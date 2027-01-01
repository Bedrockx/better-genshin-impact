using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask.Common.Map;
using BetterGenshinImpact.GameTask.Model.Area;
using System;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.AutoPathing;

public class CameraRotateTask(CancellationToken ct)
{
    private readonly double _dpi = TaskContext.Instance().DpiScale;

    /// <summary>
    /// 向目标角度旋转
    /// </summary>
    /// <param name="targetOrientation"></param>
    /// <param name="imageRegion"></param>
    /// <returns></returns>
    public float RotateToApproach(float targetOrientation, ImageRegion imageRegion)
        => RotateToApproach(targetOrientation, imageRegion, null, 0, false);

    internal float RotateWhileWalking(float targetOrientation, ImageRegion imageRegion, WaypointTransition? transition,
        double frameTime, WalkingRotation? steering, int version, bool validPosition)
        => RotateToApproach(targetOrientation, imageRegion, transition, frameTime, true, steering, version, validPosition);

    private float RotateToApproach(float targetOrientation, ImageRegion imageRegion, WaypointTransition? transition, double frameTime,
        bool walking, WalkingRotation? steering = null, int version = default, bool validPosition = false)
    {
        var camera = CameraOrientation.Compute(imageRegion.SrcMat, out var confidence);
        var diff = GetRotationDifference(camera, targetOrientation);
        if (!walking) transition?.BeforeRotation(diff);
        // 大于 1080p 时，识别图可能经过缩放，按捕获层的原始尺寸核对环境。
        var capture = imageRegion.Prev as GameCaptureRegion ?? imageRegion;
        transition?.ObserveCamera(frameTime, camera, diff, confidence, walking, capture.Width, capture.Height, _dpi, ct);
        if (!walking && transition is { IsRunningTurn: true })
        {
            if (!PathRotation.ValidFrame(diff, confidence, RotationObservation.Now - frameTime))
            {
                transition.DiscardLearning("转向画面失效");
                return float.NaN;
            }
            if (Math.Abs(diff) < 5) return diff;
        }
        if (diff == 0 && steering == null) return diff;

        // 平滑的旋转视角
        // todo dpi 和分辨率都会影响转动速度
        double controlRatio = 1;
        if (Math.Abs(diff) > 90)
        {
            controlRatio = 4;
        }
        else if (Math.Abs(diff) > 30)
        {
            controlRatio = 3;
        }
        else if (Math.Abs(diff) > 5)
        {
            controlRatio = 2;
        }

        if (!walking && transition?.CanSendInput(ct) == false) return diff;
        var movement = -controlRatio * diff;
        int dx;
        if (steering != null)
        {
            var step = steering.Next(targetOrientation, diff, confidence, movement, _dpi, capture.Width, capture.Height,
                frameTime, RotationObservation.Now - frameTime, version, validPosition);
            if (step == null) return diff;
            dx = step.Value;
        }
        else
        {
            dx = !walking && transition != null
                ? transition.GetRotationDx(movement, diff, confidence, _dpi)
                : (int)Math.Round(movement * _dpi);
        }
        if (steering != null || transition is { IsRunningTurn: true }) ct.ThrowIfCancellationRequested();
        InputHub.Foreground.Mouse.MoveMouseBy(dx, 0);
        transition?.ObserveInput(dx, _dpi);
        return diff;
    }

    internal static float GetRotationDifference(float cameraOrientation, float targetOrientation)
    {
        var diff = (cameraOrientation - targetOrientation + 180) % 360 - 180;
        return diff < -180 ? diff + 360 : diff;
    }

    /// <summary>
    /// 转动视角到目标角度
    /// </summary>
    /// <param name="targetOrientation">目标角度</param>
    /// <param name="maxDiff">最大误差</param>
    /// <param name="maxTryTimes">最大尝试次数（超时时间）</param>
    /// <returns></returns>
    public Task<bool> WaitUntilRotatedTo(int targetOrientation, int maxDiff, int maxTryTimes = 50)
        => WaitUntilRotatedTo(targetOrientation, maxDiff, null, maxTryTimes);

    internal async Task<bool> WaitUntilRotatedTo(int targetOrientation, int maxDiff, WaypointTransition? transition, int maxTryTimes = 50)
    {
        // 以本次转向开始时的状态为准，因大转角松键后仍须能取消取图和等待。
        var guarded = transition is { GuardCapture: true } ? transition : null;
        transition?.BeginRotationAttempt();
        bool isSuccessful = false;
        int count = 0;
        var lastInvalid = false;
        while (!ct.IsCancellationRequested)
        {
            if (transition?.IsStale(ct) == true) return false;
            var frameTime = RotationObservation.Now;
            using var screen = guarded == null ? CaptureToRectArea() : guarded.CaptureSingleFrame(ct);
            if (screen == null) return false;
            var diff = RotateToApproach(targetOrientation, screen, transition, frameTime, false);
            if (transition?.IsStale(ct) == true) return false;
            if (transition is { IsRunningTurn: true })
            {
                var invalid = !float.IsFinite(diff);
                if (invalid && lastInvalid) return false;
                lastInvalid = invalid;
            }
            if (Math.Abs(diff) < maxDiff)
            {
                isSuccessful = true;
                break;
            }

            if (count > maxTryTimes)
            {
                Logger.LogWarning("视角转动到目标角度超时，停止转动");
                break;
            }

            // 保持前进时不能在旧等待中阻塞到恢复焦点才松键。下一次输入前会复核绑定窗口。
            if (guarded != null)
                await Task.Delay(50, ct);
            else
                await Delay(50, ct);
            count++;
        }
        return isSuccessful;
    }
}
