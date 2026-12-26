using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoFight;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

public class RedArrowPauseTests
{
    [Fact]
    public async Task FailedCaptureCanBeCancelledWhilePaused()
    {
        var runner = new RunnerContext();
        using var local = new CancellationTokenSource();
        int attempts = 0;
        var capture = AutoFightJsonTask.CaptureRedArrowAsync(() =>
        {
            if (++attempts == 2) runner.IsSuspend = true;
            return null;
        }, runner, local.Token);

        Assert.True(runner.IsSuspend);
        local.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => capture.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Equal(2, attempts);
        Assert.True(runner.IsSuspend);
    }

    [Fact]
    public async Task FailedCaptureRetainsThreeRetries()
    {
        int attempts = 0;
        await Assert.ThrowsAsync<Exception>(() => AutoFightJsonTask.CaptureRedArrowAsync(() =>
        {
            attempts++;
            return null;
        }, new RunnerContext(), CancellationToken.None));
        Assert.Equal(4, attempts);
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    public void ResetOnlyOnceOutsidePause(bool lowered, bool paused, bool expected)
    {
        Assert.Equal(expected, AutoFightJsonTask.ConsumeRedArrowReset(ref lowered, paused));
        Assert.False(lowered);
        Assert.False(AutoFightJsonTask.ConsumeRedArrowReset(ref lowered, false));
    }
}
