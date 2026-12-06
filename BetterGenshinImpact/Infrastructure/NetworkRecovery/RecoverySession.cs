using System;
using System.Threading;

namespace BetterGenshinImpact.Infrastructure.NetworkRecovery;

public sealed class RecoverySession : IRecoverySession
{
    private readonly object _sync = new();
    private readonly AsyncLocal<long> _recoveryExecutionGeneration = new();
    private TaskExecutionContext? _currentTask;
    private bool _isRecovering;
    private long _generation;
    private CancellationToken _recoveryToken;

    public TaskExecutionContext? CurrentTask
    {
        get
        {
            lock (_sync)
            {
                return _currentTask;
            }
        }
    }

    public bool IsRecovering
    {
        get
        {
            lock (_sync)
            {
                return _isRecovering;
            }
        }
    }

    public bool IsCurrentRecoveryExecution
    {
        get
        {
            var generation = _recoveryExecutionGeneration.Value;
            lock (_sync)
            {
                return _isRecovering && generation == _generation;
            }
        }
    }

    public CancellationToken CurrentRecoveryToken
    {
        get
        {
            lock (_sync)
            {
                return _isRecovering && _recoveryExecutionGeneration.Value == _generation
                    ? _recoveryToken : CancellationToken.None;
            }
        }
    }

    public void BeginTask(TaskExecutionContext context)
    {
        lock (_sync)
        {
            _currentTask = context;
        }
    }

    public void CompleteTask(string taskId)
    {
        lock (_sync)
        {
            if (_currentTask is { TaskId: var currentTaskId } && currentTaskId == taskId)
            {
                _currentTask = null;
            }
        }
    }

    public IDisposable? BeginRecovery(CancellationToken token = default)
    {
        lock (_sync)
        {
            if (_isRecovering)
            {
                return null;
            }

            _isRecovering = true;
            _recoveryToken = token;
            _generation++;
            _recoveryExecutionGeneration.Value = _generation;
            return new RecoveryLease(this, _generation);
        }
    }

    public void Clear()
    {
        _recoveryExecutionGeneration.Value = 0;
        lock (_sync)
        {
            _currentTask = null;
            _generation++;
            _isRecovering = false;
            _recoveryToken = default;
        }
    }

    private void EndRecovery(long generation)
    {
        if (_recoveryExecutionGeneration.Value == generation)
        {
            _recoveryExecutionGeneration.Value = 0;
        }

        lock (_sync)
        {
            if (generation == _generation)
            {
                _isRecovering = false;
                _recoveryToken = default;
            }
        }
    }

    private sealed class RecoveryLease(RecoverySession owner, long generation) : IDisposable
    {
        private RecoverySession? _owner = owner;

        public void Dispose()
        {
            Interlocked.Exchange(ref _owner, null)?.EndRecovery(generation);
        }
    }
}
