using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoFight.Script;
using BetterGenshinImpact.GameTask.Runtime;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using OpenCvSharp;
using static Vanara.PInvoke.User32;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

public class RedArrowAimTests
{
    [Theory]
    [InlineData("true", "aim")]
    [InlineData("false", "off")]
    [InlineData("\"true\"", "aim")]
    [InlineData("\"false\"", "off")]
    [InlineData("\"off\"", "off")]
    [InlineData("\"aim\"", "aim")]
    [InlineData("\"aimAndMove\"", "aimAndMove")]
    [InlineData("\"  AIMandMOVE  \"", "aimAndMove")]
    [InlineData("\"追敌\"", "off")]
    [InlineData("\"\"", "off")]
    [InlineData("null", "off")]
    [InlineData("1", "off")]
    [InlineData("[true]", "off")]
    [InlineData("{\"RedArrowAim\":true}", "off")]
    public void MapsOldAndNewValuesWithoutLosingFollowingFields(string json, string expected)
    {
        var strategy = JsonConvert.DeserializeObject<JsonCombatStrategy>(
            $$"""{"Actions":[{"redArrowAim":{{json}},"Action":"wait(1)"},{}]}""")!;
        var action = strategy.Actions[0];
        Assert.Equal(expected, action.RedArrowAim);
        Assert.Equal("wait(1)", action.Action);
        Assert.Equal("off", strategy.Actions[1].RedArrowAim);
        var saved = JObject.FromObject(action)["RedArrowAim"]!;
        Assert.Equal(JTokenType.String, saved.Type);
        Assert.Equal(expected, saved.Value<string>());
    }

    [Fact]
    public void FollowsVisibleFramesAndDoesNotTakeOverAnExistingHold()
    {
        var input = new RecordingChannel();
        using var move = new RedArrowForward(input, VK.VK_UP, VK.VK_DOWN, new RunnerContext(), default, () => true);
        input.KeyDown(VK.VK_UP);
        move.Update(true, move.Version);
        move.Update(false, move.Version);
        Assert.True(input.IsKeyDown(VK.VK_UP));
        input.KeyUp(VK.VK_UP);
        input.Events.Clear();
        foreach (bool seen in new[] { false, true, true, false, false, true }) move.Update(seen, move.Version);
        move.Dispose();
        Assert.Equal(new[] { "+VK_UP", "-VK_UP", "+VK_UP", "-VK_UP" }, input.Events);
    }

    [Fact]
    public void CancellationReleasesDuringCaptureAndRejectsLateHits()
    {
        using var cts = new CancellationTokenSource();
        var input = new RecordingChannel();
        using var move = new RedArrowForward(input, VK.VK_W, VK.VK_S, new RunnerContext(), cts.Token, () => true);
        using var registration = move.ReleaseOnCancellation();
        move.Update(true, move.Version);
        cts.Cancel();
        move.Update(true, move.Version);
        Assert.Equal(new[] { "+VK_W", "-VK_W" }, input.Events);
    }

