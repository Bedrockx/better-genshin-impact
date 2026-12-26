using BetterGI.Plugin.GeminiTeleport;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class GeminiLandmarksTests
{
    // 投影真实地标到无背景画面，比例故意偏离定位先验，验证返回值采用拟合结果。
    [Theory]
    [InlineData("Teyvat", 9861.824, -1762.9348, 3.8125, 3.8125)]
    [InlineData("TheChasm", 899.7465, 1017.7111, 4, 2.8)]
    [InlineData("Enkanomiya", 291.3441, 278.04315, 1, 1)]
    [InlineData("AncientSacredMountain", -151.76184, 308.19754, 6, 4)]
    [InlineData("TempleOfSpace", 422.64957, -54.83032, 1, 1)]
    [InlineData("MoonCanon", -2576.1816, -1566.1757, 3.5, 5)]
    [InlineData("MoonCanon", -2576.1816, -1566.1757, 6, 9)]
    [InlineData("SeaOfBygoneEras", 3597.5251, 1387.9506, 1.27778, 1.166668)]
    public void ReturnsFittedWorldCoordinates(string map, double x, double y, double zoom, double networkZoom)
    {
        double scale = 2.3386 / networkZoom;
        using var frame = new Mat(1080, 1920, MatType.CV_8UC1, Scalar.All(30));
        Project(frame, map, x, y, scale);
        Assert.True(GeminiLandmarks.TryLocate(frame, map.ToLowerInvariant(), zoom, out var center, out var rect));
        Assert.InRange(Math.Abs(center.X - x) * scale, 0, 1);
        Assert.InRange(Math.Abs(center.Y - y) * scale, 0, 1);
        Assert.InRange(Math.Abs(rect.Width * scale - frame.Width), 0, 3);
        Assert.InRange(Math.Abs(rect.Height * scale - frame.Height), 0, 3);
        Assert.InRange(Math.Abs(rect.X + rect.Width / 2d - center.X), 0, 1);
        Assert.InRange(Math.Abs(rect.Y + rect.Height / 2d - center.Y), 0, 1);
    }

    [Fact]
    public void RejectsInsufficientLandmarksAndWrongZoom()
    {
        using var frame = new Mat(1080, 1920, MatType.CV_8UC1, Scalar.All(30));
        const string map = "Enkanomiya";
        Project(frame, map, 291.3441, 278.04315, 2.3386, 2);
        Assert.False(GeminiLandmarks.TryLocate(frame, map, 1, out var center, out var rect));
        Assert.Equal(default, center);
        Assert.Equal(default, rect);
        Project(frame, map, 291.3441, 278.04315, 2.3386);
        Assert.False(GeminiLandmarks.TryLocate(frame, map, 3, out _, out _));
    }

    [Fact]
    public void RejectsInvalidInputs()
    {
        using var frame = new Mat(1080, 1920, MatType.CV_8UC1, Scalar.All(30));
        Project(frame, "Teyvat", 9861.824, -1762.9348, 2.3386 / 3.8125);
        foreach (var map in new[] { "0", "Teyvat,Teyvat", "", "Unknown" })
            Assert.False(GeminiLandmarks.TryLocate(frame, map, 3.8125, out _, out _));
        foreach (double zoom in new[] { double.NaN, double.PositiveInfinity, 0, 7 })
            Assert.False(GeminiLandmarks.TryLocate(frame, "Teyvat", zoom, out _, out _));
        using var small = new Mat(frame, new Rect(0, 0, 1919, 1080));
        using var color = frame.CvtColor(ColorConversionCodes.GRAY2BGR);
        using var empty = new Mat();
        foreach (var invalid in new[] { small, color, empty })
            Assert.False(GeminiLandmarks.TryLocate(invalid, "Teyvat", 3.8125, out _, out _));
        empty.Dispose();
        Assert.False(GeminiLandmarks.TryLocate(empty, "Teyvat", 3.8125, out _, out _));
    }

    private static void Project(Mat frame, string map, double x, double y, double scale, int limit = int.MaxValue)
    {
        using var waypoint = GameTaskManager.LoadAssetImage("AutoTrackPath", "MapWaypointCore.png", 1920, 1080, ImreadModes.Grayscale);
        using var statue = GameTaskManager.LoadAssetImage("AutoTrackPath", "MapStatueCore.png", 1920, 1080, ImreadModes.Grayscale);
        var drawn = new List<Rect>();
        foreach (var p in MapLazyAssets.Get().ScenesDic[map].Points.Where(p => p.Type is "TeleportWaypoint" or "Goddess"))
        {
            bool isStatue = p.Type == "Goddess";
            var icon = isStatue ? statue : waypoint;
            int left = (int)Math.Round(frame.Width / 2d + (x - p.X) * scale) - (isStatue ? 11 : 12);
            int top = (int)Math.Round(frame.Height / 2d + (y - p.Y) * scale) - (isStatue ? 26 : 18);
            var rect = new Rect(left, top, icon.Width, icon.Height);
            if (left < 0 || top < 0 || rect.Right > frame.Width || rect.Bottom > frame.Height ||
                drawn.Any(r => r.IntersectsWith(rect))) continue;
            using var roi = new Mat(frame, rect);
            icon.CopyTo(roi);
            drawn.Add(rect);
            if (drawn.Count == limit) break;
        }
        Assert.True(drawn.Count >= Math.Min(limit, 3));
    }
}
