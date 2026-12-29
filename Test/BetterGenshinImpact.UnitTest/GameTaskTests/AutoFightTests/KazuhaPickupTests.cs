using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.Model.Assets;
using Fischless.GameCapture;
using OpenCvSharp;
using ReadyCheck = BetterGenshinImpact.GameTask.AutoFight.KazuhaPickup.ReadyCheck;
using static BetterGenshinImpact.GameTask.AutoFight.KazuhaPickupPolicy;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

public class KazuhaPickupTests
{
    private const string ReadyIcon = "S Kazuha 01 nocd";
    private const string CdIcon = "S Kazuha 01 cd";

    [Theory]
    [InlineData(ReadyIcon, .99f, false, "", 0f, false, "Ready")]
    [InlineData(ReadyIcon, .99f, false, "", 0f, true, "Lit")]
    [InlineData(ReadyIcon, .8f, false, "", 0f, false, "Unknown")]
    [InlineData(CdIcon, .99f, false, "", 0f, true, "Cooldown")]
    [InlineData(CdIcon, .78f, false, "", 0f, false, "Conflict")]
    [InlineData("", 0f, true, CdIcon, .99f, false, "Air")]
    [InlineData("", 0f, true, "", 0f, false, "Conflict")]
    [InlineData("", 0f, false, CdIcon, .99f, false, "Conflict")]
    [InlineData(ReadyIcon, .97f, true, CdIcon, .99f, false, "Conflict")]
    [InlineData("S Kazuha 02 nocd", .99f, false, "", 0f, false, "Unknown")]
    [InlineData("S Venti 01 cd", .99f, false, "", 0f, false, "Unknown")]
    public void GroundAndShiftedLayoutsRequireConsistentEvidence(string ground, float score, bool space,
        string right, float rightScore, bool ring, string expected)
    {
        Assert.Equal(expected, Classify(ground, score, space, right, rightScore, ring).ToString());
    }

    [Theory]
    [InlineData(1920, 1080, 1600, 904, 320, 152)]
    [InlineData(1600, 900, 1334, 754, 266, 126)]
    [InlineData(1280, 720, 1067, 603, 213, 101)]
    public void RingIsMeasuredRelativeToTheBottomRight(int w, int h, int x, int y, int width, int height)
    {
        Assert.Equal(new Rect(x, y, width, height), HudRect(new CaptureSize(w, h)));
        using var hud = new Mat(152, 320, MatType.CV_8UC3, Scalar.Black);
        Assert.False(HasRing(hud));
        Cv2.Circle(hud, new Point(99, 88), 33, Scalar.White, 4);
        using var scaled = hud.Resize(new Size(width, height));
        Assert.True(HasRing(scaled));
    }

    private static Sample Frame(int ms, Signal signal = Signal.Ready, int? id = null, int cost = 4) =>
        new(signal, id ?? ms, ms * 1000L, (ms + cost) * 1000L);

    [Theory]
    [InlineData(ReadyIcon, .90f, true)]
    [InlineData(ReadyIcon, .99f, true)]
    [InlineData(ReadyIcon, .8999f, false)]
    [InlineData(CdIcon, .99f, false)]
    [InlineData("S Kazuha 02 nocd", .99f, false)]
    [InlineData("S Venti 01 nocd", .99f, false)]
    [InlineData("", 0f, false)]
    public void OneReadyIconAtThresholdIsEnoughToPress(string name, float score, bool expected)
    {
        Assert.Equal(expected, IsReadyToPress(name, score));
    }

    [Theory]
    [InlineData(0, 0, 3000)]
    [InlineData(2.5, 2700, 3000)]
    [InlineData(6.8, 7000, 3000)]
    [InlineData(8.8, 9000, 1000)]
    [InlineData(9.8, 10000, 0)]
    [InlineData(12, 10000, 0)]
    public void CooldownAndIconWaitShareTenSeconds(double seconds, int cooldownMs, int iconMs)
    {
        var waited = KazuhaPickup.ReadyWait.CooldownDelayMs(seconds);
        Assert.Equal(cooldownMs, waited);
        Assert.Equal(iconMs, KazuhaPickup.ReadyWait.IconDeadlineMs(waited) - waited);
    }

