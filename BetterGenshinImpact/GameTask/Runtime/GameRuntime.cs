using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Mask;
using Fischless.GameCapture;
using System;
using System.Threading;

namespace BetterGenshinImpact.GameTask.Runtime;

/// <summary>
/// 游戏运行环境：一次绑定的产物，由 <see cref="IGameRuntimeProvider"/> 创建。
/// 两种环境的差异都在 Provider 和 <see cref="IGameWindow"/> 的实现里，这里只做组合
/// </summary>
public sealed class GameRuntime : IDisposable
{
    private readonly CancellationTokenSource _lifetime = new();

    public GameRuntime(GameRuntimeKind kind, IGameWindow window, IGameCapture capture, IInputBackend input,
        IMaskWindowDrawingBoard maskWindowDrawingBoard, IMaskWindowMapState maskWindowMapState)
    {
        Kind = kind;
        Window = window ?? throw new ArgumentNullException(nameof(window));
        Capture = capture ?? throw new ArgumentNullException(nameof(capture));
        Input = input ?? throw new ArgumentNullException(nameof(input));
        MaskWindowDrawingBoard = maskWindowDrawingBoard ?? throw new ArgumentNullException(nameof(maskWindowDrawingBoard));
        MaskWindowMapState = maskWindowMapState ?? throw new ArgumentNullException(nameof(maskWindowMapState));
        LifetimeToken = _lifetime.Token;
    }

    public GameRuntimeKind Kind { get; }

    // 仅本次绑定由联动启动创建时跳过手动启动的回主界面步骤。
    internal bool IsLinkedStart { get; set; }

    public IGameWindow Window { get; }

    // 触发器持有本次截图会话的令牌，解绑后仍能安全读取取消状态。
    internal CancellationToken LifetimeToken { get; }

    internal void CancelOperations()
    {
        if (!LifetimeToken.IsCancellationRequested)
        {
            _lifetime.Cancel();
        }
    }

    /// <summary>
    /// 已经 Start 的截图器
    /// </summary>
    public IGameCapture Capture { get; }

    /// <summary>
    /// 绑定时交给 InputHub.Attach，之后由 InputHub 负责释放
    /// </summary>
    public IInputBackend Input { get; }

    /// <summary>
    /// 在这次运行环境的画面上叠加绘制，坐标为捕获像素。
    /// 借用进程级的 DI 单例，不属于运行环境：Dispose 不释放；解绑时由 GameRuntimeService 清空内容
    /// </summary>
    public IMaskWindowDrawingBoard MaskWindowDrawingBoard { get; }

    /// <summary>
    /// 这次运行环境的地图点位状态（是否在大地图、视口）。
    /// 与 <see cref="MaskWindowDrawingBoard"/> 相同：借用进程级的 DI 单例，Dispose 不释放；解绑时由 GameRuntimeService 重置
    /// </summary>
    public IMaskWindowMapState MaskWindowMapState { get; }

    /// <summary>
    /// 释放截图器和窗口监听。不关闭游戏，也不释放 <see cref="Input"/>、<see cref="MaskWindowDrawingBoard"/>、<see cref="MaskWindowMapState"/>
    /// </summary>
    public void Dispose()
    {
        CancelOperations();
        _lifetime.Dispose();
        Capture.Dispose();
        Window.Dispose();
    }
}
