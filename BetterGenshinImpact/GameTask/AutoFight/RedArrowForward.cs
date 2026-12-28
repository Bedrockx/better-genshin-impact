using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask.Runtime;
using Microsoft.Extensions.Logging;
using System;
using System.Threading;
using System.Threading.Tasks;
using Vanara.PInvoke;

namespace BetterGenshinImpact.GameTask.AutoFight;

/// <summary>只管理当前 JSON 动作根据红箭头按下的前进键。脚本的移动指令优先。</summary>
internal sealed class RedArrowForward(IInputChannel input, User32.VK forward, User32.VK backward,
    RunnerContext runner, CancellationToken token, Func<bool> windowReady, bool web = false) : IDisposable
{
    private static readonly AsyncLocal<RedArrowForward?> Current = new();
    private readonly object _gate = new();
    private bool _held;
    private int _scriptDepth;
    private int _version;

    internal IInputChannel Input => input;
    internal int Version => Volatile.Read(ref _version);
    internal bool CanControl => !token.IsCancellationRequested && !runner.IsSuspend && windowReady();

    internal static bool WindowReady(IGameWindow window) =>
        window.IsAlive && !window.IsMinimized && (!window.RequiresForeground || window.IsForeground);

    internal static bool IsCurrent(GameRuntime runtime) =>
        ReferenceEquals(runtime, TaskContext.Instance().Runtime) &&
        ReferenceEquals(runtime.Input, InputHub.Backend) && WindowReady(runtime.Window);

    internal static RedArrowForward? Create(string mode, GameRuntime? runtime, CancellationToken token)
    {
        if (mode != "aimAndMove") return null;
        if (runtime == null) throw new InvalidOperationException("游戏窗口未绑定!");
        static User32.VK Resolve(KeyId key) =>
            key is KeyId.None or KeyId.Unknown ? User32.VK.VK_NONAME : key.ToVK();

        return new RedArrowForward(runtime.Input.Foreground, Resolve(GIActions.MoveForward.ToActionKey()),
            Resolve(GIActions.MoveBackward.ToActionKey()), RunnerContext.Instance, token,
            () => IsCurrent(runtime), runtime.Input.Kind == InputBackendKind.WebSdk);
    }

    internal CancellationTokenRegistration ReleaseOnCancellation() => token.Register(() =>
    {
        // 网页版后台按键经 Dispatcher 排队。取消也从后台投递，防止 UI 同步松键超越还在排队的按下。
        if (web) _ = Task.Run(ReleaseSafely);
        else ReleaseSafely();
    });

    private void ReleaseSafely()
    {
        try { Release(); }
        catch (Exception ex) { Common.TaskControl.Logger.LogWarning(ex, "红箭头索敌取消时释放前进键失败"); }
    }

    internal void Update(bool visible, int version)
    {
        lock (_gate)
        {
            if (!visible || _scriptDepth != 0 || version != _version || forward == User32.VK.VK_NONAME ||
                !CanControl || (backward != User32.VK.VK_NONAME && input.IsKeyDown(backward)))
            {
                ReleaseHeld();
                return;
            }
            // 已有的前进输入不归本动作所有，也不能在红箭头消失时释放它。
            bool down = input.IsKeyDown(forward);
            // 查询按键也可能跨过失焦或暂停，发键前必须再核对一次。
            if (!CanControl)
            {
                ReleaseHeld();
                return;
            }
            if (down) return;
            _held = true;
            input.Keyboard.KeyDown(forward);
        }
    }

    // 仅沿本次动作的前台命令传递。切人脱困和特化中的嵌套移动也在实际发键处交接。
    internal IDisposable TrackCommands()
    {
        var previous = Current.Value;
        Current.Value = this;
        return new Scope(() => Current.Value = previous);
    }

    internal static IDisposable? YieldToMovement(User32.VK? key = null)
    {
        var owner = Current.Value;
        if (owner == null || (key.HasValue && !owner.IsMovementKey(key.Value))) return null;
        lock (owner._gate)
        {
            owner.ReleaseHeld();
            owner._scriptDepth++;
        }
        return new Scope(() =>
        {
            lock (owner._gate)
            {
                owner._scriptDepth--;
                // 移动开始前或期间的截图不能用来恢复前进，等下一次有效识别。
                owner._version++;
            }
        });
    }

    private bool IsMovementKey(User32.VK key) => key == forward || key == backward;

    private sealed class Scope(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    private void ReleaseHeld()
    {
        if (!_held) return;
        input.Keyboard.KeyUp(forward);
        _held = false;
    }

    internal void Release()
    {
        lock (_gate) ReleaseHeld();
    }

    public void Dispose() => Release();
}
