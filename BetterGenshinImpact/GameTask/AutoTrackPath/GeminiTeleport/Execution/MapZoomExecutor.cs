using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGI.Plugin.GeminiTeleport;

internal enum ZoomPurpose { Planned, Recovery }

/// <summary>
/// 大地图缩放执行器：
/// 小幅度缩放可使用滚轮，大幅度缩放和滚轮兜底使用滑块。仅用可辨识的首轮动作标定几何。
/// 操作档位控制滚轮和滑块节奏，识别档位控制滚轮和滑块缩放后的画面停稳等待。
/// </summary>
internal sealed class MapZoomExecutor
{
    private const int ZoomButtonX1080 = 47;
    // 1080p 把手模板覆盖 x=35..60，x=62 仍可拖动且光标避开模板取样区。
    internal const double SliderDragX1080 = ZoomButtonX1080 + 15.0d;
    internal const int MaxWheelNotchesSingleShot = 10;

    private readonly GeminiRuntime _runtime;
    private readonly TpConfig _tpConfig;
    private readonly GeminiTeleportSettings _settings;
    private readonly ILogger? _detailLogger;
    private readonly CancellationToken _ct;
    private readonly GeminiDelayProfile _delays;
    private readonly Func<ImageRegion, double?> _measureFrameZoom;

    public MapZoomExecutor(
        GeminiRuntime runtime,
        TpConfig tpConfig,
        GeminiTeleportSettings settings,
        GeminiDelayProfile delays,
        Func<ImageRegion, double?> measureFrameZoom,
        ILogger logger,
        CancellationToken ct)
    {
        _runtime = runtime;
        _tpConfig = tpConfig;
        _settings = settings;
        _detailLogger = TeleportProbeSession.DetailLogger(logger);
        _ct = ct;
        _delays = delays;
        _measureFrameZoom = measureFrameZoom;
    }

    public async Task<double> AdjustZoomAsync(
        double currentZoom,
        double targetZoom,
        Func<double> measureZoom,
        ZoomPurpose purpose,
        TeleportProbeSession? probe = null,
        bool moveCursorToCenterAfter = true,
        double? maxAllowedZoom = null,
        bool isUndergroundDarkened = false)
    {
        _ct.ThrowIfCancellationRequested();
        targetZoom = Math.Clamp(targetZoom, 1.0d, 6.0d);
        if (currentZoom is not (>= 1.0d and <= 6.0d))
        {
            currentZoom = measureZoom();
        }

        if (purpose == ZoomPurpose.Recovery) _runtime.InvalidateTiming();
        Func<double, int, Task<double>> wheel = (from, count) => AdjustByWheelAsync(from, targetZoom, measureZoom, probe, count);
        return await ExecuteZoomAsync(currentZoom, targetZoom, _tpConfig.PrecisionThreshold, maxAllowedZoom,
            _settings.Costs(_delays, 1), moveCursorToCenterAfter, _runtime.Calibration, wheel,
            (from, source) => AdjustBySliderAsync(from, targetZoom, source, probe, moveCursorToCenterAfter,
                maxAllowedZoom, isUndergroundDarkened, wheel),
            5d * _runtime.SystemInfo.ZoomOutMax1080PRatio / (_tpConfig.ZoomEndY - _tpConfig.ZoomStartY), purpose);
    }

    // 显示上限只用于规划。三次失读后不能据此投影、点击或学习滚轮成败。
    internal static double ReadRequiredZoom(Func<double?> read, Action wait)
    {
        for (int i = 0; i < 3; i++)
        {
            if (i > 0) wait();
            if (read() is double zoom and >= 1 and <= 6) return zoom;
        }

        throw new RetryException("连续三次无法确认地图缩放档位，重新定位");
    }