    [Fact]
    public async Task ReleasesBeforeRetryAndWhenWaitingForResume()
    {
        var input = new RecordingChannel();
        var runner = new RunnerContext();
        using var cts = new CancellationTokenSource();
        using var move = new RedArrowForward(input, VK.VK_W, VK.VK_S, runner, cts.Token, () => true);
        move.Update(true, move.Version);
        int attempts = 0;
        using var frame = await move.CaptureAsync(() =>
        {
            if (++attempts == 1) return null;
            Assert.False(input.IsKeyDown(VK.VK_W));
            return new Mat(1, 1, MatType.CV_8UC1);
        });
        Assert.Equal(2, attempts);
        move.Update(true, move.Version);
        runner.IsSuspend = true;
        var pending = move.CaptureAsync(() => throw new InvalidOperationException());
        Assert.False(input.IsKeyDown(VK.VK_W));
        move.Update(true, move.Version);
        Assert.False(input.IsKeyDown(VK.VK_W));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Theory]
    [InlineData(VK.VK_W)]
    [InlineData(VK.VK_S)]
    [InlineData(null)]
    public void NestedScriptOwnsMovementUntilAFreshDetection(VK? key)
    {
        var input = new RecordingChannel();
        using var move = new RedArrowForward(input, VK.VK_W, VK.VK_S, new RunnerContext(), default, () => true);
        Assert.Null(RedArrowForward.YieldToMovement());
        using (move.TrackCommands())
        {
            int oldFrame = move.Version;
            move.Update(true, oldFrame);
            Assert.Null(RedArrowForward.YieldToMovement(VK.VK_E));
            Assert.True(input.IsKeyDown(VK.VK_W));
            using (RedArrowForward.YieldToMovement(key))
            {
                Assert.False(input.IsKeyDown(VK.VK_W));
                input.KeyDown(key ?? VK.VK_W);
                using (RedArrowForward.YieldToMovement()) move.Update(false, move.Version);
                Assert.True(input.IsKeyDown(key ?? VK.VK_W));
                input.KeyUp(key ?? VK.VK_W);
                move.Update(true, move.Version);
                Assert.False(input.IsKeyDown(VK.VK_W));
            }
            move.Update(true, oldFrame);
            Assert.False(input.IsKeyDown(VK.VK_W));
            move.Update(true, move.Version);
            Assert.True(input.IsKeyDown(VK.VK_W));
            input.KeyDown(VK.VK_S);
            move.Update(true, move.Version);
            Assert.False(input.IsKeyDown(VK.VK_W));
            Assert.True(input.IsKeyDown(VK.VK_S));
        }
        Assert.Null(RedArrowForward.YieldToMovement());
    }

    [Fact]
    public void OnlyTheOriginalUsableWindowReceivesForwardInput()
    {
        var input = new RecordingChannel();
        var window = new GameWindow();
        var current = window;
        using var move = new RedArrowForward(input, VK.VK_W, VK.VK_S, new RunnerContext(), default,
            () => window == current && RedArrowForward.WindowReady(window));

        move.Update(true, 0);
        window.IsForeground = false;
        move.Update(true, 0);
        move.Update(true, 0);
        Assert.Equal(new[] { "+VK_W", "-VK_W" }, input.Events);
        window.RequiresForeground = false;
        move.Update(true, 0);
        Assert.True(input.IsKeyDown(VK.VK_W));
        window.IsMinimized = true;
        move.Update(true, 0);
        window.IsMinimized = false;
        window.IsAlive = false;
        move.Update(true, 0);
        window.IsAlive = true;
        current = new GameWindow();
        move.Update(true, 0);
        Assert.Equal(new[] { "+VK_W", "-VK_W", "+VK_W", "-VK_W" }, input.Events);
    }

    [Fact]
    public void FocusLostWhileCheckingKeyStatePreventsLateKeyDown()
    {
        var window = new GameWindow();
        var input = new RecordingChannel { OnQueryForward = () => window.IsForeground = false };
        using var move = new RedArrowForward(input, VK.VK_W, VK.VK_S, new RunnerContext(), default,
            () => RedArrowForward.WindowReady(window));
        move.Update(true, 0);
        Assert.Empty(input.Events);
        input.OnQueryForward = null;
        window.IsForeground = true;
        move.Update(false, 0);
        Assert.Empty(input.Events);
        move.Update(true, 0);
        input.OnQueryForward = () => window.IsForeground = false;
        move.Update(true, 0);
        Assert.Equal(new[] { "+VK_W", "-VK_W" }, input.Events);
    }

    [Fact]
    public async Task DropsFrameOnWindowChangeAndCanCancelWithoutRefocusing()
    {
        var input = new RecordingChannel();
        var runner = new RunnerContext();
        using var cts = new CancellationTokenSource();
        var ready = true;
        using var move = new RedArrowForward(input, VK.VK_W, VK.VK_S, runner, cts.Token, () => ready);
        move.Update(true, 0);
        using var stale = new Mat(1, 1, MatType.CV_8UC1);
        var pending = move.CaptureAsync(() =>
        {
            ready = false;
            return stale;
        });
        Assert.True(stale.IsDisposed);
        Assert.False(input.IsKeyDown(VK.VK_W));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
    }

