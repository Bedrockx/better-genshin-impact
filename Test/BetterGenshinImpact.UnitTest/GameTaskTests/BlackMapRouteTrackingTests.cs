using BetterGenshinImpact.GameTask.BlackMapNavigation;
using OpenCvSharp;
using static BetterGenshinImpact.GameTask.BlackMapNavigation.MapTargetDetector;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class BlackMapRouteTrackingTests
{
    private static readonly PinScreen StarButton = new(PinState.ExistingStar, new Point(1874, 931),
        Tracking: TrackButton.Start, TrackAt: new Point(1812, 1008));

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OnlyStartOnceAndRequireStopLabel(bool statue)
    {
        var panel = new RouteTrackingPanel(statue);
        var screen = StarButton with { State = statue ? PinState.StatueDetails : PinState.ExistingStar };
        Assert.Equal(TrackStep.Wait, panel.Advance(screen, false));
        Assert.Equal(TrackStep.ClickTrack, panel.Advance(screen, false));
        Assert.Equal(TrackStep.Wait, panel.Advance(screen, true));
        var stop = screen with { Tracking = TrackButton.Stop };
        Assert.Equal(TrackStep.Wait, panel.Advance(stop, false));
        Assert.Equal(TrackStep.Confirmed, panel.Advance(stop, false));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TrackingSelectsOnlyMatchingChoiceBeforeOpeningDetails(bool statue)
    {
        var panel = new RouteTrackingPanel(statue);
        var choice = new PinScreen(statue ? PinState.ChooseStatue : PinState.ChooseStar, new Point(1356, 734));
        var wrong = choice with { State = statue ? PinState.ChooseStar : PinState.ChooseStatue };
        Assert.Equal(TrackStep.Wait, panel.Advance(wrong, false));
        Assert.Equal(TrackStep.Wait, panel.Advance(wrong, false));
        Assert.Equal(TrackStep.Wait, panel.Advance(choice, false));
        Assert.Equal(TrackStep.ClickChoice, panel.Advance(choice, false));
        Assert.Equal(TrackStep.Wait, panel.Advance(choice, true));
        var screen = StarButton with { State = statue ? PinState.StatueDetails : PinState.ExistingStar };
        Assert.Equal(TrackStep.Wait, panel.Advance(screen, false));
        Assert.Equal(TrackStep.ClickTrack, panel.Advance(screen, false));
        Assert.Equal(TrackStep.Wait, panel.Advance(choice, true));
        Assert.Equal(TrackStep.Wait, panel.Advance(choice, true));
    }

    [Fact]
    public void NeverClickTeleportOrWrongType()
    {
        var panel = new RouteTrackingPanel(true);
        var teleport = StarButton with { State = PinState.StatueDetails, Tracking = TrackButton.Teleport };
        for (int i = 0; i < 3; i++) Assert.Equal(TrackStep.Wait, panel.Advance(StarButton, true));
        Assert.Equal(TrackStep.Wait, panel.Advance(teleport, false));
        Assert.Equal(TrackStep.Unavailable, panel.Advance(teleport, false));
        var unknown = teleport with { Tracking = TrackButton.Unknown };
        Assert.Equal(TrackStep.Wait, panel.Advance(unknown, false));
        Assert.Equal(TrackStep.Wait, panel.Advance(unknown, false));
        Assert.Equal(TrackStep.Unavailable, panel.Advance(unknown, true));
        var star = new RouteTrackingPanel(false);
        for (int i = 0; i < 4; i++) Assert.Equal(TrackStep.Wait, star.Advance(teleport, true));
    }

    [Fact]
    public void NextNodeMustBeNearProjectedPositionAndMatchKind()
    {
        var statue = new MapTarget(Statue, 1129, 849, 36, 54, .89);
        var star = new MapTarget(Star, 1127, 846, 32, 36, .97);
        var point = new Point(1128, 846);
        Assert.Same(statue, BlackMapMarkingTask.FindRouteTarget([star, statue], point, 1, true));
        Assert.Same(star, BlackMapMarkingTask.FindRouteTarget([star, statue], point, 1, false));
        var waypoint = star with { Kind = MapTargetDetector.Waypoint };
        Assert.Null(BlackMapMarkingTask.FindRouteTarget([star, waypoint], point, 1, true));
        Assert.Null(BlackMapMarkingTask.FindRouteTarget([statue], new Point(800, 700), 1, true));
    }

    private static MapTarget Target(double distance, string kind = Star) =>
        new(kind, 168 + (int)distance, 125, 20, 22, .97)
        {
            Tracking = true, Distance = distance, Angle = 0,
            Wave = new Ripple(168 + (int)distance, 125, 23, .96, distance, 0)
        };

    [Fact]
    public void WaitForPaimonWithoutInputThenReacquire()
    {
        var node = RouteNode("walk");
        node.Step(0, "主界面", [], 0, 1, 1);
        Assert.True(node.Step(360, "主界面", [Target(60)], 0, 1, 1).HoldW);
        foreach (var now in new[] { 500, 10000, 30499 })
        {
            var wait = node.Step(now, "其他", [], null, null, 1);
            Assert.False(wait.Finished);
            Assert.False(wait.HoldW);
            Assert.Null(wait.TapKey);
            Assert.Equal(0, wait.MouseDx);
        }
        Assert.False(node.Step(30500, "主界面", [], 0, 1, 1).HoldW);
        Assert.False(node.Step(30900, "主界面", [], 0, 1, 1).Finished);
        Assert.True(node.Step(31800, "主界面", [Target(50)], 0, 1, 1).HoldW);
    }

    [Fact]
    public void PaimonTimeoutAndManualStopAreNotArrivals()
    {
        var node = RouteNode("walk");
        node.Step(0, "主界面", [], 0, 1, 1);
        node.Step(600, "其他", [], null, null, 1);
        var cancel = node.Stop("手动中止");
        Assert.True(cancel.Finished);
        Assert.False(cancel.Arrived);
        var timeout = node.Step(30600, "其他", [], null, null, 1);
        Assert.True(timeout.Finished);
        Assert.False(timeout.Arrived);
        Assert.Equal("等待主界面恢复超时", timeout.State);
    }

    [Fact]
    public void OnlyConfirmedArrivalCanAdvance()
    {
        var node = new SingleNodeNavigator(0, Statue, new BlackMapLeg(default, "path", "walk", null, null));
        node.Step(0, "主界面", [], 0, 1, 1);
        Assert.False(node.Step(300, "主界面", [Target(2)], 0, 1, 1).Arrived);
        var statue = new SingleNodeNavigator(0, Statue, new BlackMapLeg(default, "path", "walk", null, null));
        statue.Step(0, "主界面", [], 0, 1, 1);
        Assert.True(statue.Step(300, "主界面", [Target(2, Statue)], 0, 1, 1).Arrived);
    }

    private static SingleNodeNavigator RouteNode(string mode, string type = "path")
    {
        var node = new SingleNodeNavigator(0, Star, new BlackMapLeg(default, type, mode, null, null));
        node.Step(0, "主界面", [], 0, 1, 1);
        return node;
    }

    [Theory]
    [InlineData("walk", false, false, false)]
    [InlineData("swim", false, false, false)]
    [InlineData("run", true, false, false)]
    [InlineData("dash", false, true, false)]
    [InlineData("jump", false, false, true)]
    [InlineData("fly", false, false, true)]
    public void MovementRequiresLockedTargetAndStopsBeforeAdjustment(string mode, bool sprint, bool dash, bool jump)
    {
        var node = RouteNode(mode);
        var turn = node.Step(300, "主界面", [Target(40)], 120, 1, 1);
        Assert.False(turn.HoldW || turn.HoldSprint || turn.Dash || turn.Jump);
        var moving = node.Step(500, "主界面", [Target(38)], 0, 1, 1);
        Assert.True(moving.HoldW);
        Assert.Equal((sprint, dash, jump), (moving.HoldSprint, moving.Dash, moving.Jump));
        var hidden = node.Step(600, "其他", [], null, null, 1);
        Assert.False(hidden.HoldW || hidden.HoldSprint || hidden.Dash || hidden.Jump);
        node.Step(800, "主界面", [], 0, 1, 1);
        var near = node.Step(1200, "主界面", [Target(7)], 90, 1, 1, flying: mode == "fly");
        Assert.Equal('A', near.TapKey);
        Assert.Equal(1025, near.TapMs);
        Assert.False(near.HoldW || near.HoldSprint || near.Dash || near.Jump);
        Assert.Equal(0, near.MouseDx);
    }

    [Fact]
    public void TimeoutUses240SecondsOfActiveNavigationAndResetsPerLeg()
    {
        var node = RouteNode("swim");
        Assert.True(node.Step(200000, "主界面", [Target(50)], 0, 1, 1).HoldW);
        node.Step(210000, "其他", [], null, null, 1);
        node.Step(230000, "主界面", [], 0, 1, 1);
        Assert.False(node.Step(259999, "主界面", [Target(50)], 0, 1, 1).Finished);
        var timeout = node.Step(260000, "主界面", [Target(50)], 0, 1, 1);
        Assert.True(timeout.Finished);
        Assert.False(timeout.Arrived || timeout.HoldW);
        Assert.Contains("240", timeout.State);
        Assert.False(RouteNode("jump").Step(300, "主界面", [Target(50)], 0, 1, 1).Finished);
    }

    [Fact]
    public void RepeatedInputsRespectPathingIntervalsAndAirborneStatus()
    {
        var dash = RouteNode("dash");
        var jump = RouteNode("jump");
        var fly = RouteNode("fly");
        NodeCommand Advance(SingleNodeNavigator node, int ms, bool flying = false) =>
            node.Step(ms, "主界面", [Target(50)], 0, 1, 1, flying: flying);
        Assert.True(Advance(dash, 300).Dash);
        Assert.False(Advance(dash, 1299).Dash);
        Assert.True(Advance(dash, 1301).Dash);
        Assert.True(Advance(jump, 300).Jump);
        Assert.False(Advance(jump, 499).Jump);
        Assert.True(Advance(jump, 500).Jump);
        Assert.True(Advance(fly, 300).Jump);
        Assert.False(Advance(fly, 580).Jump);
        Assert.False(Advance(fly, 610, true).Jump);
        Assert.True(Advance(fly, 950).Jump);
    }

    [Theory]
    [InlineData("path", 2.4, false)]
    [InlineData("path", 2.3, true)]
    [InlineData("path", 1.2, true)]
    [InlineData("path", 1, true)]
    [InlineData("target", 1, false)]
    [InlineData("target", 0.6, false)]
    [InlineData("target", 0, true)]
    public void ArrivalUsesImageCoordinatesAndStrictPathingThresholds(string type, double pixels, bool arrived)
    {
        var node = RouteNode("walk", type);
        Assert.Equal(20, node.ToMapDistance(6), 6);
        var command = node.Step(300, "主界面", [Target(pixels)], 0, 1, 1);
        Assert.Equal(arrived, command.Arrived);
        Assert.Equal(arrived, command.Finished);
        Assert.Equal(!arrived, command.TapKey.HasValue);
    }

    [Theory]
    [InlineData(60, 36, 1)]
    [InlineData(60, 72, 2)]
    [InlineData(40, 72, 3)]
    [InlineData(50, 90, 1)]
    [InlineData(40, 57, 1)]
    [InlineData(10, 18, 1)]
    public void ScaleIsCheckedOnlyAtStartAndNeverFromClippedOrAmbiguousIcons(double length, double pixels, int scale)
    {
        var leg = new BlackMapLeg(default, "path", "run", null, null, length);
        var node = new SingleNodeNavigator(0, Star, leg);
        node.Step(0, "主界面", [], 0, 1, 1);
        node.Step(300, "主界面", [Target(pixels)], 0, 1, 1);
        Assert.Equal(scale, node.LayerScale);
        Assert.Equal(20, node.ToMapDistance(6 * scale), 6);
        node.Step(600, "其他", [], null, null, 1);
        node.Step(900, "主界面", [], 0, 1, 1);
        node.Step(1300, "主界面", [Target(48)], 0, 1, 1);
        Assert.Equal(scale, node.LayerScale);
    }

    [Fact]
    public void OcclusionDoesNotRestartSprintOrActOnStaleData()
    {
        var node = RouteNode("run");
        Assert.True(node.Step(300, "主界面", [Target(15)], 0, 1, 1).HoldSprint);
        var continuing = node.Step(450, "主界面", [], 0, 1, 1);
        Assert.True(continuing.HoldW);
        Assert.False(continuing.HoldSprint);
        Assert.False(continuing.Arrived);
        var wave = node.Step(1250, "主界面", [Target(7, StandaloneRipple)], 0, 1, 1);
        Assert.True(wave.TapKey.HasValue);
        Assert.False(wave.HoldSprint || wave.HoldW);
        Assert.True(node.Step(3300, "主界面", [Target(1, StandaloneRipple)], 0, 1, 1).Arrived);
    }

    [Fact]
    public void IndependentMapActionUsesRouteScene()
    {
        var route = BlackMapRoute.Parse("""
            {"info":{"map_name":"enkanomiya"},"positions":[
              {"type":"teleport","x":1,"y":2},
              {"type":"path","x":3,"y":4,"move_mode":"fly","action":"stop_flying"},
              {"type":"target","x":5,"y":6}]}
            """);
        Assert.Equal("Enkanomiya", route.MapName);
        Assert.Equal(route.MapName, route.Legs[0].PrepareAction(2, "TemplateMatch")!.MapName);
    }

    [Fact]
    public void RoutePreservesDestinationModeAndOnlyPreparesSupportedActions()
    {
        var route = BlackMapRoute.Parse("""
            {"positions":[
              {"type":"teleport","x":1,"y":2,"move_mode":"run"},
              {"type":"path","x":3,"y":4,"action":"fight"},
              {"type":"target","x":5,"y":6,"move_mode":"dash","action":"combat_script","action_params":"walk(s, 0.2)"},
              {"type":"path","x":7,"y":8,"move_mode":"fly","action":"stop_flying","action_params":"200"}]}
            """);
        Assert.Equal(2, route.IntermediatePoints.Length);
        Assert.Equal("walk", route.Legs[0].MoveMode);
        Assert.Null(route.Legs[0].PrepareAction(2));
        var combat = route.Legs[1];
        Assert.Equal("dash", combat.MoveMode);
        Assert.Equal(Math.Sqrt(8), combat.WorldLength, 6);
        Assert.Equal(2, combat.ArrivalDistance);
        var script = combat.PrepareAction(3, "TemplateMatch");
        Assert.Single(script!.CombatScript!.CombatCommands);
        Assert.Throws<InvalidDataException>(() => (combat with { ActionParams = null }).PrepareAction(3));
        var end = route.Legs[2];
        Assert.Equal(route.End, end.Position);
        Assert.Equal("fly", end.MoveMode);
        Assert.Equal("200", end.PrepareAction(4, "TemplateMatch")!.ActionParams);
        Assert.Null((end with { MoveMode = "walk" }).PrepareAction(4));
        Assert.DoesNotContain("walk(s, 0.2)", Newtonsoft.Json.JsonConvert.SerializeObject(route));
    }

    [Fact]
    public void UnsupportedMovementRejectedBeforeTeleport()
    {
        Assert.Throws<InvalidDataException>(() => BlackMapRoute.Parse("""
            {"positions":[{"type":"teleport","x":0,"y":0},{"type":"path","x":1,"y":1,"move_mode":"climb"},
                {"type":"path","x":2,"y":3}]}
            """));
    }

    [Fact]
    public void StaticArcCannotWinAndExpandingCircleIsConfirmed()
    {
        var guard = new MiniRippleGuard();
        var road = new Ripple(125, 37, 33, .625, 97.9, 244, .356);
        for (int i = 0; i < 8; i++) Assert.False(guard.Confirm(StandaloneRipple, road, 150 * i, 1));
        var real = new Ripple(232, 159, 23, .99, 72.5, 28, .92);
        Assert.False(guard.Confirm(Star, real, 1200, 1));
        Assert.True(guard.Confirm(Star, real with { Radius = 27 }, 1339, 1));
        Assert.True(guard.Confirm(Star, real with { Radius = 30 }, 1482, 1));
        guard.Reset();
        Assert.False(guard.Confirm(Star, real with { Radius = 31 }, 1622, 1));
    }

    [Fact]
    public void RequireConsistentCenterAndPreserveStrongNearRings()
    {
        var guard = new MiniRippleGuard();
        var arc = new Ripple(125, 37, 22, .79, 97, 244, .38);
        Assert.False(guard.Confirm(StandaloneRipple, arc, 0, 1));
        Assert.False(guard.Confirm(StandaloneRipple, arc with { X = 135, Radius = 27 }, 150, 1));
        var near = new Ripple(172, 114, 21, .95, 11.7, 290, .91);
        Assert.True(guard.Confirm(StandaloneRipple, near, 650, 1));
        Assert.False(guard.Confirm(StandaloneRipple, near with { Spread = .22 }, 800, 1));
        Assert.True(MiniRippleGuard.Spread(3, 0, 0, 0, 0) > MiniRippleGuard.Spread(3, 3, 0, 3, 0));
        Assert.Equal(0, MiniRippleGuard.Spread(2, 0, 0, 2, 0));
    }
}
