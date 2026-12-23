using System.Text.Json;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.AutoTrackPath.Model;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.MapMask;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class BigMapLandmarkTests
{
    private static readonly GiTpPosition[] Landmarks =
    [
        new() { Id = "A", Type = "Goddess", Position = [2000, 0, -1300] },
        new() { Id = "B", Type = "TeleportWaypoint", Position = [2300, 0, -1100] },
        new() { Id = "C", Type = "TeleportWaypoint", Position = [2200, 0, -1600] },
        new() { Id = "D", Type = "TeleportWaypoint", Position = [1900, 0, -1600] }
    ];

    private static List<MapLandmark> Icons(int shiftX, int shiftY) =>
        Landmarks.Select(p => new MapLandmark(p.Type == "Goddess" ? LandmarkKind.Statue : LandmarkKind.Waypoint,
            (int)(shiftX - p.X), (int)(shiftY - p.Y))).ToList();

    [Fact]
    public void NetworkPositioningIsDisabledByDefault()
    {
        var config = new TpConfig();
        Assert.Equal(BigMapPositioningMode.OriginalOnly, config.BigMapPositioningMode);
        var positioning = new BigMapPositioning(config);
        Assert.Null(positioning.ErrorLimit("Teyvat"));
        using var frame = new Mat();
        Assert.Null(positioning.GetGrid(frame, "Teyvat", 2));
    }

    [Theory]
    [InlineData("{}", BigMapPositioningMode.OriginalOnly)]
    [InlineData("{\"preferBigMapLandmarks\":false}", BigMapPositioningMode.OriginalOnly)]
    [InlineData("{\"preferBigMapLandmarks\":true}", BigMapPositioningMode.LandmarkFirst)]
    [InlineData("{\"preferBigMapLandmarks\":true,\"bigMapPositioningMode\":0}", BigMapPositioningMode.OriginalOnly)]
    [InlineData("{\"bigMapPositioningMode\":0,\"preferBigMapLandmarks\":true}", BigMapPositioningMode.OriginalOnly)]
    [InlineData("{\"bigMapPositioningMode\":1}", BigMapPositioningMode.OriginalFirst)]
    [InlineData("{\"bigMapPositioningMode\":2}", BigMapPositioningMode.LandmarkFirst)]
    [InlineData("{\"bigMapPositioningMode\":3}", BigMapPositioningMode.OriginalOnly)]
    public void PositioningModeMigratesOldSwitch(string json, BigMapPositioningMode expected)
    {
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var config = JsonSerializer.Deserialize<TpConfig>(json, options)!;
        Assert.Equal(expected, config.BigMapPositioningMode);
        var saved = JsonSerializer.Serialize(config, options);
        Assert.DoesNotContain("preferBigMapLandmarks", saved);
        Assert.Equal(expected, JsonSerializer.Deserialize<TpConfig>(saved, options)!.BigMapPositioningMode);
    }

    [Theory]
    [InlineData(BigMapPositioningMode.OriginalOnly, true, true, "O", 0)]
    [InlineData(BigMapPositioningMode.OriginalOnly, false, true, "O", null)]
    [InlineData(BigMapPositioningMode.OriginalFirst, true, true, "O", 0)]
    [InlineData(BigMapPositioningMode.OriginalFirst, false, true, "OL", 1)]
    [InlineData(BigMapPositioningMode.OriginalFirst, false, false, "OL", null)]
    [InlineData(BigMapPositioningMode.LandmarkFirst, true, true, "L", 1)]
    [InlineData(BigMapPositioningMode.LandmarkFirst, true, false, "LO", 0)]
    [InlineData(BigMapPositioningMode.LandmarkFirst, false, false, "LO", null)]
    public void OnlyTryFallbackAfterFailure(BigMapPositioningMode mode, bool original, bool landmark, string order, int? expected)
    {
        var config = new TpConfig { BigMapPositioningMode = mode };
        var positioning = new BigMapPositioning(config);
        config.BigMapPositioningMode = BigMapPositioningMode.OriginalOnly;
        string calls = "";
        var value = positioning.Resolve<int>(
            () => { calls += "O"; return original ? 0 : null; },
            () => { calls += "L"; return landmark ? 1 : null; });
        Assert.Equal(order, calls);
        Assert.Equal(expected, value);
    }

    [Fact]
    public void RecognitionErrorAllowsFallbackButCancellationDoesNot()
    {
        var policy = new BigMapPositioning(new TpConfig { BigMapPositioningMode = BigMapPositioningMode.OriginalFirst });
        Assert.Equal("Teyvat", policy.NormalizeMapName("teyvat"));
        Assert.Equal(5d, policy.ErrorLimit("Teyvat"));
        Assert.Equal(20d, policy.ErrorLimit("Enkanomiya"));
        var origin = policy.Resolve<Point2f>(() => throw new MapPositionNotRecognizedException("识别失败"), () => new Point2f());
        Assert.Equal(new Point2f(), origin);
        Assert.Throws<OperationCanceledException>(() => policy.Resolve<int>(() => throw new OperationCanceledException(), () => 1));
    }

    [Fact]
    public void MissingSliderOrUnknownMapAllowsBackgroundFallback()
    {
        var positioning = new BigMapPositioning(new TpConfig { BigMapPositioningMode = BigMapPositioningMode.LandmarkFirst });
        using var frame = new Mat();
        Assert.Null(positioning.GetGrid(frame, "Teyvat", null));
        Assert.Null(positioning.GetGrid(frame, "Teyvat", double.NaN));
        Assert.Null(positioning.GetGrid(frame, "Unknown", 2));
    }

    [Theory]
    [InlineData(-400, 2700)]
    [InlineData(-800, 2450)]
    public void FitUsesStatuesAndWaypointsRegardlessOfPlayerPosition(int dx, int dy)
    {
        var locator = new LandmarkLocator(Landmarks);
        var grid = locator.EstimateGrid(Icons(dx, dy), 1920, 2, 2.06, out var network);
        Assert.NotNull(grid);
        Assert.Equal(1d, network);
        Assert.Equal(Landmarks.Length, grid.LandmarkCount);
        Assert.Equal(new Point2f(dx - 960, dy - 540), grid.WorldCenter(1920, 1080));
        Assert.Equal(new Rect(dx - 1920, dy - 1080, 1920, 1080), grid.WorldRect(1920, 1080));
    }

    [Theory]
    [InlineData(1, 0)]
    [InlineData(0, 1)]
    [InlineData(1, 2)]
    public void MissingAndNewWaypointsDoNotMoveTheCenter(int missing, int added)
    {
        var icons = Icons(-400, 2700);
        icons.RemoveRange(icons.Count - missing, missing);
        for (int i = 0; i < added; i++)
            icons.Add(new MapLandmark(LandmarkKind.Waypoint, 70 + 1700 * i, 100));

        var grid = new LandmarkLocator(Landmarks).EstimateGrid(icons, 1920, 2, 2, out _);
        Assert.NotNull(grid);
        Assert.Equal(Landmarks.Length - missing, grid.LandmarkCount);
        Assert.Equal(new Point2f(-1360, 2160), grid.WorldCenter(1920, 1080));
    }

    [Fact]
    public void NewWaypointsAtEdgesDoNotCrowdOutKnownPairs()
    {
        // 三个新增锚点与中心区域的八个已知锚点之间的距离，均大于已知锚点之间的距离。
        Point[] pixels = [new(810, 490), new(900, 380), new(1000, 451), new(1100, 410),
                          new(832, 600), new(980, 570), new(1040, 621), new(1150, 510)];
        var points = pixels.Select((p, i) => new GiTpPosition
        {
            Id = i.ToString(), Type = "TeleportWaypoint", Position = [2700 - p.Y, 0, -400 - p.X]
        });
        var icons = pixels.Select(p => new MapLandmark(LandmarkKind.Waypoint, p.X, p.Y)).ToList();
        icons.Add(new MapLandmark(LandmarkKind.Waypoint, 40, 55));
        icons.Add(new MapLandmark(LandmarkKind.Waypoint, 1850, 60));
        icons.Add(new MapLandmark(LandmarkKind.Waypoint, 1820, 1000));

        var grid = new LandmarkLocator(points).EstimateGrid(icons, 1920, 2, 2, out _);
        Assert.NotNull(grid);
        Assert.Equal(pixels.Length, grid.LandmarkCount);
        Assert.Equal(new Point2f(-1360, 2160), grid.WorldCenter(1920, 1080));
    }

    [Fact]
    public void RejectWhenTooFewVisibleLandmarksAgree()
    {
        var icons = Icons(-400, 2700);
        icons.RemoveAt(3);
        for (int i = 0; i < 3; i++)
            icons.Add(new MapLandmark(LandmarkKind.Waypoint, 70 + 840 * i, 100));
        Assert.Null(new LandmarkLocator(Landmarks).EstimateGrid(icons, 1920, 2, 2, out _));
    }

    [Fact]
    public void UpperHalfMatchingIgnoresLayerBadge()
    {
        using var frame = new Mat(240, 1920, MatType.CV_8UC1, Scalar.All(25));
        using var icon = BetterGenshinImpact.GameTask.GameTaskManager.LoadAssetImage(
            "AutoTrackPath", "MapWaypointCore.png", 1920, 1080, ImreadModes.Grayscale);
        using var target = new Mat(frame, new Rect(600, 80, icon.Width, icon.Height));
        icon.CopyTo(target);
        var expected = new MapLandmark(LandmarkKind.Waypoint, 612, 98.15);
        Assert.Contains(expected, MapLandmarkDetector.Detect(frame));
        Cv2.Circle(frame, new Point(623, 110), 11, Scalar.Black, -1);
        Assert.Contains(expected, MapLandmarkDetector.Detect(frame));
    }

    [Theory]
    [InlineData("AutoTrackPath", "MapStatueCore.png", 11, 26)]
    [InlineData("QuickTeleport", "StatueOfTheSeven.png", 11.5, 22)]
    public void StatueCentersUseCalibratedTemplateOffsets(string folder, string name, double x, double y)
    {
        using var frame = new Mat(240, 1920, MatType.CV_8UC1, Scalar.All(25));
        using var icon = BetterGenshinImpact.GameTask.GameTaskManager.LoadAssetImage(
            folder, name, 1920, 1080, ImreadModes.Grayscale);
        using var target = new Mat(frame, new Rect(600, 80, icon.Width, icon.Height));
        icon.CopyTo(target);
        Assert.Contains(new MapLandmark(LandmarkKind.Statue, 600 + x, 80 + y), MapLandmarkDetector.Detect(frame));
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
    public void RejectAmbiguousLandmarkNetworks()
    {
        // 同一组图标对应两处不同地点，不能依据遍历顺序选取其中一处。
        var duplicates = Landmarks.Select(p => new GiTpPosition
        {
            Id = p.Id + "2", Type = p.Type, Position = [p.Position[0], 0, p.Position[2] + 3000]
        });
        var locator = new LandmarkLocator(Landmarks.Concat(duplicates));
        Assert.Null(locator.EstimateGrid(Icons(-400, 2700), 1920, 2, 2, out _));
    }

    [Fact]
    public void MapMaskPrefersLandmarksAndFallsBackToBackgroundIn256Layer()
    {
        var map = MapManager.GetMap("Teyvat", "TemplateMatch");
        var grid = new LandmarkGrid(-400, 2700, 1.25, .6, 3);
        var expected = map.ConvertGenshinMapCoordinatesToImageCoordinates(grid.WorldRect(1920, 1080));
        var policy = new BigMapPositioning(new TpConfig { BigMapPositioningMode = BigMapPositioningMode.LandmarkFirst });
        var previous = MapMaskTrigger.ResolveViewport(map, policy, 1920, 1080, () => grid,
            () => throw new InvalidOperationException("网络定位成功时不应读取背景"), out var viewport);
        Assert.Equal(new System.Windows.Rect(expected.X, expected.Y, expected.Width, expected.Height), viewport);
        Assert.Equal(new Rect(expected.X / 8, expected.Y / 8, expected.Width / 8, expected.Height / 8), previous);

        var background = new Rect(50, 40, 160, 90);
        var result = MapMaskTrigger.ResolveViewport(map, policy, 1920, 1080, () => null, () => background, out var fallback);
        Assert.Equal(background, result);
        Assert.Equal(new System.Windows.Rect(400, 320, 1280, 720), fallback);

        var originalFirst = new BigMapPositioning(new TpConfig { BigMapPositioningMode = BigMapPositioningMode.OriginalFirst });
        Assert.Equal(previous, MapMaskTrigger.ResolveViewport(map, originalFirst, 1920, 1080,
            () => grid, () => default, out var recovered));
        Assert.Equal(viewport, recovered);
        var abnormal = new Rect(0, 0, 4000, 2500);
        Assert.Equal(previous, MapMaskTrigger.ResolveViewport(map, originalFirst, 1920, 1080,
            () => grid, () => abnormal, out _));
        Assert.Equal(abnormal, MapMaskTrigger.ResolveViewport(map, new BigMapPositioning(new TpConfig()), 1920, 1080,
            () => throw new InvalidOperationException("默认档不应执行网络定位"), () => abnormal, out _));
        Assert.Equal(background, MapMaskTrigger.ResolveViewport(map, originalFirst, 1920, 1080,
            () => throw new InvalidOperationException("原定位成功时不应执行网络定位"), () => background, out _));
    }

    [Theory]
    [InlineData(1920, 1080, 1.25)]
    [InlineData(1280, 720, .8)]
    [InlineData(2560, 1080, 1.075)]
    public void NetworkRectMatchesCenterAtDifferentScales(int width, int height, double scale)
    {
        var grid = new LandmarkGrid(-400, 2700, scale, .6, 3);
        var center = grid.WorldCenter(width, height);
        var rect = grid.WorldRect(width, height);
        Assert.Equal((int)Math.Round(width / scale), rect.Width);
        Assert.Equal((int)Math.Round(height / scale), rect.Height);
        Assert.InRange(Math.Abs(center.X - rect.X - rect.Width / 2d), 0, 1);
        Assert.InRange(Math.Abs(center.Y - rect.Y - rect.Height / 2d), 0, 1);
    }

    [Theory]
    [InlineData("TheChasm")]
    [InlineData("Enkanomiya")]
    [InlineData("SeaOfBygoneEras")]
    [InlineData("AncientSacredMountain")]
    [InlineData("TempleOfSpace")]
    [InlineData("MoonCanon")]
    public void IndependentMapUsesItsOwnWaypointsWithoutStatues(string name)
    {
        // 用本场景 tp.json 中锚点最密集的视野模拟无背景大地图。
        var anchors = MapLazyAssets.Get().ScenesDic[name].Points.Where(p => p.Type == "TeleportWaypoint").ToArray();
        const double scale = 2d / 3;
        bool InView(GiTpPosition a, GiTpPosition b) =>
            Math.Abs(a.X - b.X) * scale < 850 && Math.Abs(a.Y - b.Y) * scale < 420;
        var center = anchors.MaxBy(a => anchors.Count(b => InView(a, b)))!;
        var icons = anchors.Where(p => InView(center, p)).Select(p => new MapLandmark(LandmarkKind.Waypoint,
            960 + (int)Math.Round((center.X - p.X) * scale), 540 + (int)Math.Round((center.Y - p.Y) * scale))).ToList();

        var grid = LandmarkLocator.ForMap(name).EstimateGrid(icons, 1920, 3, 2, out _);
        Assert.NotNull(grid);
        var position = grid.WorldCenter(1920, 1080);
        Assert.InRange(Math.Abs(center.X - position.X), 0, 1);
        Assert.InRange(Math.Abs(center.Y - position.Y), 0, 1);
    }
}