    [Fact]
    public async Task WebCancellationDoesNotOvertakePendingKeyDown()
    {
        // 模拟 WebView 的派发行为：UI 线程就地执行，后台调用等待 UI 队列。
        using var onUi = new ThreadLocal<bool>();
        var applied = new List<string>();
        var pending = new List<string>();
        var released = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var input = new RecordingChannel
        {
            Deliver = key =>
            {
                (onUi.Value ? applied : pending).Add(key);
                if (key.StartsWith('-')) released.TrySetResult();
            }
        };
        using var cts = new CancellationTokenSource();
        using var move = new RedArrowForward(input, VK.VK_W, VK.VK_S, new RunnerContext(), cts.Token, () => true, web: true);
        using var registration = move.ReleaseOnCancellation();
        move.Update(true, 0);
        onUi.Value = true;
        cts.Cancel();
        onUi.Value = false;
        await released.Task.WaitAsync(TimeSpan.FromSeconds(2));
        applied.AddRange(pending);
        Assert.Equal(new[] { "+VK_W", "-VK_W" }, applied);
    }

    [Fact]
    public void FailedInputStillReleasesOnExit()
    {
        var input = new RecordingChannel { FailDown = true };
        Assert.Throws<InvalidOperationException>(() =>
        {
            using var move = new RedArrowForward(input, VK.VK_W, VK.VK_S, new RunnerContext(), default, () => true);
            move.Update(true, move.Version);
        });
        Assert.Equal(new[] { "+VK_W", "-VK_W" }, input.Events);
    }

    /// <summary>仅对准模式既不发键也不接管移动。</summary>
    [Fact]
    public void AimOnlyDoesNotReadOrClaimMovement()
    {
        var input = new RecordingChannel { OnQueryForward = () => throw new InvalidOperationException() };
        using var move = new RedArrowForward(input, VK.VK_NONAME, VK.VK_NONAME, new RunnerContext(), default, () => true);
        Assert.False(move.CanMove);
        using var tracked = move.TrackCommands();
        Assert.Null(RedArrowForward.YieldToMovement());
        move.Update(true, 0);
        move.Update(false, 0);
        Assert.Empty(input.Events);
    }

    /// <summary>短暂停跨过取帧时丢弃旧图，即使已经连续三次空图也能重取。</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(3)]
    public async Task CompletedPauseWhileCapturingRequiresANewFrame(int failures)
    {
        var input = new RecordingChannel();
        var runner = new RunnerContext();
        using var move = new RedArrowForward(input, VK.VK_W, VK.VK_S, runner, default, () => true);
        move.Update(true, 0);
        using var stale = new Mat(1, 1, MatType.CV_8UC1);
        using var fresh = new Mat(1, 1, MatType.CV_8UC1);
        int attempts = 0;
        var result = await move.CaptureAsync(() =>
        {
            if (++attempts <= failures) return null;
            if (attempts == failures + 1)
            {
                runner.IsSuspend = true;
                runner.IsSuspend = false;
                return stale;
            }
            Assert.False(input.IsKeyDown(VK.VK_W));
            return fresh;
        });
        Assert.Same(fresh, result);
        Assert.True(stale.IsDisposed);
        Assert.Equal(failures + 2, attempts);
        move.Update(true, 0);
        Assert.True(input.IsKeyDown(VK.VK_W));
    }

    /// <summary>第四次取图恰逢暂停或失焦时，等待可取消，旧图不得算成截图失败。</summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvalidatedLastAttemptCanStillBeCancelled(bool pause)
    {
        var input = new RecordingChannel();
        var runner = new RunnerContext();
        var window = new GameWindow();
        using var cts = new CancellationTokenSource();
        using var move = new RedArrowForward(input, VK.VK_W, VK.VK_S, runner, cts.Token, () => RedArrowForward.WindowReady(window));
        using var stale = new Mat(1, 1, MatType.CV_8UC1);
        int attempts = 0;
        var invalidated = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = move.CaptureAsync(() =>
        {
            if (++attempts < 4) return null;
            runner.IsSuspend = pause;
            window.IsForeground = pause;
            invalidated.SetResult();
            return stale;
        });

        await invalidated.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(stale.IsDisposed);
        Assert.Equal(4, attempts);
        Assert.Empty(input.Events);
    }

