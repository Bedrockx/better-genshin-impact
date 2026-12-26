using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoFight.Model;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

public class MizukiPauseTests
{
    [Fact]
    public async Task PausedStartupCanCancelWithoutResuming()
    {
        var runner = new RunnerContext { IsSuspend = true };
        using var local = new CancellationTokenSource();
        var wait = Task.Run(() => AvatarSpecialAction.WaitForMizukiInput(runner, local.Token));
        try
        {
            local.CancelAfter(50);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(2)));
            Assert.True(runner.IsSuspend);
        }
        finally
        {
            runner.IsSuspend = false;
        }
    }

    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    public void CleanupInputsRequireActiveTask(bool paused, bool cancelled, bool allowed)
    {
        var runner = new RunnerContext { IsSuspend = paused };
        Assert.Equal(allowed, AvatarSpecialAction.CanSendMizukiInput(runner, new CancellationToken(cancelled)));
    }

    [Fact]
    public async Task ActiveRotationSkipsPausedFramesAndCanStopWhilePaused()
    {
        var runner = new RunnerContext();
        using var cancel = new CancellationTokenSource();
        int moves = 0;
        var resumed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rotation = AvatarSpecialAction.RunMizukiNoArrowRotationAsync(runner, () =>
        {
            runner.IsSuspend = true;
            if (Interlocked.Increment(ref moves) == 2) resumed.TrySetResult();
        }, cancel.Token);
        try
        {
            Assert.Equal(1, Volatile.Read(ref moves));
            await Task.Delay(250);
            Assert.Equal(1, Volatile.Read(ref moves));
            runner.IsSuspend = false;
            await resumed.Task.WaitAsync(TimeSpan.FromSeconds(3));
        }
        finally
        {
            cancel.Cancel();
            await rotation.WaitAsync(TimeSpan.FromSeconds(2));
        }
        Assert.Equal(2, moves);
    }
}
