using System;
using BetterGenshinImpact.Model;
using System.Threading;

namespace BetterGenshinImpact.Core.Script;

public class CancellationContext : Singleton<CancellationContext>
{
    private readonly object _sync = new();
    private readonly AsyncLocal<CancellationTokenSource?> _flowContext = new();
    private readonly AsyncLocal<CancellationTokenSource?> _taskContext = new();
    private CancellationTokenSource? _activeFlow;
    public CancellationTokenSource Cts { get; private set; } = new();
    public bool IsManualStop { get; private set; }
    internal CancellationToken CurrentFlowToken
    {
        get
        {
            lock (_sync)
            {
                return _activeFlow != null && ReferenceEquals(_flowContext.Value, _activeFlow)
                    ? _activeFlow.Token : CancellationToken.None;
            }
        }
    }

    public bool IsCurrentTaskExecution
    {
        get
        {
            lock (_sync)
                return !disposed && ReferenceEquals(_taskContext.Value, Cts);
        }
    }

    public bool IsCancellationRequested
    {
        get
        {
            lock (_sync) 
            {
                return _activeFlow?.IsCancellationRequested == true || (!disposed && Cts.IsCancellationRequested);
            }
        }
    }

    private bool disposed;

    // 子任务之间仍由同一流程持有停止信号。无关执行栈不能覆盖当前流程。
    public FlowLease? TryBeginFlow()
    {
        lock (_sync)
        {
            // 已结束子任务派生出的延迟回调不能借同一条龙的上下文启动另一项。
            if (_taskContext.Value is { } inheritedTask && (disposed || !ReferenceEquals(inheritedTask, Cts)))
                return null;
            if (_flowContext.Value is { } inherited)
                return ReferenceEquals(inherited, _activeFlow) ? new FlowLease(this, inherited, false) : null;
            if (_activeFlow != null)
                return null;
            _activeFlow = new CancellationTokenSource();
            _flowContext.Value = _activeFlow;
            IsManualStop = false;
            return new FlowLease(this, _activeFlow, true);
        }
    }

    public sealed class FlowLease : IDisposable
    {
        private readonly CancellationContext _owner;
        private readonly CancellationTokenSource _source;
        private readonly bool _ownsSource;
        internal FlowLease(CancellationContext owner, CancellationTokenSource source, bool ownsSource)
        {
            _owner = owner;
            _source = source;
            _ownsSource = ownsSource;
            Token = source.Token;
        }
        public CancellationToken Token { get; }
        public void Dispose()
        {
            if (!_ownsSource) return;
            lock (_owner._sync)
            {
                if (!ReferenceEquals(_source, _owner._activeFlow)) return;
                _owner._flowContext.Value = null;
                _owner._activeFlow = null;
            }
            _source.Dispose();
        }
    }

    // 调用方持有 TaskSemaphore，从创建到 Clear 均属于同一个子任务。
    internal CancellationToken BeginTask(CancellationToken flowToken)
    {
        lock (_sync)
        {
            Cts = CancellationTokenSource.CreateLinkedTokenSource(flowToken);
            _taskContext.Value = Cts;
            disposed = false;
            return Cts.Token;
        }
    }

    public void ManualCancel() => RequestStop(true);

    public void Cancel() => RequestStop(false);

    private void RequestStop(bool manual)
    {
        CancellationTokenSource cts;
        lock (_sync)
        {
            if (_activeFlow == null && disposed)
            {
                return;
            }

            if (manual) IsManualStop = true;
            cts = _activeFlow ?? Cts;
        }

        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // 并发 Clear 可能已释放 CTS，这里视为已取消/已清理。
        }
    }

    public void Clear()
    {
        CancellationTokenSource cts;
        lock (_sync)
        {
            if (disposed)
            {
                return;
            }

            cts = Cts;
            disposed = true;
            _taskContext.Value = null;
        }

        // 先取消再释放：已发出的令牌必须被触发。回调异常不得外抛，否则调用方后续清理会被跳过。
        try
        {
            cts.Cancel();
        }
        catch (Exception)
        {
            // 取消回调自身抛异常时仍须完成释放
        }

        cts.Dispose();
    }

    /// <summary>
    /// 任务令牌。Clear() 会并发释放 CTS，此时返回 false 且 token 为 <see cref="CancellationToken.None"/>。
    /// </summary>
    public bool TryGetToken(out CancellationToken token)
    {
        lock (_sync)
        {
            token = disposed ? CancellationToken.None : Cts.Token;
            return !disposed;
        }
    }

    /// <summary>
    /// 取任务令牌；<paramref name="preferred"/> 可取消时优先用它。
    /// Clear() 并发释放 CTS 时退化为不可取消。
    /// </summary>
    public CancellationToken ResolveToken(CancellationToken preferred = default)
    {
        if (preferred.CanBeCanceled)
        {
            return preferred;
        }

        return TryGetToken(out var taskToken) ? taskToken : CancellationToken.None;
    }
}