    /// <summary>跨暂停的识别结果不能触发按键或转向。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PauseAfterCaptureOrDuringKeyLookupInvalidatesCommands(bool duringLookup)
    {
        var runner = new RunnerContext();
        var input = new RecordingChannel();
        using var move = new RedArrowForward(input, VK.VK_W, VK.VK_S, runner, default, () => true);
        // 取帧结束到发键前完成暂停和恢复。
        void PauseOnce()
        {
            runner.IsSuspend = true;
            runner.IsSuspend = false;
        }
        if (duringLookup) input.OnQueryForward = PauseOnce;
        else PauseOnce();
        move.Update(true, 0);
        Assert.False(move.CanUseFrame);
        Assert.Empty(input.Events);
    }

    /// <summary>前台 check 已返回、后台还在取图或持键时，红箭头不能抢按或提前松键。</summary>
    [Fact]
    public async Task QueuedCheckOwnsMovementThroughActualKeyUp()
    {
        var input = new RecordingChannel();
        using var cts = new CancellationTokenSource();
        using var move = new RedArrowForward(input, VK.VK_W, VK.VK_S, new RunnerContext(), cts.Token, () => true);
        using var tracked = move.TrackCommands(cts);
        var captured = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var pressed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var finish = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        move.Update(true, move.Version);
        using (RedArrowForward.YieldToMovement())
        {
            RedArrowForward.QueueMovement(async token =>
            {
                await captured.Task.WaitAsync(token);
                input.KeyDown(VK.VK_W);
                pressed.SetResult();
                try { await finish.Task.WaitAsync(token); }
                finally { input.KeyUp(VK.VK_W); }
            }, cts.Token);
        }
        int stale = move.Version;
        move.Update(true, stale);
        Assert.False(input.IsKeyDown(VK.VK_W));
        captured.SetResult();
        await pressed.Task.WaitAsync(TimeSpan.FromSeconds(2));
        move.Update(false, stale);
        Assert.True(input.IsKeyDown(VK.VK_W));
        finish.SetResult();
        await move.PendingMovement.WaitAsync(TimeSpan.FromSeconds(2));
        move.Update(true, stale);
        Assert.False(input.IsKeyDown(VK.VK_W));
        move.Update(true, move.Version);
        Assert.True(input.IsKeyDown(VK.VK_W));
    }

    /// <summary>脚本先持键、后执行 check 时，只归还附属移动自己按下的方向。</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CheckPreservesPreviouslyHeldDirections(bool forward, bool left)
    {
        using var action = new CancellationTokenSource();
        var input = new RecordingChannel();
        using var move = new RedArrowForward(input, VK.VK_W, VK.VK_S, new RunnerContext(), action.Token, () => true)
            { ResolveKey = RecordingChannel.Resolve };
        using var tracked = move.TrackCommands(action);
        if (forward) input.KeyDown(VK.VK_W);
        if (left) input.KeyDown(VK.VK_A);
        input.Events.Clear();
        input.Deliver = key => { if (key.StartsWith('+')) action.Cancel(); };
        RedArrowForward.QueueMovement(token =>
            MoveForwardTask.HoldAsync(input, token, GIActions.MoveForward, GIActions.MoveLeft), action.Token);
        await move.PendingMovement.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(forward, input.IsKeyDown(VK.VK_W));
        Assert.Equal(left, input.IsKeyDown(VK.VK_A));
        Assert.Equal(forward && left ? Array.Empty<string>() :
            forward ? new[] { "+VK_A", "-VK_A" } : new[] { "+VK_W", "-VK_W" }, input.Events);
        if (forward) input.KeyUp(VK.VK_W);
        if (left) input.KeyUp(VK.VK_A);
    }

