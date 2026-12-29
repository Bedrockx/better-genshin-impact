using BetterGenshinImpact.GameTask.AutoTrackPath;
using System;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>
/// 仅处理提瓦特清晰长拖的移动步间与按下前后等待。按本次位移、停稳和补救判断风险，
/// 不比较不同路线、行程、步长的耗时，也不为取样额外发送输入。
/// </summary>
internal sealed class GeminiDragTiming
{
    private readonly TpConfig _config;
    private readonly GeminiTeleportConfig _owner;
    private readonly GeminiTeleportSettings _settings;
    private readonly GeminiInterval _step;
    private readonly int _manual;
    private GeminiInterval _beforePress;
    private GeminiInterval _afterPress;
    private InputInterval? _selected;
    private bool _holdsStarted;
    private bool _held;
    private int _steps;
    private int _sent;
    private bool _pointAttempted;
    private bool _pointConfirmed;
    private bool _stationary;
    private bool _observed;
    private bool _risk;
    private bool _invalid;
    private bool _closed;

    internal GeminiDragTiming(TpConfig config, GeminiTeleportSettings settings, int manual)
    {
        _config = config;
        _owner = config.Gemini;
        _settings = settings;
        _manual = manual;
        // 仅合格长拖从固定步间起学，关闭学习、补拖和不合格输入均使用手动倍率。
        _step = new(settings, InputInterval.DragStep, GeminiDelayProfile.InitialDragStepMs, settings.Learning.DragStepInterval);
    }

    // Low 至 Persistent 分别控制下探前的合格机会和下探后需要的连续确认。
    internal static (int Opportunities, int Confirmations) Policy(int level) => level switch
    {
        0 => (28, 4), 2 => (10, 3), 3 => (8, 2), 4 => (6, 2), 5 => (4, 1), _ => (14, 3)
    };

    private bool Current => ReferenceEquals(_config.Gemini, _owner) && _config.UseGeminiTeleport
        && _settings.LearningEnabled
        && _owner.ResetVersion == _settings.ResetVersion && _owner.LearningLevel == _settings.LearningLevel
        && _owner.InputIntervalMultiplier == _settings.InputIntervalMultiplier
        && _owner.UseLandmarkPositioning && _owner.RecognitionDelayScale == 1;

    internal static bool Enabled(GeminiTeleportSettings settings, string map, int width, int height,
        int retries, bool force, int activityVersion) =>
        retries == 0 && !force && activityVersion == 0 && width == 1920 && height == 1080
        && map == "Teyvat" && settings.UseLandmarkPositioning && settings.RecognitionDelayScale == 1
        && settings.LearningEnabled;

    internal static bool CanStart(int iteration, bool verified, bool clearStart, bool dark, double zoom,
        bool verifyEnd, bool longDrag, int rereads) =>
        iteration == 0 && verified && clearStart && !dark && zoom is >= 1 and <= 6
        && !MapDragExecutor.IsHighZoomDrag(zoom) && verifyEnd && longDrag && rereads == 0;

    // 原起手共用一个倍率值，按前和按后分开读回。刚接纳的起手优先复核，随后优先原步间。
    internal (int Before, int After) BeginHolds(int manual, int steps)
    {
        if (_holdsStarted || _steps != 0 || _closed || !Current || steps is < 23 or > MapDragExecutor.MaxMoveSteps)
            Invalidate();
        if (_invalid || _risk) return (manual, manual);
        _holdsStarted = true;
        _beforePress = new(_settings, InputInterval.DragBefore, manual, _settings.Learning.DragBeforeInterval);
        _afterPress = new(_settings, InputInterval.DragAfter, manual, _settings.Learning.DragAfterInterval);
        if (_beforePress.Recheck) _selected = InputInterval.DragBefore;
        else if (_afterPress.Recheck) _selected = InputInterval.DragAfter;
        else if (_step.Ready) _selected = InputInterval.DragStep;
        else if (_beforePress.Ready) _selected = InputInterval.DragBefore;
        else if (_afterPress.Ready) _selected = InputInterval.DragAfter;

        return (_selected == InputInterval.DragBefore ? _beforePress.Request : _beforePress.Reliable,
            _selected == InputInterval.DragAfter ? _afterPress.Request : _afterPress.Reliable);
    }

    internal void HoldsCompleted() => _held = _holdsStarted;

    internal int Begin(int steps, bool clear)
    {
        if (_steps != 0 || _closed || !Current || !clear || steps is < 23 or > MapDragExecutor.MaxMoveSteps)
            Invalidate();
        if (_invalid || _risk) return _manual;
        _steps = steps;
        if (!_holdsStarted && _step.Ready) _selected = InputInterval.DragStep;
        return _selected == InputInterval.DragStep ? _step.Request : _step.Reliable;
    }

