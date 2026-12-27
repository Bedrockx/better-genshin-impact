using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Model;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.GameTask.Runtime;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>一次传送只操作启动时绑定的窗口，统一检查暂停、取消与运行时切换。</summary>
internal sealed class GeminiRuntime(CancellationToken ct)
{
    internal GameRuntime Binding { get; } = TaskContext.Instance().Runtime
        ?? throw new InvalidOperationException("截图器未初始化");
    internal IGameWindow Window => Binding.Window;
    internal ISystemInfo SystemInfo { get; } = TaskContext.Instance().SystemInfo;
    internal TeleportCostCalibration Calibration { get; } = new();
    private bool _holdingLeft;

    internal IInputBackend Input
    {
        get
        {
            EnsureActive();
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
            Calibration.Interrupt();
            // 暂停会释放按键，恢复后必须重新识别地图，不能接着发送原拖动的剩余位移。
            bool interrupted = _holdingLeft;
            if (interrupted)
            {
                ReleaseLeft();
            }

            TaskControl.TrySuspend(ct);
            CheckBinding();
            if (WindowNeedsActivation())
            {
                TaskControl.Sleep(1, ct);
                CheckBinding();
            }

            if (interrupted)
            {
                throw new RetryException("拖动中断，重新定位地图");
            }
        }
    }

    private bool WindowNeedsActivation()
        => Window.RequiresForeground ? !Window.IsForeground : Window.IsMinimized;

    internal void PressLeft()
    {
        Input.Foreground.Mouse.LeftButtonDown();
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

    internal ImageRegion CaptureToRectArea()
    {
        EnsureActive();
        return TaskControl.CaptureToRectArea();
    }

    internal async Task Delay(int milliseconds, CancellationToken token)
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