    /// <summary>旋转寻敌的前台连点与后台移动独立，必须沿用前台首图的暂停代次。</summary>
    [Theory]
    [InlineData("held", 0)]
    [InlineData("capture", 0)]
    [InlineData("between", 1)]
    [InlineData("cancel", 1)]
    [InlineData("normal", 2)]
    public void ForwardTapsRespectExistingHoldAndOriginalFrame(string scenario, int taps)
    {
        using var action = new CancellationTokenSource();
        var runner = new RunnerContext();
        var input = new RecordingChannel();
        using var move = new RedArrowForward(input, VK.VK_W, VK.VK_S, runner, action.Token, () => true)
            { ResolveKey = RecordingChannel.Resolve };
        using var tracked = move.TrackCommands(action);
        Assert.Same(move, RedArrowForward.CurrentAction);
        if (scenario == "held") input.KeyDown(VK.VK_W);
        input.Events.Clear();
        int pause = move.PauseVersion;
        void PauseOnce()
        {
            runner.IsSuspend = true;
            runner.IsSuspend = false;
        }
        if (scenario == "capture") PauseOnce();
        input.Deliver = key =>
        {
            if (key != "+VK_W") return;
            if (scenario == "between") PauseOnce();
            if (scenario == "cancel") action.Cancel();
        };
        move.TapForwardTwice(pause);
        Assert.Equal(Enumerable.Repeat(new[] { "+VK_W", "-VK_W" }, taps).SelectMany(pair => pair), input.Events);
        Assert.Equal(scenario == "held", input.IsKeyDown(VK.VK_W));
        if (scenario == "held") input.KeyUp(VK.VK_W);
    }

    /// <summary>查键期间完成暂停及恢复时，不能在旧的检查结果上发键。</summary>
    [Fact]
    public async Task PauseDuringCheckKeyLookupDiscardsBothDirections()
    {
        var runner = new RunnerContext();
        var input = new RecordingChannel { OnQueryForward = () => { runner.IsSuspend = true; runner.IsSuspend = false; } };
        using var move = new RedArrowForward(input, VK.VK_W, VK.VK_S, runner, default, () => true)
            { ResolveKey = RecordingChannel.Resolve };
        using var tracked = move.TrackCommands();
        RedArrowForward.QueueMovement(token =>
            MoveForwardTask.HoldAsync(input, token, GIActions.MoveForward, GIActions.MoveLeft), default);
        await move.PendingMovement.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Empty(input.Events);
    }