    internal static async Task<double> ExecuteZoomAsync(double currentZoom, double targetZoom, double precision,
        double? maxAllowedZoom, CostModelParams costs, bool returnCursor, TeleportCostCalibration calibration,
        Func<double, int, Task<double>> wheel, Func<double, ZoomPurpose, Task<double>> slider,
        double zoomPerPixel = double.NaN, ZoomPurpose purpose = ZoomPurpose.Planned)
    {
        if (currentZoom is not (>= 1 and <= 6))
            throw new RetryException("缩放前无法确认地图档位");
        if (IsZoomAtTarget(currentZoom, targetZoom, precision, maxAllowedZoom))
            return currentZoom;

        // 定位自救、终检复原和点击纠偏可以产生真实损失，但不代表正常缩放的耗时、步距或成功机会。
        bool planned = purpose == ZoomPurpose.Planned;
        double tolerance = Math.Max(precision, .12);
        var choice = TeleportPathPlanner.ChooseZoom(Math.Abs(targetZoom - currentZoom), costs, returnCursor);
        if (!choice.Wheel)
        {
            double adjusted = await slider(currentZoom, purpose);
            if (planned && choice.Notches > 0) calibration.RecordSkippedWheel(choice.Notches);
            return adjusted;
        }

        async Task<(double Zoom, bool Arrived, bool Moved)> Scroll(double from, int count, bool primary)
        {
            int retries = calibration.ZoomReadRetries;
            long start = Stopwatch.GetTimestamp();
            double zoom = await wheel(from, count);
            if (zoom is not (>= 1 and <= 6))
                throw new RetryException("滚轮操作后未读到有效缩放档位");

            bool arrived = IsZoomAtTarget(zoom, targetZoom, tolerance, maxAllowedZoom);
            bool moved = MovedToward(from, zoom, targetZoom);
            // 补滚已计入首次意图的恢复开销。失读后补采的帧仍可用于到位检查。
            if (planned && primary && arrived && moved && retries == calibration.ZoomReadRetries)
            {
                calibration.RecordWheelSuccess(count);
                calibration.RecordWheel(Stopwatch.GetElapsedTime(start).TotalMilliseconds, count);
                if (from is > 1.15 and < 5.85 && zoom is > 1.15 and < 5.85 && Math.Abs(zoom - targetZoom) <= .12)
                    calibration.RecordWheelStep(count, zoom - from, zoomPerPixel);
            }
            return (zoom, arrived, moved);
        }

        var first = await Scroll(currentZoom, choice.Notches, primary: true);
        if (first.Arrived) return first.Zoom;

        long recovery = Stopwatch.GetTimestamp();
        double reserveMs = Math.Max(400, costs.CostZoomSliderBaseMs + costs.CostZoomWheelBaseMs);
        int entry = calibration.BeginWheelRecovery(choice.Notches, reserveMs);
        bool completed = false;
        try
        {
            double afterWheel = first.Zoom;
            var correction = TeleportPathPlanner.ChooseZoom(Math.Abs(targetZoom - afterWheel), costs, returnCursor);
            if (first.Moved && correction.Wheel)
            {
                var second = await Scroll(afterWheel, correction.Notches, primary: false);
                afterWheel = second.Zoom;
                if (second.Arrived)
                {
                    completed = true;
                    return afterWheel;
                }
            }

            double result = await slider(afterWheel, ZoomPurpose.Recovery);
            completed = true;
            return result;
        }
        finally
        {
            // 补偿本身异常时，已确认的首次失手至少按实际等待和预留中的较大者计一次。
            calibration.FinishWheelRecovery(entry, Stopwatch.GetElapsedTime(recovery).TotalMilliseconds, !completed);
        }
    }

    private static bool MovedToward(double from, double zoom, double target)
        => (zoom - from) * (target - from) > 0 && Math.Abs(zoom - from) >= .03;

    private async Task<double> AdjustByWheelAsync(
        double currentZoom, double targetZoom, Func<double> measureZoom, TeleportProbeSession? probe, int notches)
    {
        _runtime.ActionTiming?.Invalidate();
        // 光标置于地图安全中心再滚动
        MoveTo1080P(960, 540);
        await PreciseDelayHelper.DelayAsync(_runtime, _delays.WheelPreScrollDelayMs, _ct);

        // 缩放语义：1.0 最大(放大), 6.0 最小(缩小)；向下滚(-1)增大 zoomLevel，向上滚(+1)减小 zoomLevel
        int sign = targetZoom > currentZoom ? -1 : 1;
        int intervalMs = _delays.WheelNotchIntervalMs;
        for (int i = 0; i < notches; i++)
        {
            _ct.ThrowIfCancellationRequested();
            _runtime.Input.Foreground.Mouse.VerticalScroll(sign);
            if (i + 1 < notches)
            {
                await PreciseDelayHelper.DelayAsync(_runtime, intervalMs, _ct);
            }
        }

        await PreciseDelayHelper.DelayAsync(_runtime, _delays.WheelSettleMs, _ct);
        double afterZoom = measureZoom();
        probe?.RecordZoom("wheel");
        return afterZoom;
    }

