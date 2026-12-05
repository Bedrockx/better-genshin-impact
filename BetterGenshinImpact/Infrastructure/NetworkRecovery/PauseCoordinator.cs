using System;
using System.Linq;
using System.Threading;
using BetterGenshinImpact.Core.Script;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoPathing.Suspend;
using BetterGenshinImpact.GameTask.Common;
using Microsoft.Extensions.Logging;
using Timer = System.Timers.Timer;

namespace BetterGenshinImpact.Infrastructure.NetworkRecovery;

public sealed class PauseCoordinator : IPauseCoordinator, IDisposable
{
    private readonly INetworkPauseGate _networkPauseGate;
    private readonly INetworkHealthMonitor _networkHealthMonitor;
    private readonly IRecoverySession _recoverySession;
    private readonly ILogger<PauseCoordinator> _logger;
    private readonly object _pauseSync = new();
    private readonly Timer _sideEffectWatchdog;
    private bool _pauseSideEffectsApplied;
    private int _pauseWaiters;

    public PauseCoordinator(
        INetworkPauseGate networkPauseGate,
        INetworkHealthMonitor networkHealthMonitor,
        IRecoverySession recoverySession,
        ILogger<PauseCoordinator> logger)
    {
        _networkPauseGate = networkPauseGate;
        _networkHealthMonitor = networkHealthMonitor;
        _recoverySession = recoverySession;
        _logger = logger;

        // 等待者可能先被取消；暂停解除后用独立看门狗归还共享副作用。
        _sideEffectWatchdog = new Timer { AutoReset = true, Interval = 1000 };
        _sideEffectWatchdog.Elapsed += (_, _) => ReleaseSideEffectsWhenPauseCleared();
        _sideEffectWatchdog.Start();
    }

    public void Dispose()
    {
        _sideEffectWatchdog.Stop();
        _sideEffectWatchdog.Dispose();
    }

    public bool IsPaused => RunnerContext.Instance.IsSuspend ||
                            (_networkPauseGate.IsNetworkPaused &&
                             !_recoverySession.IsCurrentRecoveryExecution);

    /// <summary>
    /// 暂停来源是否仍生效。归还共享副作用不能使用 IsPaused 判断，
    /// 因为恢复流程自身在暂停期间会被豁免。
    /// </summary>
    private bool IsPauseSourceActive => RunnerContext.Instance.IsSuspend || _networkPauseGate.IsNetworkPaused;

    public void ToggleManualPause()
    {
        RunnerContext.Instance.IsSuspend = !RunnerContext.Instance.IsSuspend;
    }

    public void WaitIfPaused(CancellationToken cancellationToken = default)
    {
        var effectiveCancellationToken = CancellationContext.Instance.ResolveToken(cancellationToken);

        if (IsPaused)
        {
            // 长按操作可能停在 KeyDown 与 KeyUp 之间，各等待方先释放自己的残留输入。
            InputHub.ReleaseAll();
        }

        lock (_pauseSync)
        {
            _pauseWaiters++;
        }

        try
        {
            while (IsPaused)
            {
                effectiveCancellationToken.ThrowIfCancellationRequested();
                ApplyPauseSideEffects();

                if (_networkPauseGate.IsNetworkPaused && !_recoverySession.IsCurrentRecoveryExecution)
                {
                    _logger.LogDebug("网络恢复中，任务暂停等待恢复结果");
                    _networkHealthMonitor.RequestCheck(effectiveCancellationToken);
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
        lock (_pauseSync)
        {
            if (_pauseSideEffectsApplied)
            {
                return;
            }

            _pauseSideEffectsApplied = true;
            InputHub.ReleaseAll();
            RunnerContext.Instance.StopAutoPick();
            foreach (var suspendable in RunnerContext.Instance.SuspendableDictionary.Values.ToArray())
            {
                suspendable.Suspend();
            }

            _logger.LogWarning(RunnerContext.Instance.IsSuspend ? "快捷键触发暂停，等待解除" : "网络探测失败，任务暂停等待恢复");
        }
    }

    private void ReleasePauseSideEffects()
    {
        if (!_pauseSideEffectsApplied)
        {
            return;
        }

        _pauseSideEffectsApplied = false;
        RunnerContext.Instance.ResumeAutoPick();
        foreach (var suspendable in RunnerContext.Instance.SuspendableDictionary.Values.ToArray())
        {
            suspendable.Resume();
        }

        _logger.LogWarning("任务暂停已解除，继续当前任务上下文");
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