    /// <summary>取消时同时归还主方向和侧向，尚未启动的第二次检查不能补按。</summary>
    [Fact]
    public async Task CancellingQueuedCheckReleasesBothDirectionsAndSkipsPendingCheck()
    {
        using var cts = new CancellationTokenSource();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var input = new RecordingChannel { Deliver = key => { if (key == "+VK_A") held.TrySetResult(); } };
        using var move = new RedArrowForward(input, VK.VK_W, VK.VK_S, new RunnerContext(), cts.Token, () => true)
            { ResolveKey = RecordingChannel.Resolve };
        using var tracked = move.TrackCommands(cts);
        RedArrowForward.QueueMovement(token => MoveForwardTask.HoldAsync(input, token, GIActions.MoveForward, GIActions.MoveLeft), cts.Token);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(2));
        bool late = false;
        RedArrowForward.QueueMovement(_ => { late = true; return Task.CompletedTask; }, cts.Token);
        cts.Cancel();
        await move.PendingMovement.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(late);
        Assert.Equal(new[] { "+VK_W", "+VK_A", "-VK_W", "-VK_A" }, input.Events);
    }

    /// <summary>取图后或主键已按下时暂停再恢复、失焦，不能再发下一键。</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task InvalidatedCheckCannotSendLateDirection(bool afterPrimary, bool pause)
    {
        var runner = new RunnerContext();
        var window = new GameWindow();
        var input = new RecordingChannel();
        using var action = new CancellationTokenSource();
        using var move = new RedArrowForward(input, VK.VK_W, VK.VK_S, runner, action.Token, () => RedArrowForward.WindowReady(window))
            { ResolveKey = RecordingChannel.Resolve };
        using var tracked = move.TrackCommands(action);
        void Invalidate()
        {
            if (pause)
            {
                runner.IsSuspend = true;
                runner.IsSuspend = false;
            }
            else window.IsForeground = false;
        }

        input.Deliver = key => { if (afterPrimary && key == "+VK_W") Invalidate(); };
        RedArrowForward.QueueMovement(token =>
        {
            if (!afterPrimary) Invalidate();
            return MoveForwardTask.HoldAsync(input, token, GIActions.MoveForward, GIActions.MoveLeft);
        }, action.Token);
        await move.PendingMovement.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.Equal(afterPrimary ? new[] { "+VK_W", "-VK_W" } : Array.Empty<string>(), input.Events);
    }

    /// <summary>两键都已按下后再暂停、恢复或失焦，也要提前归还，不能等满一秒。</summary>
    [Theory]
    [InlineData("pause")]
    [InlineData("resume")]
    [InlineData("focus")]
    public async Task CheckReleasesHeldDirectionsWhenInputBecomesInvalid(string scenario)
    {
        using var action = new CancellationTokenSource();
        var runner = new RunnerContext();
        var window = new GameWindow();
        var held = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var input = new RecordingChannel { Deliver = key => { if (key == "+VK_A") held.TrySetResult(); } };
        using var move = new RedArrowForward(input, VK.VK_W, VK.VK_S, runner, action.Token, () => RedArrowForward.WindowReady(window))
            { ResolveKey = RecordingChannel.Resolve };
        using var tracked = move.TrackCommands(action);
        RedArrowForward.QueueMovement(token =>
            MoveForwardTask.HoldAsync(input, token, GIActions.MoveForward, GIActions.MoveLeft), action.Token);
        await held.Task.WaitAsync(TimeSpan.FromSeconds(2));
        if (scenario == "focus") window.IsForeground = false;
        else
        {
            runner.IsSuspend = true;
            if (scenario == "resume") runner.IsSuspend = false;
        }

        await move.PendingMovement.WaitAsync(TimeSpan.FromMilliseconds(750));
        Assert.Equal(new[] { "+VK_W", "+VK_A", "-VK_W", "-VK_A" }, input.Events);
        Assert.False(input.IsKeyDown(VK.VK_W));
        Assert.False(input.IsKeyDown(VK.VK_A));
    }

    /// <summary>脚本先按或后按前进键时，附属移动都不能在接管后补按或提前松键。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScriptTakesOverBeforeOrAfterCheckPresses(bool holding)
    {
        using var action = new CancellationTokenSource();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var input = new RecordingChannel { Deliver = key => { if (key == "+VK_A") reached.TrySetResult(); } };
        using var move = new RedArrowForward(input, VK.VK_W, VK.VK_S, new RunnerContext(), action.Token, () => true)
            { ResolveKey = RecordingChannel.Resolve };
        using var tracked = move.TrackCommands(action);
        RedArrowForward.QueueMovement(async token =>
        {
            if (!holding)
            {
                reached.SetResult();
                await resume.Task; // 模拟取消后才返回的截图
            }
            await MoveForwardTask.HoldAsync(input, token, GIActions.MoveForward, GIActions.MoveLeft);
        }, action.Token);

        await reached.Task.WaitAsync(TimeSpan.FromSeconds(2));
        using (RedArrowForward.YieldToMovement(VK.VK_W))
            input.KeyDown(VK.VK_W);
        resume.SetResult();
        await move.PendingMovement.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.True(input.IsKeyDown(VK.VK_W));
        Assert.False(input.IsKeyDown(VK.VK_A));
        Assert.Equal(holding ? new[] { "+VK_W", "+VK_A", "-VK_W", "-VK_A", "+VK_W" } : new[] { "+VK_W" }, input.Events);
        input.KeyUp(VK.VK_W);
    }

    /// <summary>复苏或恢复传送接管后，两种模式都不再发送转向、下压或前进。</summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RecoveryStopsAimAndForwardWithoutCancellingFight(bool advance)
    {
        using var fight = new CancellationTokenSource();
        using var action = CancellationTokenSource.CreateLinkedTokenSource(fight.Token);
        var input = new RecordingChannel();
        using var move = new RedArrowForward(input, advance ? VK.VK_W : VK.VK_NONAME, VK.VK_S,
            new RunnerContext(), action.Token, () => true);
        using var tracked = move.TrackCommands(action);
        move.Update(true, 0);
        Assert.True(move.TryRotate(1, 2));
        RedArrowForward.StopForRecovery();
        RedArrowForward.StopForRecovery();
        Assert.True(move.Recovering);
        Assert.True(move.SuppressViewReset);
        RedArrowForward.FinishSwimRecovery();
        Assert.False(move.SuppressViewReset);
        Assert.True(move.Recovering);
        Assert.True(action.IsCancellationRequested);
        Assert.False(fight.IsCancellationRequested);
        Assert.False(move.TryRotate(0, 1));
        Assert.False(move.TryRotate(10, 2));
        move.Update(true, move.Version);
        Assert.Equal(advance ? new[] { "+VK_W", "1,2", "-VK_W" } : new[] { "1,2" }, input.Events);
        // 同一动作之后再进入传送时，不能在地图界面回正。
        RedArrowForward.StopForRecovery();
        Assert.True(move.SuppressViewReset);
    }

    private sealed class GameWindow : IGameWindow
    {
        public nint Handle => 1;
        public int ProcessId => 1;
        public GameViewport Viewport => default;
        public bool IsAlive { get; set; } = true;
        public bool IsForeground { get; set; } = true;
        public bool IsMinimized { get; set; }
        public bool RequiresForeground { get; set; } = true;
        public event EventHandler? ViewportChanged { add { } remove { } }
        public void Activate() => throw new NotSupportedException();
        public void Dispose() { }
    }

    internal sealed class RecordingChannel : InputChannelBase
    {
        internal readonly List<string> Events = [];
        internal bool FailDown;
        internal Action<string>? Deliver;
        internal Action? OnQueryForward;

        // 不读取实际键位配置，用固定的内存键模拟方向键交接。
        internal static KeyId Resolve(GIActions action) => action switch
        {
            GIActions.MoveForward => KeyId.W,
            GIActions.MoveLeft => KeyId.A,
            _ => throw new NotSupportedException()
        };

        public override IInputChannel SimulateAction(GIActions action, KeyType type = KeyType.KeyPress)
        {
            var key = Resolve(action).ToVK();
            if (type == KeyType.KeyDown) KeyDown(key);
            else if (type == KeyType.KeyUp) KeyUp(key);
            else if (type == KeyType.KeyPress) KeyPress(key);
            else throw new NotSupportedException();
            return this;
        }

        public override bool IsKeyDown(VK key)
        {
            if (key == VK.VK_W) OnQueryForward?.Invoke();
            return base.IsKeyDown(key);
        }

        protected override void OnKeyDown(VK key)
        {
            Events.Add("+" + key);
            Deliver?.Invoke("+" + key);
            if (FailDown) throw new InvalidOperationException();
        }

        protected override void OnKeyUp(VK key)
        {
            Events.Add("-" + key);
            Deliver?.Invoke("-" + key);
        }

        protected override void OnMouseClick(InputMouseButton button)
        {
            if (button != InputMouseButton.Middle) throw new NotSupportedException();
            Deliver?.Invoke("middle");
            Events.Add("middle");
        }

        protected override void OnMouseButton(InputMouseButton button, bool down) => throw new NotSupportedException();
        protected override void OnMoveBy(int dx, int dy) => Events.Add($"{dx},{dy}");
        protected override void OnMoveTo(double absX, double absY) => throw new NotSupportedException();
        protected override void OnScroll(int clicks) => throw new NotSupportedException();
    }
}
