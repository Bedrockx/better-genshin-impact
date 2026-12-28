using BetterGenshinImpact.GameTask;
using static Vanara.PInvoke.User32;
using BetterGenshinImpact.GameTask.AutoFight;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

public class RedArrowPauseTests
{
    private static RedArrowForward CreateControl(RunnerContext runner, CancellationToken token) =>
        new(new RedArrowAimTests.RecordingChannel(), VK.VK_NONAME, VK.VK_NONAME, runner, token, () => true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FirstCommandWaitsForResumeAndCanBeCancelled(bool cancel)
    {
        var runner = new RunnerContext { IsSuspend = true };
        using var local = new CancellationTokenSource();
        using var control = CreateControl(runner, local.Token);
        var pending = control.WaitForInputAsync();
        Assert.False(pending.IsCompleted);
        if (cancel) local.Cancel();
        runner.IsSuspend = false;
        if (cancel)
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
        else
            await pending.WaitAsync(TimeSpan.FromSeconds(2));
    }

    [Fact]
    public async Task FailedCaptureCanBeCancelledWhilePaused()
    {
        var runner = new RunnerContext();
        using var local = new CancellationTokenSource();
        int attempts = 0;
        using var control = CreateControl(runner, local.Token);
        var capture = control.CaptureAsync(() =>
        {
            if (++attempts == 2) runner.IsSuspend = true;
            return null;
        });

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
        using var control = CreateControl(new RunnerContext(), default);
        await Assert.ThrowsAsync<InvalidOperationException>(() => control.CaptureAsync(() =>
        {
            attempts++;
            return null;
        }));
        Assert.Equal(4, attempts);
    }

    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    public void ResetOnlyOnceOutsidePause(bool lowered, bool paused, bool expected)
    {
        var input = new RedArrowAimTests.RecordingChannel();
        bool deferred = lowered && paused;
        Assert.Equal(expected, AutoFightJsonTask.ConsumeRedArrowReset(ref lowered, paused, input.Mouse));
        Assert.Equal(deferred, lowered);
        Assert.Equal(deferred, AutoFightJsonTask.ConsumeRedArrowReset(ref lowered, false, input.Mouse));
        Assert.False(lowered);
        Assert.False(AutoFightJsonTask.ConsumeRedArrowReset(ref lowered, false, input.Mouse));
        Assert.Equal(expected || deferred ? 1 : 0, input.Events.Count);
    }

    [Fact]
    public void FailedResetRetainsRequestUntilSuccessfulClick()
    {
        var input = new RedArrowAimTests.RecordingChannel { Deliver = _ => throw new InvalidOperationException() };
        bool lowered = true;
        Assert.Throws<InvalidOperationException>(() => AutoFightJsonTask.ConsumeRedArrowReset(ref lowered, false, input.Mouse));
        Assert.True(lowered);
        input.Deliver = null;
        Assert.True(AutoFightJsonTask.ConsumeRedArrowReset(ref lowered, false, input.Mouse));
        Assert.False(lowered);
        Assert.Single(input.Events);
    }

    /// <summary>并发的相同状态写入只发布一次，暂停和恢复各占一个版本。</summary>
    [Fact]
    public void ConcurrentPauseChangesPublishStateAndVersionTogether()
    {
        var runner = new RunnerContext();
        Parallel.For(0, 32, _ => runner.IsSuspend = true);
        Assert.True(runner.IsSuspend);
        Assert.Equal(1, runner.PauseVersion);
        Parallel.For(0, 32, _ => runner.IsSuspend = false);
        Assert.False(runner.IsSuspend);
        Assert.Equal(2, runner.PauseVersion);
    }

    /// <summary>下限和上限都只截断本次调整，不锁死后续反馈。</summary>
    [Fact]
    public void RotationStepCanRecoverFromBothBounds()
    {
        double ema = 0;
        double step = 30;
        for (int i = 0; i < 8; i++)
            step = AutoFightJsonTask.AdjustRedArrowStep(step, 30, 1, ref ema);
        Assert.Equal(5, step);
        Assert.Equal(step, AutoFightJsonTask.AdjustRedArrowStep(step, 0.5, 170, ref ema));
        Assert.True(AutoFightJsonTask.AdjustRedArrowStep(step, 1, 170, ref ema) > step);
        for (int i = 0; i < 32; i++)
            step = AutoFightJsonTask.AdjustRedArrowStep(step, 1, 170, ref ema);
        Assert.Equal(600, step);
        Assert.True(AutoFightJsonTask.AdjustRedArrowStep(step, 40, 1, ref ema) < step);
    }
}
