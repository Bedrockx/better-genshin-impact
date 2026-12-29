using BetterGenshinImpact.GameTask.AutoTrackPath;
using System;
using System.Collections.Generic;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>成功后按发生顺序校准下一次规划的权重。失败时只结算已确认的滚轮补偿。</summary>
internal sealed class TeleportCostCalibration
{
    private enum Cost { Switch, Slider, Wheel, DragFixed, DragDistance, Locate, Secondary }

    // 异常慢样本不直接更新。来自三次成功传送的相近观测才能推动估计，单次仍只允许变化 5%。
    internal sealed class SlowSamples
    {
        private readonly Dictionary<int, (double Ms, int Count)> _recent = [];

        internal bool Confirm(int key, double ms)
        {
            var previous = _recent.GetValueOrDefault(key);
            int count = Math.Abs(ms - previous.Ms) <= previous.Ms * .25 ? Math.Min(3, previous.Count + 1) : 1;
            _recent[key] = (ms, count);
            return count == 3;
        }

        internal void Clear(int key) => _recent.Remove(key);
    }

    private readonly List<(Cost Kind, double Ms)> _samples = [];
    private readonly List<Func<GeminiGeometry, GeminiGeometry>> _geometry = [];
    private bool _recordedWheelStep;

    internal void RecordWheelStep(int count, double movement, double pixel)
    {
        // 同站多次缩放共用同一起始快照，不能互作独立证据。
        if (_recordedWheelStep || _retry || _interrupted
            || !GeminiGeometry.CanLearnWheelStep(count, Math.Abs(movement), pixel)) return;
        _recordedWheelStep = true;
        RecordGeometry(s => s.ObserveWheelStep(count, movement, pixel));
    }

    internal void RecordGeometry(Func<GeminiGeometry, GeminiGeometry> update)
    {
        if (!_retry && !_interrupted) _geometry.Add(update);
    }

    private GeminiDelayProfile _delays = GeminiDelayProfile.Default;
    private volatile bool _interrupted;

    private GeminiLearning _policy = GeminiLearning.ForLevel(1);
    private GeminiLearningState _state = new();
    private readonly List<(int Notches, double? Recovery)> _wheels = [];
    private double _completion;
    private double _dragError;
    private int _dragCount;
    private bool _retry;
    private bool _learningEnabled = true;
    internal bool? CrossMap { get; set; }
    internal int ZoomReadRetries { get; private set; }
    internal void NoteZoomReadRetry() => ZoomReadRetries++;

    internal void RecordSkippedWheel(int notches)
    {
        _wheels.Add((notches, null));
    }

    // 未到位即入账，局部捕获补偿异常后仍能保留本笔失败。正常结束只替换这一笔的预留值。
    internal int BeginWheelRecovery(int notches, double reserveMs = 400)
    {
        _wheels.Add((notches, reserveMs));
        return _wheels.Count - 1;
    }

    internal void FinishWheelRecovery(int index, double elapsedMs, bool failed = false)
    {
        var current = _wheels[index];
        if (double.IsFinite(elapsedMs) && elapsedMs > 0)
            _wheels[index] = (current.Notches, failed ? Math.Max(current.Recovery ?? 0, elapsedMs) : elapsedMs);
    }

    internal void AbortAttempt(GeminiTeleportConfig config, int resetVersion)
    {
        if (!_learningEnabled || _interrupted || !_wheels.Exists(w => w.Recovery > 0)) return;
        lock (config.CalibrationLock)
        {
            if (_interrupted || config.ResetVersion != resetVersion) return;
            var state = _policy.Normalize(config.Learning);
            config.Learning = ApplyWheels(state, failuresOnly: true);
            _wheels.Clear();
        }
    }

    private GeminiLearningState ApplyWheels(GeminiLearningState state, bool failuresOnly)
    {
        foreach (var w in _wheels)
        {
            if (failuresOnly && w.Recovery is not > 0) continue;
            state = GeminiLearning.ObserveWheel(state, w.Notches <= 4, w.Recovery);
        }
        return state;
    }

    internal int PollCompletion(double elapsed, double checkMs) =>
        _learningEnabled && CrossMap is bool cross
            ? _policy.CompletionPoll(_state, elapsed, cross, checkMs)
            : GeminiTeleportSettings.DefaultCompletionPollIntervalMilliseconds;