    [Fact]
    public async Task CancelDuringRecordedCooldownEndsTheWait()
    {
        using var source = new CancellationTokenSource();
        var ready = new KazuhaPickup.ReadyWait();
        var pending = ready.WaitCooldownAsync(9000, source.Token);
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public async Task FirstReadyFrameEndsTheWait(int readyAt)
    {
        var frames = 0;
        var ready = new KazuhaPickup.ReadyWait();
        Assert.True(await ready.WaitAsync(context =>
        {
            Assert.Null(context);
            var score = ++frames == readyAt ? .90f : .89f;
            return IsReadyToPress(ReadyIcon, score) ? ReadyCheck.Ready : ReadyCheck.Wait;
        }, () => true, () => throw new InvalidOperationException(), default));
        Assert.Equal(readyAt, frames);
    }

    [Fact]
    public async Task CooldownWithTwoAndAHalfSecondsLeftCanFinishInTheWindow()
    {
        var ready = new KazuhaPickup.ReadyWait();
        var elapsed = Stopwatch.StartNew();
        Assert.True(await ready.WaitAsync(_ =>
        {
            var name = elapsed.ElapsedMilliseconds < 2500 ? CdIcon : ReadyIcon;
            return IsReadyToPress(name, .90f) ? ReadyCheck.Ready : ReadyCheck.Wait;
        }, () => true, () => throw new InvalidOperationException(), default));
    }

    [Fact]
    public async Task ReselectOnceThenReadANewFrameEvenWhenRetrying()
    {
        var ready = new KazuhaPickup.ReadyWait();
        var frames = 0;
        var switchedAt = 0;
        Assert.True(await ready.WaitAsync(context =>
        {
            frames++;
            if (context != null) return ReadyCheck.OtherAvatar;
            return switchedAt > 0 ? ReadyCheck.Ready : ReadyCheck.Wait;
        }, () => true, () =>
        {
            switchedAt = frames;
            return true;
        }, default));
        Assert.Equal(3, switchedAt);
        Assert.Equal(switchedAt + 1, frames);

        // 重试也要等新画面，持续未就绪时退出，不再切人。
        var elapsed = Stopwatch.StartNew();
        Assert.False(await ready.WaitAsync(context =>
        {
            Assert.Null(context);
            return ReadyCheck.Wait;
        }, () => true, () => throw new InvalidOperationException(), default));
        Assert.True(elapsed.ElapsedMilliseconds >= 3000);
    }

    [Fact]
    public async Task InterruptedReadCannotAllowSkillOrReselect()
    {
        var ready = new KazuhaPickup.ReadyWait();
        var context = new RunnerContext();
        var version = context.PauseVersion;
        Assert.False(await ready.WaitAsync(check =>
        {
            if (check == null) return ReadyCheck.Wait;
            context.IsSuspend = true;
            context.IsSuspend = false;
            return ReadyCheck.OtherAvatar;
        }, () => context.PauseVersion == version, () => throw new InvalidOperationException(), default));

        var held = false;
        Assert.False(await ready.WaitAsync(_ =>
        {
            held = true;
            return ReadyCheck.Ready;
        }, () => !held, () => throw new InvalidOperationException(), default));

        using var source = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ready.WaitAsync(_ =>
        {
            source.Cancel();
            return ReadyCheck.Ready;
        }, () => true, () => throw new InvalidOperationException(), source.Token));
    }

    private static Decision Decide(params Sample[] frames)
    {
        var gate = new After(0);
        foreach (var frame in frames)
        {
            var result = gate.Feed(frame);
            if (result != Decision.Wait) return result;
        }
        return Decision.Wait;
    }

