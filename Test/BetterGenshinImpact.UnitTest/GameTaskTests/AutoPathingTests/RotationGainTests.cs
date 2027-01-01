using BetterGenshinImpact.Core.Input.Backends.Win32;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoFight.Model;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.Genshin.Settings;
using Fischless.GameCapture.Graphics;
using Microsoft.Extensions.Logging.Abstractions;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

public class RotationGainTests : IDisposable
{
    private readonly string _path = Path.Join(Path.GetTempPath(), "RotationGain-" + Guid.NewGuid().ToString("N"));

    private RotationGainSession Session(string profile = "original", Func<bool>? bound = null, Func<bool>? sameSettings = null)
        => new(_path, profile, 1920, 1080, 1, bound ?? (() => true), sameSettings ?? (() => true), NullLogger.Instance);

    public void Dispose()
    {
        if (!Directory.Exists(_path)) return;
        foreach (var file in Directory.GetFiles(_path)) File.Delete(file);
        Directory.Delete(_path);
    }

    private static RotationObservation Stable(int sign = 1, double dpi = 1, int input = 400)
    {
        var observation = new RotationObservation();
        var start = sign == 1 ? 345 : 15;
        var end = sign == 1 ? 23 : 337;
        observation.Frame(0, start, -38 * sign, 0.9, false);
        observation.Sent(sign * (int)(input * dpi), dpi, 5);
        observation.Frame(55, start, -38 * sign, 0.9, false);
        observation.Frame(145, end, 0, 0.9, true, 48);
        observation.Frame(265, end, 8, 0.9, true, 45);
        return observation;
    }

    [Theory]
    [InlineData(1, 1)]
    [InlineData(-1, 1)]
    [InlineData(1, 1.25)]
    [InlineData(-1, 1.5)]
    [InlineData(1, 2)]
    public void UsesActualMovementAcrossNorthAndDpiOnlyOnce(int sign, double dpi)
    {
        var sample = Stable(sign, dpi);
        Assert.Equal(sign * 0.095, sample.Result!.Value, 8);
        sample.Sent(-sign * 80, dpi, 282);
        Assert.Equal(sign * 400, sample.Input);
    }

    [Fact]
    public void UsesAllReturnedInputsAndWaitsForNaturalQuietFrames()
    {
        var sample = new RotationObservation();
        sample.Frame(0, 310, -38, .9, false);
        sample.Sent(250, 1, 5);
        sample.Frame(65, 310, -38, .9, false);
        sample.Sent(142, 1, 70);
        sample.Frame(135, 337, -11, .9, false);
        sample.Sent(3, 1, 140);
        sample.Frame(203, 347, 5, .9, true, 46);
        sample.Sent(5, 1, 210);
        sample.Frame(270, 347.5, 8, .9, true, 45);
        Assert.Null(sample.Result);
        sample.Frame(321, 348, -7, .9, true, 44);
        Assert.Equal(0.095, sample.Result!.Value, 8);
    }

    [Theory]
    [InlineData(0, 1, 0.19, false)]
    [InlineData(0, double.NaN, 0.9, false)]
    [InlineData(0, 1, double.NaN, false)]
    [InlineData(-8, 1, 0.9, true)]
    [InlineData(110, 1, 0.9, true)]
    [InlineData(1, 0, 0.9, false)]
    public void InvalidFramesNeverContribute(int angle, double dpi, double confidence, bool walking)
    {
        var sample = new RotationObservation();
        sample.Frame(0, 0, -38, confidence, false);
        sample.Sent(400, dpi, 5);
        sample.Frame(65, angle, -38, .9, walking);
        sample.Frame(145, 38, 0, .9, true, 48);
        sample.Frame(265, 38, 0, .9, true, 45);
        Assert.False(sample.Pending);
        Assert.Null(sample.Result);
    }

