using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Threading;
using System.Threading.Tasks;
using Vanara.PInvoke;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.BlackMapNavigation;

internal enum TrackStep { Wait, ClickChoice, ClickTrack, Confirmed, Unavailable }

// 六角星和神像复用流程，但面板必须与路线目标类型一致。只在明确的“追踪”按钮上发出一次点击。
internal sealed class RouteTrackingPanel(bool statue)
{
    private PinScreen? _last;
    private bool _requested;
    private bool _choseTarget;
    private PinState Details => statue ? PinState.StatueDetails : PinState.ExistingStar;

    public TrackStep Advance(PinScreen screen, bool settled)
    {
        if (_last != screen)
        {
            _last = screen;
            return TrackStep.Wait;
        }
        if (!_requested && !_choseTarget && screen.Button != default &&
            screen.State == (statue ? PinState.ChooseStatue : PinState.ChooseStar))
        {
            _choseTarget = true;
            return TrackStep.ClickChoice;
        }
        if (screen.State != Details) return TrackStep.Wait;
        if (screen.Tracking == TrackButton.Stop) return TrackStep.Confirmed;
        if (_requested) return TrackStep.Wait;
        if (screen.Tracking == TrackButton.Start && screen.TrackAt != default)
        {
            _requested = true;
            return TrackStep.ClickTrack;
        }
        if (statue && (screen.Tracking == TrackButton.Teleport || (settled && screen.Tracking == TrackButton.Unknown)))
            return TrackStep.Unavailable;
        return TrackStep.Wait;
    }

    public async Task<bool> SelectAsync(MapMarkerPanel panel, int width, int height, CancellationToken ct)
    {
        // 已点击图标，等待详情进入。确认追踪后仍停留在详情中，需先关闭详情再关地图。
        await Delay(450, ct);
        bool? tracked = null;
        for (int i = 0; i < 25 && tracked == null; i++)
        {
            using var frame = CaptureToRectArea();
            var screen = panel.Read(frame.CacheGreyMat, Details);
            var step = Advance(screen, i >= 12);
            if (step != TrackStep.Wait || i == 0 || i == 24)
                Logger.LogDebug("黑图追踪面板 {Panel}，按钮 {Button}，操作 {Step}，候选 {Choice}",
                    screen.State, screen.Tracking, step, step == TrackStep.ClickChoice ? (Point?)screen.Button : null);
            switch (step)
            {
                case TrackStep.ClickChoice:
                    CheckFrame(frame, width, height, ct);
                    frame.ClickTo(screen.Button.X, screen.Button.Y);
                    await Delay(420, ct);
                    // 选完列表项才开始等待详情，保留完整的按钮确认时间。
                    i = -1;
                    continue;
                case TrackStep.ClickTrack:
                    CheckFrame(frame, width, height, ct);
                    frame.ClickTo(screen.TrackAt.X, screen.TrackAt.Y);
                    await Delay(420, ct);
                    continue;
                case TrackStep.Confirmed:
                case TrackStep.Unavailable:
                    tracked = step == TrackStep.Confirmed;
                    CheckFrame(frame, width, height, ct);
                    InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
                    break;
                default:
                    await Delay(130, ct);
                    break;
            }
        }
        if (tracked == null) throw new InvalidOperationException("目标详情与预期不符或未确认停止追踪按钮，已停止。");

        await Delay(500, ct);
        for (int i = 0; i < 12; i++)
        {
            using var frame = CaptureToRectArea();
            if (Bv.IsInMainUi(frame)) return tracked.Value;
            if (Bv.IsInBigMapUi(frame) && panel.Read(frame.CacheGreyMat).State == PinState.Map)
            {
                if (tracked.Value)
                {
                    CheckFrame(frame, width, height, ct);
                    InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
                    await Delay(550, ct);
                }
                return tracked.Value;
            }
            await Delay(150, ct);
        }
        throw new InvalidOperationException("无法确认目标详情已关闭，停止操作。");
    }

    private static void CheckFrame(ImageRegion frame, int width, int height, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (frame.Width != width || frame.Height != height || !SystemControl.IsGenshinImpactActive())
            throw new InvalidOperationException("游戏窗口变化或失去焦点，停止操作。");
    }
}
