#define DEBUG
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using VK = Vanara.PInvoke.User32.VK;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Suspend;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.GameTask.Runtime;
using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.Mvvm.Messaging.Messages;
using Mat = OpenCvSharp.Mat;
using Rect = OpenCvSharp.Rect;
using Point2f = OpenCvSharp.Point2f;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using System.Text.Json;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

public class WaypointTransitionTests
{
    private static WaypointTransition Sample(FakeTimeProvider clock, bool enabled, Func<bool, bool> check,
        RunnerContext? runner = null)
    {
        runner ??= new RunnerContext();
        return new WaypointTransition(enabled, (clock.GetTimestamp(), runner.SuspendVersion), "路线", 0, 1, runner,
            clock, check, (ms, ct) =>
            {
                check(false);
                return Task.Delay(TimeSpan.FromMilliseconds(ms), clock, ct);
            });
    }

    [Fact]
    public void OptionDefaultsOffAndRoundTrips()
    {
        var config = JsonSerializer.Deserialize<PathingPartyConfig>("{}")!;
        Assert.False(config.OptimizeWaypointSwitch);
        Assert.Equal(0, config.KeepForwardAngle);
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var old = JsonSerializer.Deserialize<PathingPartyConfig>("""{"keepForwardOnWaypointSwitch":true}""", options)!;
        Assert.Equal(0, old.KeepForwardAngle);
        config.KeepForwardAngle = 30;
        var json = JsonSerializer.Serialize(config, options);
        Assert.Contains("\"keepForwardAngle\":30", json);
        Assert.DoesNotContain("keepForwardOnWaypointSwitch", json);
        var keepOnly = JsonSerializer.Deserialize<PathingPartyConfig>(json, options)!;
        Assert.Equal(30, keepOnly.KeepForwardAngle);
        Assert.False(keepOnly.OptimizeWaypointSwitch);
        config.OptimizeWaypointSwitch = true;
        var saved = JsonSerializer.Serialize(config);
        Assert.True(JsonSerializer.Deserialize<PathingPartyConfig>(saved)!.OptimizeWaypointSwitch);
        Assert.False(new PathingPartyConfig().OptimizeWaypointSwitch);
    }

    [Theory]
    [InlineData("path", null, true)]
    [InlineData("path", "", true)]
    [InlineData("path", "fight", false)]
    [InlineData("path", "up_down_grab_leaf", false)]
    [InlineData("target", null, false)]
    [InlineData("orientation", null, false)]
    [InlineData("teleport", null, false)]
    public void BothEndsMustBeOrdinary(string type, string? action, bool eligible)
    {
        var point = new Waypoint { Type = type, Action = action };
        var other = new Waypoint();
        Assert.Equal(eligible, WaypointTransition.Create(true, false, (1, 0), "", 0, 1, other, point) != null);
        Assert.Equal(eligible, WaypointTransition.Create(true, false, (1, 0), "", 0, 1, point, other) != null);
    }

    [Fact]
    public void SkipsSegmentStartRetryAndMissingRelease()
    {
        var point = new Waypoint();
        Assert.Null(WaypointTransition.Create(true, false, (1, 0), "", 0, 0, null, point));
        Assert.Null(WaypointTransition.Create(true, true, (1, 0), "", 0, 1, point, point));
        Assert.Null(WaypointTransition.Create(true, false, default, "", 0, 1, point, point));
    }

    [Theory]
    [InlineData(false, "None", 100, 15, 0)]
    [InlineData(false, "Switch", 100, 15, 0)]
    [InlineData(false, "Resend", 100, 15, 0)]
    [InlineData(true, "None", 0, 15, 0)]
    [InlineData(true, "Switch", 0, 15, 85)]
    [InlineData(true, "Switch", 0, 100, 0)]
    [InlineData(true, "Switch", 0, 130, 0)]
    [InlineData(true, "Resend", 60, 15, 25)]
    [InlineData(true, "Resend", 60, 48, 0)]
    public async Task WaitAccountsForWorkAndLogsBothGroups(bool enabled, string input, int before, int work, int remaining)
    {
        var clock = new FakeTimeProvider();
        var checks = 0;
        var sample = Sample(clock, enabled, _ => { checks++; return false; });
        // 切人内部复查不计入成功后的等待窗口。
        clock.Advance(TimeSpan.FromMilliseconds(250));
        var prepare = sample.AfterCheckAsync(true, Enum.Parse<AvatarSwitchInput>(input), default);
        await Advance(clock, prepare, before);
        var capture = clock.GetTimestamp();
        clock.Advance(TimeSpan.FromMilliseconds(work));
        sample.RecordPosition(capture, capture, clock.GetTimestamp(), clock.GetTimestamp(), false);
        var finish = sample.FinishPositionAsync(false, default);
        await Advance(clock, finish, remaining);
        Assert.False(await finish);
        Assert.True(checks > 0);
        sample.StartRotation();
        clock.Advance(TimeSpan.FromMilliseconds(50));
        sample.EndRotation();
        clock.Advance(TimeSpan.FromMilliseconds(2));
        var logger = new SampleLogger();
        sample.Log(logger, "2", 90);
        // 已经恢复前进后再发生的异常不属于本次切换。
        sample.LogAborted(logger, new InvalidOperationException());
        Assert.Equal(LogLevel.Debug, logger.Level);
        Assert.Contains($"开关={enabled}", logger.Message);
        Assert.Contains("点=1->2", logger.Message);
        Assert.Contains($"前等Ms={before}.000", logger.Message);
        Assert.Contains($"补等Ms={remaining}.000", logger.Message);
        Assert.Contains($"定位Ms={work}.000", logger.Message);
        Assert.Contains("转向Ms=50.000 恢复前进Ms=2.000", logger.Message);
        Assert.Contains($"松按间隔Ms={302 + before + work + remaining}.000", logger.Message);
    }

    [Fact]
    public async Task InvalidFrameDuringSwitchWaitIsReplacedOnlyOnce()
    {
        var clock = new FakeTimeProvider();
        var sample = Sample(clock, true, _ => false);
        await sample.AfterCheckAsync(true, AvatarSwitchInput.Switch, default);
        var first = sample.FinishPositionAsync(true, default);
        await Advance(clock, first, 100);
        Assert.True(await first);
        Assert.False(await sample.FinishPositionAsync(true, default));
    }

