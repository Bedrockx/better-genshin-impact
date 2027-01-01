using BetterGenshinImpact.GameTask.AutoTrackPath;
using System;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>一次首轮只采纳计划滑块或原地直点。用已有画面判断，不增加截图和补点。</summary>
internal sealed class GeminiActionTiming(TpConfig config, GeminiTeleportSettings settings)
{
    private readonly GeminiTeleportConfig _owner = config.Gemini;
    private InputInterval? _planned;
    private InputInterval? _active;
    private GeminiInterval _interval;
    private bool _sent;
    private bool _invalid;
    private bool _closed;
    private bool _confirmed;
    private bool _clicked;
    private bool _verifiedPoint;
    private bool _silence;
    private bool _responded;
    private bool _sliderRecovered;
    private bool _sliderSettled;
    private double _from;
    private int _unchanged;
    private bool _missedSlider;

    internal static bool Enabled(GeminiTeleportSettings settings, int width, int height, int retries,
        bool force, int activityVersion) => settings.LearningEnabled && width == 1920 && height == 1080
        && settings.RecognitionDelayScale == 1 && retries == 0 && !force && activityVersion == 0;

    private bool Current => !_closed && config.UseGeminiTeleport && ReferenceEquals(config.Gemini, _owner)
        && settings.LearningEnabled && settings.ResetVersion == _owner.ResetVersion
        && _owner.LearningLevel == settings.LearningLevel && _owner.RecognitionDelayScale == 1
        && _owner.InputIntervalMultiplier == settings.InputIntervalMultiplier;

    internal void SetPlan(RouteStrategyKind strategy, bool directWaypoint)
    {
        _planned = strategy switch
        {
            RouteStrategyKind.ZoomOnly => InputInterval.Slider,
            RouteStrategyKind.DirectClick when directWaypoint => InputInterval.ClickHold,
            _ => null
        };
    }

    internal void Invalidate() => _invalid = true;

    internal int BeginSlider(int manual, double from, double target, bool usable)
    {
        if (_planned != InputInterval.Slider || !usable || _active != null || _invalid || !Current
            || from is not (>= 1 and <= 6) || target is not (>= 1 and <= 6) || Math.Abs(from - target) < .25)
        {
            Invalidate();
            return manual;
        }
        _active = InputInterval.Slider;
        _from = from;
        _interval = new(settings, InputInterval.Slider, manual, settings.Learning.SliderInterval);
        return _interval.Request;
    }

    internal void SliderReleased() => _sent = _active == InputInterval.Slider;

    internal void SliderFrame(double? zoom)
    {
        if (_active != InputInterval.Slider || _invalid || _missedSlider) return;
        // 只看原本就会读取的手柄。早期仍在原位很常见，不能据此认为丢拖。
        _unchanged = AtOrigin(zoom) ? _unchanged + 1 : 0;
    }

    private bool AtOrigin(double? zoom) => zoom is >= 1 and <= 6 && Math.Abs(zoom.Value - _from) <= .08;

    internal void SliderRetry(double? actual, bool movedOffSlider)
    {
        if (!_sent || _invalid || movedOffSlider || !AtOrigin(actual) || _unchanged < 2)
            Invalidate();
        else
            _missedSlider = true;
    }

    internal void SliderSettled(int attempt, double actual, double target, bool movedOffSlider, int rereads = 0)
    {
        if (_active != InputInterval.Slider || _invalid) return;
        if (!_sent || movedOffSlider || rereads != 0 || !MapZoomExecutor.IsZoomAtTarget(actual, target, .15, null)
            || (actual - _from) * (target - _from) <= 0)
            Invalidate();
        else if (attempt == 0 && !_missedSlider)
            _sliderSettled = true;
        else if (attempt == 1 && _missedSlider)
            _sliderRecovered = true;
        else Invalidate();
    }

    internal int BeforePoint(int manual, bool verified, int rereads)
    {
        if (_clicked || rereads != 0) Invalidate();
        _clicked = true;
        if (_planned != InputInterval.ClickHold || _invalid || !Current || _active != null) return manual;
        _active = InputInterval.ClickHold;
        _verifiedPoint = verified;
        _interval = new(settings, InputInterval.ClickHold, manual, settings.Learning.ClickHoldInterval);
        return _interval.Request;
    }

    internal void ClickReleased()
    {
        if (_active == InputInterval.ClickHold && !_invalid) _sent = true;
    }

    internal void OtherPanel() => PointResult(singleDirectResponse: false, emptyMap: false);

    internal void PointResult(bool singleDirectResponse, bool emptyMap)
    {
        if (_invalid || !_sent || emptyMap && _responded) return;
        _confirmed = singleDirectResponse;
        _responded = !emptyMap;
        // 未经画面定位核实的投影点可能偏离锚点。空窗只能暂停试短，不能给保持时间记错。
        if (!_confirmed && emptyMap && _active == InputInterval.ClickHold && _verifiedPoint)
            _silence = true;
    }

    private GeminiLearningState? Result(bool success, int rereads, GeminiLearningState now)
    {
        var snapshot = settings.Learning;
        bool slider = _active == InputInterval.Slider;
        var before = slider ? snapshot.SliderInterval : snapshot.ClickHoldInterval;
        if (!ReferenceEquals(before, slider ? now.SliderInterval : now.ClickHoldInterval)
            || !slider && now.ClickHoldSilencePending != snapshot.ClickHoldSilencePending) return null;

        bool eligible = !_invalid && rereads == 0 && success && _confirmed;
        var feedback = InputFeedback.Unknown;
        bool pending = now.ClickHoldSilencePending;
        if (slider)
        {
            if (eligible && _sliderSettled) feedback = InputFeedback.Clean;
            // 原地持续未动，原逻辑以倍率重拖。稳定到位时局部证据已经完整，
            // 之后的列表、改点和重读不应抹掉它。中断和过期快照仍由 Complete 拦截。
            else if (_sliderRecovered || (!_invalid && rereads == 0 && _missedSlider && _interval.Ready))
                feedback = InputFeedback.Risk;
        }
        else if (_silence && rereads == 0)
        {
            // 仅首击完整无响应窗口。改点或重定位救回不作为按住时间的证据。
            // 日常档须连续两次经定位确认的空窗。试短有风险则立即退回。
            bool same = pending && before?.Multiplier == settings.InputIntervalMultiplier
                && before.Level == settings.LearningLevel && before.IntervalMs == _interval.Reliable;
            if (!_interval.Ready && !same)
                return now with { ClickHoldInterval = _interval.Restart, ClickHoldSilencePending = true };
            feedback = InputFeedback.Risk;
            pending = false;
        }
        else if (_responded)
        {
            // 首击已出现面板就打断连续空窗。补按 F、列表和错误面板不增加成功次数。
            pending = false;
            if (eligible) feedback = InputFeedback.Clean;
        }

        var next = _interval.Result(feedback);
        if ((next is null || next == before) && pending == now.ClickHoldSilencePending) return null;
        return slider ? now with { SliderInterval = next }
            : now with { ClickHoldInterval = next ?? before, ClickHoldSilencePending = pending };
    }

    internal void Complete(bool success, bool uninterrupted, int rereads)
    {
        if (_closed || !_sent)
        {
            _closed = true;
            return;
        }
        lock (_owner.CalibrationLock)
        {
            bool publish = uninterrupted && Current;
            _closed = true;
            if (publish && Result(success, rereads, _owner.Learning) is { } next) _owner.Learning = next;
        }
    }
}
