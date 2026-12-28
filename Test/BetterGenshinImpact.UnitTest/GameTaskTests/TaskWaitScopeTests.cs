using BetterGenshinImpact.GameTask.Common;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class TaskWaitScopeTests
{
    [Fact]
    public async Task NestedWaitUsesLocalCancellationAndRestoresOuterToken()
    {
        using var outer = new CancellationTokenSource();
        using var local = new CancellationTokenSource();
        using (new TaskWaitScope(outer.Token))
        {
            using (new TaskWaitScope(local.Token))
            {
                await Task.Yield();
                using var empty = new TaskWaitScope(default);
                var waiting = Task.Delay(Timeout.Infinite, TaskWaitScope.CurrentToken);
                local.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(2)));
            }
            Assert.Equal(outer.Token, TaskWaitScope.CurrentToken);
            Assert.False(outer.IsCancellationRequested);
        }
        Assert.False(TaskWaitScope.CurrentToken.CanBeCanceled);
    }

    [Fact]
    public async Task FinishedScopeDoesNotLeakIntoLateChildOrNextScript()
    {
        using var local = new CancellationTokenSource();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<CancellationToken> child;
        using (new TaskWaitScope(local.Token))
        {
            child = Task.Run(async () =>
            {
                await release.Task;
                return TaskWaitScope.CurrentToken;
            });
            local.Cancel();
        }
        release.SetResult();
        Assert.False((await child).CanBeCanceled);
        Assert.False(TaskWaitScope.CurrentToken.CanBeCanceled);
    }
}