    internal static bool IsLargeSliderChange(double zoomDelta) => zoomDelta >= 1.2d;

    public async Task<double> AdjustBySliderAsync(
        double currentZoom,
        double targetZoom,
        ZoomPurpose purpose,
        TeleportProbeSession? probe = null,
        bool moveCursorToCenterAfter = true,
        double? maxAllowedZoom = null,
        bool isUndergroundDarkened = false,
        Func<double, int, Task<double>>? wheel = null)
    {
        if (currentZoom is not (>= 1.0d and <= 6.0d))
        {
            throw new RetryException("无法读取滑块拖动前的缩放档位");
        }

        targetZoom = Math.Clamp(targetZoom, 1.0d, 6.0d);
        if (purpose == ZoomPurpose.Recovery) _runtime.InvalidateTiming();
        double bias = (targetZoom > 1.05d && targetZoom < 5.95d) ? _settings.Geometry.SliderBias : 0.0d;
        double aimedZoom = Math.Clamp(targetZoom - bias, 1.0d, 6.0d);

        double targetY = _tpConfig.ZoomStartY + (_tpConfig.ZoomEndY - _tpConfig.ZoomStartY) * (aimedZoom - 1.0d) / 5.0d;
        var sampleBefore = new Vec3b[MapDragExecutor.MapSamplePointCount];
        int manual = _delays.OperationStepDelayMs;
        double targetTolerance = Math.Max(_tpConfig.PrecisionThreshold, 0.15d);
        double afterZoom;
        for (int attempt = 0; ; attempt++)
        {
            long startTick = Stopwatch.GetTimestamp();
            double initialY = _tpConfig.ZoomStartY + (_tpConfig.ZoomEndY - _tpConfig.ZoomStartY) * (currentZoom - 1.0d) / 5.0d;
            double zoomDelta = Math.Abs(currentZoom - targetZoom);
            bool hasSampleBefore = TryCaptureSliderCanvasSamples(sampleBefore);
            bool sampleIsFlat = hasSampleBefore && MapDragExecutor.IsMapSampleFlat(sampleBefore, MapDragExecutor.MapSampleThreshold(10, isUndergroundDarkened));

            // 同一个值只用于首次滑块的按前、按后和松开前。补拖和回中沿用用户倍率。
            int opDelay = attempt == 0 && _runtime.ActionTiming is { } timing
                ? timing.BeginSlider(manual, currentZoom, targetZoom, purpose == ZoomPurpose.Planned
                    && hasSampleBefore && !isUndergroundDarkened && _runtime.Calibration.ZoomReadRetries == 0)
                : manual;
            MoveTo1080P(SliderDragX1080, initialY);
            await PreciseDelayHelper.DelayAsync(_runtime, opDelay, _ct);
            try
            {
                _runtime.PressLeft();
                await PreciseDelayHelper.DelayAsync(_runtime, opDelay, _ct);
                MoveTo1080P(SliderDragX1080, targetY);
                await PreciseDelayHelper.DelayAsync(_runtime, opDelay, _ct);
            }
            finally
            {
                _runtime.ReleaseLeft();
            }

            if (attempt == 0) _runtime.ActionTiming?.SliderReleased();
            if (moveCursorToCenterAfter)
            {
                await PreciseDelayHelper.DelayAsync(_runtime, manual, _ct);
                MoveTo1080P(960, 540);
                await PreciseDelayHelper.DelayAsync(_runtime, _delays.SliderPostMoveSettleMs, _ct);
            }

            var (settled, sampledZoom, movedOffSlider) = await WaitSliderCanvasSettleAsync(
                hasSampleBefore ? sampleBefore : null, sampleIsFlat, zoomDelta, targetZoom,
                maxAllowedZoom, cursorOnSlider: !moveCursorToCenterAfter, isUndergroundDarkened: isUndergroundDarkened);
            if (settled && sampledZoom is double settledZoom)
            {
                afterZoom = settledZoom;
                _runtime.ActionTiming?.SliderSettled(attempt, afterZoom, targetZoom, movedOffSlider,
                    _runtime.Calibration.ZoomReadRetries);
                // 补读、补拖及滚轮或定位失败后的接管只用于恢复现场。
                if (attempt == 0 && !movedOffSlider)
                    RecordSettledSlider(_runtime.Calibration, purpose, currentZoom, targetZoom, aimedZoom, afterZoom,
                        Stopwatch.GetElapsedTime(startTick).TotalMilliseconds, moveCursorToCenterAfter, opDelay == manual);
                break;
            }

            _runtime.DragTiming?.Invalidate();
            // 超时边缘补采一帧，避免画布刚好晚几毫秒完成渲染时把已到位的结果误判成失败重试。
            double? fallbackZoom = TryReadZoomAfterTimeout(!moveCursorToCenterAfter, ref movedOffSlider);
            if (IsZoomAtTarget(fallbackZoom, targetZoom, targetTolerance, maxAllowedZoom))
            {
                _runtime.ActionTiming?.Invalidate();
                afterZoom = fallbackZoom!.Value;
                _detailLogger?.LogDebug("[GeminiZoom] 滑块缩放超时后补读确认已到位 target={Target:0.00} actual={Actual:0.00}",
                    targetZoom, afterZoom);
                break;
            }

            if (attempt == 0 && fallbackZoom is double observedZoom && Math.Abs(observedZoom - currentZoom) <= 0.08d)
            {
                _detailLogger?.LogDebug("[GeminiZoom] 滑块拖动疑似被吞（target={Target:0.00} actual={Actual:0.00}），原地补拖一次",
                    targetZoom, observedZoom);
                _runtime.ActionTiming?.SliderRetry(observedZoom, movedOffSlider);
                currentZoom = observedZoom;
                continue;
            }

            if (wheel is not null && maxAllowedZoom is double limit && fallbackZoom is double near && near > limit)
            {
                bool firstPlanned = purpose == ZoomPurpose.Planned && attempt == 0 && !movedOffSlider
                    && hasSampleBefore && !sampleIsFlat && !isUndergroundDarkened;
                var miss = new SliderOvershoot(currentZoom, targetZoom, aimedZoom, near, limit, sampledZoom);
                probe?.RecordZoom("slider");
                return await CorrectSliderOvershootAsync(miss, targetTolerance, _settings, wheel,
                    firstPlanned ? _runtime.Calibration : null, _ct);
            }

            _detailLogger?.LogDebug("[GeminiZoom] 滑块缩放停稳或到位确认超时 target={Target:0.00} actual={Actual:0.00}",
                targetZoom, fallbackZoom ?? sampledZoom);
            throw new RetryException("滑块缩放后的地图画布未能确认停稳或到位");
        }

        probe?.RecordZoom("slider");
        return afterZoom;
    }

