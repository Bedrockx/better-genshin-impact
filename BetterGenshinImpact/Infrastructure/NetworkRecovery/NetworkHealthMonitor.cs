using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BetterGenshinImpact.Infrastructure.NetworkRecovery;

public sealed class NetworkHealthMonitor : INetworkHealthMonitor
{
    private const int FailureThreshold = 3;
    private const int ProbeTimeoutMilliseconds = 1500;
    private static readonly TimeSpan ProbeInterval = TimeSpan.FromSeconds(5);
    private readonly INetworkHealthProbe _probe;
    private readonly INetworkPauseGate _pauseGate;
    private readonly ILoginRecoveryStateMachine _recoveryStateMachine;
    private readonly ILogger<NetworkHealthMonitor> _logger;
    private readonly CancellationToken _applicationStopping;
    private readonly Func<string?> _getTarget;
    private readonly object _sync = new();
    private CancellationToken? _taskToken;
    private bool _ending;
    private CancellationTokenSource? _checkSource;
    private Task _worker = Task.CompletedTask;
    private Task _cancelCallbacks = Task.CompletedTask;
    private DateTimeOffset _lastCheckAt = DateTimeOffset.MinValue;
    private NetworkHealthSnapshot? _lastSnapshot;
    private string? _lastRecoveryWarning;

    public NetworkHealthMonitor(INetworkHealthProbe probe, INetworkPauseGate pauseGate,
        ILoginRecoveryStateMachine recoveryStateMachine, ILogger<NetworkHealthMonitor> logger,
        IHostApplicationLifetime lifetime)
        : this(probe, pauseGate, recoveryStateMachine, logger, lifetime.ApplicationStopping,
            GetConfiguredTarget) { }

    internal NetworkHealthMonitor(INetworkHealthProbe probe, INetworkPauseGate pauseGate,
        ILoginRecoveryStateMachine recoveryStateMachine, ILogger<NetworkHealthMonitor> logger,
        CancellationToken applicationStopping, Func<string?> getTarget)
    {
        _probe = probe;
        _pauseGate = pauseGate;
        _recoveryStateMachine = recoveryStateMachine;
        _logger = logger;
        _applicationStopping = applicationStopping;
        _getTarget = getTarget;
    }

    private static string? GetConfiguredTarget()
    {
        var context = TaskContext.Instance();
        if (!context.IsInitialized) return null;
        var config = context.Config.OtherConfig;
        return config.NetworkHealthMonitoringEnabled ? config.NetworkProbeTarget : null;
    }

    public CancellationToken? ActiveTaskToken
    {
        get { lock (_sync) { return _taskToken; } }
    }

    public NetworkHealthSnapshot? LastSnapshot
    {
        get { lock (_sync) { return _lastSnapshot; } }
    }

    public void BeginTask(CancellationToken taskToken)
    {
        lock (_sync)
        {
            if (_applicationStopping.IsCancellationRequested || taskToken.IsCancellationRequested) return;
            if (!taskToken.CanBeCanceled || _taskToken.HasValue)
                throw new InvalidOperationException("网络监控需要独占任务及其取消令牌");
            _taskToken = taskToken;
        }
    }

    public async Task EndTaskAsync(CancellationToken taskToken)
    {
        Task worker;
        lock (_sync)
        {
            if (_taskToken != taskToken) return;
            _ending = true;
            CancelCheck();
            worker = _worker;
        }

        // 任务交接前等旧恢复退出，包括仍在运行的 OCR 和登录操作。
        await worker.ConfigureAwait(false);
        lock (_sync)
        {
            if (_taskToken != taskToken) return;
            ResetMonitoringState();
            _taskToken = null;
            _ending = false;
        }
    }

    public void RequestCheck(CancellationToken cancellationToken = default)
    {
        lock (_sync)
        {
            if (_taskToken != cancellationToken || _ending || cancellationToken.IsCancellationRequested ||
                _applicationStopping.IsCancellationRequested) return;

            var target = _getTarget();
            if (string.IsNullOrWhiteSpace(target))
            {
                if (_checkSource == null)
                    ResetMonitoringState();
                else
                    CancelCheck(); // 检查结束后再清门，确保原任务和恢复操作不会同时使用界面。
                return;
            }

            var now = DateTimeOffset.UtcNow;
            if (!_worker.IsCompleted || now - _lastCheckAt < ProbeInterval) return;
            _lastCheckAt = now;
            var source = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _applicationStopping);
            _checkSource = source;
            _worker = Task.Run(() => CheckAsync(target, now, source));
        }
    }

    // 调用者持有 _sync，取消回调在锁外执行。
    private void CancelCheck()
    {
        if (_checkSource is { IsCancellationRequested: false } source)
            _cancelCallbacks = source.CancelAsync();
    }

    private async Task CheckAsync(string target, DateTimeOffset now, CancellationTokenSource source)
    {
        var token = source.Token;
        try
        {
            token.ThrowIfCancellationRequested();
            var probe = await _probe.ProbeAsync(target, ProbeTimeoutMilliseconds, token).ConfigureAwait(false);
            lock (_sync)
            {
                token.ThrowIfCancellationRequested();
                if (_getTarget() != target)
                {
                    ResetMonitoringState();
                    return;
                }
                var snapshot = NetworkHealthDecisions.CreateSnapshot(probe, target,
                    _lastSnapshot?.ConsecutiveFailures ?? 0, now);
                _lastSnapshot = snapshot;
                if (!snapshot.IsHealthy)
                {
                    if (NetworkHealthDecisions.ShouldPause(snapshot, FailureThreshold))
                    {
                        _pauseGate.EnterNetworkPause(snapshot);
                        if (snapshot.ConsecutiveFailures == FailureThreshold)
                        {
                            _lastRecoveryWarning = null;
                            _logger.LogWarning("网络探测失败，任务已暂停：{Status}，连续失败 {Count} 次", snapshot.Status,
                                snapshot.ConsecutiveFailures);
                        }
                    }
                    return;
                }
                if (!_pauseGate.IsNetworkPaused) return;
            }

            var result = await _recoveryStateMachine.RecoverAsync(token).ConfigureAwait(false);
            // 探测会持续重试，同一轮恢复只在失败原因变化时提示。
            if (!result.Succeeded && !token.IsCancellationRequested && result.Message != _lastRecoveryWarning)
                _logger.LogWarning("网络已连通但恢复流程未完成：{Message}", result.Message);
            _lastRecoveryWarning = result.Succeeded ? null : result.Message;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception e)
        {
            _logger.LogError(e, "网络健康监控执行失败");
        }
        finally
        {
            Task callbacks;
            lock (_sync)
            {
                if (token.IsCancellationRequested)
                    ResetMonitoringState();
                callbacks = _cancelCallbacks;
                _cancelCallbacks = Task.CompletedTask;
                _checkSource = null;
            }
            try
            {
                await callbacks.ConfigureAwait(false);
            }
            catch (Exception e)
            {
                _logger.LogError(e, "网络恢复取消回调执行失败");
            }
            finally
            {
                source.Dispose();
            }
        }
    }

    private void ResetMonitoringState()
    {
        _pauseGate.ClearNetworkPause();
        _lastCheckAt = DateTimeOffset.MinValue;
        _lastSnapshot = null;
        _lastRecoveryWarning = null;
    }
}