    internal void StepCompleted() => _sent++;

    internal void Invalidate()
    {
        if (!_risk) _invalid = true;
    }

    private bool Tried => _selected is not null;
    private bool Applied => _steps > 0 && _sent == _steps;

    // 已有清晰的零位移证据时，后续换点补拖不能将这次风险抹掉。
    internal void NoMotion()
    {
        if (!_invalid && Applied) _risk = true;
        else Invalidate();
    }

    private static bool Reliable(DragLocateResult end, double zoom) =>
        end.Found && end.UsedLandmarks && !end.UsedDeadReckon && !end.Retried && !end.ZoomChanged
        && end.MeasuredZoom is >= 1 and <= 6 && Math.Abs(end.MeasuredZoom.Value - zoom) <= 1e-6;

    internal void NoMotionAfterLocate(DragLocateResult end, double zoom, bool settled, bool checkedStill,
        bool lowContrast, int rereads)
    {
        if (settled && checkedStill && !lowContrast && rereads == 0 && Reliable(end, zoom)) NoMotion();
        else Invalidate();
    }

    internal void VerifyDrag(bool stationary)
    {
        _stationary = stationary;
        if (!stationary) Invalidate();
    }

    internal void Observe(DragGeometrySample sample, double cosine, double finalZoom, bool eligible, int rereads)
    {
        if (_observed || !Applied || !_stationary || !sample.StartVerified || sample.LowContrast || rereads != 0
            || !Reliable(sample.End, sample.Zoom) || !double.IsFinite(finalZoom) || Math.Abs(finalZoom - sample.Zoom) > 1e-6
            || sample.Travel is not (> 950 and < 3000) || !double.IsFinite(sample.Actual) || sample.Actual < 0
            || !double.IsFinite(cosine) || !double.IsFinite(sample.Error) || sample.Error < 0)
        {
            Invalidate();
            return;
        }

        // 当前行程的方向、相对位移和终点可信度必须同时成立。一般的模型偏差不算步间失手。
        double ratio = sample.Actual / sample.Travel;
        bool aligned = cosine is >= .99 and <= 1.000001;
        if (eligible && aligned && ratio is >= .70 and <= 1.01 && sample.Error <= 45)
            _observed = true;
        else if (!_invalid && (Tried || aligned && ratio < .70 && sample.Actual + 45 < sample.Predicted))
            _risk = true;
        else Invalidate();
    }

    internal void BeforePoint()
    {
        if (_pointAttempted) Invalidate();
        _pointAttempted = true;
    }

    internal void PointResult(bool confirmed)
    {
        if (!_pointAttempted || _pointConfirmed || !confirmed) Invalidate();
        _pointConfirmed = confirmed;
    }

    internal void Complete(bool success, bool uninterrupted, int rereads)
    {
        if (_closed) return;
        _closed = true;
        if (!uninterrupted || !Current || (!Applied && !_held)) return;
        if (rereads != 0) Invalidate();
        var feedback = _risk ? InputFeedback.Risk
            : Applied && !_invalid && success && _observed && _pointConfirmed ? InputFeedback.Clean
            : InputFeedback.Unknown;

        // 无试探时的零位移保留原步间处理。仅凭一次零位移不能同时认定按前和按后都过短。
        var snapshot = _settings.Learning;
        // >6 ms 的中途检查可能提前结束拖动。部分实发的试短先暂停，未发出的试短不消费。
        bool triedPart = _selected == InputInterval.DragStep && _steps > 0 && _sent > 0;
        var step = (Applied || triedPart) && (_selected is null or InputInterval.DragStep)
            ? _step.Result(feedback) : null;
        GeminiDragTimingState? HoldResult(InputInterval item, GeminiInterval interval)
        {
            if (!_held || _selected != item && (_selected != null || feedback != InputFeedback.Clean)) return null;
            var next = interval.Result(feedback);
            return next is not null && next.IntervalMs < interval.Reliable ? next with { Recheck = true } : next;
        }
        var before = HoldResult(InputInterval.DragBefore, _beforePress);
        var after = HoldResult(InputInterval.DragAfter, _afterPress);
        if (step is null && before is null && after is null) return;
        lock (_owner.CalibrationLock)
        {
            var now = _owner.Learning;
            if (!Current || !ReferenceEquals(now.DragStepInterval, snapshot.DragStepInterval)
                || !ReferenceEquals(now.DragBeforeInterval, snapshot.DragBeforeInterval)
                || !ReferenceEquals(now.DragAfterInterval, snapshot.DragAfterInterval)) return;
            _owner.Learning = now with
            {
                DragStepInterval = step ?? now.DragStepInterval,
                DragBeforeInterval = before ?? now.DragBeforeInterval,
                DragAfterInterval = after ?? now.DragAfterInterval
            };
        }
    }
}
