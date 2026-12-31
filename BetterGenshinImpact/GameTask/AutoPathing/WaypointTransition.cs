using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Input.Backends.Win32;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;
using Mat = OpenCvSharp.Mat;
using Microsoft.Extensions.Logging;
using Point2f = OpenCvSharp.Point2f;
using VK = Vanara.PInvoke.User32.VK;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>
/// 只在同段相邻的普通途经点之间使用。到达前一点时开始，记录前进键交接及下一点到达。
/// </summary>
internal sealed class WaypointTransition(bool enabled, (long Timestamp, int SuspendVersion) release,
    string route, int segment, int index, RunnerContext runner, TimeProvider clock,
    Func<bool, bool> windowUnavailable, Func<int, CancellationToken, Task> originalDelay,
    int keepForwardAngle = 0, bool runningPair = false, bool ordinaryPair = true,
    string incoming = "", string outgoing = "", double? routeAngle = null, RotationGainSession? learning = null)
{
    internal const int SwitchDelayMs = 100;
    private float? _firstTurnAngle, _maxTurnAngle;
    private long _checkStart = clock.GetTimestamp();
    private long _releasedAt = release.Timestamp;
    private IInputChannel? _forwardInput;
    private VK _forwardKey;
    private bool _continued;
    private string _releaseReason = keepForwardAngle <= 0 ? "阈值为零" : !runningPair ? "移动方式" : "不满足保持条件";
    private Point2f _startPosition;
    private double _targetDistance;
    private double _maxDistance;
    private int _corrections;
    private long _checkedAt;
    private AvatarSwitchInput _input;
    private bool? _success;
    private bool _pending;
    private bool _interrupted;
    private bool _invalidated;
    private int _decisionVersion = release.SuspendVersion;
    private bool _abnormalPosition;
    private int _frames;
    private int _emptyFrames;
    private double _beforeMs, _remainingMs, _captureMs, _matchMs, _angleMs;
    private long _rotationStart, _rotationEnd;
    private bool _completed;

    internal bool RecoveryObserved { get; set; }
    internal bool CanAccelerateRotation => KeepRequested && _frames == 1 && !_abnormalPosition &&
                                           !_interrupted && !_invalidated && _success == true && _input == AvatarSwitchInput.None &&
                                           !RecoveryObserved && !runner.IsSuspend && runner.SuspendVersion == release.SuspendVersion;

    private int _rotationAttempts, _rotationFrames;
    private float _initialDifference;
    private double _previousMove, _earlierMove;
    private bool _predictionDisabled;

    private RotationObservation? _sample;
    private double _gain = RotationGain.Default;
    private int _changed;
    private double _walkingDistance = double.NaN;

    internal void BeginRotationAttempt()
    {
        _rotationAttempts++;
        if (learning == null) return;
        _sample ??= new RotationObservation();
        if (!ValidTurn) DiscardLearning("重试或交接异常");
    }

    private bool ValidTurn => runningPair && _rotationAttempts == 1 && _frames == 1 && !_abnormalPosition &&
        !_interrupted && !_invalidated && _success != false && _input == AvatarSwitchInput.None &&
        !RecoveryObserved && !runner.IsSuspend && runner.SuspendVersion == release.SuspendVersion;

    internal void DiscardLearning(string reason)
    {
        _sample?.Reject(reason);
        _gain = RotationGain.Default;
    }

    internal void ObserveCamera(double time, float camera, float difference, float confidence, bool walking,
        int width, int height, double dpi, CancellationToken ct)
    {
        if (learning == null || _sample == null || (walking && !_sample.Pending)) return;
        if (ct.IsCancellationRequested || !ValidTurn || !learning.Matches(width, height, dpi) ||
            !float.IsFinite(confidence) || confidence < 0.2f)
        {
            DiscardLearning("运行环境或识别失效");
            return;
        }
        if (!walking && _sample.Pending) _gain = learning.Model.Value;
        _sample.Frame(time, camera, difference, confidence, walking, _walkingDistance);
    }

    internal void ObserveInput(int dx, double dpi, double? returned = null)
    {
        if (_sample is { Pending: true }) _sample.Sent(dx, dpi, returned ?? RotationObservation.Now);
    }

    internal void FinishLearning(bool validArrival, CancellationToken ct)
    {
        if (_sample == null) return;
        learning?.Finish(index, _sample, !ct.IsCancellationRequested && validArrival && ValidTurn,
            _gain, _changed);
        _sample = null;
    }

    private int Adjusted(int dx, int reference)
    {
        if (dx != reference) _changed++;
        return dx;
    }

    // 只在换点初转的首次尝试中预测。切人、恢复或定位异常后沿用普通转向。
    internal int GetRotationDx(double original, float difference, float confidence, double dpi)
    {
        var scale = _gain / RotationGain.Default;
        if (!CanAccelerateRotation)
        {
            var raw = (int)Math.Round(original * dpi);
            // 未启用保持前进时只修正原来的比例，仍然松键、逐帧反馈，不启用预测。
            if (KeepRequested || scale == 1 || !ValidTurn || _rotationFrames >= 12 || _predictionDisabled)
                return raw;
            if (++_rotationFrames == 1) _initialDifference = difference;
            if (_initialDifference * difference <= 0 || !(confidence >= 0.2f)) _predictionDisabled = true;
            if (_predictionDisabled || Math.Abs(difference) < 5) return raw;
            return Adjusted((int)Math.Round(original / scale * dpi), raw);
        }
        if (_rotationAttempts != 1 || _rotationFrames >= 12 || _predictionDisabled)
            return (int)Math.Round(original * dpi);

        if (++_rotationFrames == 1) _initialDifference = difference;
        var angle = Math.Abs(difference);
        if (angle < 5) return (int)Math.Round(original * dpi);
        if (!(confidence >= 0.2) || !(_initialDifference * difference > 0) || !(dpi > 0))
        {
            _predictionDisabled = true;
            return (int)Math.Round(original * dpi);
        }

        // 上两次移动的效果可能尚未全部显示。按实际取整的输入估算尚未反映的角度。
        var pending = 0.070 * _previousMove + 0.022 * _earlierMove;
        var limit = Math.Abs(_initialDifference) >= 90 ? 400.0 : 250.0;
        // 比例只转换一次单位，原来的两笔未显权重和每笔上限不变。
        int Request(double factor)
        {
            var request = Math.Clamp(8 * (angle - 1.0 - pending * factor) / factor, 0, limit);
            if (_rotationFrames <= 3)
                request = Math.Min(request, Math.Max(0, 10.0 * Math.Abs(_initialDifference) / factor - _previousMove - _earlierMove));
            return (int)Math.Round(Math.CopySign(request, original) * dpi);
        }
        var dx = Request(scale);
        if (scale != 1) dx = Adjusted(dx, Request(1));
        (_earlierMove, _previousMove) = (_previousMove, Math.Abs((double)dx) / dpi);
        return dx;
    }

    private bool OptimizeWait => enabled && ordinaryPair;
    internal bool Guarded => OptimizeWait || KeepRequested;
    internal bool KeepRequested => keepForwardAngle > 0 && runningPair;
    internal bool Holding => _forwardInput != null;
    internal bool GuardCapture => Holding || _emptyFrames != 0;
    internal bool SharedWait => OptimizeWait && _success == true && _input != AvatarSwitchInput.None;

    internal static bool IsOrdinary(Waypoint point)
        => point.Type == WaypointType.Path.Code && string.IsNullOrEmpty(point.Action);

    // 移动方式记在该段的终点。只看当前点和进出两段，不用下一终点的到点动作或再下一段来限制。
    internal static bool CanKeepForwardAt(Waypoint current, Waypoint next)
    {
        static bool Runs(Waypoint point) => point.MoveMode == MoveModeEnum.Run.Code || point.MoveMode == MoveModeEnum.Dash.Code;

        // 方位、传送和抓叶不会进入下一段 MoveTo。
        return IsOrdinary(current) && Runs(current) && Runs(next)
            && next.Type != WaypointType.Orientation.Code && next.Type != WaypointType.Teleport.Code
            && next.Action != ActionEnum.UpDownGrabLeaf.Code;
    }

    internal static WaypointTransition? Create(bool optimize, bool retry, (long Timestamp, int SuspendVersion) release,
        string route, int segment, int index, Waypoint? current, Waypoint next, int keepForwardAngle = 0,
        IReadOnlyList<Waypoint>? waypoints = null, RotationGainSession? learning = null)
    {
#if !DEBUG
        if (!optimize && keepForwardAngle <= 0 && learning == null) return null;
#endif
        if (retry || release.Timestamp == 0 || current == null || !IsOrdinary(current)) return null;

        var runningPair = CanKeepForwardAt(current, next);
        var ordinaryPair = IsOrdinary(next);
        var checkAngle = keepForwardAngle > 0 && runningPair;
        if (!runningPair) learning = null;
        if (!ordinaryPair && !checkAngle && learning == null) return null;
#if !DEBUG
        if (!optimize && !checkAngle && learning == null) return null;
#else
        // 对照组也记录同一点的路线转角。
        checkAngle = true;
#endif
        var routeAngle = checkAngle && waypoints != null ? GetSegmentTurn(waypoints, index) : null;
        var runtime = TaskContext.Instance().Runtime;
        return new WaypointTransition(optimize, release, route, segment, index, RunnerContext.Instance,
            TimeProvider.System, restore => CheckWindow(runtime?.Window,
                runtime != null && ReferenceEquals(runtime, TaskContext.Instance().Runtime)
                                && ReferenceEquals(runtime.Input, InputHub.Backend), restore), TaskControl.Delay,
            keepForwardAngle, runningPair, ordinaryPair, current.MoveMode, next.MoveMode, routeAngle, learning);
    }

    // nextIndex 是下一点在当前传送段内的下标。纯方位点只转镜头，不改变进路起点。
    internal static double? GetSegmentTurn(IReadOnlyList<Waypoint> waypoints, int nextIndex)
    {
        if (nextIndex < 2 || nextIndex >= waypoints.Count) return null;
        for (var i = nextIndex - 2; i >= 0; i--)
        {
            var previous = waypoints[i];
            // 抓叶可能移动，但没有到点确认，不能把更早的位置当作来路。
            if (previous.Action == ActionEnum.UpDownGrabLeaf.Code) return null;
            if (previous.Type == WaypointType.Orientation.Code)
            {
                if (!string.IsNullOrEmpty(previous.Action)) return null;
                continue;
            }
            return GetRouteAngle(previous, waypoints[nextIndex - 1], waypoints[nextIndex]);
        }
        return null;
    }

    // 用原路线坐标算两段行进方向的最短夹角。直行为 0°，掉头为 180°。
    internal static double? GetRouteAngle(Waypoint? previous, Waypoint current, Waypoint next)
    {
        if (previous == null) return null;
        static (double X, double Y) Position(Waypoint point)
            => point is WaypointForTrack track ? (track.GameX, track.GameY) : (point.X, point.Y);

        var a = Position(previous);
        var b = Position(current);
        var c = Position(next);
        var dx1 = b.X - a.X;
        var dy1 = b.Y - a.Y;
        var dx2 = c.X - b.X;
        var dy2 = c.Y - b.Y;
        if ((dx1 == 0 && dy1 == 0) || (dx2 == 0 && dy2 == 0)) return null;
        var cross = dx1 * dy2 - dy1 * dx2;
        var dot = dx1 * dx2 + dy1 * dy2;
        if (!double.IsFinite(cross) || !double.IsFinite(dot) || (cross == 0 && dot == 0)) return null;
        return Math.Atan2(Math.Abs(cross), dot) * 180 / Math.PI;
    }

    // 仅接管已经按下的前进键，不额外按键。释放使用交接时绑定的通道和实际键位。
    internal bool TryKeepForward(bool validArrival, IInputChannel input, VK key, CancellationToken ct)
    {
        if (!KeepRequested || !validArrival) return false;
        if (!(routeAngle < keepForwardAngle))
        {
            _releaseReason = routeAngle == null ? "路线夹角未知" : "路线转角过大";
            return false;
        }
        if (!input.IsKeyDown(key) || !CanSendInput(ct)) return false;
        _forwardInput = input;
        _forwardKey = key;
        _continued = true;
        _releasedAt = 0;
        _releaseReason = "保持";
        return true;
    }

    // 持键时首张空图就松开。后续重判仍只取单帧，不能回到不响应取消的同步截图重试。
    internal ImageRegion? Capture(CancellationToken ct)
        => GuardCapture ? CaptureSingleFrame(ct) : TaskControl.CaptureToRectArea();

    internal ImageRegion? CaptureSingleFrame(CancellationToken ct)
    {
        var image = TaskControl.CaptureGameImageNoRetry(TaskContext.Instance().Runtime?.Capture);
        if (!AcceptFrame(image, ct)) return null;
        try
        {
            return new CaptureContent(image, 0, 0).CaptureRectArea;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    internal bool AcceptFrame([NotNullWhen(true)] Mat? image, CancellationToken ct)
    {
        if (image != null && !image.Empty()) return true;
        ReleaseForward("截图失败");
        image?.Dispose();
        _invalidated = _abnormalPosition = true;
        ct.ThrowIfCancellationRequested();
        if (++_emptyFrames > 3) throw new InvalidOperationException("路段切换时多次截图失败");
        return false;
    }

    internal void MarkReleased(bool observed = true) => _releasedAt = observed ? clock.GetTimestamp() : 0;

    internal bool ReleaseForward(string reason)
    {
        if (_forwardInput == null) return false;
        _forwardInput.Keyboard.KeyUp(_forwardKey);
        _forwardInput = null;
        _continued = false;
        _releaseReason = reason;
        MarkReleased();
        return true;
    }

    // 续行前和后续补按都核对同一次读取的映射。旧键已松开才允许下一次重判。
    internal bool CheckForwardBinding(IInputChannel input, VK key)
    {
        if (_forwardInput == null || (_forwardInput == input && _forwardKey == key)) return true;
        ReleaseForward("前进键改绑");
        _invalidated = true;
        return false;
    }

    // 转交前再核对一次。途中改绑或外部已按下的新键不属于当前交接。
    internal bool CanTransferForward(IInputChannel input, VK key)
        => !KeepRequested || (Holding && CheckForwardBinding(input, key));

    internal bool ResumeForward(IInputChannel input, VK key, CancellationToken ct)
    {
        if (!CheckForwardBinding(input, key)) return false;
        var down = input.IsKeyDown(key);
        if (Holding && !down)
        {
            // 外部已松开，无法知道真实时刻，不伪造松按间隔。
            _forwardInput = null;
            _continued = false;
            _releaseReason = "已松开";
        }
        if (!CanSendInput(ct)) return false;
        if (!down) PressForward(input, key);
        else if (!Holding)
        {
            _releasedAt = 0;
            _releaseReason = "外部已按";
        }
        return true;
    }

    internal bool EnsureForward(IInputChannel input, VK key, CancellationToken ct)
    {
        if (!CheckForwardBinding(input, key)) return false;
        if (input.IsKeyDown(key)) return true;
        if (!CanSendInput(ct)) return false;
        PressForward(input, key);
        return true;
    }

    // 换键后也要记住实际按下的键，异常退出或到点时由原通道释放。
    private void PressForward(IInputChannel input, VK key)
    {
        _forwardInput = input;
        _forwardKey = key;
        input.Keyboard.KeyDown(key);
    }

    // 复用当前帧的最短视角差。先松原前进键，再转镜头，转向结束后由续行流程补按。
    internal void BeforeRotation(float difference)
    {
        var angle = Math.Abs(difference);
        _firstTurnAngle ??= angle;
        _maxTurnAngle = Math.Max(_maxTurnAngle ?? angle, angle);
        if (Holding && !(angle < keepForwardAngle)) ReleaseForward("视角过大");
    }

    internal bool BeforeOtherAction(CancellationToken ct)
    {
        ReleaseForward("切人或恢复");
        return CanSendInput(ct);
    }

    [Conditional("DEBUG")]
    internal void StartCheck() => _checkStart = clock.GetTimestamp();

    [Conditional("DEBUG")]
    internal void RecordStart(Point2f start, double distance)
    {
        _startPosition = start;
        _targetDistance = _maxDistance = distance;
    }

    internal void ObserveDistance(double distance)
    {
        _walkingDistance = distance;
#if DEBUG
        _maxDistance = Math.Max(_maxDistance, distance);
#endif
    }

    // 选中赶路角色时也可能只检查距离或冷却。只看该次赶路调用是否接管移动或实际尝试发送输入。
    internal (SendInputChannel Channel, long Version)? BeginHurryWatch(IInputChannel input)
    {
        if (_sample == null || (!_sample.Pending && _sample.Result == null)) return null;
        if (input is SendInputChannel channel) return (channel, channel.SendVersion);
        _sample.Reject("输入通道失效");
        return null;
    }

    internal void EndHurryWatch((SendInputChannel Channel, long Version) start, IInputChannel input, bool tookOver)
    {
        // 切人或放技能后仍可能返回 false。已判稳、尚未到点的样本也要撤销。
        if (tookOver || !ReferenceEquals(start.Channel, input) || start.Channel.SendVersion != start.Version)
            _sample?.Reject("赶路动作");
    }

    [Conditional("DEBUG")]
    internal void RecordCorrection() => _corrections++;

    // 只在重新开始角色识别前恢复窗口、记录版本。发键前的检查只作废当前判断，不等待或激活窗口。
    internal async Task BeginAttemptAsync(CancellationToken ct)
    {
        if (!Guarded) return;
        if (Holding && IsStale(ct)) ReleaseForward("交接失效");
        if (_emptyFrames > 1) await Task.Delay(TimeSpan.FromMilliseconds(30), clock, ct);
        var attempts = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var version = runner.SuspendVersion;
            if (runner.IsSuspend)
            {
                ReleaseForward("暂停");
                _interrupted = true;
                await runner.StopAutoPickRunTask(() => WaitForResumeAsync(ct));
                continue;
            }

            if (!windowUnavailable(!Holding))
            {
                _decisionVersion = version;
                _invalidated = false;
                return;
            }

            if (Holding)
            {
                ReleaseForward("失焦");
                _interrupted = true;
                continue;
            }
            _interrupted = true;
            if (++attempts >= 100)
                throw new NormalEndException("路段切换时游戏窗口一直不可用");
            await Task.Delay(TimeSpan.FromSeconds(1), clock, ct);
        }
    }

    // 换点时 W 已松开。保留暂停回调和松键，等待期间按停止也能及时退出。
    internal async Task WaitForResumeAsync(CancellationToken ct)
    {
        var suspended = runner.SuspendableDictionary.Values.Where(item => !item.IsSuspended).ToArray();
        try
        {
            foreach (var item in suspended) item.Suspend();
            await Task.Delay(TimeSpan.FromMilliseconds(300), clock, ct);
            if (runner.IsSuspend && !windowUnavailable(false)) InputHub.Foreground.ReleaseAll();
            while (runner.IsSuspend)
                await Task.Delay(TimeSpan.FromSeconds(1), clock, ct);
        }
        finally
        {
            foreach (var item in suspended)
                if (item.IsSuspended) item.Resume();
        }
    }

    internal bool IsStale(CancellationToken ct)
    {
        if (!Guarded) return false;
        if (ct.IsCancellationRequested) ReleaseForward("取消");
        ct.ThrowIfCancellationRequested();
        if (runner.IsSuspend || runner.SuspendVersion != _decisionVersion)
            _invalidated = _interrupted = true;
        if (_invalidated) ReleaseForward("暂停或失焦");
        return _invalidated;
    }

    internal bool CanSendInput(CancellationToken ct)
    {
        if (!Guarded) return true;
        if (IsStale(ct)) return false;
        if (windowUnavailable(false)) _invalidated = _interrupted = true;
        return !IsStale(ct);
    }

    internal static bool CheckWindow(IGameWindow? window, bool bound, bool restore)
    {
        if (!bound || window == null || !window.IsAlive)
            throw new NormalEndException("路段切换时游戏窗口或输入绑定已失效");
        if (!window.IsMinimized && (!window.RequiresForeground || window.IsForeground)) return false;
        if (restore && (!window.RequiresForeground || TaskContext.Instance().Config.OtherConfig.RestoreFocusOnLostEnabled))
            window.Activate();
        return true;
    }

    // 普通切人内部已经等待 250ms 并重新识别。补发则会立即返回，先给游戏留出响应时间。
    internal static (int BeforeCaptureMs, bool Overlap) Plan(bool optimize, bool success, AvatarSwitchInput input)
    {
        if (!success) return (0, false);
        if (!optimize) return (SwitchDelayMs, false);
        return input switch
        {
            AvatarSwitchInput.None => (0, false),
            AvatarSwitchInput.Resend => (60, true),
            _ => (0, true)
        };
    }

    internal static int RemainingMs(double elapsedMs)
        => (int)Math.Ceiling(Math.Max(0, SwitchDelayMs - elapsedMs));

    internal async Task AfterCheckAsync(bool success, AvatarSwitchInput input, CancellationToken ct)
    {
        _checkedAt = clock.GetTimestamp();
        _success = success;
        _input = input;
        var (beforeMs, overlap) = Plan(OptimizeWait, success, input);
        _pending = overlap;
        if (!success) ReleaseForward("切人失败");
        if (Guarded) ct.ThrowIfCancellationRequested();
        if (!success) return;

        // 零等待时，TrySwitch 已核对当前画面和焦点，定位结束后还会在输入前复核。
        if (beforeMs == 0) return;

        var start = clock.GetTimestamp();
        if (Guarded)
            await Task.Delay(TimeSpan.FromMilliseconds(beforeMs), clock, ct);
        else
            await originalDelay(beforeMs, ct);
        _beforeMs += clock.GetElapsedTime(start).TotalMilliseconds;
    }

    internal void RecordPosition(long beforeCapture, long captured, long matched, long calculated, bool abnormal)
    {
        if (_checkedAt == 0) _checkedAt = beforeCapture;
        _frames++;
        _abnormalPosition |= abnormal;
        _captureMs += clock.GetElapsedTime(beforeCapture, captured).TotalMilliseconds;
        _matchMs += clock.GetElapsedTime(captured, matched).TotalMilliseconds;
        _angleMs += clock.GetElapsedTime(matched, calculated).TotalMilliseconds;
    }

    // 切人等待从 TrySwitch 返回开始计算。只在定位无效或暂停、失焦恢复后丢弃这次结果。
    internal async Task<bool> FinishPositionAsync(bool abnormal, CancellationToken ct)
    {
        if (!Guarded) return false;
        ct.ThrowIfCancellationRequested();
        if (abnormal) ReleaseForward("定位异常");
        var needsRefresh = _pending && abnormal;
        if (_pending)
        {
            _pending = false;
            var left = RemainingMs(clock.GetElapsedTime(_checkedAt).TotalMilliseconds);
            if (left > 0)
            {
                var start = clock.GetTimestamp();
                await Task.Delay(TimeSpan.FromMilliseconds(left), clock, ct);
                _remainingMs += clock.GetElapsedTime(start).TotalMilliseconds;
            }
        }

        return !CanSendInput(ct) || needsRefresh;
    }

    [Conditional("DEBUG")]
    internal void StartRotation() => _rotationStart = clock.GetTimestamp();

    [Conditional("DEBUG")]
    internal void EndRotation() => _rotationEnd = clock.GetTimestamp();

    [Conditional("DEBUG")]
    internal void LogArrival(ILogger logger, long timestamp, Point2f position, double distance)
    {
        logger.LogDebug("[路段到达] 开关={Enabled} 不松W={Keep} 路线={Route} 段={Segment} 点={From}->{To} 到达间隔Ms={Elapsed:F3} " +
            "起点X={X:F3} 起点Y={Y:F3} 到达X={EndX:F3} 到达Y={EndY:F3} 起始距离={Start:F3} 到点距离={End:F3} 最大距离={Max:F3} 纠偏次数={Corrections} 暂停版本={Version}",
            enabled, keepForwardAngle > 0, route, segment + 1, index, index + 1, clock.GetElapsedTime(release.Timestamp, timestamp).TotalMilliseconds,
            _startPosition.X, _startPosition.Y, position.X, position.Y, _targetDistance, distance, _maxDistance, _corrections, runner.SuspendVersion);
    }

    [Conditional("DEBUG")]
    internal void LogAborted(ILogger logger, Exception exception)
    {
        if (_completed) return;
        logger.LogDebug("[路段切换中止] 开关={Enabled} 路线={Route} 段={Segment} 点={From}->{To} " +
            "异常={ExceptionType} 已用Ms={Elapsed:F3} 发键={Input} 定位次数={Frames}",
            enabled, route, segment + 1, index, index + 1, exception.GetType().Name,
            clock.GetElapsedTime(release.Timestamp).TotalMilliseconds, _input, _frames);
    }

    [Conditional("DEBUG")]
    internal void Log(ILogger logger, string slot, int direction)
    {
        var down = clock.GetTimestamp();
        _completed = true;
        var endVersion = runner.SuspendVersion;
        _interrupted |= runner.IsSuspend || endVersion != release.SuspendVersion;
        var state = _success switch
        {
            null => string.IsNullOrEmpty(slot) ? "未配置" : "角色缺失",
            false => "失败",
            true when _input == AvatarSwitchInput.None => "已在场",
            true when _input == AvatarSwitchInput.Resend => "补发",
            _ => "切换"
        };
        // 续行决策和到达在三组均有相同边界。持续前进时没有松按事件。
        double? interval = _releasedAt == 0 ? null : clock.GetElapsedTime(_releasedAt, down).TotalMilliseconds;
        logger.LogDebug("[路段切换] 开关={Enabled} 路线={Route} 段={Segment} 点={From}->{To} 行走位={Slot} 结果={State} 发键={Input} " +
            "检查前Ms={Lead:F3} 角色检查Ms={Check:F3} 前等Ms={Before:F3} 截图Ms={Capture:F3} 定位Ms={Match:F3} " +
            "算角Ms={Angle:F3} 补等Ms={Remaining:F3} 转向Ms={Rotate:F3} 恢复前进Ms={StartMove:F3} 松按间隔Ms={Total:F3} " +
            "目标方向={Direction} 定位次数={Frames} 定位异常={Abnormal} 暂停或失焦={Interrupted} 起始暂停版本={FromVersion} 结束暂停版本={ToVersion} " +
            "不松W={Keep} 连续跑动={Running} 保持W={Held} 松键原因={Reason} 到达至续行Ms={Decision:F3} " +
            "交接点={At} 进入={Incoming} 离开={Outgoing} 优化等待={OptimizeWait} 首帧夹角={FirstTurn} 最大夹角={MaxTurn} 阈值={Threshold} 路线夹角={RouteAngle}",
            enabled, route, segment + 1, index, index + 1, slot, state, _input,
            clock.GetElapsedTime(release.Timestamp, _checkStart).TotalMilliseconds,
            clock.GetElapsedTime(_checkStart, _checkedAt).TotalMilliseconds, _beforeMs, _captureMs, _matchMs,
            _angleMs, _remainingMs, clock.GetElapsedTime(_rotationStart, _rotationEnd).TotalMilliseconds,
            clock.GetElapsedTime(_rotationEnd, down).TotalMilliseconds, interval,
            direction, _frames, _abnormalPosition, _interrupted, release.SuspendVersion, endVersion,
            keepForwardAngle > 0, runningPair, _continued, _releaseReason, clock.GetElapsedTime(release.Timestamp, down).TotalMilliseconds,
            index, incoming, outgoing, OptimizeWait, _firstTurnAngle, _maxTurnAngle, keepForwardAngle, routeAngle);
    }
}