    [Fact]
    public void OnlyFreshCooldownOrAirCanStartPlungeOnce()
    {
        var gate = new After(0);
        Assert.Equal(Decision.Plunge, gate.Feed(Frame(65, Signal.Cooldown)));
        Assert.Equal(Decision.Stop, gate.Feed(Frame(150, Signal.Cooldown)));
        Assert.Equal(Decision.Plunge, Decide(Frame(80, Signal.Lit), Frame(180, Signal.Unknown), Frame(270, Signal.Air)));
        Assert.Equal(Decision.Stop, Decide(Frame(38, Signal.Cooldown)));
        Assert.Equal(Decision.Stop, Decide(Frame(59, Signal.Cooldown, cost: 185)));
        Assert.Equal(Decision.Stop, Decide(Frame(620, Signal.Air, cost: 120)));
    }

    [Fact]
    public void OnlySustainedReadyReachesVerificationAfterHalfASecond()
    {
        Assert.Equal(Decision.Wait, Decide(Frame(70, Signal.Lit), Frame(150), Frame(230), Frame(360), Frame(499)));
        Assert.Equal(Decision.VerifyReady, Decide(Frame(70, Signal.Lit), Frame(150), Frame(230), Frame(360), Frame(500)));
        foreach (var invalid in new[] { Signal.Lit, Signal.Conflict })
            Assert.Equal(Decision.Stop, Decide(Frame(70), Frame(150), Frame(220, invalid), Frame(300), Frame(400), Frame(520)));
        Assert.Equal(Decision.Stop, Decide(Frame(70, id: 1), Frame(225, id: 1), Frame(372, id: 1),
            Frame(506, id: 1), Frame(620, id: 1), Frame(716, id: 1)));
    }

    [Fact]
    public void UnknownFrameRequiresThreeNewReadyFrames()
    {
        var gate = new After(0);
        foreach (var sample in new[] { Frame(70), Frame(150), Frame(240), Frame(330, Signal.Unknown), Frame(430), Frame(520) })
            Assert.Equal(Decision.Wait, gate.Feed(sample));
        Assert.Equal(Decision.VerifyReady, gate.Feed(Frame(610)));
        Assert.Equal(Decision.Stop, gate.Feed(Frame(695)));
    }

    [Fact]
    public void LongGapStartsANewSequenceAtTheCurrentFrame()
    {
        Assert.Equal(Decision.VerifyReady, Decide(Frame(80), Frame(290), Frame(500)));
        Assert.Equal(Decision.Wait, Decide(Frame(70), Frame(150), Frame(240), Frame(480), Frame(550)));
        Assert.Equal(Decision.VerifyReady, Decide(Frame(70), Frame(150), Frame(240), Frame(480), Frame(550), Frame(640)));
        Assert.Equal(Decision.VerifyReady, Decide(Frame(247), Frame(338), Frame(450), Frame(544)));
    }

    [Fact]
    public void LateObservationCanConfirmSuccessWithoutRetrying()
    {
        foreach (var success in new[] { Signal.Cooldown, Signal.Air })
            Assert.Equal(Decision.Plunge, Decide(Frame(100), Frame(240), Frame(390), Frame(510, Signal.Unknown),
                Frame(610, success)));
    }

    [Fact]
    public void VerificationMustFinishWithinTheReleaseWindow()
    {
        Assert.Equal(Decision.Wait, Decide(Frame(410, Signal.Unknown), Frame(510), Frame(605)));
        Assert.Equal(Decision.VerifyReady, Decide(Frame(410, Signal.Unknown), Frame(510), Frame(605), Frame(716)));
        Assert.Equal(Decision.Stop, Decide(Frame(410, Signal.Unknown), Frame(510), Frame(605), Frame(717)));
        Assert.Equal(Decision.Stop, Decide(Frame(510, Signal.Unknown), Frame(605), Frame(716)));
    }

