using System;
using System.Threading;

namespace BetterGenshinImpact.GameTask.Common;

/// <summary>让截图重试等无参等待继承本次操作的取消令牌，不改动全局任务。</summary>
internal sealed class TaskWaitScope : IDisposable
{
    private static readonly AsyncLocal<TaskWaitScope?> Current = new();
    private readonly TaskWaitScope? _previous = Current.Value;
    private readonly CancellationToken _token;
    private volatile bool _disposed;

    internal TaskWaitScope(CancellationToken token)
    {
        _token = token;
        Current.Value = this;
    }

    // 子任务可能晚于原操作退出，不能在作用域结束后继续沿用已释放的令牌。
    internal static CancellationToken CurrentToken
    {
        get
        {
            for (var scope = Current.Value; scope != null; scope = scope._previous)
                if (!scope._disposed && scope._token.CanBeCanceled)
                    return scope._token;
            return default;
        }
    }

    public void Dispose()
    {
        _disposed = true;
        if (ReferenceEquals(Current.Value, this))
            Current.Value = _previous;
    }
}
