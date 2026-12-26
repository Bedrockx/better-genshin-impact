using System;
using System.Collections.Generic;
using System.Threading;
using BetterGenshinImpact.Core.Script;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoPathing.Suspend;
using Microsoft.Extensions.Logging;
using Timer = System.Timers.Timer;

namespace BetterGenshinImpact.Infrastructure.NetworkRecovery;

public sealed class PauseCoordinator : IPauseCoordinator, IDisposable
{
    private readonly INetworkPauseGate _networkPauseGate;
    private readonly IRecoverySession _recoverySession;
    private readonly ILogger<PauseCoordinator> _logger;
    private readonly RunnerContext _runner;
    private readonly CancellationContext _cancellation;
    private readonly Action _releaseInput;
    private readonly object _pauseSync = new();
    private readonly Timer _sideEffectWatchdog;
    private bool _pauseSideEffectsApplied;
    private int _pauseWaiters;
    private readonly List<ISuspendable> _suspendedObjects = new();

    public PauseCoordinator(
        INetworkPauseGate networkPauseGate,
        IRecoverySession recoverySession,
        ILogger<PauseCoordinator> logger)
        : this(networkPauseGate, recoverySession, logger, RunnerContext.Instance, InputHub.ReleaseAll)
    {
    }

    internal PauseCoordinator(INetworkPauseGate networkPauseGate, IRecoverySession recoverySession,
        ILogger<PauseCoordinator> logger, RunnerContext runner, Action releaseInput,
        CancellationContext? cancellation = null)
    {
        _networkPauseGate = networkPauseGate;
        _recoverySession = recoverySession;
        _logger = logger;
        _runner = runner;
        _cancellation = cancellation ?? CancellationContext.Instance;
        _releaseInput = releaseInput;

        // 等待者可能先被取消；暂停解除后用独立看门狗归还共享副作用。
        _sideEffectWatchdog = new Timer { AutoReset = true, Interval = 1000 };
        _sideEffectWatchdog.Elapsed += (_, _) => ReleaseSideEffectsWhenPauseCleared();
        _sideEffectWatchdog.Start();
        Volatile.Write(ref _runner.InputPauseCoordinator, this);
    }

    public void Dispose()
    {
        Interlocked.CompareExchange(ref _runner.InputPauseCoordinator, null, this);
        _sideEffectWatchdog.Stop();
        _sideEffectWatchdog.Dispose();
    }

    public bool IsPaused => _runner.IsManuallyPaused ||
                            (_networkPauseGate.IsNetworkPaused && _cancellation.IsCurrentTaskExecution &&
                             !_recoverySession.IsCurrentRecoveryExecution);

    /// <summary>
    /// 暂停来源是否仍生效。归还共享副作用不能使用 IsPaused 判断，
    /// 因为恢复流程自身在暂停期间会被豁免。
    /// </summary>
    private bool IsPauseSourceActive => _runner.IsManuallyPaused || _networkPauseGate.IsNetworkPaused;

    public void ToggleManualPause()
    {
        lock (_pauseSync)
        {
            _runner.IsManuallyPaused = !_runner.IsManuallyPaused;
        }
    }

    public void WaitIfPaused(CancellationToken cancellationToken = default)
    {
        lock (_pauseSync)
        {
            if (!IsPaused)
            {
                return;
            }
            _pauseWaiters++;
        }

        try
        {
            bool releaseInput = true;
            while (true)
            {
                lock (_pauseSync)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!IsPaused)
                    {
                        return;
                    }
                    if (releaseInput)
                    {
                        // 长按操作可能停在 KeyDown 与 KeyUp 之间，每个等待方在进入暂停时释放一次。
                        _releaseInput();
                        releaseInput = false;
                    }
                    ApplyPauseSideEffects();
                }
                Thread.Sleep(1000);
            }
        }
        finally
        {
            lock (_pauseSync)
            {
                if (--_pauseWaiters == 0 && !IsPauseSourceActive)
                {
                    ReleasePauseSideEffects();
                }
            }
        }
    }

    private void ApplyPauseSideEffects()
    {
        if (_pauseSideEffectsApplied)
        {
            return;
        }

        _pauseSideEffectsApplied = true;
        _runner.TriggersPausedByCoordinator = true;
        foreach (var suspendable in _runner.SuspendableDictionary.Values)
        {
            if (suspendable.IsSuspended)
            {
                continue;
            }
            suspendable.Suspend();
            _suspendedObjects.Add(suspendable);
        }
        _logger.LogWarning(_runner.IsManuallyPaused ? "快捷键触发暂停，等待解除" : "网络探测失败，任务暂停等待恢复");
    }

    private void ReleasePauseSideEffects()
    {
        if (!_pauseSideEffectsApplied)
        {
            return;
        }

        _pauseSideEffectsApplied = false;
        _runner.TriggersPausedByCoordinator = false;
        foreach (var suspendable in _suspendedObjects)
        {
            suspendable.Resume();
        }
        _suspendedObjects.Clear();

        _logger.LogWarning("已解除触发器与寻路的暂停状态");
    }

    // 调用方已停止本任务的网络恢复，且尚未释放独立任务锁。
    public void EndTask()
    {
        lock (_pauseSync)
        {
            _runner.IsManuallyPaused = false;
            ReleasePauseSideEffects();
        }
    }

    private void ReleaseSideEffectsWhenPauseCleared()
    {
        try
        {
            lock (_pauseSync)
            {
                if (!IsPauseSourceActive && _pauseWaiters == 0)
                {
                    ReleasePauseSideEffects();
                }
            }
        }
        catch (Exception e)
        {
            // Timer 回调抛出未处理异常会终止进程。
            _logger.LogError(e, "归还暂停副作用失败");
        }
    }
}
