using System.Text.Json;
using BetterGI.Plugin.GeminiTeleport;
using BetterGenshinImpact.Service;
using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.Mvvm.Messaging.Messages;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class GeminiTeleportTests
{
    [Fact]
    public void ExistingProfilesDefaultToGeminiWithoutChangingGeneralMapPositioning()
    {
        var config = JsonSerializer.Deserialize<TpConfig>("{}");
        Assert.NotNull(config);
        Assert.True(config.UseGeminiTeleport);
        Assert.Equal(BigMapPositioningMode.OriginalOnly, config.BigMapPositioningMode);
        Assert.True(config.MapZoomEnabled);
        Assert.Equal(100, config.TeleportOperationDelayPercentage);
    }

    [Theory]
    [InlineData(BigMapPositioningMode.OriginalOnly)]
    [InlineData(BigMapPositioningMode.OriginalFirst)]
    [InlineData(BigMapPositioningMode.LandmarkFirst)]
    public void ExplicitOptOutSurvivesSavingAllMapModes(BigMapPositioningMode mode)
    {
        var config = new TpConfig { UseGeminiTeleport = false, BigMapPositioningMode = mode };
        try
        {
            var json = JsonSerializer.Serialize(config, ConfigService.JsonOptions);
            var reloaded = JsonSerializer.Deserialize<TpConfig>(json, ConfigService.JsonOptions);
            Assert.NotNull(reloaded);
            Assert.False(reloaded.UseGeminiTeleport);
            Assert.Equal(mode, reloaded.BigMapPositioningMode);
            reloaded.UseGeminiTeleport = true;
            Assert.Equal(mode, reloaded.BigMapPositioningMode);
        }
        finally
        {
            config.UseGeminiTeleport = true;
        }
    }

    [Fact]
    public void NavigationPriorIsKeptOnlyForTheBoundWindow()
    {
        var first = new object();
        NavigationPositionCache.InvalidateIfRuntimeChanged(first);
        var position = new Point2f(100, 200);
        WeakReferenceMessenger.Default.Send(new PropertyChangedMessage<object>(
            first, "SendCurrentPosition", new object(), position));
        Assert.False(NavigationPositionCache.InvalidateIfRuntimeChanged(first));
        Assert.True(NavigationPositionCache.TryGetNavImagePrior(5000, out var cached, out _));
        Assert.Equal(position, cached);
        Assert.True(NavigationPositionCache.InvalidateIfRuntimeChanged(new object()));
        Assert.False(NavigationPositionCache.TryGetNavImagePrior(5000, out _, out _));
    }

    [Theory]
    [InlineData(-600, -400, 1920, 1080)]
    [InlineData(400, 100, 0, 0)]
    [InlineData(-100, -150, 960, 540)]
    [InlineData(150, -275, 480, 810)]
    public void WorldViewportProjectsBothAxesWithoutMapRegistration(double x, double y, double expectedX, double expectedY)
    {
        var projected = GeminiTpTask.ProjectWorldPoint(new Rect(-600, -400, 1000, 500), x, y, 1920, 1080);
        Assert.Equal(expectedX, projected.ClickX, 4);
        Assert.Equal(expectedY, projected.ClickY, 4);
    }

    [Fact]
    public void EmptyViewportCannotGenerateAClick()
    {
        Assert.Throws<BetterGI.Plugin.GeminiTeleport.MapPositionNotRecognizedException>(
            () => GeminiTpTask.ProjectWorldPoint(default, 100, -300, 1920, 1080));
    }

    [Theory]
    [InlineData("Teyvat", 4.4, 4.4)]
    [InlineData("MoonCanon", 6, 9)]
    [InlineData("TempleOfSpace", 6, 4)]
    [InlineData("SeaOfBygoneEras", 1.5, 1.3)]
    public void UsesRawSliderExactlyOnce(string map, double zoom, double effective)
    {
        Assert.Equal(effective, TeleportClickSafeZone.GetEffectiveZoom(map, zoom), 6);
    }

    [Fact]
    public void PlannerPrefersSafeDirectClickAndZoomOnlyForSmallAdjustment()
    {
        var near = CreatePlan();
        var direct = TeleportPathPlanner.PlanBestRoute(near).Chosen;
        Assert.Equal(RouteStrategyKind.DirectClick, direct.Strategy);
        Assert.Equal(0, direct.DragSegments);
        Assert.Equal(0, direct.ZoomCount);
        var zoomOnly = TeleportPathPlanner.PlanBestRoute(near with { CurrentZoom = 5 }).Chosen;
        Assert.Equal(RouteStrategyKind.ZoomOnly, zoomOnly.Strategy);
        Assert.Equal(0, zoomOnly.DragSegments);
        Assert.Equal(1, zoomOnly.ZoomCount);
    }

    [Fact]
    public void PlannerUsesTeleportRegionForDistantTargets()
    {
        var far = CreatePlan() with
        {
            TargetX = 9500,
            TargetY = -1850,
            CountryPositions = new Dictionary<string, double[]> { ["纳塔"] = [8973.89, -1879.04] }
        };
        var route = TeleportPathPlanner.PlanBestRoute(far);
        Assert.Equal(RouteStrategyKind.SwitchAreaThenPlan, route.Chosen.Strategy);
        Assert.Equal("纳塔", route.Chosen.SwitchAreaName);
        Assert.Equal(0, route.Chosen.DragSegments);
        Assert.Equal(route.Candidates.Min(c => c.EstimatedMs), route.Chosen.EstimatedMs);
    }

    [Fact]
    public void UnavailableControlsAndOffScreenIndicatorBlockGeometricClick()
    {
        const double mapScale = TeleportClickSafeZone.CalibratedMapScaleFactor;
        static bool TryProject(double x, double y, DynamicBigMapOcclusions? occlusions, int width = 1920)
            => TeleportClickSafeZone.TryComputeGeometricClick((960 - x) / mapScale, (540 - y) / mapScale,
                0, 0, mapScale, 1, "Teyvat", width, 1080, 1, null, out _, out _, occlusions);

        Assert.True(TryProject(142, 520, null));
        Assert.False(TryProject(142, 520, new DynamicBigMapOcclusions([new(142, 520, false, 0, 20)], false)));
        Assert.False(TryProject(45, 540, null));
        Assert.False(TryProject(960, 540, null, 2560));
    }

    [Fact]
    public void CancelBeforeMapReadyNeverCapturesOrWaits()
    {
        var ct = new CancellationToken(canceled: true);
        Assert.Throws<OperationCanceledException>(() => new GeminiTpTask(ct));
    }

    [Fact]
    public async Task CancelDuringMapOpenStopsBeforeNextCapture()
    {
        using var cts = new CancellationTokenSource();
        int captures = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GeminiTpTask.WaitForBigMapInputReadyCoreAsync(100, cts.Token, () => 0,
                _ => throw new InvalidOperationException("取消后不应继续等待"),
                _ =>
                {
                    captures++;
                    cts.Cancel();
                    return true;
                }));
        Assert.Equal(1, captures);
    }

    [Fact]
    public void ConfirmationSharesOnePressIntervalAndRequiresTransition()
    {
        int count = 0;
        var attempt = new TeleportConfirmExecutor.ConfirmAttempt();
        Assert.True(attempt.TryPress(100, 280, () => count++));
        Assert.False(attempt.TryPress(379, 280, () => count++));
        Assert.True(attempt.TryPress(380, 280, () => count++));
        Assert.Equal(2, count);

        var watch = new TeleportConfirmExecutor.TransitionWatch(200);
        Assert.Null(watch.Observe(0, true, false, 0, false));
        Assert.Null(watch.Observe(1, false, false, 30, true));
        Assert.Equal(TeleportConfirmExecutor.TransitionStatus.MapExitedWithoutTransition,
            watch.Observe(201, false, false, 0, true));
        Assert.Equal(TeleportConfirmExecutor.TransitionStatus.TransitionObserved,
            watch.Observe(202, false, true, 0, false));
    }

    [Fact]
    public void BusyOrExpiredPriorCannotAuthorizeLongJump()
    {
        var origin = new Point2f(500, 500);
        Assert.True(MiniMapParallelLocator.IsLocalMatchDisplacementPlausible(origin, new Point2f(550, 500), 300));
        Assert.False(MiniMapParallelLocator.IsLocalMatchDisplacementPlausible(origin, new Point2f(800, 500), 10000));
    }

    [Fact]
    public void BundledTemplatesAreLoadableWithoutExternalPlugin()
    {
        var assets = GeminiTeleportAssets.Get(AppContext.BaseDirectory, 1920, 1080);
        Assert.NotNull(assets.MapScaleButtonRo.TemplateImageMat);
        Assert.NotEmpty(assets.MapChooseIconRoList);
        var folder = Path.Combine(AppContext.BaseDirectory, "GameTask", "QuickTeleport", "Assets", "1920x1080", "switch");
        var names = Directory.EnumerateFiles(folder, "*.png").ToArray();
        Assert.Equal(31, names.Length);
        foreach (var path in names)
        {
            using var template = GeminiAssetLoader.LoadAssetImage(AppContext.BaseDirectory, "QuickTeleport",
                Path.Combine("switch", Path.GetFileName(path)), 1920, 1080);
            Assert.False(template.Empty());
        }
    }

    private static PlanInput CreatePlan()
        => new("Teyvat", "Teyvat", new Point2f(0, 0), 4, 300, 80, "蒙德", 4.4, 6,
            TeleportClickSafeZone.CalibratedMapScaleFactor, .05, true, new Dictionary<string, double[]>(),
            new CostModelParams(595, 280, 80, 215, 10, 55, true, 1.1, .15, GeminiDelayProfile.Default, 1));
}
