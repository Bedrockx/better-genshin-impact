using System;
using System.Threading;
using System.Threading.Tasks;
using OpenCvSharp;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.Job;
using Vanara.PInvoke;
using BetterGenshinImpact.GameTask.Model;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>一次传送只操作启动时绑定的窗口，统一检查暂停、取消与运行时切换。</summary>
internal sealed class GeminiRuntime(CancellationToken ct) : JobUiContext
{
    internal GameRuntime Binding { get; } = TaskContext.Instance().Runtime
        ?? throw new InvalidOperationException("截图器未初始化");
    internal IGameWindow Window => Binding.Window;
    internal ISystemInfo SystemInfo { get; } = TaskContext.Instance().SystemInfo;
    internal TeleportCostCalibration Calibration { get; } = new();
    internal GeminiDragTiming? DragTiming { get; set; }
    internal GeminiActionTiming? ActionTiming { get; set; }

    internal void InvalidateTiming()
    {
        DragTiming?.Invalidate();
        ActionTiming?.Invalidate();
    }

    private bool _holdingLeft;
    internal int ActivityVersion { get; private set; }
    internal int CaptureVersion { get; private set; }
    private int? _planVersion;

    // 新截图不能证明暂停前算出的坐标仍然有效。整个规划期间的鼠标输入都受同一代次约束。
    internal void BeginMapPlan() => _planVersion = CaptureVersion;
    internal void EndMapPlan() => _planVersion = null;

    internal IInputBackend Input
    {
        get
        {
            RequireFreshFrame();
            return Binding.Input;
        }
    }

    private void CheckBinding()
    {
        ct.ThrowIfCancellationRequested();
        if (!ReferenceEquals(TaskContext.Instance().Runtime, Binding))
        {
            throw new NormalEndException("游戏窗口已解绑，停止传送");
        }
    }

    internal void EnsureActive()
    {
        CheckBinding();
        if (RunnerContext.Instance.IsSuspend || WindowNeedsActivation())
        {
            ActivityVersion++;
            Calibration.Interrupt();
            DragTiming = null;
            ActionTiming = null;
            // 暂停会释放按键，恢复后必须重新识别地图，不能接着发送原拖动的剩余位移。
            bool interrupted = _holdingLeft;
            if (interrupted)
            {
                ReleaseLeft();
            }

            // 宿主 Sleep 内部使用无令牌的暂停等待。这里只恢复原绑定，始终允许取消本次传送。
            int attempts = 0;
            do
            {
                TaskControl.TrySuspend(ct);
                CheckBinding();
                if (!WindowNeedsActivation()) break;
                if (!Window.IsAlive || ++attempts > 100)
                    throw new NormalEndException("游戏窗口不可用，停止传送");
                if (!Window.RequiresForeground || TaskContext.Instance().Config.OtherConfig.RestoreFocusOnLostEnabled)
                    Window.Activate();

                if (ct.WaitHandle.WaitOne(1000)) ct.ThrowIfCancellationRequested();
                CheckBinding();
            } while (true);

            if (interrupted)
            {
                throw new RetryException("拖动中断，重新定位地图");
            }
        }
    }

    private bool WindowNeedsActivation()
        => Window.RequiresForeground ? !Window.IsForeground : Window.IsMinimized;

    private void RequireFreshFrame()
    {
        EnsureActive();
        VerifyInputVersion(ActivityVersion, CaptureVersion, _planVersion);
    }

    internal static void VerifyInputVersion(int current, int captured, int? planned)
    {
        if (current != captured || planned is int start && start != current)
            throw new RetryException("界面操作已中断，需要重新识别画面");
    }

    internal override void PressKey(User32.VK key)
    {
        RequireFreshFrame();
        Binding.Input.Foreground.Keyboard.KeyPress(key);
    }

    internal override async Task ClickRegionAsync(Region region, CancellationToken token)
    {
        RequireFreshFrame();
        await FastInputHelper.FastClickRegionAsync(this, region, holdMs: 50, ct: token);
        await Delay(50, token);
    }

    internal override async Task DoubleClick1080PAsync(double x, double y, bool first, CancellationToken token)
    {
        // 使用宿主的等比换算，避免宽屏上的月卡点击被横向拉伸。
        var rect = SystemInfo.CaptureAreaRect;
        double scale = SystemInfo.ScaleTo1080PRatio;
        Task Click() => FastInputHelper.FastClickCaptureAsync(this, rect.Width, rect.Height,
            x * scale, y * scale, holdMs: 50, ct: token);
        await Click();
        await Delay(150, token);
        await Click();
        await Delay(50, token);
    }

    internal void PressLeft()
    {
        RequireFreshFrame();
        Binding.Input.Foreground.Mouse.LeftButtonDown();
        _holdingLeft = true;
    }

    internal void ReleaseLeft()
    {
        _holdingLeft = false;
        // 取消也要松开左键。解绑时宿主已释放全部按键，不能将松键发送给新的绑定。
        if (ReferenceEquals(TaskContext.Instance().Runtime, Binding))
        {
            Binding.Input.Foreground.Mouse.LeftButtonUp();
        }
    }

    internal override ImageRegion CaptureToRectArea()
    {
        var image = CaptureWithRetry(() => TaskControl.CaptureGameImageNoRetry(Binding.Capture), EnsureActive, ct, DragTiming, ActionTiming);
        try
        {
            CheckBinding();
            CaptureVersion = ActivityVersion;
            return new CaptureContent(image, 0, 0).CaptureRectArea;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }

    // 与宿主一致，首帧失败后再试三次。每次重试都核对暂停、取消和原窗口绑定。
    internal static Mat CaptureWithRetry(Func<Mat?> capture, Action ensureActive, CancellationToken token,
        GeminiDragTiming? learning = null, GeminiActionTiming? action = null)
    {
        for (int i = 0; i <= 3; i++)
        {
            token.ThrowIfCancellationRequested();
            ensureActive();
            Mat? frame = capture();
            if (frame is not null && !frame.Empty()) return frame;
            frame?.Dispose();
            learning?.Invalidate();
            action?.Invalidate();
            if (i is 1 or 2 && token.WaitHandle.WaitOne(30)) token.ThrowIfCancellationRequested();
        }
        throw new RetryException("尝试多次后截图失败");
    }

    internal override async Task Delay(int milliseconds, CancellationToken token)
    {
        EnsureActive();
        // 前后由 EnsureActive 检查窗口与暂停，避免再次进入宿主无令牌的暂停等待。
        await Task.Delay(milliseconds, token);
        EnsureActive();
    }

    internal void Sleep(int milliseconds, CancellationToken token)
    {
        EnsureActive();
        if (token.WaitHandle.WaitOne(milliseconds))
        {
            token.ThrowIfCancellationRequested();
        }
        EnsureActive();
    }
}