    internal void RecordCompletion(double ms)
    {
        if (CrossMap.HasValue) _completion = ms;
    }
    internal void RecordPredictionError(double px)
    {
        if (px is >= 0 and <= 240)
        {
            _dragError += px;
            _dragCount++;
        }
    }

    internal void RecordWheelSuccess(int notches) => _wheels.Add((notches, 0));

    internal void BeginAttempt(GeminiDelayProfile delays, GeminiTeleportSettings? settings = null, bool retry = false)
    {
        _retry = retry;
        CrossMap = null;
        ZoomReadRetries = 0;
        _recordedWheelStep = false;
        _wheels.Clear();
        _completion = _dragError = _dragCount = 0;
        _policy = settings?.Policy ?? GeminiLearning.ForLevel(1);
        _learningEnabled = settings?.LearningEnabled ?? true;
        _state = settings?.Learning ?? new();
        _samples.Clear();
        _geometry.Clear();
        _interrupted = false;
        _delays = delays;
    }

    internal void Interrupt() => _interrupted = true;

    internal void RecordSwitch(AreaSwitchKind kind, double beforeClickMs, double afterClickMs)
    {
        // 规划只在提瓦特同图跳板间竞价。缩放可提前开始，估价时才扣掉它与拖动解锁的重叠。
        if (kind != AreaSwitchKind.TeyvatSameMap || !(beforeClickMs > 0 && afterClickMs > 0)) return;
        double readyMs = Math.Max(afterClickMs, _delays.TeyvatDragReadyAfterClickMs);
        Add(Cost.Switch, beforeClickMs + readyMs - CostModelParams.SwitchDelta(_delays));
    }

    internal void RecordSlider(double elapsedMs, bool movedCursorBack, double zoomDelta)
    {
        if (!(elapsedMs > 0) || zoomDelta is not (> 0 and <= 5)) return;
        // 滑块基准含回中前的一步等待和回中后的停稳。省去回中时补回同档等待再折算。
        double skippedMs = CostModelParams.SkippedSliderWait(_delays, movedCursorBack);
        Add(Cost.Slider, elapsedMs + skippedMs - CostModelParams.SliderDelta(_delays, zoomDelta));
    }

    internal void RecordWheel(double elapsedMs, int notches)
    {
        if (!(elapsedMs > 0) || notches is < 1 or > MapZoomExecutor.MaxWheelNotchesSingleShot) return;
        Add(Cost.Wheel, elapsedMs - CostModelParams.WheelStepsMs(_delays, notches) - CostModelParams.WheelDelta(_delays));
    }

    internal void RecordDrag(double beforeBrakeMs, double movingMs, double settleMs, int steps, double verifiedMs = 0)
    {
        if (!(movingMs > 0 && beforeBrakeMs > movingMs && settleMs >= 0 && verifiedMs >= 0) ||
            steps is < 3 or > MapDragExecutor.MaxMoveSteps) return;

        // 只把实际移动的时间按步数归入距离项。定位及复检超出刹车的部分计入固定项，后置缩放后的独立定位仍另计。
        double fixedMs = beforeBrakeMs - movingMs + Math.Max(Math.Max(settleMs, verifiedMs), _delays.DragMinBrakeHoldMs);
        Add(Cost.DragFixed, fixedMs - CostModelParams.DragFixedDelta(_delays));
        Add(Cost.DragDistance, CostModelParams.NormalizeDragDistance(_delays, steps, movingMs));
    }

    internal void RecordLocalLocate(double elapsedMs) => Add(Cost.Locate, elapsedMs);

    internal void RecordSecondary(double elapsedMs)
    {
        if (elapsedMs > 0) Add(Cost.Secondary, elapsedMs - CostModelParams.SecondaryDelta(_delays));
    }

    private void Add(Cost kind, double ms)
    {
        if (!_interrupted && double.IsFinite(ms) && ms > 0) _samples.Add((kind, ms));
    }

    internal string? SampleSummary()
    {
        if (_interrupted || _retry || _samples.Count == 0) return null;
        return string.Join(",", _samples.ConvertAll(x => FormattableString.Invariant($"{x.Kind}={x.Ms:0.00}")));
    }