    internal readonly record struct SliderOvershoot(double From, double Target, double Aimed, double Observed,
        double Limit, double? Stable);

    // 用超时补读的实际档位向内补滚一次。直接调用滚轮执行器，避免失败后再次转滑块。
    internal static async Task<double> CorrectSliderOvershootAsync(SliderOvershoot miss, double tolerance,
        GeminiTeleportSettings settings, Func<double, int, Task<double>> wheel,
        TeleportCostCalibration? calibration, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        double delta = miss.Observed - miss.Target;
        if (!settings.EnableWheelZoom || miss.Observed is not (>= 1 and <= 6)
            || !(miss.Target <= miss.Limit && miss.Limit < miss.Observed)
            || delta > Math.Min(.35, settings.WheelZoomMaxDelta) + 1e-9
            || Math.Abs(miss.Observed - miss.From) <= .08 || !MovedToward(miss.From, miss.Observed, miss.Target))
            throw new RetryException("滑块缩放后的地图画布未能确认停稳或到位");

        double step = settings.Geometry.WheelStep;
        int count = miss.Observed - step > miss.Limit || delta > 1.5 * step ? 2 : 1;
        double corrected = await wheel(miss.Observed, count);
        ct.ThrowIfCancellationRequested();
        if (!IsZoomAtTarget(corrected, miss.Target, tolerance, miss.Limit))
            throw new RetryException("滑块超限后补滚仍未到位，重新定位");

        // 只学习首拖在补滚前的偏差。停稳帧与补读必须指向同一手柄位置，补救不计时、不标定滚轮。
        if (calibration is { ZoomReadRetries: 0 } && miss.Stable == miss.Observed)
            RecordSliderBias(calibration, miss.Target, miss.Aimed, miss.Observed);
        return corrected;
    }

