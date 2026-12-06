using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoPathing.Suspend;
using BetterGenshinImpact.Infrastructure.NetworkRecovery;
using Microsoft.Extensions.Logging.Abstractions;

namespace BetterGenshinImpact.UnitTest.Infrastructure;

public class PauseCoordinatorCompletionTests
{
    [Fact]
    public async Task EndTask_ReleasesOnlyObjectsAndPauseShareOwnedByCoordinator()
    {
        var runner = new RunnerContext();
        var original = new Suspendable();
        var alreadyPaused = new Suspendable();
        alreadyPaused.Suspend();
        runner.SuspendableDictionary["path"] = original;
        runner.SuspendableDictionary["other"] = alreadyPaused;
        int releasedInput = 0;
        using var coordinator = new PauseCoordinator(new NetworkPauseGate(), new RecoverySession(),
            NullLogger<PauseCoordinator>.Instance, runner, () => releasedInput++);
        using var cancellation = new CancellationTokenSource();
        coordinator.ToggleManualPause();
        var waiter = Task.Run(() => coordinator.WaitIfPaused(cancellation.Token));
        try
        {
            await original.Suspended.Task.WaitAsync(TimeSpan.FromSeconds(5));
            cancellation.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter);

            Assert.Equal(1, releasedInput);
            Assert.Equal(1, runner.AutoPickTriggerStopCount);
            var replacement = new Suspendable();
            runner.SuspendableDictionary["path"] = replacement;
            coordinator.EndTask();

            Assert.Equal(0, runner.AutoPickTriggerStopCount);
            Assert.Equal(1, original.ResumeCount);
            Assert.Equal(0, replacement.ResumeCount);
            Assert.True(alreadyPaused.IsSuspended);
        }
        finally
        {
            cancellation.Cancel();
            coordinator.EndTask();
        }
    }

    [Fact]
    public void NetworkPauseOutsideOwner_DoesNotApplySideEffects()
    {
        var gate = new NetworkPauseGate();
        gate.EnterNetworkPause(default);
        var runner = new RunnerContext();
        using var coordinator = new PauseCoordinator(gate, new RecoverySession(), NullLogger<PauseCoordinator>.Instance,
            runner, () => throw new InvalidOperationException("无所属任务时不应发送输入"));

        coordinator.WaitIfPaused(new CancellationToken(true));

        Assert.False(coordinator.IsPaused);
        Assert.Equal(0, runner.AutoPickTriggerStopCount);
    }

    private sealed class Suspendable : ISuspendable
    {
        public bool IsSuspended { get; private set; }
        public int ResumeCount { get; private set; }
        public TaskCompletionSource Suspended { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void Suspend()
        {
            IsSuspended = true;
            Suspended.TrySetResult();
        }

        public void Resume()
        {
            IsSuspended = false;
            ResumeCount++;
        }
    }
}
