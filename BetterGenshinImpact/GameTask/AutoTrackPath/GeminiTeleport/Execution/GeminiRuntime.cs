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

    // 解绑只取消这次操作，不能让外层误判为传送超时。截图重试等无参等待也要继承局部取消。
    internal static async Task<(double, double)> RunBoundAsync(CancellationToken taskToken,
        CancellationToken lifetimeToken, Func<CancellationToken, Task<(double, double)>> teleport)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(taskToken, lifetimeToken);
        using var waitScope = new TaskWaitScope(linked.Token);
        linked.Token.ThrowIfCancellationRequested();
        var result = await teleport(linked.Token);
        linked.Token.ThrowIfCancellationRequested();
        return result;
    }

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
        if (!ReferenceEquals(TaskContext.Instance().Runtime, Binding) || !ReferenceEquals(InputHub.Backend, Binding.Input))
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
        if (ReferenceEquals(TaskContext.Instance().Runtime, Binding) && ReferenceEquals(InputHub.Backend, Binding.Input))
        {
            Binding.Input.Foreground.Mouse.LeftButtonUp();
        }
    }

    internal ImageRegion CaptureToRectArea()
    {
        EnsureActive();
        var frame = TaskControl.CaptureToRectArea();
        try
        {
            CheckBinding();
            return frame;
        }
        catch
        {
            frame.Dispose();
            throw;
        }
    }

    internal async Task Delay(int milliseconds, CancellationToken token)
    {
        EnsureActive();
        // 集成版宿主的等待已支持局部令牌，同时负责请求网络检查。
        await TaskControl.Delay(milliseconds, token);
        EnsureActive();
    }

    internal void Sleep(int milliseconds, CancellationToken token)
    {
        EnsureActive();
        TaskControl.Sleep(milliseconds, token);
        EnsureActive();
    }
}