    [Fact]
    public void RejectsLargeLateMovesOppositeInputsAndUnstableTails()
    {
        foreach (var dx in new[] { -25, 15, 100 })
        {
            var sample = new RotationObservation();
            sample.Frame(0, 0, -38, .9, false);
            sample.Sent(400, 1, 5);
            sample.Frame(150, 38, 0, .9, true, 47);
            sample.Sent(dx, 1, 158);
            sample.Frame(265, 38, 0, .9, true, 45);
            Assert.Null(sample.Result);
        }
        var late = new RotationObservation();
        late.Frame(0, 0, -40, .9, false);
        late.Sent(400, 1, 5);
        late.Frame(150, 35, 0, .9, true, 47);
        late.Frame(265, 38, 0, .9, true, 45);
        Assert.Null(late.Result);
        late.Frame(700, 38, 0, .9, true, 36);
        Assert.Null(late.Result);
        Assert.False(late.Pending);
    }

    [Theory]
    [InlineData(0.0768)]
    [InlineData(0.1152)]
    public void LearnsSlowlyOnlyWithNewBilateralEvidence(double truth)
    {
        var model = new RotationGain();
        Assert.Equal(0.096, model.Value);
        for (var i = 0; i < 30; i++) model.Observe(truth);
        Assert.Equal(0.096, model.Value);
        model.Observe(-truth);
        model.Observe(-truth);
        Assert.Equal(0.096, model.Value);
        Assert.Equal("更新", model.Observe(-truth));
        Assert.Equal(0.00096, Math.Abs(model.Value - .096), 10);
        Assert.Empty(model.Left);
        Assert.Empty(model.Right);
        for (var i = 0; i < 300; i++)
        {
            var old = model.Value;
            model.Observe(-truth);
            model.Observe(truth);
            Assert.True(Math.Abs(old - model.Value) <= .000961);
        }
        Assert.InRange(Math.Abs(model.Value - truth), 0, .00048);
    }

    [Fact]
    public void NoLearningFromDirectionDependentShortTurns()
    {
        var model = new RotationGain();
        foreach (var invalid in new[] { 0, .035, .141, double.NaN, double.NegativeInfinity })
            Assert.Equal("比例越界", model.Observe(invalid));
        Assert.Empty(model.Left);
        Assert.Empty(model.Right);
        for (var i = 0; i < 20; i++)
        {
            model.Observe(.096);
            model.Observe(-.068);
        }
        Assert.Equal(.096, model.Value);
        for (var i = 0; i < 3; i++) model.Observe(-.096);
        Assert.Equal(.096, model.Value);
    }

    [Fact]
    public void SingleOutlierDoesNotChangeReference()
    {
        var model = new RotationGain();
        foreach (var v in new[] { -.065, .096, -.096, .096, -.096, .096 }) model.Observe(v);
        Assert.Equal(.096, model.Value);
        Assert.Empty(model.Left);
        Assert.Empty(model.Right);
    }

    [Fact]
    public void ReloadsValueAndWindowInSameEnvironmentOnly()
    {
        using (var first = Session())
        {
            for (var i = 0; i < 7; i++)
                first.Finish(Stable(i % 2 == 0 ? 1 : -1), true);
        }
        using var second = Session();
        Assert.Equal(.095875, second.Model.Value, 9);
        Assert.Single(second.Model.Right);
        Assert.Empty(second.Model.Left);
        using var changed = Session("other");
        Assert.Equal(.096, changed.Model.Value);
        Assert.True(changed.Matches(1920, 1080, 1));
        Assert.False(changed.Matches(2560, 1440, 1));
        Assert.False(changed.Matches(1920, 1080, 1.25));
        Assert.Single(Directory.GetFiles(_path));
    }

