using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask.BlackMapNavigation;
using Vanara.PInvoke;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.BlackMapNavigation.MapTargetDetector;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class BlackMapNavigationTests
{
    private readonly SingleNodeNavigator _navigator = new(0, Star, new BlackMapLeg(default, "path", "walk", null, null));

    public BlackMapNavigationTests()
    {
        Step(0);
    }

    private NodeCommand Step(long time, MapTarget? target = null, float camera = 0, float confidence = 1) =>
        _navigator.Step(time, "主界面", target == null ? [] : [target], camera, confidence, 1);

    private static MapTarget Target(double distance, double angle = 0, bool wave = true, string kind = Star) =>
        new(kind, 168 + (int)distance, 125, kind == Star ? 20 : 0, 22, .92)
        {
            Tracking = true,
            Distance = distance,
            Angle = angle,
            Wave = wave ? new Ripple(168 + (int)distance, 125, 24, .89, distance, angle) : null
        };

    [Theory]
    [InlineData(310, 315, 'W')]
    [InlineData(345, 75, 'D')]
    [InlineData(45, 225, 'S')]
    [InlineData(10, 280, 'A')]
    [InlineData(355, 15, 'W')]
    [InlineData(0, 46, 'D')]
    [InlineData(0, 314, 'A')]
    public void Adjust_UsesOneCameraRelativeKeyPerWave(float camera, double angle, char expected)
    {
        var target = Target(8, angle, kind: StandaloneRipple);
        var command = Step(300, target, camera);
        Assert.Equal(expected, command.AlignKey);
        if (command.TapKey == null)
        {
            Assert.False(command.HoldW);
            Assert.NotEqual(0, command.MouseDx);
            camera = (float)((camera + command.AlignError!.Value + 360) % 360);
            command = Step(400, target, camera);
        }
        Assert.Equal(expected, command.TapKey);
        Assert.Equal(1150, command.TapMs);
        Assert.Equal(8d, command.TapDistance);
        Assert.False(command.HoldW);
        Assert.Equal(0, command.MouseDx);
        Assert.Null(Step(450, target, camera).TapKey);
        Assert.Null(Step(600).TapKey);
        Assert.Null(Step(800, target, camera).TapKey);
        Assert.Equal(expected, Step(2300, target, camera).TapKey);
    }

    [Fact]
    public void Adjust_VisibleIconWalksUntilEightPixels()
    {
        Assert.True(Step(300, Target(25)).HoldW);
        Assert.True(Step(500, Target(14)).HoldW);
        Assert.True(Step(700, Target(8.1)).HoldW);
        var wait = Step(900, Target(8, wave: false));
        Assert.False(wait.HoldW);
        Assert.Null(wait.TapKey);
        var tap = Step(1100, Target(8));
        Assert.Equal('W', tap.TapKey);
        Assert.Equal(1150, tap.TapMs);
    }

    [Fact]
    public void Occlusion_ApproachesUsingConfirmedWavesUntilEightPixels()
    {
        Assert.True(Step(300, Target(32)).HoldW);
        Assert.True(Step(450, Target(15.1)).HoldW);
        Assert.True(Step(600).HoldW);
        var approach = Step(1200, Target(14.1, kind: StandaloneRipple));
        Assert.True(approach.HoldW);
        Assert.Null(approach.TapKey);
        Assert.True(Step(3100).HoldW);
        Assert.True(Step(3200, Target(8.1, kind: StandaloneRipple)).HoldW);
        var pulse = Step(5200, Target(7.2, 90, kind: StandaloneRipple));
        Assert.Equal('D', pulse.TapKey);
        Assert.Equal(1050, pulse.TapMs);
        Assert.False(pulse.HoldW);
        Assert.False(Step(5400, Target(19, wave: false)).HoldW);
        Assert.Equal("微调波纹定位超时", Step(10300).State);
    }

    [Fact]
    public void Occlusion_NoFreshWaveCannotAdvanceOrArrive()
    {
        Assert.True(Step(300, Target(15)).HoldW);
        var unconfirmed = Target(2, kind: StandaloneRipple);
        unconfirmed.Tracking = false;
        unconfirmed.Candidate = unconfirmed.Wave;
        unconfirmed.Wave = null;
        var suspect = Step(1700, unconfirmed);
        Assert.True(suspect.HoldW);
        Assert.False(suspect.Arrived);
        var lost = Step(2700);
        Assert.False(lost.HoldW);
        Assert.Null(lost.TapKey);
        Assert.Equal("追踪目标丢失", Step(5300).State);
    }

    [Fact]
    public void Adjust_UsesWaveCenterEvenWhenIconIsStillVisible()
    {
        var icon = Target(8);
        icon.Wave = new Ripple(168, 132, 22, .9, 7, 90);
        Assert.Equal('D', Step(300, icon).TapKey);
        Assert.Null(Step(800, Target(5, wave: false)).TapKey);
        var arrival = Step(2300, Target(2, kind: StandaloneRipple));
        Assert.True(arrival.Finished);
        Assert.Equal(2d, arrival.Distance);
        Assert.Null(arrival.TapKey);
        Assert.False(arrival.HoldW);
        Assert.Equal(0, arrival.MouseDx);
    }

    [Fact]
    public void Adjust_RequiresReliableCameraAndCurrentWave()
    {
        Assert.Null(Step(300, Target(7), confidence: .1f).TapKey);
        Assert.Null(Step(450, Target(7, wave: false)).TapKey);
        Assert.Equal('W', Step(600, Target(7)).TapKey);
        var changed = Step(2300, Target(7, kind: Statue));
        Assert.True(changed.Finished);
        Assert.Null(changed.TapKey);
    }

    [Theory]
    [InlineData(33.7, 'W', 33.7f, 1)]
    [InlineData(56.3, 'D', 326.3f, -1)]
    [InlineData(146.3, 'S', 326.3f, -1)]
    [InlineData(303.7, 'A', 33.7f, 1)]
    [InlineData(359, 'W', 359f, -1, 10f)]
    [InlineData(186, 'S', 6f, 1)]
    public void Adjust_AlignsNearestAxisBeforeTap(double bearing, char key, float aligned, int sign, float start = 0)
    {
        var turn = Step(300, Target(7.2, bearing), start);
        Assert.Equal(key, turn.AlignKey);
        Assert.Equal(sign, Math.Sign(turn.MouseDx));
        Assert.InRange(Math.Abs(turn.MouseDx), 1, 60);
        Assert.Null(turn.TapKey);
        Assert.False(turn.HoldW);
        // 圆环消失后，本圈内可用新识别的相机朝向完成对齐。时长按转向后的轴向投影计算。
        var press = Step(460, camera: aligned);
        Assert.Equal(key, press.TapKey);
        Assert.Equal(7.2, press.TapDistance);
        Assert.Equal(1050, press.TapMs);
        Assert.Equal(0, press.MouseDx);
        Assert.Null(Step(600, Target(7.2, bearing), aligned).TapKey);
    }

    [Fact]
    public void Adjust_DiscardsExpiredAlignmentAndRequiresLiveCamera()
    {
        Assert.NotEqual(0, Step(300, Target(6, 30)).MouseDx);
        var low = Step(460, camera: 30, confidence: .1f);
        Assert.Null(low.TapKey);
        Assert.Equal(0, low.MouseDx);
        Assert.Null(Step(1200, camera: 30).TapKey);
        var next = Step(2300, Target(6, 120), 30);
        Assert.Equal('D', next.TapKey);
        Assert.Equal(900, next.TapMs);
    }

    [Fact]
    public void Adjust_CenterReachedOrSceneHiddenCancelsPendingTurn()
    {
        Assert.NotEqual(0, Step(300, Target(7, 25)).MouseDx);
        var pause = _navigator.Step(410, "其他", [], null, null, 1);
        Assert.False(pause.HoldW);
        Assert.Equal(0, pause.MouseDx);
        Step(580);
        Assert.Null(Step(900, camera: 25).TapKey);
        Assert.NotEqual(0, Step(1100, Target(7, 35)).MouseDx);
        var reached = Step(1250, Target(2, 35), 35);
        Assert.True(reached.Arrived);
        Assert.Null(reached.TapKey);
        Assert.Equal(0, reached.MouseDx);
    }

    [Fact]
    public void Adjust_RejectsEdgeRippleAndDoesNotStackAnotherPressWhileMoving()
    {
        Assert.True(Step(300, Target(15.2)).HoldW);
        var noise = Step(500, Target(89, kind: StandaloneRipple));
        Assert.Null(noise.TapKey);
        Assert.False(noise.HoldW);
        var turn = Step(1000, Target(7, 291, kind: StandaloneRipple), 299);
        Assert.True(turn.MouseDx < 0);
        Assert.Null(turn.TapKey);
        var press = Step(1160, camera: 291);
        Assert.Equal('W', press.TapKey);
        Assert.Equal(7, press.TapDistance);
        Assert.Equal(1025, press.TapMs);
        var busy = _navigator.Step(3000, "主界面", [Target(8, 90)], 0, 1, 1, tapInProgress: true);
        Assert.Null(busy.TapKey);
        Assert.False(busy.HoldW);
        Assert.Equal(0, busy.MouseDx);
        Assert.True(Step(5000, Target(2, kind: StandaloneRipple)).Arrived);
    }

    [Fact]
    public void FarLoss_DoesNotEnterAdjustment()
    {
        Assert.True(Step(300, Target(32)).HoldW);
        Assert.Null(Step(600).TapKey);
        Assert.Equal("追踪目标丢失", Step(3200).State);
    }

    private static void PlaceIcon(Mat frame, string name, int left, int top)
    {
        var path = Path.Combine(AppContext.BaseDirectory, "GameTask", "BlackMapNavigation", "Assets", "1920x1080", name + ".png");
        using var icon = Cv2.ImRead(path, ImreadModes.Grayscale);
        Assert.False(icon.Empty());
        using var area = new Mat(frame, new Rect(left, top, icon.Width, icon.Height));
        icon.CopyTo(area);
    }

    [Fact]
    public void MapChoicesUseTopMatchingRowAndIgnoreMapIconsWithoutLabels()
    {
        using var image = new Mat(1080, 1920, MatType.CV_8UC1, Scalar.All(38));
        using var panel = new MapMarkerPanel();
        PlaceIcon(image, "PinChoiceStar", 1271, 490);
        Assert.Equal(PinState.Map, panel.Read(image, PinState.ExistingStar).State);
        PlaceIcon(image, "PinChoiceStatue", 1323, 567);
        PlaceIcon(image, "PinChoiceStar", 1271, 638);
        PlaceIcon(image, "PinChoiceStar", 1271, 712);
        PlaceIcon(image, "PinChoiceStatue", 1323, 789);
        Cv2.Rectangle(image, new Rect(1330, 650, 35, 20), Scalar.All(248), -1);
        Cv2.Rectangle(image, new Rect(1330, 724, 35, 20), Scalar.All(248), -1);
        // 让下方行匹配得更准，仍必须优先点击上方行。
        Cv2.Rectangle(image, new Rect(1294, 655, 4, 4), Scalar.All(80), -1);
        Cv2.Rectangle(image, new Rect(1330, 578, 6, 6), Scalar.All(80), -1);
        Assert.Equal(new PinScreen(PinState.ChooseStar, new Point(1356, 660)), panel.Read(image, PinState.ExistingStar));
        Assert.Equal(new PinScreen(PinState.ChooseStatue, new Point(1356, 586)), panel.Read(image, PinState.StatueDetails));
        Assert.Equal(PinState.Map, panel.Read(image, PinState.Create).State);
        PlaceIcon(image, "PinDeleteSuccess", 896, 521);
        Assert.Equal(PinState.DeleteSuccess, panel.Read(image).State);
    }

    [Fact]
    public void LayerIconsUseBodyCenterWithoutDuplicatingOverlappingTemplates()
    {
        using var image = new Mat(1080, 1920, MatType.CV_8UC1, Scalar.All(38));
        PlaceIcon(image, "MapStarLayer", 310, 410);
        PlaceIcon(image, "MapStatueCore", 357, 427);
        PlaceIcon(image, "MapWaypointCore", 450, 550);
        string[] statues = ["MapStatueLayer", "MapStatueLayerBlue", "MapStatueLockedLayer"];
        string[] waypoints = ["MapWaypointLayer", "MapWaypointLockedLayer", "MapWaypointLayerBlue", "MapWaypointLockedLayerBlue"];
        for (int i = 0; i < statues.Length; i++) PlaceIcon(image, statues[i], 600 + 100 * i, 410);
        for (int i = 0; i < waypoints.Length; i++) PlaceIcon(image, waypoints[i], 600 + 100 * i, 600);

        using var detector = new MapTargetDetector(new BlackMapNavigationConfig { MapRipples = false });
        var hits = detector.Detect(image, true, default, 0);
        Assert.Equal(10, hits.Count);
        void Check(string kind, int x, int y) =>
            Assert.Single(hits, t => t.Kind == kind && Math.Abs(t.X - x) <= 1 && Math.Abs(t.Y - y) <= 1);
        Check(Star, 325, 427);
        Check(Statue, 368, 453);
        Check(Waypoint, 462, 568);
        for (int i = 0; i < statues.Length; i++) Check(Statue, 614 + 100 * i, 427);
        for (int i = 0; i < waypoints.Length; i++) Check(Waypoint, 611 + 100 * i, 614);
    }

    [Fact]
    public void MiniLayerStarUsesBodyForDirectionAndHonorsSwitch()
    {
        using var image = new Mat(212, 212, MatType.CV_8UC1, Scalar.All(38));
        PlaceIcon(image, "MiniStarLayer", 173, 45);
        var config = new BlackMapNavigationConfig { MiniRipples = false, MiniStatues = false };
        using var detector = new MapTargetDetector(config);
        var rect = new Rect(0, 0, 212, 212);
        var star = Assert.Single(detector.Detect(image, false, rect, 0));
        Assert.Equal((Star, 180, 55), (star.Kind, star.X, star.Y));
        Assert.InRange(star.Distance!.Value, 89, 91);
        config.MiniStars = false;
        Assert.Empty(detector.Detect(image, false, rect, 200));
    }

    [Theory]
    [InlineData("MiniStatueLayer", 170, 43)]
    [InlineData("MiniStatueLayerLight", 180, 55)]
    public void MiniLayerStatueUsesBodyCenterEvenAtEdge(string template, int x, int y)
    {
        using var image = new Mat(212, 212, MatType.CV_8UC1, Scalar.All(38));
        PlaceIcon(image, template, x - 10, y - 15);
        var config = new BlackMapNavigationConfig { MiniRipples = false };
        using var detector = new MapTargetDetector(config);
        var rect = new Rect(0, 0, 212, 212);
        var statue = Assert.Single(detector.Detect(image, false, rect, 0));
        Assert.Equal((Statue, x, y), (statue.Kind, statue.X, statue.Y));
        Assert.True(statue.Edge);
        config.MiniStatues = false;
        Assert.Empty(detector.Detect(image, false, rect, 200));
        Assert.Equal(Statue, Assert.Single(detector.Detect(image, false, rect, 400, navigating: true)).Kind);
    }

    [Fact]
    public async Task Tap_CancellationReleasesExactlyThePressedKey()
    {
        using var cancel = new CancellationTokenSource();
        var keyboard = new RecordingKeyboard();
        var tap = BlackMapNavigationTask.TapAsync(keyboard, 'A', 2100, cancel.Token);
        Assert.Equal([User32.VK.VK_A], keyboard.Down);
        Assert.Empty(keyboard.Up);
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => tap);
        Assert.Equal([User32.VK.VK_A], keyboard.Up);
    }

    private sealed class RecordingKeyboard : IKeyboardInput
    {
        public List<User32.VK> Down { get; } = [];
        public List<User32.VK> Up { get; } = [];
        public IKeyboardInput KeyDown(User32.VK key) { Down.Add(key); return this; }
        public IKeyboardInput KeyUp(User32.VK key) { Up.Add(key); return this; }
        public IKeyboardInput KeyPress(User32.VK key) => throw new NotSupportedException();
        public IKeyboardInput Sleep(int ms) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(5, -13)]
    [InlineData(7, 18)]
    [InlineData(8, -8)]
    [InlineData(0, 0)]
    [InlineData(-68, 28)]
    [InlineData(89, 0)]
    public void MiniRipple_FindsCircleWithoutIcon(int dx, int dy)
    {
        using var mini = new Mat(212, 212, MatType.CV_8UC1, Scalar.All(45));
        Cv2.Circle(mini, 106 + dx, 106 + dy, 24, Scalar.All(170), 2, LineTypes.AntiAlias);
        var wave = FindMiniRipple(mini, new Rect(62, 19, 212, 212), 1);
        Assert.NotNull(wave);
        Assert.InRange(wave.X, 168 + dx - 1, 168 + dx + 1);
        Assert.InRange(wave.Y, 125 + dy - 1, 125 + dy + 1);
        Assert.InRange(wave.Distance!.Value, Math.Sqrt(dx * dx + dy * dy) - 1.5, Math.Sqrt(dx * dx + dy * dy) + 1.5);
    }
}