    [Fact]
    public async Task InterruptedPositionIsDiscardedWithoutAnotherWait()
    {
        var clock = new FakeTimeProvider();
        var checks = 0;
        var sample = Sample(clock, true, _ => ++checks == 1);
        await sample.AfterCheckAsync(true, AvatarSwitchInput.None, default);
        Assert.True(await sample.FinishPositionAsync(false, default));
        Assert.False(sample.CanSendInput(default));
        await sample.BeginAttemptAsync(default);
        Assert.False(await sample.FinishPositionAsync(false, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ShortPauseWithinWaitIsExcludedFromBothGroups(bool enabled)
    {
        var clock = new FakeTimeProvider();
        var runner = new RunnerContext();
        var sample = Sample(clock, enabled, _ => false, runner);
        await sample.BeginAttemptAsync(default);
        var before = sample.AfterCheckAsync(true, AvatarSwitchInput.Switch, default);
        var wait = enabled ? sample.FinishPositionAsync(false, default) : before;
        clock.Advance(TimeSpan.FromMilliseconds(20));
        runner.IsSuspend = true;
        runner.IsSuspend = false;
        clock.Advance(TimeSpan.FromMilliseconds(80));
        await wait.WaitAsync(TimeSpan.FromSeconds(2));
        Assert.False(runner.IsSuspend);
        Assert.Equal(enabled, sample.IsStale(default));
        Assert.Equal(!enabled, sample.CanSendInput(default));
        if (enabled) await sample.BeginAttemptAsync(default);
        Assert.True(sample.CanSendInput(default));
        var logger = new SampleLogger();
        sample.StartRotation();
        sample.EndRotation();
        sample.Log(logger, "1", 45);
        Assert.Contains("暂停或失焦=True", logger.Message);
        Assert.Contains("起始暂停版本=0 结束暂停版本=2", logger.Message);
    }

    [Fact]
    public async Task ShortPauseInvalidatesDecisionsUntilNextAttempt()
    {
        var runner = new RunnerContext();
        var sample = Sample(new FakeTimeProvider(), true, _ => false, runner);
        await sample.BeginAttemptAsync(default);
        runner.IsSuspend = false;
        Assert.True(sample.CanSendInput(default));
        runner.IsSuspend = true;
        Assert.False(sample.CanSendInput(default));
        runner.IsSuspend = false;
        Assert.False(sample.CanSendInput(default));
        await sample.BeginAttemptAsync(default);
        Assert.True(sample.CanSendInput(default));
        runner.IsSuspend = true;
        runner.IsSuspend = false;
        Assert.False(sample.CanSendInput(default));
        Assert.Throws<OperationCanceledException>(() => sample.CanSendInput(new CancellationToken(true)));
    }

    [Fact]
    public async Task PauseInsideLastInputCheckInvalidatesTheFrame()
    {
        var runner = new RunnerContext();
        var sample = Sample(new FakeTimeProvider(), true, restore =>
        {
            if (restore) return false;
            runner.IsSuspend = true;
            runner.IsSuspend = false;
            return false;
        }, runner);
        await sample.BeginAttemptAsync(default);
        Assert.False(sample.CanSendInput(default));
    }

    [Fact]
    public async Task FailedSwitchDoesNotAcquireSuccessfulSwitchWait()
    {
        var clock = new FakeTimeProvider();
        var sample = Sample(clock, true, _ => false);
        Assert.True(sample.AfterCheckAsync(false, AvatarSwitchInput.Switch, default).IsCompletedSuccessfully);
        Assert.False(sample.SharedWait);
        Assert.False(await sample.FinishPositionAsync(false, default));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingWalkingSlotAddsNoDelay(bool enabled)
    {
        var clock = new FakeTimeProvider();
        var start = clock.GetTimestamp();
        var sample = Sample(clock, enabled, _ => false);
        sample.RecordPosition(start, start, start, start, false);
        Assert.False(await sample.FinishPositionAsync(false, default));
        sample.StartRotation();
        sample.EndRotation();
        var logger = new SampleLogger();
        sample.Log(logger, "", 0);
        Assert.Contains("结果=未配置", logger.Message);
        Assert.Contains("松按间隔Ms=0.000", logger.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CancelledCheckHasNoSuccessfulSample(bool enabled)
    {
        var clock = new FakeTimeProvider();
        using var cts = new CancellationTokenSource();
        var sample = Sample(clock, enabled, _ => false);
        var wait = sample.AfterCheckAsync(true, AvatarSwitchInput.Resend, cts.Token);
        cts.Cancel();
        var error = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
        var logger = new SampleLogger();
        sample.LogAborted(logger, error);
        Assert.Contains("[路段切换中止]", logger.Message);
        Assert.DoesNotContain("松按间隔Ms=", logger.Message);
    }

    [Fact]
    public async Task CancellationStopsRemainder()
    {
        var clock = new FakeTimeProvider();
        using var cts = new CancellationTokenSource();
        var sample = Sample(clock, true, _ => false);
        await sample.AfterCheckAsync(true, AvatarSwitchInput.Switch, cts.Token);
        var finish = sample.FinishPositionAsync(false, cts.Token);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => finish);
    }

    [Fact]
    public async Task LostFocusRequiresNewDecisionAfterRecovery()
    {
        var clock = new FakeTimeProvider();
        var window = new TestWindow();
        var sample = Sample(clock, true, _ => WaypointTransition.CheckWindow(window, true, false));
        await sample.BeginAttemptAsync(default);
        Assert.True(sample.CanSendInput(default));
        // 同进程的另一个窗口也不满足绑定窗口的前台条件。
        window.IsForeground = false;
        Assert.False(sample.CanSendInput(default));
        var retry = sample.BeginAttemptAsync(default);
        Assert.False(retry.IsCompleted);
        window.IsForeground = true;
        Assert.False(sample.CanSendInput(default));
        await Advance(clock, retry, 1000);
        Assert.True(sample.CanSendInput(default));
        Assert.Equal(0, window.Activations);
    }

    [Fact]
    public void MissingBindingOrDeadWindowStopsInput()
    {
        var window = new TestWindow();
        Assert.Throws<NormalEndException>(() => WaypointTransition.CheckWindow(window, false, false));
        Assert.Throws<NormalEndException>(() => WaypointTransition.CheckWindow(null, false, false));
        window.IsAlive = false;
        Assert.Throws<NormalEndException>(() => WaypointTransition.CheckWindow(window, true, true));
        Assert.Equal(0, window.Activations);
    }

    [Fact]
    public void WebWindowOnlyRequiresRestoringFromMinimized()
    {
        var window = new TestWindow { RequiresForeground = false, IsForeground = false };
        Assert.False(WaypointTransition.CheckWindow(window, true, true));
        Assert.Equal(0, window.Activations);
        window.IsMinimized = true;
        Assert.True(WaypointTransition.CheckWindow(window, true, false));
        Assert.Equal(0, window.Activations);
        Assert.True(WaypointTransition.CheckWindow(window, true, true));
        Assert.Equal(1, window.Activations);
        Assert.False(WaypointTransition.CheckWindow(window, true, false));
    }

    [Fact]
    public async Task CancelWhileWindowRemainsUnavailable()
    {
        var clock = new FakeTimeProvider();
        using var cts = new CancellationTokenSource();
        var sample = Sample(clock, true, _ => true);
        Assert.False(sample.CanSendInput(cts.Token));
        var wait = sample.BeginAttemptAsync(cts.Token);
        Assert.False(wait.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.False(sample.CanSendInput(default));
    }

    [Fact]
    public async Task CancelWhilePausedResumesCallbacksWithoutWaitingForHotkey()
    {
        var clock = new FakeTimeProvider();
        var runner = new RunnerContext { IsSuspend = true };
        var callback = new TestSuspendable();
        runner.SuspendableDictionary.Add("PathExecutor", callback);
        using var cts = new CancellationTokenSource();
        var check = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // 没有绑定可用窗口，不调用系统输入。
        var sample = Sample(clock, true, _ => { check.TrySetResult(); return true; }, runner);
        var wait = sample.WaitForResumeAsync(cts.Token);
        Assert.True(callback.IsSuspended);
        clock.Advance(TimeSpan.FromMilliseconds(300));
        await check.Task.WaitAsync(TimeSpan.FromSeconds(2));
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.True(runner.IsSuspend);
        Assert.False(callback.IsSuspended);
        Assert.False(sample.CanSendInput(default));
        runner.IsSuspend = false;
        var next = Sample(clock, true, _ => false, runner);
        await next.BeginAttemptAsync(default);
        Assert.True(next.CanSendInput(default));
    }

    [Fact]
    public async Task DisabledUsesOriginalDelayWithoutNewInputGate()
    {
        var clock = new FakeTimeProvider();
        var runner = new RunnerContext();
        var sample = new WaypointTransition(false, (clock.GetTimestamp(), 0), "", 0, 1, runner, clock,
            _ => throw new InvalidOperationException(), (ms, ct) => Task.Delay(TimeSpan.FromMilliseconds(ms), clock, ct));
        await sample.BeginAttemptAsync(default);
        await Advance(clock, sample.AfterCheckAsync(true, AvatarSwitchInput.None, default), 100);
        Assert.False(await sample.FinishPositionAsync(false, default));
        Assert.True(sample.CanSendInput(default));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task OnlyAcceptedFrameChangesReferenceAndPublishesPosition(bool far, bool pause)
    {
        var clock = new FakeTimeProvider();
        var runner = new RunnerContext();
        var sample = Sample(clock, true, _ => false, runner);
        var navigation = new NavigationInstance();
        var previous = new Point2f(100, 200);
        var normal = new Point2f(102, 203);
        navigation.SetPrevPosition(previous.X, previous.Y);
        var map = new TestMap { Point = far ? new Point2f(900, 950) : normal };
        var positions = new List<Point2f>();
        var messenger = WeakReferenceMessenger.Default;
        messenger.Register<PropertyChangedMessage<object>>(positions, (r, message) =>
        {
            if (ReferenceEquals(message.Sender, typeof(Navigation)) && message.PropertyName == "SendCurrentPosition")
                ((List<Point2f>)r).Add((Point2f)message.NewValue);
        });

        try
        {
            await sample.BeginAttemptAsync(default);
            await sample.AfterCheckAsync(true, AvatarSwitchInput.Switch, default);
            var capturedAt = DateTime.UnixEpoch.AddSeconds(1);
            var first = navigation.MatchPosition(null!, map, capturedAt);
            Assert.Equal(previous, map.Centers.Single());
            Assert.Empty(positions);
            if (pause)
            {
                runner.IsSuspend = true;
                runner.IsSuspend = false;
            }

            var abnormal = Navigation.GetDistance(new Waypoint { X = normal.X, Y = normal.Y }, first.Point) > 500;
            var finish = sample.FinishPositionAsync(abnormal, default);
            await Advance(clock, finish, 100);
            Assert.Equal(far || pause, await finish);
            var accepted = first;
            if (await finish)
            {
                Assert.Empty(positions);
                if (sample.IsStale(default))
                {
                    await sample.BeginAttemptAsync(default);
                    await sample.AfterCheckAsync(true, AvatarSwitchInput.None, default);
                }
                map.Point = normal;
                accepted = navigation.MatchPosition(null!, map, capturedAt.AddMilliseconds(101));
                Assert.Equal(previous, map.Centers[1]);
                Assert.False(await sample.FinishPositionAsync(false, default));
            }

            navigation.AcceptPosition(accepted);
            // 同一帧重复来到或更旧帧晚到，都不得覆盖。
            navigation.AcceptPosition(first);
            navigation.MatchPosition(null!, map, capturedAt.AddSeconds(1));
            Assert.Equal(normal, map.Centers.Last());
            Assert.Equal(normal, Assert.Single(positions));
            Assert.Equal(far || pause ? 3 : 2, map.Centers.Count);
        }
        finally
        {
            messenger.UnregisterAll(positions);
        }
    }

    private sealed class TestMap : ISceneMap
    {
        public Point2f Point { get; set; }
        public List<Point2f> Centers { get; } = [];
        public Point2f GetMiniMapPosition(Mat mat, float prevX, float prevY)
        {
            Centers.Add(new Point2f(prevX, prevY));
            return Point;
        }

        public void WarmUp() => throw new NotSupportedException();
        public Point2f GetBigMapPosition(Mat mat) => throw new NotSupportedException();
        public Point2f GetBigMapPosition(Mat mat, Point2f center) => throw new NotSupportedException();
        public Rect GetBigMapRect(Mat mat) => throw new NotSupportedException();
        public Point2f GetMiniMapPosition(Mat mat) => throw new NotSupportedException();
        public Point2f? ConvertImageCoordinatesToGenshinMapCoordinates(Point2f point) => throw new NotSupportedException();
        public Rect? ConvertImageCoordinatesToGenshinMapCoordinates(Rect rect) => throw new NotSupportedException();
        public Point2f ConvertGenshinMapCoordinatesToImageCoordinates(Point2f? point) => throw new NotSupportedException();
        public Rect ConvertGenshinMapCoordinatesToImageCoordinates(Rect? rect) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData("path", "", "dash", "run", "path", "", true)]
    [InlineData("path", null, "run", "run", "target", "fight", true)]
    [InlineData("path", "", "dash", "dash", "path", "fight", true)]
    [InlineData("path", "", "run", "dash", "target", "", true)]
    [InlineData("target", "", "dash", "run", "path", "", false)]
    [InlineData("path", "fight", "run", "run", "path", "", false)]
    [InlineData("path", "", "run", "walk", "path", "", false)]
    [InlineData("path", "", "walk", "run", "path", "", false)]
    [InlineData("path", "", "jump", "dash", "path", "", false)]
    [InlineData("path", "", "run", "fly", "path", "", false)]
    [InlineData("path", "", "dash", "dash", "teleport", "", false)]
    [InlineData("path", "", "run", "run", "orientation", "", false)]
    [InlineData("path", "", "run", "run", "path", "up_down_grab_leaf", false)]
    public void KeepDependsOnCurrentPointAndItsTwoMovementLegs(string type, string? action, string incoming,
        string outgoing, string endType, string endAction, bool expected)
    {
        var current = new Waypoint { Type = type, Action = action, MoveMode = incoming };
        var next = new Waypoint { Type = endType, Action = endAction, MoveMode = outgoing };
        Assert.Equal(expected, WaypointTransition.CanKeepForwardAt(current, next));
        var transition = WaypointTransition.Create(false, false, (1, 0), "", 0, 1, current, next, 30);
        Assert.Equal(expected, transition?.KeepRequested == true);
        Assert.Null(WaypointTransition.Create(true, true, (1, 0), "", 0, 1, current, next, 30));
    }

    [Fact]
    public void OnlyFourthPointConnectsTwoDashes()
    {
        var points = new[] { "dash", "walk", "dash", "dash", "walk", "dash", "walk", "dash", "walk", "dash", "walk" }
            .Select(mode => new Waypoint { MoveMode = mode }).ToArray();
        var kept = Enumerable.Range(0, points.Length - 1)
            .Where(i => WaypointTransition.CanKeepForwardAt(points[i], points[i + 1])).Select(i => i + 2);
        Assert.Equal(new[] { 4 }, kept);
        // 改第 6 点不影响第 4 点。下一终点有到点动作也一样。
        points[4].MoveMode = "run";
        points[3].Type = "target";
        points[3].Action = "fight";
        Assert.True(WaypointTransition.CanKeepForwardAt(points[2], points[3]));
        Assert.False(WaypointTransition.CanKeepForwardAt(points[3], points[4]));
    }

    private static WaypointTransition Running(FakeTimeProvider clock, RunnerContext runner, bool optimize = true,
        bool keep = true, Func<bool, bool>? unavailable = null, int threshold = 45, double? routeAngle = 0)
        => new(optimize, (clock.GetTimestamp(), runner.SuspendVersion), "路线", 0, 4, runner, clock,
            unavailable ?? (_ => false), (ms, token) => Task.Delay(TimeSpan.FromMilliseconds(ms), clock, token),
            keep ? threshold : 0, true, true, "dash", "dash", routeAngle);

    [Theory]
    [InlineData(false, false, 100)]
    [InlineData(true, false, 0)]
    [InlineData(true, true, 0)]
    [InlineData(false, true, 100)]
    public async Task IndependentOptionsUseCommonArrivalTimesWithoutFakingKeyEvents(bool optimize, bool keep, int wait)
    {
        var clock = new FakeTimeProvider();
        var runner = new RunnerContext();
        var transition = Running(clock, runner, optimize, keep);
        var input = RecordingInput.Pressed(VK.VK_W);
        if (!transition.TryKeepForward(true, input, VK.VK_W, default))
        {
            input.KeyUp(VK.VK_W);
            transition.MarkReleased();
        }
        clock.Advance(TimeSpan.FromMilliseconds(15));
        transition.StartCheck();
        await transition.BeginAttemptAsync(default);
        await Advance(clock, transition.AfterCheckAsync(true, AvatarSwitchInput.None, default), wait);
        Assert.False(await transition.FinishPositionAsync(false, default));
        transition.StartRotation();
        clock.Advance(TimeSpan.FromMilliseconds(45));
        transition.EndRotation();
        if (keep) Assert.True(transition.ResumeForward(input, VK.VK_W, default));
        else input.KeyDown(VK.VK_W);
        Assert.Equal(keep ? Array.Empty<string>() : new[] { "Up VK_W", "Down VK_W" }, input.Events);
        var logger = new SampleLogger();
        transition.Log(logger, "1", 90);
        Assert.Contains($"保持W={keep}", logger.Message);
        Assert.Contains("交接点=4 进入=dash 离开=dash", logger.Message);
        Assert.Contains($"到达至续行Ms={wait + 60}.000", logger.Message);
        if (keep) Assert.DoesNotContain("松按间隔Ms=0.000", logger.Message);
        else Assert.Contains($"松按间隔Ms={wait + 60}.000", logger.Message);
        clock.Advance(TimeSpan.FromMilliseconds(200));
        transition.LogArrival(logger, clock.GetTimestamp(), new Point2f(3, 4), 2.5);
        Assert.Contains($"到达间隔Ms={wait + 260}.000", logger.Message);
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("focus")]
    [InlineData("cancel")]
    [InlineData("switch")]
    [InlineData("failure")]
    [InlineData("abnormal")]
    [InlineData("timeout")]
    public async Task LostContinuityReleasesOnceAndDoesNotCarryIntoRetry(string reason)
    {
        var clock = new FakeTimeProvider();
        var runner = new RunnerContext();
        var inactive = false;
        var transition = Running(clock, runner, unavailable: _ => inactive);
        var input = RecordingInput.Pressed(VK.VK_W);
        Assert.True(transition.TryKeepForward(true, input, VK.VK_W, default));
        switch (reason)
        {
            case "pause":
                runner.IsSuspend = true;
                runner.IsSuspend = false;
                Assert.False(transition.CanSendInput(default));
                break;
            case "focus":
                inactive = true;
                Assert.False(transition.CanSendInput(default));
                inactive = false;
                break;
            case "cancel":
                Assert.Throws<OperationCanceledException>(() => transition.CanSendInput(new CancellationToken(true)));
                break;
            case "switch":
                Assert.True(transition.BeforeOtherAction(default));
                break;
            case "failure":
                await transition.AfterCheckAsync(false, AvatarSwitchInput.None, default);
                break;
            case "abnormal":
                await transition.FinishPositionAsync(true, default);
                break;
            case "timeout":
                transition.ReleaseForward("转向超时");
                break;
        }
        Assert.Equal(new[] { "Up VK_W" }, input.Events);
        Assert.False(transition.Holding);
        transition.ReleaseForward("中断");
        Assert.Single(input.Events);
        await transition.BeginAttemptAsync(default);
        Assert.True(transition.ResumeForward(input, VK.VK_W, default));
        Assert.Equal(new[] { "Up VK_W", "Down VK_W" }, input.Events);
    }

    [Fact]
    public void BadArrivalOrMissingKeyNeverCreatesAHold()
    {
        var runner = new RunnerContext();
        var transition = Running(new FakeTimeProvider(), runner);
        var input = new RecordingInput();
        Assert.False(transition.TryKeepForward(true, input, VK.VK_W, default));
        input.KeyDown(VK.VK_W);
        Assert.False(transition.TryKeepForward(false, input, VK.VK_W, default));
        Assert.True(transition.TryKeepForward(true, input, VK.VK_W, default));
        input.KeyUp(VK.VK_W);
        input.Events.Clear();
        Assert.True(transition.ResumeForward(input, VK.VK_W, default));
        Assert.Equal(new[] { "Down VK_W" }, input.Events);
        var logger = new SampleLogger();
        transition.Log(logger, "1", 0);
        Assert.Contains("保持W=False 松键原因=已松开", logger.Message);
        Assert.DoesNotContain("松按间隔Ms=0.000", logger.Message);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptyFrameReleasesBeforeLosingFocusOrCancelling(bool cancelDuringCapture)
    {
        var clock = new FakeTimeProvider();
        var inactive = false;
        var transition = Running(clock, new RunnerContext(), unavailable: _ => inactive);
        var input = RecordingInput.Pressed(VK.VK_I);
        using var cts = new CancellationTokenSource();
        Assert.True(transition.TryKeepForward(true, input, VK.VK_I, cts.Token));
        inactive = true;
        if (cancelDuringCapture)
        {
            cts.Cancel();
            Assert.Throws<OperationCanceledException>(() => transition.AcceptFrame(null, cts.Token));
        }
        else
        {
            Assert.False(transition.AcceptFrame(null, cts.Token));
            Assert.True(transition.IsStale(cts.Token));
            Assert.True(transition.GuardCapture);
            var wait = transition.BeginAttemptAsync(cts.Token);
            Assert.False(wait.IsCompleted);
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(2)));
        }
        transition.ReleaseForward("中断");
        Assert.False(input.IsKeyDown(VK.VK_I));
        Assert.Equal(new[] { "Up VK_I" }, input.Events);
    }

    [Fact]
    public async Task EmptyMatIsDisposedAndNeverCountedAsAnUninterruptedSwitch()
    {
        var clock = new FakeTimeProvider();
        var transition = Running(clock, new RunnerContext());
        var input = RecordingInput.Pressed(VK.VK_W);
        Assert.True(transition.TryKeepForward(true, input, VK.VK_W, default));
        using var empty = new Mat();
        Assert.False(transition.AcceptFrame(empty, default));
        Assert.True(empty.IsDisposed);
        Assert.False(transition.ResumeForward(input, VK.VK_W, default));
        await transition.BeginAttemptAsync(default);
        Assert.True(transition.ResumeForward(input, VK.VK_W, default));
        var logger = new SampleLogger();
        transition.Log(logger, "1", 30);
        Assert.Contains("定位异常=True", logger.Message);
        Assert.Contains("保持W=False 松键原因=截图失败", logger.Message);
        Assert.Equal(new[] { "Up VK_W", "Down VK_W" }, input.Events);
    }

    [Fact]
    public async Task RepeatedEmptyFramesAreBoundedAndWaitIsCancellable()
    {
        var clock = new FakeTimeProvider();
        var transition = Running(clock, new RunnerContext());
        var input = RecordingInput.Pressed(VK.VK_W);
        Assert.True(transition.TryKeepForward(true, input, VK.VK_W, default));
        for (var i = 0; i < 3; i++)
        {
            Assert.False(transition.AcceptFrame(null, default));
            Assert.False(transition.CanSendInput(default));
            await Advance(clock, transition.BeginAttemptAsync(default), i == 0 ? 0 : 30);
        }
        using var cts = new CancellationTokenSource();
        var wait = transition.BeginAttemptAsync(cts.Token);
        Assert.False(wait.IsCompleted);
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait.WaitAsync(TimeSpan.FromSeconds(2)));
        Assert.Throws<InvalidOperationException>(() => transition.AcceptFrame(null, default));
        Assert.Equal(new[] { "Up VK_W" }, input.Events);
    }

    [Theory]
    [InlineData(VK.VK_I)]
    [InlineData(VK.VK_W)]
    public void ValidFrameKeepsSameBindingWithoutExtraKeys(VK key)
    {
        var transition = Running(new FakeTimeProvider(), new RunnerContext());
        var input = RecordingInput.Pressed(key);
        Assert.True(transition.TryKeepForward(true, input, key, default));
        using var frame = new Mat(1, 1, OpenCvSharp.MatType.CV_8UC1);
        Assert.True(transition.AcceptFrame(frame, default));
        Assert.False(frame.IsDisposed);
        Assert.True(transition.ResumeForward(input, key, default));
        Assert.True(transition.CheckForwardBinding(input, key));
        Assert.Empty(input.Events);
        transition.ReleaseForward("到点");
        Assert.Equal(new[] { $"Up {key}" }, input.Events);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task ChangedKeyReleasesPreviousBeforeMovingOrExiting(bool atFirstPoll, bool interrupted)
    {
        var transition = Running(new FakeTimeProvider(), new RunnerContext());
        var input = RecordingInput.Pressed(VK.VK_I);
        Assert.True(transition.TryKeepForward(true, input, VK.VK_I, default));
        if (atFirstPoll)
        {
            Assert.True(transition.ResumeForward(input, VK.VK_I, default));
            Assert.False(transition.EnsureForward(input, VK.VK_K, default));
        }
        else
        {
            Assert.False(transition.ResumeForward(input, VK.VK_K, default));
        }
        Assert.False(transition.CanSendInput(default));
        Assert.Equal(new[] { "Up VK_I" }, input.Events);
        await transition.BeginAttemptAsync(default);
        if (atFirstPoll) Assert.True(transition.EnsureForward(input, VK.VK_K, default));
        else Assert.True(transition.ResumeForward(input, VK.VK_K, default));
        Assert.False(input.IsKeyDown(VK.VK_I));
        Assert.True(input.IsKeyDown(VK.VK_K));
        transition.ReleaseForward(interrupted ? "中断" : "到点");
        Assert.False(input.IsKeyDown(VK.VK_K));
        Assert.Equal(new[] { "Up VK_I", "Down VK_K", "Up VK_K" }, input.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RebindingAtArrivalDoesNotReleaseOrTransferAnExternalKey(bool external)
    {
        var transition = Running(new FakeTimeProvider(), new RunnerContext());
        var input = RecordingInput.Pressed(VK.VK_I);
        Assert.True(transition.TryKeepForward(true, input, VK.VK_I, default));
        Assert.True(transition.EnsureForward(input, VK.VK_I, default));
        if (external) input.KeyDown(VK.VK_K);
        input.Events.Clear();
        Assert.False(transition.CanTransferForward(input, VK.VK_K));
        Assert.False(transition.CanTransferForward(input, VK.VK_K));
        transition.ReleaseForward("到点");
        transition.ReleaseForward("中断");
        Assert.Equal(new[] { "Up VK_I" }, input.Events);
        Assert.Equal(external, input.IsKeyDown(VK.VK_K));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void CorrectionTracksOnlyTheKeyItActuallyPresses(bool external, bool pollBeforeCancel)
    {
        var transition = Running(new FakeTimeProvider(), new RunnerContext());
        var input = RecordingInput.Pressed(VK.VK_I);
        Assert.True(transition.TryKeepForward(true, input, VK.VK_I, default));
        transition.ReleaseForward("转向纠偏");
        if (external) input.KeyDown(VK.VK_K);
        Assert.True(transition.ResumeForward(input, VK.VK_K, default));
        if (pollBeforeCancel) Assert.True(transition.EnsureForward(input, VK.VK_K, default));
        Assert.Equal(!external, transition.CanTransferForward(input, VK.VK_K));
        transition.ReleaseForward("取消");
        transition.ReleaseForward("中断");
        Assert.Equal(external
            ? new[] { "Up VK_I", "Down VK_K" }
            : new[] { "Up VK_I", "Down VK_K", "Up VK_K" }, input.Events);
        Assert.Equal(external, input.IsKeyDown(VK.VK_K));
    }

    [Fact]
    public void CancelledRotationNeverPressesNewKey()
    {
        var transition = Running(new FakeTimeProvider(), new RunnerContext());
        var input = RecordingInput.Pressed(VK.VK_I);
        Assert.True(transition.TryKeepForward(true, input, VK.VK_I, default));
        transition.ReleaseForward("转向纠偏");
        Assert.Throws<OperationCanceledException>(() => transition.ResumeForward(input, VK.VK_K, new CancellationToken(true)));
        transition.ReleaseForward("中断");
        Assert.Equal(new[] { "Up VK_I" }, input.Events);
    }

    [Theory]
    [InlineData(-1, 0)]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(30, 30)]
    [InlineData(180, 180)]
    [InlineData(181, 180)]
    public void ForwardAngleStaysWithinHalfTurn(int input, int expected)
    {
        var config = new PathingPartyConfig { KeepForwardAngle = input };
        Assert.Equal(expected, config.KeepForwardAngle);
    }

    [Theory]
    [InlineData(0, 0, 0)]
    [InlineData(0, 30, 30)]
    [InlineData(0, -30, 30)]
    [InlineData(359, 1, 2)]
    [InlineData(1, 359, 2)]
    [InlineData(350, 20, 30)]
    [InlineData(45, 225, 180)]
    [InlineData(60, 30.01, 29.99)]
    public void RouteAngleUsesTravelDirectionInBothLegs(double incoming, double outgoing, double expected)
    {
        static Waypoint At(double angle, int scale)
        {
            var radians = angle * Math.PI / 180;
            return new Waypoint { X = 10 + scale * Math.Cos(radians), Y = -25 + scale * Math.Sin(radians) };
        }
        var current = new Waypoint { X = 10, Y = -25 };
        Assert.Equal(expected, WaypointTransition.GetRouteAngle(At(incoming, -20), current, At(outgoing, 7))!.Value, 9);
    }

    [Theory]
    [InlineData(0, "path", false, 90)]
    [InlineData(1, "path", false, 90)]
    [InlineData(2, "target", false, 90)]
    [InlineData(1, "path", true, 0)]
    [InlineData(2, "path", true, 0)]
    [InlineData(1, "teleport", true, 0)]
    [InlineData(0, "teleport", false, 90)]
    public void IncomingLegStartsAtLastPositionInSegment(int turns, string start, bool straight, double expected)
    {
        var segment = new List<Waypoint> { new() { X = 100, Y = 100, Type = start } };
        for (var i = 0; i < turns; i++)
            segment.Add(new Waypoint { X = 120, Y = 120, Type = "orientation" });
        segment.Add(new Waypoint { X = 120, Y = 100, MoveMode = "run" });
        segment.Add(new Waypoint { X = straight ? 140 : 120, Y = straight ? 100 : 80, MoveMode = "dash" });
        var angle = WaypointTransition.GetSegmentTurn(segment, segment.Count - 1);
        Assert.Equal(expected, angle);
        var transition = Running(new FakeTimeProvider(), new RunnerContext(), threshold: 30, routeAngle: angle);
        var input = RecordingInput.Pressed(VK.VK_W);
        if (!transition.TryKeepForward(true, input, VK.VK_W, default))
        {
            input.KeyUp(VK.VK_W);
            transition.MarkReleased();
        }
        Assert.Equal(straight, input.IsKeyDown(VK.VK_W));
        transition.BeforeRotation(0);
        Assert.Equal(straight ? Array.Empty<string>() : new[] { "Up VK_W" }, input.Events);
        Assert.True(transition.ResumeForward(input, VK.VK_W, default));
        Assert.Equal(straight ? Array.Empty<string>() : new[] { "Up VK_W", "Down VK_W" }, input.Events);
    }

    [Theory]
    [InlineData("orientation", null, false)]
    [InlineData("orientation", "fight", true)]
    [InlineData("path", "up_down_grab_leaf", true)]
    [InlineData("orientation", "up_down_grab_leaf", true)]
    public void NoReliableOriginRejectsHolding(string type, string? action, bool hasEarlierPoint)
    {
        var segment = new List<Waypoint>();
        if (hasEarlierPoint) segment.Add(new Waypoint { X = -10, Type = "teleport" });
        segment.Add(new Waypoint { X = 1, Type = type, Action = action });
        segment.Add(new Waypoint { X = 2, Type = "orientation" });
        segment.Add(new Waypoint { X = 3, MoveMode = "run" });
        segment.Add(new Waypoint { X = 4, MoveMode = "dash" });
        Assert.Null(WaypointTransition.GetSegmentTurn(segment, segment.Count - 1));
        Assert.Null(WaypointTransition.GetSegmentTurn(segment, 1));
        Assert.Null(WaypointTransition.GetSegmentTurn(segment, segment.Count));
    }

    [Fact]
    public void MissingOrDegenerateLegCannotProvideDirection()
    {
        var a = new Waypoint { Type = "teleport" };
        var b = new Waypoint { X = 1 };
        var c = new Waypoint { X = 2 };
        Assert.Equal(0d, WaypointTransition.GetRouteAngle(a, b, c));
        Assert.Null(WaypointTransition.GetRouteAngle(null, b, c));
        Assert.Null(WaypointTransition.GetRouteAngle(b, b, c));
        Assert.Null(WaypointTransition.GetRouteAngle(a, b, b));
        c.Y = double.NaN;
        Assert.Null(WaypointTransition.GetRouteAngle(a, b, c));
        c.Y = double.PositiveInfinity;
        Assert.Null(WaypointTransition.GetRouteAngle(a, b, c));
    }

    [Theory]
    [InlineData(0, 0d, 0f, false, false, "阈值为零")]
    [InlineData(30, null, 0f, false, false, "路线夹角未知")]
    [InlineData(30, 30d, 0f, false, false, "路线转角过大")]
    [InlineData(30, 31d, 45f, false, false, "路线转角过大")]
    [InlineData(30, 29.99, 29.99f, true, true, "保持")]
    [InlineData(30, 29.99, -30f, true, false, "视角过大")]
    [InlineData(30, 0d, 30f, true, false, "视角过大")]
    [InlineData(30, 0d, 29.999985f, true, true, "保持")]
    [InlineData(30, 0d, -29.999985f, true, true, "保持")]
    [InlineData(30, 0d, -29.99f, true, true, "保持")]
    [InlineData(30, 2d, float.NaN, true, false, "视角过大")]
    [InlineData(1, 0d, 0f, true, true, "保持")]
    [InlineData(180, 180d, 0f, false, false, "路线转角过大")]
    [InlineData(180, 0d, -180f, true, false, "视角过大")]
    public void BothAnglesMustBeStrictlyBelowLimit(int threshold, double? route, float actual, bool accepted,
        bool held, string reason)
    {
        var clock = new FakeTimeProvider();
        var transition = Running(clock, new RunnerContext(), threshold: threshold, routeAngle: route);
        var input = RecordingInput.Pressed(VK.VK_W);
        Assert.Equal(accepted, transition.TryKeepForward(true, input, VK.VK_W, default));
        if (!accepted)
        {
            input.KeyUp(VK.VK_W);
            transition.MarkReleased();
        }
        transition.BeforeRotation(actual);
        Assert.Equal(held, input.IsKeyDown(VK.VK_W));
        Assert.Equal(held ? Array.Empty<string>() : new[] { "Up VK_W" }, input.Events);
        Assert.True(transition.ResumeForward(input, VK.VK_W, default));
        var logger = new SampleLogger();
        transition.Log(logger, "1", 0);
        Assert.Contains($"保持W={held} 松键原因={reason}", logger.Message);
        Assert.Contains($"阈值={threshold} 路线夹角=", logger.Message);
    }

    [Theory]
    [InlineData(350f, 20f, false)]
    [InlineData(20f, 350f, false)]
    [InlineData(359f, 1f, true)]
    [InlineData(1f, 359f, true)]
    public void CameraWrapAtThirtyDegreesIsSymmetric(float camera, float target, bool held)
    {
        var transition = Running(new FakeTimeProvider(), new RunnerContext(), threshold: 30);
        var input = RecordingInput.Pressed(VK.VK_W);
        Assert.True(transition.TryKeepForward(true, input, VK.VK_W, default));
        transition.BeforeRotation(CameraRotateTask.GetRotationDifference(camera, target));
        Assert.Equal(held, input.IsKeyDown(VK.VK_W));
    }

    [Theory]
    [InlineData(0f, 0f, 0f, false)]
    [InlineData(359f, 1f, -2f, false)]
    [InlineData(1f, 359f, 2f, false)]
    [InlineData(44.99f, 0f, 44.99f, false)]
    [InlineData(0f, 44.99f, -44.99f, false)]
    [InlineData(45f, 0f, 45f, true)]
    [InlineData(0f, 45f, -45f, true)]
    [InlineData(5f, 320f, 45f, true)]
    [InlineData(320f, 5f, -45f, true)]
    [InlineData(10f, 300f, 70f, true)]
    [InlineData(180f, 0f, -180f, true)]
    public void SharpTurnUsesTheShortestCameraAngle(float camera, float target, float expected, bool release)
    {
        var clock = new FakeTimeProvider();
        var transition = Running(clock, new RunnerContext());
        var input = RecordingInput.Pressed(VK.VK_I);
        Assert.True(transition.TryKeepForward(true, input, VK.VK_I, default));
        var diff = CameraRotateTask.GetRotationDifference(camera, target);
        Assert.Equal(expected, diff, 3);
        transition.BeforeRotation(diff);
        Assert.Equal(!release, input.IsKeyDown(VK.VK_I));
        transition.BeforeRotation(diff);
        transition.BeforeRotation(1);
        Assert.Equal(release ? new[] { "Up VK_I" } : Array.Empty<string>(), input.Events);
        Assert.True(transition.ResumeForward(input, VK.VK_I, default));
        Assert.Equal(release ? new[] { "Up VK_I", "Down VK_I" } : Array.Empty<string>(), input.Events);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LaterSharpFrameReleasesOnlyOnceAndTimesActualGap(bool optimize)
    {
        var clock = new FakeTimeProvider();
        var transition = Running(clock, new RunnerContext(), optimize);
        var input = RecordingInput.Pressed(VK.VK_W);
        Assert.True(transition.TryKeepForward(true, input, VK.VK_W, default));
        transition.StartRotation();
        transition.BeforeRotation(12);
        clock.Advance(TimeSpan.FromMilliseconds(50));
        Assert.Empty(input.Events);
        transition.BeforeRotation(-45);
        clock.Advance(TimeSpan.FromMilliseconds(50));
        transition.BeforeRotation(61);
        clock.Advance(TimeSpan.FromMilliseconds(50));
        transition.EndRotation();
        Assert.True(transition.ResumeForward(input, VK.VK_W, default));
        Assert.Equal(new[] { "Up VK_W", "Down VK_W" }, input.Events);
        var logger = new SampleLogger();
        transition.Log(logger, "1", 150);
        Assert.Contains("保持W=False 松键原因=视角过大", logger.Message);
        Assert.Contains("首帧夹角=12 最大夹角=61", logger.Message);
        Assert.Contains("松按间隔Ms=100.000", logger.Message);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LargeRotationDoesNotChangeDisabledOrAlreadyReleasedInput(bool keep)
    {
        var transition = Running(new FakeTimeProvider(), new RunnerContext(), keep: keep);
        var input = RecordingInput.Pressed(VK.VK_W);
        Assert.Equal(keep, transition.TryKeepForward(true, input, VK.VK_W, default));
        if (keep) Assert.True(transition.BeforeOtherAction(default));
        transition.BeforeRotation(-120);
        Assert.Equal(keep ? new[] { "Up VK_W" } : Array.Empty<string>(), input.Events);
        var logger = new SampleLogger();
        transition.Log(logger, "1", 120);
        Assert.Contains(keep ? "松键原因=切人或恢复" : "松键原因=阈值为零", logger.Message);
    }

    [Fact]
    public void CancellationDuringLargeTurnDoesNotResumeMovement()
    {
        var transition = Running(new FakeTimeProvider(), new RunnerContext());
        var input = RecordingInput.Pressed(VK.VK_I);
        Assert.True(transition.TryKeepForward(true, input, VK.VK_I, default));
        transition.BeforeRotation(45);
        Assert.Throws<OperationCanceledException>(() => transition.ResumeForward(input, VK.VK_I, new CancellationToken(true)));
        transition.ReleaseForward("中断");
        Assert.Equal(new[] { "Up VK_I" }, input.Events);
    }

    [Theory]
    [InlineData(363, 91, false)]
    [InlineData(369, 184, false)]
    [InlineData(93, 46, true)]
    [InlineData(362, 91, false)]
    [InlineData(370, 184, false)]
    public void CameraSampleUsesComputedDifferenceWithoutRounding(int peak, int target, bool release)
    {
        // 与 CameraOrientationCalculator 的单精度计算顺序一致。
        var camera = (float)(peak - 1) / 360 * 360 / 2 - 45;
        if (camera < 0) camera += 360;
        var transition = Running(new FakeTimeProvider(), new RunnerContext());
        var input = RecordingInput.Pressed(VK.VK_I);
        Assert.True(transition.TryKeepForward(true, input, VK.VK_I, default));
        var diff = CameraRotateTask.GetRotationDifference(camera, target);
        transition.BeforeRotation(diff);
        Assert.Equal(!release, input.IsKeyDown(VK.VK_I));
        transition.BeforeRotation(diff);
        Assert.Equal(release ? new[] { "Up VK_I" } : Array.Empty<string>(), input.Events);
    }

    [Fact]
    public async Task EmptyFrameAfterSharpTurnDoesNotWaitForManualResumeOnCancel()
    {
        var runner = new RunnerContext();
        var transition = Running(new FakeTimeProvider(), runner);
        var input = RecordingInput.Pressed(VK.VK_W);
        using var source = new CancellationTokenSource();
        Assert.True(transition.TryKeepForward(true, input, VK.VK_W, source.Token));
        transition.BeforeRotation(45);
        runner.IsSuspend = true;
        Assert.False(transition.AcceptFrame(null, source.Token));
        Assert.True(transition.IsStale(source.Token));
        // 只测暂停等待本身，避免把恢复拾取时宿主日志服务的首次初始化计入取消响应。
        var waiting = transition.WaitForResumeAsync(source.Token);
        Assert.False(waiting.IsCompleted);
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting.WaitAsync(TimeSpan.FromSeconds(2)));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transition.BeginAttemptAsync(source.Token));
        Assert.True(runner.IsSuspend);
        Assert.False(transition.ReleaseForward("中断"));
        Assert.Equal(new[] { "Up VK_W" }, input.Events);
    }

    [Fact]
    public void NoMeasuredReleaseWhenAnExternalKeyIsHeldAcrossArrival()
    {
        var clock = new FakeTimeProvider();
        var runner = new RunnerContext();
        var current = Running(clock, runner);
        var input = RecordingInput.Pressed(VK.VK_I);
        Assert.True(current.TryKeepForward(true, input, VK.VK_I, default));
        Assert.True(current.ReleaseForward("转向纠偏"));
        input.KeyDown(VK.VK_K);
        Assert.True(current.ResumeForward(input, VK.VK_K, default));
        Assert.False(current.CanTransferForward(input, VK.VK_K));
        var next = Running(clock, runner);
        next.MarkReleased(current.ReleaseForward("到点"));
        Assert.True(input.IsKeyDown(VK.VK_K));
        clock.Advance(TimeSpan.FromMilliseconds(30));
        input.KeyUp(VK.VK_K);
        input.Events.Clear();
        clock.Advance(TimeSpan.FromMilliseconds(40));
        Assert.True(next.ResumeForward(input, VK.VK_K, default));
        Assert.Equal(new[] { "Down VK_K" }, input.Events);
        var logger = new SampleLogger();
        next.Log(logger, "1", 0);
        Assert.Contains("到达至续行Ms=70.000", logger.Message);
        Assert.DoesNotContain("松按间隔Ms=70.000", logger.Message);
        Assert.Contains("松按间隔Ms=", logger.Message);
        Assert.DoesNotMatch("松按间隔Ms=[0-9]", logger.Message);
        Assert.True(next.ReleaseForward("取消"));
        Assert.Equal(new[] { "Down VK_K", "Up VK_K" }, input.Events);
    }

    private sealed class RecordingInput : InputChannelBase
    {
        internal List<string> Events { get; } = [];

        internal static RecordingInput Pressed(VK key)
        {
            var input = new RecordingInput();
            input.KeyDown(key);
            input.Events.Clear();
            return input;
        }

        protected override void OnKeyDown(VK key) => Events.Add($"Down {key}");
        protected override void OnKeyUp(VK key) => Events.Add($"Up {key}");
        protected override void OnMouseButton(InputMouseButton button, bool down) => throw new NotSupportedException();
        protected override void OnMoveBy(int dx, int dy) => throw new NotSupportedException();
        protected override void OnMoveTo(double absX, double absY) => throw new NotSupportedException();
        protected override void OnScroll(int clicks) => throw new NotSupportedException();
    }

    private sealed class TestSuspendable : ISuspendable
    {
        public bool IsSuspended { get; private set; }
        public void Suspend() => IsSuspended = true;
        public void Resume() => IsSuspended = false;
    }

    private sealed class TestWindow : IGameWindow
    {
        public nint Handle => 1;
        public int ProcessId => 2;
        public GameViewport Viewport => default;
        public bool IsAlive { get; set; } = true;
        public bool IsForeground { get; set; } = true;
        public bool IsMinimized { get; set; }
        public bool RequiresForeground { get; set; } = true;
        public int Activations { get; private set; }
        public void Activate() { Activations++; IsMinimized = false; }
        public event EventHandler? ViewportChanged { add { } remove { } }
        public void Dispose() { }
    }

    private static async Task Advance(FakeTimeProvider clock, Task task, int ms)
    {
        if (ms > 0)
        {
            clock.Advance(TimeSpan.FromMilliseconds(ms - 1));
            Assert.False(task.IsCompleted);
            clock.Advance(TimeSpan.FromMilliseconds(1));
        }
        await task.WaitAsync(TimeSpan.FromSeconds(2));
    }

    private static async Task<WaypointTransition> FirstTurn(bool keep = true, bool abnormal = false,
        bool recovery = false, AvatarSwitchInput input = AvatarSwitchInput.None)
    {
        var transition = Running(new FakeTimeProvider(), new RunnerContext(), keep: keep);
        transition.RecoveryObserved = recovery;
        await transition.AfterCheckAsync(true, input, default);
        transition.RecordPosition(1, 2, 3, 4, abnormal);
        transition.BeginRotationAttempt();
        return transition;
    }

    [Theory]
    [InlineData(30, -60, 1, -232)]
    [InlineData(-30, 60, 1.25, 290)]
    [InlineData(60, -180, 1, -250)]
    [InlineData(89.5, -268.5, 1, -250)]
    [InlineData(90, -270, 1, -400)]
    [InlineData(-135, 540, 1.5, 600)]
    [InlineData(4.5, -4.5, 1, -4)]
    public async Task FirstTurnUsesTheInitialAngleForItsLimit(float difference, double original, double dpi, int expected)
    {
        var transition = await FirstTurn();
        Assert.Equal(expected, transition.GetRotationDx(original, difference, 0.9f, dpi));
    }

    [Fact]
    public async Task ReleasingForwardDoesNotDisableCameraPrediction()
    {
        var transition = await FirstTurn(keep: false);
        Assert.False(transition.KeepRequested);
        Assert.Equal(-232, transition.GetRotationDx(-60, 30, .9f, 1));
        Assert.Equal(-68, transition.GetRotationDx(-60, 30, .9f, 1));
    }

    [Fact]
    public async Task FirstThreeFramesDeductTheRoundedPreviousInputs()
    {
        var transition = await FirstTurn();
        Assert.Equal(-232, transition.GetRotationDx(-60, 30, 0.9f, 1));
        Assert.Equal(-68, transition.GetRotationDx(-60, 30, 0.9f, 1));
        Assert.Equal(0, transition.GetRotationDx(-60, 30, 0.9f, 1));
        Assert.Equal(-220, transition.GetRotationDx(-60, 30, 0.9f, 1));
        for (var i = 5; i <= 12; i++) transition.GetRotationDx(-60, 30, 0.9f, 1);
        Assert.Equal(-60, transition.GetRotationDx(-60, 30, 0.9f, 1));
    }

    [Fact]
    public async Task RetryOrReversedDirectionDisablesPrediction()
    {
        var transition = await FirstTurn();
        Assert.Equal(-232, transition.GetRotationDx(-60, 30, 0.9f, 1));
        Assert.Equal(12, transition.GetRotationDx(12, -6, 0.9f, 1));
        Assert.Equal(-60, transition.GetRotationDx(-60, 30, 0.9f, 1));
        var retry = await FirstTurn();
        retry.BeginRotationAttempt();
        Assert.Equal(-60, retry.GetRotationDx(-60, 30, 0.9f, 1));
    }

    [Fact]
    public async Task UnreliableFramesAndNonRunningTransitionsKeepOriginalMovement()
    {
        var other = Sample(new FakeTimeProvider(), true, _ => false);
        await other.AfterCheckAsync(true, AvatarSwitchInput.None, default);
        other.RecordPosition(1, 2, 3, 4, false);
        other.BeginRotationAttempt();
        foreach (var transition in new[] { other, await FirstTurn(abnormal: true),
                     await FirstTurn(recovery: true), await FirstTurn(input: AvatarSwitchInput.Switch) })
            Assert.Equal(-60, transition.GetRotationDx(-60, 30, 0.9f, 1));

        var uncertain = await FirstTurn();
        Assert.Equal(-60, uncertain.GetRotationDx(-60, 30, 0.1f, 1));
        Assert.Equal(-60, uncertain.GetRotationDx(-60, 30, 0.9f, 1));
    }

    private sealed class SampleLogger : ILogger
    {
        public LogLevel Level { get; private set; }
        public string Message { get; private set; } = "";
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel level, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Level = level;
            Message = formatter(state, exception);
        }
    }
}
