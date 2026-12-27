using System;
using System.Threading;
using System.Threading.Tasks;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.Model.Assets;
using Fischless.GameCapture;
using OpenCvSharp;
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

    [Fact]
    public void BeforeRequiresTwoDistinctFreshReadyFrames()
    {
        var gate = new Before();
        Assert.False(gate.Feed(Frame(1)));
        Assert.False(gate.Feed(Frame(81, id: 1)));
        Assert.False(gate.Feed(Frame(161, cost: 201)));
        Assert.False(gate.Feed(Frame(380)));
        Assert.False(gate.Feed(Frame(460, Signal.Unknown)));
        Assert.False(gate.Feed(Frame(540)));
        Assert.False(gate.Feed(Frame(850)));
        Assert.False(gate.Feed(Frame(902)));
        Assert.True(gate.Feed(Frame(980)));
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
        foreach (var invalid in new[] { Signal.Lit, Signal.Unknown, Signal.Conflict })
            Assert.Equal(Decision.Stop, Decide(Frame(70), Frame(150), Frame(220, invalid), Frame(300), Frame(400), Frame(520)));
        Assert.Equal(Decision.Stop, Decide(Frame(70), Frame(150), Frame(240), Frame(480), Frame(550)));
        Assert.Equal(Decision.Stop, Decide(Frame(70, id: 1), Frame(225, id: 1), Frame(372, id: 1), Frame(506, id: 1)));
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
