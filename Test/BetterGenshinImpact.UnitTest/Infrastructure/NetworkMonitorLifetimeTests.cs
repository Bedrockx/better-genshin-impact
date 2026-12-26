using BetterGenshinImpact.Infrastructure.NetworkRecovery;
using Microsoft.Extensions.Logging.Abstractions;

namespace BetterGenshinImpact.UnitTest.Infrastructure;

public class NetworkMonitorLifetimeTests
{
    [Theory]
    [InlineData("结束任务")]
    [InlineData("禁用监控")]
    [InlineData("停止宿主")]
    public async Task RecoveryKeepsPauseUntilItReturns(string reason)
    {
        using var task = new CancellationTokenSource();
        using var host = new CancellationTokenSource();
        var target = "example.invalid";
        var gate = new NetworkPauseGate();
        var login = new BlockingRecovery();
        var monitor = new NetworkHealthMonitor(new HealthyProbe(), gate, login,
            NullLogger<NetworkHealthMonitor>.Instance, host.Token, () => target);

        monitor.BeginTask(task.Token);
        gate.EnterNetworkPause(new NetworkHealthSnapshot(DateTimeOffset.UtcNow, target,
            NetworkHealthStatus.Unreachable, 3, TimeSpan.Zero));
        monitor.RequestCheck(task.Token);
        try
        {
            await login.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            switch (reason)
            {
                case "结束任务":
                    task.Cancel();
                    break;
                case "禁用监控":
                    target = "";
                    monitor.RequestCheck(task.Token);
                    break;
                case "停止宿主":
                    host.Cancel();
                    break;
            }

            await login.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(5));
            if (reason == "禁用监控")
            {
                Assert.True(gate.IsNetworkPaused);
                login.Release.TrySetResult();
                Assert.True(SpinWait.SpinUntil(() => !gate.IsNetworkPaused, TimeSpan.FromSeconds(5)));
                Assert.Equal(task.Token, monitor.ActiveTaskToken);
                return;
            }
            var ending = monitor.EndTaskAsync(task.Token);
            Assert.False(ending.IsCompleted);
            Assert.True(gate.IsNetworkPaused);

            login.Release.TrySetResult();
            await ending.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(gate.IsNetworkPaused);
            Assert.Null(monitor.LastSnapshot);
            Assert.Null(monitor.ActiveTaskToken);
        }
        finally
        {
            login.Release.TrySetResult();
            await monitor.EndTaskAsync(task.Token);
        }
    }

    [Fact]
    public async Task ExpiredRecoveryCannotBypassAnotherNetworkPause()
    {
        var session = new RecoverySession();
        using var firstTask = new CancellationTokenSource();
        using var nextTask = new CancellationTokenSource();
        using var previous = session.BeginRecovery(firstTask.Token);
        Assert.Equal(firstTask.Token, session.CurrentRecoveryToken);
        var checkInheritedContext = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var inherited = Task.Run(async () =>
        {
            await checkInheritedContext.Task;
            return (session.IsCurrentRecoveryExecution, session.CurrentRecoveryToken);
        });

        previous!.Dispose();
        using var next = session.BeginRecovery(nextTask.Token);
        checkInheritedContext.SetResult();
        Assert.Equal((false, CancellationToken.None), await inherited);
        Assert.True(session.IsCurrentRecoveryExecution);
        Assert.Equal(nextTask.Token, session.CurrentRecoveryToken);
    }

    [Fact]
    public async Task OnlyCurrentTaskCanRequestCheckOrFinishMonitoring()
    {
        var configReads = 0;
        var monitor = new NetworkHealthMonitor(new HealthyProbe(), new NetworkPauseGate(), new BlockingRecovery(),
            NullLogger<NetworkHealthMonitor>.Instance, CancellationToken.None,
            () => { configReads++; return null; });
        using var first = new CancellationTokenSource();
        using var next = new CancellationTokenSource();

        monitor.RequestCheck();
        monitor.BeginTask(first.Token);
        await monitor.EndTaskAsync(first.Token);
        monitor.BeginTask(next.Token);
        monitor.RequestCheck();
        monitor.RequestCheck(first.Token);
        await monitor.EndTaskAsync(first.Token);
        Assert.Equal(0, configReads);
        Assert.Equal(next.Token, monitor.ActiveTaskToken);

        monitor.RequestCheck(next.Token);
        Assert.Equal(1, configReads);
        await monitor.EndTaskAsync(next.Token);
    }

    private sealed class HealthyProbe : INetworkHealthProbe
    {
        public ValueTask<NetworkProbeResult> ProbeAsync(string target, int timeoutMilliseconds, CancellationToken token)
            => ValueTask.FromResult(new NetworkProbeResult(true, NetworkHealthStatus.Healthy, TimeSpan.Zero));
    }

    private sealed class BlockingRecovery : ILoginRecoveryStateMachine
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public LoginRecoveryState State => LoginRecoveryState.Detecting;

        public async Task<LoginRecoveryResult> RecoverAsync(CancellationToken cancellationToken)
        {
            using var registration = cancellationToken.Register(() => Cancelled.TrySetResult());
            Entered.TrySetResult();
            await Release.Task;
            cancellationToken.ThrowIfCancellationRequested();
            return new LoginRecoveryResult(true, LoginRecoveryState.Succeeded, "");
        }
    }
}
