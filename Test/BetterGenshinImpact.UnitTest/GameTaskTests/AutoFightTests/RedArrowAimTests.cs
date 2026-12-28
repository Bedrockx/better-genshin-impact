using BetterGenshinImpact.Core.Input;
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
        if (expected != "aimAndMove")
            Assert.Null(RedArrowForward.Create(action.RedArrowAim, null, CancellationToken.None));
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
        using var frame = await AutoFightJsonTask.CaptureRedArrowAsync(() =>
        {
            if (++attempts == 1) return null;
            Assert.False(input.IsKeyDown(VK.VK_W));
            return new Mat(1, 1, MatType.CV_8UC1);
        }, runner, cts.Token, move);
        Assert.Equal(2, attempts);
        move.Update(true, move.Version);
        runner.IsSuspend = true;
        var pending = AutoFightJsonTask.CaptureRedArrowAsync(() => throw new InvalidOperationException(),
            runner, cts.Token, move);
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
        var pending = AutoFightJsonTask.CaptureRedArrowAsync(() =>
        {
            ready = false;
            return stale;
        }, runner, cts.Token, move);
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

    private sealed class RecordingChannel : InputChannelBase
    {
        internal readonly List<string> Events = [];
        internal bool FailDown;
        internal Action<string>? Deliver;
        internal Action? OnQueryForward;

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

        protected override void OnMouseButton(InputMouseButton button, bool down) => throw new NotSupportedException();
        protected override void OnMoveBy(int dx, int dy) => throw new NotSupportedException();
        protected override void OnMoveTo(double absX, double absY) => throw new NotSupportedException();
        protected override void OnScroll(int clicks) => throw new NotSupportedException();
    }
}