    [Fact]
    public void RejectsInterruptedOrInvalidatedEvidenceAndCompetingSave()
    {
        using (var lost = Session(bound: () => false))
            lost.Finish(Stable(), true);
        using (var failed = Session()) failed.Finish(Stable(), false);
        using (var changed = Session(sameSettings: () => false))
            changed.Finish(Stable(), true);
        Assert.False(Directory.Exists(_path));
        using (var stale = Session())
        {
            stale.Finish(Stable(), true);
            using var newer = Session();
            newer.Finish(Stable(-1), true);
        }
        using var restored = Session();
        Assert.Single(restored.Model.Left);
        Assert.Empty(restored.Model.Right);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"Profile\":\"other\",\"Model\":{}}")]
    [InlineData("{\"Profile\":\"original\",\"Model\":{\"Value\":10}}")]
    [InlineData("{\"Profile\":\"original\",\"Model\":{\"Left\":[0.2]}}")]
    [InlineData("{\"Profile\":\"original\",\"Model\":{\"Right\":null}}")]
    public void RejectsForeignOrOutOfBoundsState(string raw)
        => Assert.Throws<InvalidDataException>(() => RotationGainSession.Decode(raw, "original"));

    private static async Task<WaypointTransition> Start(RotationGainSession session, int angle, RunnerContext runner)
    {
        var t = new WaypointTransition(true, (1, runner.SuspendVersion), "测试", 0, 2, runner, TimeProvider.System,
            _ => false, (_, _) => Task.CompletedTask, angle, true, learning: session);
        await t.AfterCheckAsync(true, AvatarSwitchInput.None, default);
        t.RecordPosition(1, 2, 3, 4, false);
        t.BeginRotationAttempt();
        t.ObserveCamera(0, 0, -30, .9f, false, 1920, 1080, 1, default);
        return t;
    }

    [Theory]
    [InlineData(0, 312, 260)]
    [InlineData(90, 312, 260)]
    public async Task LearnedGainDoesNotEnableForwardOrReplaceDelay(int threshold, int reference, int learned)
    {
        using var session = Session();
        var runner = new RunnerContext();
        var t = await Start(session, threshold, runner);
        Assert.Equal(threshold > 0, t.KeepRequested);
        Assert.Equal(reference, t.GetRotationDx(60, -30, .9f, 1));
        session.Model.Value = .1152;
        var next = await Start(session, threshold, runner);
        Assert.Equal(learned, next.GetRotationDx(60, -30, .9f, 1));
        next.BeginRotationAttempt();
        Assert.Equal(60, next.GetRotationDx(60, -30, .9f, 1));
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task OnlyFirstInputUsesLearnedGain(int sign)
    {
        using var session = Session();
        session.Model.Value = .100;
        var turn = await Start(session, 0, new RunnerContext());
        Assert.False(turn.KeepRequested);
        Assert.Equal(1200 * sign, turn.GetRotationDx(600 * sign, -150 * sign, .9f, 1));
        Assert.Equal(280 * sign, turn.GetRotationDx(480 * sign, -120 * sign, .9f, 1));
        var small = await Start(session, 0, new RunnerContext());
        Assert.Equal(300 * sign, small.GetRotationDx(60 * sign, -30 * sign, .9f, 1));
        for (int i = 0; i < 2; i++) Assert.Equal(0, small.GetRotationDx(60 * sign, -30 * sign, .9f, 1));
        Assert.Equal(232 * sign, small.GetRotationDx(60 * sign, -30 * sign, .9f, 1));
    }

    [Theory]
    [InlineData(19.5, 1, true, 148)]
    [InlineData(20, 1, false, 208)]
    [InlineData(115, 1, false, 1198)]
    [InlineData(116, 1, false, 400)]
    [InlineData(116, 1, true, 1200)]
    [InlineData(160, 1, true, 1200)]
    [InlineData(160.5, 1, true, 400)]
    [InlineData(30, 1.25, true, 290)]
    public void BoundedFirstStepRequiresCalibratedRange(float angle, double dpi, bool stopped, int expected)
    {
        var rotation = new PathRotation();
        Assert.Equal(expected, rotation.Next(60, -angle, dpi, .096, stopped));
    }

    [Theory]
    [InlineData(0.2, 100, true)]
    [InlineData(0.19, 90, false)]
    [InlineData(0.9, 101, false)]
    [InlineData(float.NaN, 10, false)]
    public void RejectsWeakOrOldTurnReadings(float confidence, double age, bool expected)
    {
        Assert.Equal(expected, PathRotation.ValidFrame(30, confidence, age));
        Assert.False(PathRotation.ValidFrame(float.NaN, confidence, age));
    }

    [Fact]
    public void WalkingTurnsKeepSeparateHistoryAndNeverAssumeARelease()
    {
        using var session = Session();
        session.Model.Value = .1;
        var runner = new RunnerContext();
        var walk = new WalkingRotation(session, runner);
        int? Step(float target, float diff, double time)
            => walk.Next(target, diff, .9f, -2 * diff, 1, 1920, 1080, time, 5, runner.SuspendVersion, true);
        Assert.Equal(300, Step(359, -30, 0));
        Assert.Null(Step(1, -30, 15));
        Assert.Equal(0, Step(2, -30, 65));
        Assert.Equal(0, Step(3, -30, 130));
        Assert.Equal(232, Step(4, -30, 205));
        Assert.Equal(-60, Step(4, 30, 270));
        Assert.Equal(60, Step(4, -30, 340));
        Assert.Null(Step(4, 2, 410));
        Assert.Equal(-400, Step(4, 150, 470));
        Assert.Empty(session.Model.Left);
        Assert.Empty(session.Model.Right);
    }

    [Theory]
    [InlineData("pause")]
    [InlineData("focus")]
    [InlineData("skill")]
    [InlineData("jump")]
    [InlineData("gap")]
    [InlineData("position")]
    [InlineData("confidence")]
    [InlineData("viewport")]
    public void WalkingDoesNotRepeatEstimateAfterInterruption(string reason)
    {
        var bound = true;
        using var session = Session(bound: () => bound);
        var runner = new RunnerContext();
        var walk = new WalkingRotation(session, runner);
        int? Step(double time, float confidence = .9f, bool valid = true, float target = 30)
            => walk.Next(target, -30, confidence, 60, 1, 1920, 1080, time, 5, runner.SuspendVersion, valid);
        Assert.Equal(312, Step(10));
        switch (reason)
        {
            case "pause": runner.IsSuspend = true; Assert.Null(Step(80)); runner.IsSuspend = false; break;
            case "focus": bound = false; Assert.Null(Step(80)); bound = true; break;
            case "skill":
                var channel = new SendInputChannel();
                var watch = WaypointTransition.BeginHurryWatch(channel, null, walk);
                channel.RecordSendAttempt();
                WaypointTransition.EndHurryWatch(watch!.Value, channel, false, null, walk);
                break;
            case "jump": Assert.Equal(60, Step(80, target: 50)); break;
            case "gap": Assert.Equal(60, Step(370)); break;
            case "position": Assert.Null(Step(80, valid: false)); break;
            case "confidence": Assert.Null(Step(80, confidence: .1f)); break;
            case "viewport": session.InvalidateViewport(null, EventArgs.Empty); break;
        }
        Assert.Equal(60, Step(reason == "gap" ? 430 : 150));
    }

    [Fact]
    public async Task AbnormalPositionOrCancelLeavesNoSample()
    {
        using var session = Session();
        session.Model.Value = .0768;
        var t = await Start(session, 0, new RunnerContext());
        t.DiscardLearning("定位异常");
        Assert.Equal(60, t.GetRotationDx(60, -30, .9f, 1));
        t.FinishLearning(true, default);
        var canceled = await Start(session, 0, new RunnerContext());
        canceled.ObserveCamera(150, 30, 0, .9f, true, 1920, 1080, 1, new CancellationToken(true));
        Assert.Equal(60, canceled.GetRotationDx(60, -30, .9f, 1));
        Assert.Empty(session.Model.Right);
    }

    [Fact]
    public void RequiresMovementBetweenQuietFrames()
    {
        var sample = new RotationObservation();
        sample.Frame(0, 0, -38, .9, false);
        sample.Sent(400, 1, 5);
        sample.Frame(155, 38, 0, .9, true, 42);
        sample.Frame(275, 38, 0, .9, true, 42);
        sample.Frame(375, 38, 0, .9, true, 41.9);
        Assert.Null(sample.Result);
        sample.Frame(475, 38, 0, .9, true, 41);
        Assert.Equal(.095, sample.Result!.Value, 8);
    }

    [Fact]
    public void SendVersionIsLocalAndCountsConcurrentAttempts()
    {
        var channel = new SendInputChannel();
        var other = new SendInputChannel();
        Parallel.For(0, 1000, _ => channel.RecordSendAttempt());
        Assert.Equal(1000L, channel.SendVersion);
        Assert.Equal(0L, other.SendVersion);
    }

    [Theory]
    // 自动选到玛薇卡后，短距或冷却只检查条件，既未发指令也未接管，允许保留样本。
    [InlineData(false, 0, false, false, true)]
    [InlineData(true, 0, false, false, true)]
    // 切人或技能已经发出，即便允许继续通用移动也必须丢弃。
    [InlineData(false, 1, false, false, false)]
    [InlineData(true, 1, false, false, false)]
    [InlineData(true, 3, false, false, false)]
    [InlineData(true, 0, true, false, false)]
    [InlineData(true, 0, false, true, false)]
    public async Task HurryOnlyKeepsUndisturbedSamples(bool stable, int sends, bool tookOver, bool replaced, bool eligible)
    {
        using var session = Session();
        var runner = new RunnerContext();
        var transition = new WaypointTransition(true, (1, runner.SuspendVersion), "测试", 0, 2, runner, TimeProvider.System,
            _ => false, (_, _) => Task.CompletedTask, 0, true, learning: session);
        await transition.AfterCheckAsync(true, AvatarSwitchInput.None, default);
        transition.RecordPosition(1, 2, 3, 4, false);
        transition.BeginRotationAttempt();
        const double now = 1000;
        transition.ObserveCamera(now, 0, -38, .9f, false, 1920, 1080, 1, default);
        transition.ObserveInput(400, 1, now + 5);
        transition.ObserveDistance(30);
        transition.ObserveCamera(now + 160, 38, 0, .9f, true, 1920, 1080, 1, default);
        void Settle()
        {
            transition.ObserveDistance(29);
            transition.ObserveCamera(now + 285, 38, 0, .9f, true, 1920, 1080, 1, default);
        }
        if (stable) Settle();
        var channel = new SendInputChannel();
        // 只模拟尝试次数，窗口外的原行进指令不算作技能干扰。测试不发真实输入。
        channel.RecordSendAttempt();
        var watch = WaypointTransition.BeginHurryWatch(channel, transition, null);
        Assert.True(watch.HasValue);
        for (var i = 0; i < sends; i++) channel.RecordSendAttempt();
        WaypointTransition.EndHurryWatch(watch.Value, replaced ? new SendInputChannel() : channel, tookOver, transition, null);
        channel.RecordSendAttempt();
        if (!stable) Settle();
        transition.FinishLearning(true, default);
        Assert.Equal(eligible ? 1 : 0, session.Model.Right.Count);
    }

    [Fact]
    public void ViewportChangeRevokesExistingObservationsAndSave()
    {
        using (var session = Session())
        {
            session.Finish(Stable(), true);
            session.InvalidateViewport(null, EventArgs.Empty);
            Assert.False(session.Matches(1920, 1080, 1));
            session.Finish(Stable(), true);
            Assert.Single(session.Model.Right);
        }
        Assert.False(Directory.Exists(_path));
    }

    [Fact]
    public void ExplicitProcessBindsSettingsIndependentlyOfOtherClients()
    {
        Assert.Equal(GenshinRegistryType.Chinese, RotationGainSession.RegistryFor("YuanShen"));
        Assert.Equal(GenshinRegistryType.Global, RotationGainSession.RegistryFor("GenshinImpact"));
        Assert.Null(RotationGainSession.RegistryFor("other"));
    }

    [Fact]
    public void IsolatesWgcHdrFromStandardAndFallback()
    {
        using var standard = new GraphicsCapture();
        using var hdr = new GraphicsCapture(true);
        var normal = RotationGainSession.CaptureKey(standard);
        Assert.NotEqual(normal, RotationGainSession.CaptureKey(hdr));
        Assert.Equal("WgcHdr", RotationGainSession.CaptureKey(hdr));
        Assert.NotEqual(normal, RotationGainSession.WgcKey(true, false));
        Assert.NotEqual(RotationGainSession.CaptureKey(hdr), RotationGainSession.WgcKey(true, false));
    }
}
