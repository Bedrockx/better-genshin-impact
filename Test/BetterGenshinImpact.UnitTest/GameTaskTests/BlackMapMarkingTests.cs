using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.AutoTrackPath.Model;
using BetterGenshinImpact.GameTask.BlackMapNavigation;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class BlackMapMarkingTests
{
    [Theory]
    [InlineData(24, 25, 38, 40)]
    [InlineData(35, 5, 38, 6)]
    public void ZoomSeparatesLastPinFromStatueEvenIfStatueIsHidden(int dx, int dy, int largerX, int largerY)
    {
        Point start = new(960, 540), end = new(1050, 350);
        Assert.NotNull(BlackMapRoute.FindMarkerOverlap([new Point(end.X - dx, end.Y - dy)], start, end, [], 1));
        Assert.Null(BlackMapRoute.FindMarkerOverlap([new Point(end.X - largerX, end.Y - largerY)], start, end, [], 1));
    }

    [Fact]
    public void MarkerSpacingAccountsForUiScaleAndIgnoresOldStars()
    {
        Point start = new(480, 270), end = new(600, 300), pin = new(520, 240);
        var oldStar = new MapTarget(MapTargetDetector.Star, 520, 240, 16, 18, .98);
        var waypoint = new MapTarget(MapTargetDetector.Waypoint, 535, 240, 14, 21, .98);
        Assert.Null(BlackMapRoute.FindMarkerOverlap([pin], start, end, [oldStar], .5));
        Assert.NotNull(BlackMapRoute.FindMarkerOverlap([pin], start, end, [waypoint], .5));
        Assert.NotNull(BlackMapRoute.FindMarkerOverlap([pin, new Point(536, 240)], start, end, [], .5));
        Assert.NotNull(BlackMapRoute.FindMarkerOverlap([new Point(481, 269)], start, end, [], .5));
        Assert.Null(BlackMapRoute.FindMarkerOverlap([pin, new Point(540, 240)], start, end, [], .5));
    }

    [Fact]
    public void PreCleanupOnlyUsesVisibleStarsAnywhereOnTheMap()
    {
        var waypoint = new MapTarget(MapTargetDetector.Waypoint, 810, 490, 28, 42, .98);
        var statue = new MapTarget(MapTargetDetector.Statue, 630, 560, 36, 54, .95);
        Assert.Null(BlackMapMarkingTask.FindCleanupEntry([waypoint, statue], 1920, 1080));

        var outsideRoute = new MapTarget(MapTargetDetector.Star, 1510, 240, 32, 36, .91);
        var edge = new MapTarget(MapTargetDetector.Star, 80, 650, 32, 36, .99);
        Assert.Same(outsideRoute, BlackMapMarkingTask.FindCleanupEntry([waypoint, edge, outsideRoute, statue], 1920, 1080));
        Assert.Same(edge, BlackMapMarkingTask.FindCleanupEntry([edge], 1920, 1080));
    }

    [Fact]
    public void PreCleanupThenNewPinsThenOptionalCleanupUseSeparateFlows()
    {
        var before = new PinFlow(true);
        Assert.True(ObserveTwice(before, PinState.ExistingStar));
        Assert.True(ObserveTwice(before, PinState.Manage));
        Assert.True(ObserveTwice(before, PinState.Filter, 550));
        Assert.True(ObserveTwice(before, PinState.StarsOnly, 548));
        Assert.True(ObserveTwice(before, PinState.ConfirmDelete));
        Assert.False(before.Advance(new PinScreen(PinState.DeleteSuccess, default), 150));
        Assert.False(before.Advance(new PinScreen(PinState.Map, default), 1700));
        Assert.False(before.Advance(new PinScreen(PinState.Map, default), 2200));
        Assert.True(before.Finished);
        Assert.False(ObserveTwice(before, PinState.ExistingStar));

        for (int i = 0; i < 3; i++)
        {
            var create = new PinFlow(false);
            Assert.False(ObserveTwice(create, PinState.ExistingStar));
            Assert.True(ObserveTwice(create, PinState.CreateStar));
            Assert.False(ObserveTwice(create, PinState.Map));
            Assert.True(create.Finished);
        }
        Assert.True(ObserveTwice(new PinFlow(true), PinState.ExistingStar));
    }

    [Fact]
    public void CleanupChoosesOnlyOneStarAndStillWaitsForItsDetails()
    {
        var flow = new PinFlow(true);
        var star = new PinScreen(PinState.ChooseStar, new Point(1356, 734));
        var statue = new PinScreen(PinState.ChooseStatue, new Point(1356, 808));
        Assert.False(flow.Advance(statue, 0));
        Assert.False(flow.Advance(statue, 140));
        Assert.False(flow.Advance(star, 280));
        Assert.True(flow.Advance(star, 420));
        Assert.Equal(PinState.ExistingStar, flow.Expected);
        Assert.False(flow.Advance(star, 840));
        Assert.False(flow.Advance(star, 980));
        Assert.True(ObserveTwice(flow, PinState.ExistingStar));
        Assert.Equal(PinState.Manage, flow.Expected);
        var create = new PinFlow(false);
        Assert.False(create.Advance(star, 0));
        Assert.False(create.Advance(star, 140));
    }

    [Fact]
    public void MarkingWaitsForStablePanelAndSubmitsOnlyOnce()
    {
        var flow = new PinFlow(false);
        Assert.False(ObserveTwice(flow, PinState.ExistingStar));
        Assert.False(ObserveTwice(flow, PinState.ConfirmDelete));
        Assert.True(ObserveTwice(flow, PinState.Create));
        Assert.False(ObserveTwice(flow, PinState.Create));
        Assert.True(ObserveTwice(flow, PinState.CreateStar));
        Assert.False(ObserveTwice(flow, PinState.CreateStar));
        Assert.False(flow.Finished);
        Assert.False(ObserveTwice(flow, PinState.Map));
        Assert.True(flow.Finished);
        Assert.True(ObserveTwice(new PinFlow(false), PinState.CreateStar));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void CleanupRequiresMatchingStarFilterBeforeConfirmation(bool expanded)
    {
        var flow = new PinFlow(true);
        Assert.False(ObserveTwice(flow, PinState.CreateStar));
        Assert.False(ObserveTwice(flow, PinState.Filter, 550));
        Assert.True(ObserveTwice(flow, PinState.ExistingStar));
        if (!expanded) Assert.True(ObserveTwice(flow, PinState.Manage));
        Assert.False(ObserveTwice(flow, PinState.StarsOnly, 548));
        Assert.True(ObserveTwice(flow, PinState.Filter, 550));
        Assert.False(ObserveTwice(flow, PinState.StarsOnly, 382));
        Assert.False(ObserveTwice(flow, PinState.ConfirmDelete));
        Assert.True(ObserveTwice(flow, PinState.StarsOnly, 548));
        Assert.True(ObserveTwice(flow, PinState.ConfirmDelete));
        Assert.False(ObserveTwice(flow, PinState.ConfirmDelete));
        var map = new PinScreen(PinState.Map, default);
        var toast = new PinScreen(PinState.DeleteSuccess, default);
        Assert.False(flow.Advance(map, 100));
        Assert.False(flow.Advance(map, 800));
        Assert.False(flow.Finished);
        Assert.False(flow.Advance(toast, 900));
        Assert.False(flow.Advance(map, 1800));
        Assert.False(flow.Advance(toast, 1980));
        Assert.False(flow.Advance(map, 2400));
        Assert.False(flow.Advance(map, 2899));
        Assert.False(flow.Finished);
        Assert.False(flow.Advance(map, 2900));
        Assert.True(flow.Finished);
    }

    private static bool ObserveTwice(PinFlow flow, PinState state, int filterX = 0)
    {
        var screen = new PinScreen(state, default, filterX);
        Assert.False(flow.Advance(screen, 0));
        return flow.Advance(screen, 130);
    }

    private static readonly GiTpPosition[] Landmarks =
    [
        new() { Id = "A", Type = "Goddess", Position = [2000, 0, -1300] },
        new() { Id = "B", Type = "TeleportWaypoint", Position = [2300, 0, -1100] },
        new() { Id = "C", Type = "TeleportWaypoint", Position = [2200, 0, -1600] },
        new() { Id = "D", Type = "TeleportWaypoint", Position = [1900, 0, -1600] }
    ];

    private static List<MapTarget> Icons(int shiftX, int shiftY) =>
        Landmarks.Select(p => new MapTarget(p.Type == "Goddess" ? MapTargetDetector.Statue : MapTargetDetector.Waypoint,
            (int)(shiftX - p.X), (int)(shiftY - p.Y), 30, 40, .96)).ToList();

    [Theory]
    [InlineData(-400, 2700)]
    [InlineData(-800, 2450)]
    public void FitUsesLandmarksRegardlessOfPlayerPosition(int dx, int dy)
    {
        var locator = new LandmarkLocator(Landmarks);
        var icons = Icons(dx, dy);
        var grid = locator.EstimateGrid(icons, 1920, 2, 2.06, out var network);
        Assert.NotNull(grid);
        Assert.Equal(1d, network);
        Assert.Equal(new Point(dx + 1200, dy - 2100), grid.Project(new Point2d(-1200, 2100)));
        var center = locator.Estimate(icons, 1920, 1080, 2, 2.06);
        Assert.NotNull(center);
        Assert.Equal(dx - 960d, center.X);
        Assert.Equal(dy - 540d, center.Y);
    }

    [Fact]
    public void PrimaryCoordinatesTakePrecedenceAndReferencesNeverFallBack()
    {
        var primary = new Point2f(30, -80);
        var fallback = new Point2f(31, -82);
        int calls = 0;
        Point2f? Network() { calls++; return fallback; }
        var background = BigMapReading<Point2f>.Resolve("Teyvat", primary, true, Network);
        Assert.Equal(BigMapCoordinateSource.Background, background!.Value.Source);
        Assert.Equal(primary, background.Value.Value);
        Assert.Null(BigMapReading<Point2f>.Resolve("Teyvat", null, false, Network));
        Assert.Null(BigMapReading<Point2f>.Resolve("Unknown", null, true, Network));
        Assert.Null(BigMapReading<Point2f>.Resolve("Enkanomiya", null, false, Network));
        Assert.Equal(0, calls);
        var network = BigMapReading<Point2f>.Resolve("Teyvat", null, true, Network);
        Assert.Equal(BigMapCoordinateSource.Landmarks, network!.Value.Source);
        Assert.Equal(fallback, network.Value.Value);
        Assert.Equal(1, calls);
        Assert.Null(BigMapReading<Point2f>.Resolve("Teyvat", null, true, () => null));
    }

    [Theory]
    [InlineData(1920, 1080, 1.25)]
    [InlineData(1280, 720, .8)]
    [InlineData(2560, 1080, 1.075)]
    public void NetworkRectMatchesCenterAndWorldCoordinates(int width, int height, double scale)
    {
        var grid = new LandmarkGrid(-400, 2700, scale, .6, ["A", "B", "C"]);
        var center = grid.WorldCenter(width, height);
        var fallback = BigMapReading<Rect>.Resolve("Teyvat", null, true, () => grid.WorldRect(width, height));
        Assert.Equal(BigMapCoordinateSource.Landmarks, fallback!.Value.Source);
        var rect = fallback.Value.Value;
        Assert.True(rect.Width > 0 && rect.Height > 0);
        Assert.InRange(Math.Abs(center.X - rect.X - rect.Width / 2d), 0, 1);
        Assert.InRange(Math.Abs(center.Y - rect.Y - rect.Height / 2d), 0, 1);
        Assert.Equal(new Point(width / 2, height / 2), grid.Project(new Point2d(center.X, center.Y)));
        var pixel = new Point(500, 320);
        var world = new Point2d(rect.X + rect.Width * (1 - pixel.X / (double)width),
            rect.Y + rect.Height * (1 - pixel.Y / (double)height));
        Assert.InRange(grid.Project(world).DistanceTo(pixel), 0, 2);
        Assert.Null(BigMapReading<Rect>.Resolve("Teyvat", null, false, () => rect));
    }

    [Fact]
    public void RejectConflictingZoomAndInsufficientLandmarks()
    {
        var locator = new LandmarkLocator(Landmarks);
        var icons = Icons(-400, 2700);
        Assert.Null(locator.EstimateGrid(icons, 1920, 2, 2.1, out var scale));
        Assert.Equal(1d, scale);
        Assert.Null(locator.EstimateGrid(icons.Take(2).ToList(), 1920, 2, 2, out _));
        Assert.Null(locator.EstimateGrid(icons, 1920, double.NaN, 2, out _));
    }

    [Fact]
    public void VerificationUsesUncompensatedStarPosition()
    {
        var pin = new Point(800, 600);
        var star = new MapTarget(MapTargetDetector.Star, 804, 603, 32, 36, .95);
        var other = new MapTarget(MapTargetDetector.Statue, 800, 600, 36, 54, .97);
        Assert.Same(star, BlackMapRoute.FindStar([other, star], pin, 1));
        Assert.Null(BlackMapRoute.FindStar([other, star], new Point(850, 630), 1));
        Assert.Equal(new Point(802, 599), BlackMapRoute.MarkerClick(pin, 1));
        Assert.Equal(new Point(801, 599), BlackMapRoute.MarkerClick(pin, 2d / 3));
        Assert.False(BlackMapRoute.CanClick(new Point(120, 210), 1920, 1080));
        Assert.True(BlackMapRoute.CanClick(pin, 1920, 1080));
    }

    [Theory]
    [InlineData("Teyvat", true)]
    [InlineData("Teyvat", false)]
    [InlineData("TheChasm", true)]
    [InlineData("TheChasm", false)]
    public void EndUsesNearbyStatueOrCreatesOneMoreStar(string mapName, bool nearby)
    {
        var route = BlackMapRoute.Parse($$"""
            {"info":{"map_name":"{{mapName}}"},"positions":[
              {"type":"teleport","x":300,"y":150},{"type":"path","x":150,"y":50},{"type":"target","x":0,"y":0}]}
            """);
        var grid = new LandmarkGrid(900, 600, 1, 0, ["1", "2", "3"]);
        var statue = new MapTarget(MapTargetDetector.Statue, nearby ? 908 : 1100, 598, 36, 54, .96);
        var map = BlackMapMarkingTask.MapView.Project(route, grid, [statue], 2, 1, null);
        Assert.Equal(nearby, map.EndStatue.HasValue);
        Assert.Equal(nearby ? 1 : 2, map.Pixels.Length);
        Assert.Equal(grid.Project(route.IntermediatePoints[0]), map.Pixels[0]);
        Assert.Equal(grid.Project(route.End), map.EndStatue ?? map.Pixels[^1]);
        Assert.Null(BlackMapRoute.FindMarkerOverlap(map.Pixels, grid.Project(route.Start), map.EndStatue, [statue], 1));

        // 追踪时地图中心已改变，图标可能被遮住。投影应刷新，但不能反转已确定的终点类型。
        var moved = grid with { OffsetX = 800 };
        var next = BlackMapMarkingTask.MapView.Project(route, moved,
            nearby ? [] : [statue with { X = 800 }], 2, 1, map.EndStatue.HasValue);
        Assert.Equal(map.Pixels.Length, next.Pixels.Length);
        Assert.Equal(nearby, next.EndStatue.HasValue);
        Assert.Equal(moved.Project(route.End), next.EndStatue ?? next.Pixels[^1]);
    }

    [Fact]
    public void DirectRouteRequiresOnlyStartAndEnd()
    {
        var route = BlackMapRoute.Parse("""
            {"positions":[{"type":"teleport","x":150,"y":150},{"type":"path","x":1,"y":2}]}
            """);
        var grid = new LandmarkGrid(900, 600, 1, 0, ["1", "2", "3"]);
        var normal = BlackMapMarkingTask.MapView.Project(route, grid, [], 2, 1, null);
        Assert.Equal(grid.Project(route.End), Assert.Single(normal.Pixels));
        Assert.Null(normal.EndStatue);
        var statue = new MapTarget(MapTargetDetector.Statue, 899, 598, 36, 54, .98);
        var direct = BlackMapMarkingTask.MapView.Project(route, grid, [statue], 2, 1, null);
        Assert.Empty(direct.Pixels);
        Assert.Equal(grid.Project(route.End), direct.EndStatue);
        Assert.Throws<InvalidDataException>(() => BlackMapRoute.Parse("""
            {"positions":[{"type":"teleport","x":150,"y":150}]}
            """));
    }

    [Fact]
    public void RouteSeparatesStartIntermediatePointsAndDestination()
    {
        const string json = """
            {"info":{"map_name":"Teyvat","bgi_version":"0.78.91+mno.1219.2"},"positions":[
              {"type":"teleport","x":-1120,"y":2190},
              {"type":"path","x":-1128,"y":2139,"action":"combat_script"},
              {"type":"path","x":-1190,"y":2065},
              {"type":"path","x":-1219,"y":1988},
              {"type":"path","x":-1265,"y":1928}]}
            """;
        var route = BlackMapRoute.Parse(json);
        Assert.Equal(new Point2d(-1120, 2190), route.Start);
        Assert.Equal(new Point2d(-1265, 1928), route.End);
        Assert.Equal(3, route.IntermediatePoints.Length);
        Assert.Equal(new Point2d(-1128, 2139), route.IntermediatePoints[0]);
        Assert.Throws<InvalidDataException>(() => BlackMapRoute.Parse(json.Replace("teleport", "path")));
    }

    [Theory]
    [InlineData("TheChasm")]
    [InlineData("Enkanomiya")]
    [InlineData("SeaOfBygoneEras")]
    [InlineData("AncientSacredMountain")]
    [InlineData("TempleOfSpace")]
    [InlineData("MoonCanon")]
    public void IndependentMapUsesItsOwnAnchorsAndDistanceScale(string name)
    {
        var route = BlackMapRoute.Parse($$"""
            {"info":{"map_name":"{{name}}"},"positions":[
              {"type":"teleport","x":1,"y":2},
              {"type":"path","x":3,"y":4},
              {"type":"target","x":5,"y":6}]}
            """);
        Assert.Equal(name, route.MapName);
        Assert.Single(route.IntermediatePoints);
        Assert.All(route.Legs, leg =>
        {
            Assert.Equal(name, leg.Map.ToString());
            var node = new SingleNodeNavigator(0, MapTargetDetector.Star, leg);
            Assert.Equal(10, node.ToMapDistance(6), 6);
        });

        // 取本场景 tp.json 的真实锚点，以锚点最密集的视野模拟无背景大地图。
        var anchors = MapLazyAssets.Get().ScenesDic[name].Points.Where(p => p.Type == "TeleportWaypoint").ToArray();
        const double scale = 2d / 3;
        bool InView(GiTpPosition a, GiTpPosition b) =>
            Math.Abs(a.X - b.X) * scale < 850 && Math.Abs(a.Y - b.Y) * scale < 420;
        var center = anchors.MaxBy(a => anchors.Count(b => InView(a, b)))!;
        var icons = anchors.Where(p => InView(center, p)).Select(p => new MapTarget(MapTargetDetector.Waypoint,
            960 + (int)Math.Round((center.X - p.X) * scale), 540 + (int)Math.Round((center.Y - p.Y) * scale),
            28, 42, .98)).ToList();
        var grid = LandmarkLocator.ForMap(route.MapName).EstimateGrid(icons, 1920, 3, 2, out _);
        Assert.NotNull(grid);
        var reading = BigMapReading<Point2f>.Resolve(route.MapName, null, true, () => grid.WorldCenter(1920, 1080));
        Assert.Equal(BigMapCoordinateSource.Landmarks, reading!.Value.Source);
        Assert.InRange(Math.Abs(center.X - reading.Value.Value.X), 0, 1);
        Assert.InRange(Math.Abs(center.Y - reading.Value.Value.Y), 0, 1);
        Assert.Null(BlackMapMarkingTask.FindRouteTarget(icons, new Point(960, 540), 1, true));
    }

    [Theory]
    [InlineData("Unknown")]
    [InlineData("1")]
    [InlineData("TheChasm, Enkanomiya")]
    [InlineData("")]
    public void RejectUnknownMapBeforeTeleport(string name)
    {
        var error = Assert.Throws<InvalidDataException>(() => BlackMapRoute.Parse($$"""
            {"info":{"map_name":"{{name}}"},"positions":[
              {"type":"teleport","x":1,"y":2},{"type":"path","x":3,"y":4},{"type":"target","x":5,"y":6}]}
            """));
        Assert.Contains("info.map_name", error.Message);
    }

    [Fact]
    public void SwimAndJumpAreSupportedByRouteParser()
    {
        var route = BlackMapRoute.Parse("""
            {"positions":[{"type":"teleport","x":0,"y":0},{"type":"path","x":1,"y":1,"move_mode":"swim"},
                {"type":"target","x":2,"y":3,"move_mode":"jump"}]}
            """);
        Assert.Equal("Teyvat", route.MapName);
        Assert.Equal("swim", route.Legs[0].MoveMode);
        Assert.Equal(8, route.Legs[0].ArrivalDistance);
        Assert.Equal("jump", route.Legs[1].MoveMode);
        Assert.Equal(2, route.Legs[1].ArrivalDistance);
    }
}