    internal string? WheelSummary()
    {
        if (_interrupted || _retry || _wheels.Count == 0) return null;
        // 按原始缩放意图汇总。0 表示到位，skip 表示因旧损失而改用滑块。
        return string.Join(",", _wheels.ConvertAll(x => x.Recovery is double ms
            ? FormattableString.Invariant($"{x.Notches}={ms:0.00}")
            : FormattableString.Invariant($"{x.Notches}=skip")));
    }

    internal void Publish(GeminiTeleportConfig config, int resetVersion)
    {
        // 关闭学习时保留既有数据，本场不发布任何新学习结果。
        if (!_learningEnabled) return;
        // 整次重试会改变起始视口、点击限制和待执行动作，不能代表常规路径，只结算确认失手。
        if (_retry)
        {
            AbortAttempt(config, resetVersion);
            return;
        }
        bool hasLearning = _wheels.Count != 0 || _completion > 0 || _dragCount > 0;
        if (_interrupted || (_samples.Count == 0 && _geometry.Count == 0 && !hasLearning)) return;

        double Update(Cost kind, double current, double initial)
        {
            double alpha = kind switch
            {
                Cost.Locate => _policy.Alpha,
                Cost.Wheel => _policy.WheelCostAlpha,
                _ => _policy.RouteCostAlpha
            };
            double? slow = null;
            bool accepted = false;
            foreach (var sample in _samples)
            {
                if (sample.Kind != kind) continue;
                if (sample.Ms > 4 * Math.Max(initial, current))
                {
                    slow = Math.Min(sample.Ms, slow ?? sample.Ms);
                    continue;
                }
                accepted = true;
                current += Math.Clamp(alpha * (Math.Min(sample.Ms, current * 2) - current), -.05 * current, .05 * current);
            }
            if (accepted)
                config.SlowCosts.Clear((int)kind);
            else if (slow is double ms && config.SlowCosts.Confirm((int)kind, ms))
                current += Math.Min(alpha, .05) * current;
            return current;
        }

        // 多个运行实例按当前值依次合并。只发布每项最终值，通过原有属性通知、防抖保存。
        lock (config.CalibrationLock)
        {
            if (_interrupted || config.ResetVersion != resetVersion) return;
            foreach (var update in _geometry)
                config.Geometry = update(config.Geometry);
            _geometry.Clear();
            if (hasLearning)
            {
                var state = _policy.Normalize(config.Learning);
                if (CrossMap is bool cross)
                    state = _policy.ObserveCompletion(state, _completion, cross);
                state = ApplyWheels(state, failuresOnly: false);
                if (_dragCount > 0)
                    state = state with
                    {
                        DragErrorPx = state.DragErrorPx + _policy.DragErrorAlpha(state.DragCount)
                            * (_dragError / _dragCount - state.DragErrorPx),
                        DragCount = Math.Min(1000, state.DragCount + 1)
                    };
                config.Learning = state;
                _completion = _dragError = _dragCount = 0;
                _wheels.Clear();
            }
            config.CostSwitchAreaMs = Update(Cost.Switch, config.CostSwitchAreaMs, GeminiTeleportConfig.DefaultCostSwitchAreaMs);
            config.CostZoomSliderBaseMs = Update(Cost.Slider, config.CostZoomSliderBaseMs, GeminiTeleportConfig.DefaultCostZoomSliderBaseMs);
            config.CostZoomWheelBaseMs = Update(Cost.Wheel, config.CostZoomWheelBaseMs, GeminiTeleportConfig.DefaultCostZoomWheelBaseMs);
            config.CostDragFixedMs = Update(Cost.DragFixed, config.CostDragFixedMs, GeminiTeleportConfig.DefaultCostDragFixedMs);
            config.CostDragMsPer100Px = Update(Cost.DragDistance, config.CostDragMsPer100Px, GeminiTeleportConfig.DefaultCostDragMsPer100Px);
            config.CostLocalLocateMs = Update(Cost.Locate, config.CostLocalLocateMs, GeminiTeleportConfig.DefaultCostLocalLocateMs);
            config.CostSecondarySelectMs = Update(Cost.Secondary, config.CostSecondarySelectMs, GeminiTeleportConfig.DefaultCostSecondarySelectMs);
            _samples.Clear();
        }
    }
}