    [Fact]
    public void RecheckCannotGrantAThirdAttempt()
    {
        foreach (var attempt in new[] { 1, 2, 3 })
        foreach (var decision in Enum.GetValues<Decision>())
        foreach (var current in new[] { true, false })
        foreach (var verified in new[] { true, false })
        {
            Assert.Equal(attempt == 1 && decision == Decision.VerifyReady && current && verified,
                MayRepeat(attempt, decision, current, verified));
        }
    }

    private sealed class CaptureStub(Func<GameCaptureFrame?> next) : IGameCapture
    {
        public bool IsCapturing => true;
        public int Calls { get; private set; }
        public GameCaptureFrame? Capture()
        {
            Calls++;
            if (Calls > 1) throw new InvalidOperationException("空帧不应重取");
            return next();
        }

        public void Start(nint hWnd, Dictionary<string, object>? settings = null) => throw new NotSupportedException();
        public void Stop() { }
        public void Dispose() { }
    }

    [Fact]
    public void EmptyFrameDoesNotRetryOrWaitForResume()
    {
        using var cancel = new CancellationTokenSource();
        var paused = false;
        using var source = new CaptureStub(() =>
        {
            paused = true;
            cancel.Cancel();
            return null;
        });
        Assert.ThrowsAny<OperationCanceledException>(() =>
            KazuhaPickup.CaptureOnce(source, () => !paused, cancel.Token));
        Assert.True(paused);
        Assert.Equal(1, source.Calls);

        using var empty = new CaptureStub(() => null);
        Assert.Null(KazuhaPickup.CaptureOnce(empty, () => true, default));
        Assert.Equal(1, empty.Calls);
    }

    [Fact]
    public void InvalidationDuringCaptureDiscardsTheRawFrame()
    {
        var active = true;
        using var image = new Mat(4, 4, MatType.CV_8UC3);
        using var source = new CaptureStub(() =>
        {
            active = false;
            return new GameCaptureFrame(image);
        });
        Assert.Null(KazuhaPickup.CaptureOnce(source, () => active, default));
        Assert.True(image.IsDisposed);
        Assert.Null(KazuhaPickup.CaptureOnce(source, () => active, default));
        Assert.Equal(1, source.Calls);
    }

    [Fact]
    public void CancelDuringCaptureReleasesTheRawFrame()
    {
        using var cancel = new CancellationTokenSource();
        using var image = new Mat(4, 4, MatType.CV_8UC3);
        using var source = new CaptureStub(() =>
        {
            cancel.Cancel();
            return new GameCaptureFrame(image);
        });
        Assert.ThrowsAny<OperationCanceledException>(() =>
            KazuhaPickup.CaptureOnce(source, () => true, cancel.Token));
        Assert.True(image.IsDisposed);
        Assert.Equal(1, source.Calls);
    }

    [Fact]
    public async Task ShortPauseInvalidatesTheActionEvenAfterResume()
    {
        var context = new RunnerContext();
        var version = context.PauseVersion;
        var released = 0;
        var completed = await KazuhaPickup.HoldAsync(() =>
        {
            context.IsSuspend = true;
            context.IsSuspend = false;
        }, () => released++, 800, () => version == context.PauseVersion, CancellationToken.None);
        Assert.False(completed);
        Assert.Equal(1, released);
    }

    [Fact]
    public async Task NeverPressWhenFocusIsLostAndAlwaysReleaseAfterCancellationOrError()
    {
        using var source = new CancellationTokenSource();
        var pressed = 0;
        var released = 0;
        Assert.False(await KazuhaPickup.HoldAsync(() => pressed++, () => released++, 35, () => false, source.Token));
        Assert.Equal(0, pressed);
        Assert.Equal(0, released);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            KazuhaPickup.HoldAsync(source.Cancel, () => released++, 800, () => true, source.Token));
        Assert.Equal(1, released);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            KazuhaPickup.HoldAsync(() => throw new InvalidOperationException(), () => released++, 35, () => true, default));
        Assert.Equal(2, released);
    }
}