    internal static void RecordSettledSlider(TeleportCostCalibration calibration, ZoomPurpose purpose,
        double from, double target, double aimed, double actual, double elapsedMs, bool returnCursor, bool standardTiming = true)
    {
        if (purpose != ZoomPurpose.Planned || !MovedToward(from, actual, target)) return;
        if (standardTiming) calibration.RecordSlider(elapsedMs, returnCursor, Math.Abs(from - target));
        RecordSliderBias(calibration, target, aimed, actual);
    }

    private static void RecordSliderBias(TeleportCostCalibration calibration, double target, double aimed, double actual)
    {
        if (target is not (> 1.15 and < 5.85) || aimed is not (> 1.15 and < 5.85) || actual is not (> 1.15 and < 5.85))
            return;

        double observedBias = Math.Clamp(actual - aimed, -.18, .18);
        calibration.RecordGeometry(s => s with
        {
            SliderBias = Math.Clamp(s.SliderBias * .4 + observedBias * .6, -.18, .18)
        });
    }

    private async Task<(bool Settled, double? Zoom, bool MovedOffSlider)> WaitSliderCanvasSettleAsync(
        Vec3b[]? sampleBefore, bool sampleIsFlat, double zoomDelta, double targetZoom,
        double? maxAllowedZoom, bool cursorOnSlider, bool isUndergroundDarkened)
    {
        int sampleThreshold = MapDragExecutor.MapSampleThreshold(3, isUndergroundDarkened);
        var curSamples = new Vec3b[MapDragExecutor.MapSamplePointCount];
        var prevSamples = new Vec3b[MapDragExecutor.MapSamplePointCount];
        bool needsMotion = sampleBefore is not null && !sampleIsFlat && zoomDelta >= 0.25d;
        bool motionSeen = !needsMotion;
        bool movedOffSlider = false;
        bool isLargeZoom = IsLargeSliderChange(zoomDelta);
        int minSettleMs = _delays.GetSliderZoomMinSettleMs(isLargeZoom);
        int stableTimeoutMs = _delays.GetSliderZoomStableTimeoutMs(isLargeZoom);
        double targetTolerance = Math.Max(_tpConfig.PrecisionThreshold, 0.15d);
        const int pollMs = 13;
        int hits = 0;
        bool hasPrev = false;
        double? sampledZoom = null;
        long startTick = Stopwatch.GetTimestamp();
        long lastMotionTick = startTick;
        long settleTick = startTick;

        while (Stopwatch.GetElapsedTime(motionSeen ? settleTick : startTick).TotalMilliseconds
               < (motionSeen ? stableTimeoutMs : _delays.SliderZoomMotionWaitMs))
        {
            _ct.ThrowIfCancellationRequested();
            try
            {
                using var frame = _runtime.CaptureToRectArea();
                if (MapDragExecutor.TryCaptureCentralMapSamples(frame.SrcMat, curSamples))
                {
                    if (!motionSeen)
                    {
                        bool canvasMoved = MapDragExecutor.CountCloseMapSamples(curSamples, sampleBefore!, sampleThreshold) <= 9;
                        if (!canvasMoved && Stopwatch.GetElapsedTime(startTick).TotalMilliseconds >= 60)
                        {
                            double? earlyZoom = _measureFrameZoom(frame);
                            _runtime.ActionTiming?.SliderFrame(earlyZoom);
                            if (IsZoomAtTarget(earlyZoom, targetZoom, targetTolerance, maxAllowedZoom))
                            {
                                sampledZoom = earlyZoom;
                                canvasMoved = true;
                            }
                        }

                        if (canvasMoved)
                        {
                            motionSeen = true;
                            settleTick = lastMotionTick = Stopwatch.GetTimestamp();
                        }
                    }

                    if (motionSeen)
                    {
                        // 相邻帧至少 10 点一致，允许少量地名或图标渐显。
                        if (hasPrev && MapDragExecutor.CountCloseMapSamples(curSamples, prevSamples, sampleThreshold) >= 10)
                        {
                            hits++;
                        }
                        else
                        {
                            hits = 0;
                            lastMotionTick = Stopwatch.GetTimestamp();
                            sampledZoom = null;
                        }

                        if (hits >= 2 && Stopwatch.GetElapsedTime(lastMotionTick).TotalMilliseconds >= minSettleMs)
                        {
                            sampledZoom = _measureFrameZoom(frame);
                            _runtime.ActionTiming?.SliderFrame(sampledZoom);
                            if (IsZoomAtTarget(sampledZoom, targetZoom, targetTolerance, maxAllowedZoom))
                            {
                                return (true, sampledZoom, movedOffSlider);
                            }

                            if (cursorOnSlider && sampledZoom is not (>= 1.0d and <= 6.0d))
                            {
                                cursorOnSlider = false;
                                movedOffSlider = true;
                                _runtime.ActionTiming?.Invalidate();
                                MoveTo1080P(960, 540);
                            }
                        }

                        (curSamples, prevSamples) = (prevSamples, curSamples);
                        hasPrev = true;
                    }
                }
                else
                {
                    _runtime.ActionTiming?.Invalidate();
                    hasPrev = false;
                    hits = 0;
                    sampledZoom = null;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
            {
                _runtime.ActionTiming?.Invalidate();
                _detailLogger?.LogDebug(ex, "[GeminiZoom] 滑块缩放画布采样失败");
                hasPrev = false;
                hits = 0;
                sampledZoom = null;
            }

            await PreciseDelayHelper.DelayAsync(_runtime, pollMs, _ct);
        }

        return (false, sampledZoom, movedOffSlider);
    }

    internal static bool IsZoomAtTarget(double? measuredZoom, double targetZoom, double tolerance, double? maxAllowedZoom)
        => measuredZoom is >= 1.0d and <= 6.0d
           && Math.Abs(measuredZoom.Value - targetZoom) <= tolerance
           && (maxAllowedZoom is null || measuredZoom.Value <= maxAllowedZoom.Value);

    private double? TryReadZoomAfterTimeout(bool moveCursorOffSlider, ref bool movedOffSlider)
    {
        _ct.ThrowIfCancellationRequested();
        try
        {
            using var frame = _runtime.CaptureToRectArea();
            double? zoom = _measureFrameZoom(frame);
            if (zoom is >= 1.0d and <= 6.0d)
            {
                return zoom;
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
        {
            _runtime.ActionTiming?.Invalidate();
            _detailLogger?.LogDebug(ex, "[GeminiZoom] 超时补读缩放失败");
        }

        _runtime.ActionTiming?.Invalidate();
        if (!moveCursorOffSlider)
        {
            return null;
        }

        try
        {
            movedOffSlider = true;
            MoveTo1080P(960, 540);
            using var retryFrame = _runtime.CaptureToRectArea();
            return _measureFrameZoom(retryFrame);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
        {
            _detailLogger?.LogDebug(ex, "[GeminiZoom] 移离滑块补读缩放失败");
            return null;
        }
    }

    private bool TryCaptureSliderCanvasSamples(Span<Vec3b> samples)
    {
        _ct.ThrowIfCancellationRequested();
        try
        {
            using var snapshot = _runtime.CaptureToRectArea();
            return MapDragExecutor.TryCaptureCentralMapSamples(snapshot.SrcMat, samples);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
        {
            _detailLogger?.LogDebug(ex, "[GeminiZoom] 滑块缩放画布采样失败");
            return false;
        }
    }

    public void MoveTo1080P(double x1080, double y1080)
        => FastInputHelper.MoveTo1080P(_runtime, x1080, y1080);
}
