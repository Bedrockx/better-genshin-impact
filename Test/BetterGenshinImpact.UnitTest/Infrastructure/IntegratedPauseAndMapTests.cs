using BetterGenshinImpact.Core.Script;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoPathing.MapMarker;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.Infrastructure.NetworkRecovery;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.Infrastructure;

public class IntegratedPauseAndMapTests
{
    [Fact]
    public async Task LocalCancellationPreservesBothPauseSources()
    {
        var runner = new RunnerContext();
        var gate = new NetworkPauseGate();
        var context = new CancellationContext();
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var coordinator = new PauseCoordinator(gate, new RecoverySession(), NullLogger<PauseCoordinator>.Instance,
            runner, () => released.TrySetResult(), context);
        using var local = new CancellationTokenSource();
        context.BeginTask(default);
        try
        {
            gate.EnterNetworkPause(default);
            coordinator.ToggleManualPause();
            using var scope = new TaskWaitScope(local.Token);
            var waiter = Task.Run(() => coordinator.WaitIfPaused(TaskWaitScope.CurrentToken));
            await released.Task.WaitAsync(TimeSpan.FromSeconds(5));
            local.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiter.WaitAsync(TimeSpan.FromSeconds(5)));
            Assert.True(gate.IsNetworkPaused);
            gate.ClearNetworkPause();
            Assert.True(runner.IsSuspend);
            coordinator.ToggleManualPause();
            Assert.False(runner.IsSuspend);
        }
        finally
        {
            local.Cancel();
            coordinator.EndTask();
            context.Clear();
        }
    }

    [Fact]
    public async Task NetworkPauseBlocksRedArrowWithoutBlockingRecovery()
    {
        var runner = new RunnerContext();
        var gate = new NetworkPauseGate();
        var context = new CancellationContext();
        var session = new RecoverySession();
        using var coordinator = new PauseCoordinator(gate, session, NullLogger<PauseCoordinator>.Instance,
            runner, () => throw new InvalidOperationException(), context);
        using var local = new CancellationTokenSource();
        context.BeginTask(default);
        try
        {
            gate.EnterNetworkPause(default);
            var calls = 0;
            var capture = AutoFightJsonTask.CaptureRedArrowAsync(() => { calls++; return null; }, runner, local.Token);
            local.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture.WaitAsync(TimeSpan.FromSeconds(3)));
            Assert.Equal(0, calls);
            bool lowered = true;
            Assert.False(AutoFightJsonTask.ConsumeRedArrowReset(ref lowered, runner.IsSuspend));
            using (session.BeginRecovery()) Assert.False(runner.IsSuspend);
            Assert.True(runner.IsSuspend);
        }
        finally
        {
            gate.ClearNetworkPause();
            context.Clear();
        }
    }

    [Fact]
    public void TeleportClickAreaCannotStandInForMarkerSearchArea()
    {
        Assert.True(ExperimentalTeleportDrag.IsSafePoint(200, 540, 1920, 1080,
            ExperimentalTeleportDrag.EarlyStopMargin, null));
        Assert.False(MarkerPlacement.CanSearch(new Point(200, 540), 1920, 1080));
        Assert.False(TpTask.CanUseTeleportEarlyStop(teleportClickArea: false, targetAtCenter: false, iteration: 1));
    }
}
