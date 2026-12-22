using BetterGenshinImpact.Core.Mask;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Common.Map.MiniMap;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vanara.PInvoke;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.BlackMapNavigation;

// 由黑图路线任务在每一段移动时调用，停止或异常时统一释放按键和绘制。
internal sealed partial class BlackMapNavigationTask(bool drawResults) : IDisposable
{
    private static readonly MaskWindowDrawingGroup Overlay = new("BlackMapNavigation", MaskWindowDrawingKind.Feature);
    private bool _holdingW;
    private bool _holdingSprint;

    public void Dispose() => ClearRouteDrawing();

    internal async Task<NodeCommand> RunAsync(CancellationToken ct, string expectedKind, BlackMapLeg leg)
    {
        using var camera = new MiniMapPreprocessor();
        using var detector = new MapTargetDetector(new BlackMapNavigationConfig());
        var clock = Stopwatch.StartNew();
        var node = new SingleNodeNavigator(0, expectedKind, leg);
        Task? tap = null;
        CancellationTokenSource? tapCancellation = null;
        string? lastState = null;
        string? previousScene = null;

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                if (tap?.IsCompleted == true) await EndTapAsync();
                NodeCommand command;
                using (var frame = CaptureToRectArea())
                {
                    var scene = Bv.IsInBigMapUi(frame) ? "大地图" : Bv.IsInMainUi(frame) ? "主界面" : "其他";
                    if (scene != previousScene)
                    {
                        detector.Reset();
                        previousScene = scene;
                    }

                    var now = clock.ElapsedMilliseconds;
                    var sample = new Sample { Scene = scene };
                    bool flying = false;
                    if (scene == "主界面")
                    {
                        sample.Targets = detector.Detect(frame.CacheGreyMat, false, MapAssets.Get(frame).MimiMapRect,
                            now, navigating: true);
                        ObserveMiniMap(frame, camera, sample);
                        flying = leg.MoveMode == MoveModeEnum.Fly.Code && Bv.GetMotionStatus(frame) == MotionStatus.Fly;
                        if (drawResults) Draw(frame, sample);
                    }
                    else
                    {
                        SetForward(false);
                        await EndTapAsync();
                        ClearRouteDrawing();
                    }

                    CheckInput();
                    command = node.Step(now, scene, sample.Targets, sample.CameraAngle,
                        sample.CameraConfidence, TaskContext.Instance().DpiScale, tap != null, flying);
                }

                if (command.State != lastState || command.TapKey != null)
                {
                    Logger.LogDebug("黑图追踪 {State}，{Kind}，距离 {Distance:F2}，微调 {Key} {Ms} ms",
                        command.State, expectedKind, command.Distance is double d ? node.ToMapDistance(d) : (double?)null,
                        command.TapKey, command.TapMs);
                    lastState = command.State;
                }
                if (command.Finished) return command;

                if (command.TapKey is char key)
                {
                    // 先松开持续前进的 W，再独立计时短按，期间继续识别和响应取消。
                    bool wasWalking = _holdingW;
                    SetForward(false);
                    if (wasWalking) await Task.Delay(70, ct);
                    CheckInput();
                    tapCancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    tap = TapAsync(InputHub.Foreground.Keyboard, key, command.TapMs, tapCancellation.Token);
                }
                else
                {
                    SetForward(command.HoldW, command.HoldSprint);
                    if (command.MouseDx != 0)
                        InputHub.Foreground.Mouse.MoveMouseBy(command.MouseDx, 0);
                    if (command.Dash) InputHub.Foreground.SimulateAction(GIActions.SprintMouse);
                    if (command.Jump) InputHub.Foreground.SimulateAction(GIActions.Jump);
                }
                await Task.Delay(100, ct);
            }
        }
        finally
        {
            SetForward(false);
            await EndTapAsync();
            ClearRouteDrawing();
        }

        void CheckInput()
        {
            ct.ThrowIfCancellationRequested();
            if (!SystemControl.IsGenshinImpactActive()) throw new InvalidOperationException("游戏失去焦点。");
            if (RunnerContext.Instance.IsSuspend || ChatUiHotkeyGuard.ShouldBlockHotkey(null))
                throw new InvalidOperationException("游戏暂停或进入聊天界面。");
        }

        async Task EndTapAsync()
        {
            if (tap == null) return;
            var current = tap;
            using var cancellation = tapCancellation!;
            tap = null;
            tapCancellation = null;
            cancellation.Cancel();
            try
            {
                await current;
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                // 中止时也要等到按键已释放，再允许开始下一次追踪。
            }
        }
    }

    internal static async Task TapAsync(IKeyboardInput keyboard, char key, int duration, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Windows 的字母虚拟键码与大写字母相同。用独立计时释放，避免按键时长受识图帧率影响。
        var vk = (User32.VK)key;
        try
        {
            keyboard.KeyDown(vk);
            await Task.Delay(duration, ct).ConfigureAwait(false);
        }
        finally
        {
            keyboard.KeyUp(vk);
        }
        // 等待游戏响应松键，下一次微调只读取松键后的画面。
        await Task.Delay(70, ct).ConfigureAwait(false);
    }

    private void SetForward(bool hold, bool sprint = false)
    {
        // 转向、失去主界面、中止和微调共用此处松键，持续疾跑与 W 分别管理。
        if (_holdingSprint && !sprint)
        {
            InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyUp);
            _holdingSprint = false;
        }
        if (_holdingW != hold)
        {
            if (hold)
                InputHub.Foreground.Keyboard.KeyDown(User32.VK.VK_W);
            else
                InputHub.Foreground.Keyboard.KeyUp(User32.VK.VK_W);
            _holdingW = hold;
        }
        if (hold && sprint && !_holdingSprint)
        {
            InputHub.Foreground.SimulateAction(GIActions.SprintMouse, KeyType.KeyDown);
            _holdingSprint = true;
        }
    }

    private void ObserveMiniMap(ImageRegion frame, MiniMapPreprocessor camera, Sample sample)
    {
        var rect = MapAssets.Get(frame).MimiMapRect;
        using var mini = new Mat(frame.SrcMat, rect);
        if (drawResults)
        {
            // 只取覆盖小地图中心的青蓝色主体，排除背景中的零散色块。
            var r = Math.Max(1, rect.Width * 16 / 212);
            var roi = new Rect(rect.Width / 2 - r, rect.Height / 2 - r, 2 * r, 2 * r);
            using var center = new Mat(mini, roi);
            using var hsv = new Mat();
            using var mask = new Mat();
            Cv2.CvtColor(center, hsv, ColorConversionCodes.BGR2HSV);
            Cv2.InRange(hsv, new Scalar(85, 120, 160), new Scalar(105, 255, 255), mask);
            Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            var arrow = contours.Where(c => Cv2.BoundingRect(c).Contains(r, r)).MaxBy(c => Cv2.ContourArea(c));
            if (arrow != null && Cv2.ContourArea(arrow) >= r * r / 6d)
            {
                var origin = new Point(rect.X + roi.X, rect.Y + roi.Y);
                sample.ArrowContour = Cv2.ApproxPolyDP(arrow, 1, true).Select(p => p + origin).ToArray();
            }
        }

        using var normalized = new Mat();
        using var bgr = new Mat();
        if (mini.Channels() == 4)
            Cv2.CvtColor(mini, bgr, ColorConversionCodes.BGRA2BGR);
        Cv2.Resize(bgr.Empty() ? mini : bgr, normalized, new Size(212, 212));
        (sample.CameraAngle, sample.CameraConfidence) = camera.PredictRotationWithConfidence(normalized);
    }

    private sealed class Sample
    {
        public required string Scene { get; init; }
        public double? Zoom { get; init; }
        public float? CameraAngle { get; set; }
        public float? CameraConfidence { get; set; }
        public Point[] ArrowContour { get; set; } = [];
        public List<MapTarget> Targets { get; set; } = [];
    }
}
