using System.Text.Json;
using BetterGI.Plugin.GeminiTeleport;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.Service;
using CommunityToolkit.Mvvm.Messaging;
using CommunityToolkit.Mvvm.Messaging.Messages;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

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
        NavigationInstance.PublishPosition("Teyvat", position, DateTime.UtcNow);
        Assert.False(NavigationPositionCache.InvalidateIfRuntimeChanged(first));
        Assert.True(NavigationPositionCache.TryGetNavImagePrior("Teyvat", 5000, out var cached, out _));
        Assert.Equal(position, cached);
        Assert.True(NavigationPositionCache.InvalidateIfRuntimeChanged(new object()));
        Assert.False(NavigationPositionCache.TryGetNavImagePrior("Teyvat", 5000, out _, out _));
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void OnlyGeminiWithFixedStatueSkipsPreOpeningMap(bool useGemini, bool nearest, bool preOpen)
    {
        Assert.Equal(preOpen, TpTask.ShouldPreOpenMapForStatue(useGemini, nearest));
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
    public void BrightnessJumpWhileMapIsVisibleCannotConfirmTeleport()
    {
        var watch = new TeleportConfirmExecutor.TransitionWatch(200);
        Assert.Null(watch.Observe(0, true, false, 40, false));
        Assert.Null(watch.Observe(100, true, true, 100, false));
        Assert.Equal(TeleportConfirmExecutor.TransitionStatus.TransitionObserved,
            watch.Observe(200, false, false, 40, false));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void ExistingPanelIsDetectedBeforeClick(bool hasCloseButton, bool hasTeleport, bool expected)
    {
        var assets = GeminiTeleportAssets.Get(AppContext.BaseDirectory, 1920, 1080);
        using var frame = new GameCaptureRegion(new Mat(1080, 1920, MatType.CV_8UC3, Scalar.Black), 0, 0);
        if (hasCloseButton)
        {
            var template = assets.MapCloseButtonWhiteRo.TemplateImageMat!;
            using var roi = frame.SrcMat[new Rect(1842, 8, template.Width, template.Height)];
            template.CopyTo(roi);
        }
        if (hasTeleport)
        {
            var template = assets.TeleportButtonRo.TemplateImageMat!;
            using var roi = frame.SrcMat[new Rect(1450, 970, template.Width, template.Height)];
            template.CopyTo(roi);
        }

        Assert.Equal(expected, assets.HasOpenPanel(frame));
    }

    [Theory]
    [InlineData("TheChasm", "Teyvat", "Exact", true)]
    [InlineData("Teyvat", "TheChasm", "Normalized", true)]
    [InlineData("TheChasm", "TheChasm", "Exact", false)]
    [InlineData("TheChasm", "Teyvat", "Fuzzy", false)]
    [InlineData("TheChasm", null, "Skip", false)]
    [InlineData(null, "Teyvat", "Exact", false)]
    public void OnlyKnownMismatchingMapsBlockFixedCenter(string? expectedMap, string? actualMap, string mode, bool blocked)
    {
        var area = actualMap is null
            ? BottomRightAreaResult.Unknown with { OcrPath = "SkipCulture", MatchMode = mode }
            : new BottomRightAreaResult(BottomRightAreaKind.MatchedKnownArea, MapName: actualMap, MatchMode: mode);
        Assert.Equal(blocked, AreaSwitchExecutor.ConflictsWithFixedCenter(expectedMap, area));
        Assert.False(AreaSwitchExecutor.ConflictsWithFixedCenter(expectedMap, null));
        Assert.False(AreaSwitchExecutor.ConflictsWithFixedCenter(expectedMap, BottomRightAreaResult.Unknown));
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public void ProbeOnlyReportsSuccessAtInformationLevel(bool debug, bool success)
    {
        var logger = new ProbeLogger(debug);
        var probe = new TeleportProbeSession(logger, "Teyvat");
        probe.SetPositionInfo("L2_Landmarks");
        probe.CompleteAndLog(success);

        var info = logger.Entries.Where(entry => entry.Level == LogLevel.Information).ToArray();
        Assert.Equal(success ? 1 : 0, info.Length);
        if (success)
        {
            Assert.Contains("L2_Landmarks", info[0].Message);
            Assert.Contains("ms", info[0].Message);
        }
        Assert.Equal(debug, logger.Entries.Any(entry => entry.Level == LogLevel.Debug && entry.Message.Contains("[GeminiProbe]")));
    }

    private sealed class ProbeLogger(bool debug) : ILogger
    {
        public List<(LogLevel Level, string Message)> Entries { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => debug || logLevel >= LogLevel.Information;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Entries.Add((logLevel, formatter(state, exception)));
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

    [Theory]
    [InlineData(2.361)]
    [InlineData(2.66)]
    [InlineData(2.661)]
    public void LegacyDragFactorCannotChangeGeminiProjection(double legacy)
    {
        var config = new TpConfig { MapScaleFactor = legacy, TeleportOperationDelayMilliseconds = 30 };
        var settings = new GeminiTeleportSettings(config);
        var click = TeleportClickSafeZone.PredictScreenPoint1080(600, 200, 0, 0, settings.MapScaleFactor, 2);
        Assert.Equal(258.42, click.ClickX1080, 4);
        Assert.Equal(306.14, click.ClickY1080, 4);
        Assert.Equal(legacy, config.MapScaleFactor);
        Assert.Equal(1.5, settings.OperationDelayScale);
    }

    [Fact]
    public void DistortedBackgroundViewportDoesNotExposeAStandaloneClickCenter()
    {
        Point2f[] corners = [new(100, 100), new(100, 370), new(580, 370), new(580, 100)];
        var regular = BigMapRegionMatcher.GetViewportFromCorners(corners);
        Assert.NotEqual(default, regular.Center);
        Assert.True(regular.Rect.Width > 0);
        corners[3] = new Point2f(350, 100);
        var distorted = BigMapRegionMatcher.GetViewportFromCorners(corners);
        Assert.Equal(default, distorted.Rect);
        Assert.Equal(default, distorted.Center);
    }

    [Fact]
    public void AreaDrawerMustCloseBeforeUsingCalibratedCenter()
    {
        Assert.Equal(1234, AreaSwitchExecutor.ConfirmAreaClick(1234, drawerClosed: true));
        Assert.Throws<RetryException>(() => AreaSwitchExecutor.ConfirmAreaClick(1234, drawerClosed: false));
    }

    [Fact]
    public void NavigationPriorIsMapScopedAndKeepsOriginalMessageContract()
    {
        var recipient = new object();
        PropertyChangedMessage<object>? lastMessage = null;
        WeakReferenceMessenger.Default.Register<PropertyChangedMessage<object>>(recipient, (_, msg) => lastMessage = msg);
        try
        {
            var capturedAt = DateTime.UtcNow;
            var expected = new Point2f(500, 600);
            var config = JsonSerializer.Deserialize<TpConfig>("""{"useGeminiTeleport":true}""",
                new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
            Assert.True(config?.UseGeminiTeleport);
            NavigationPositionCache.InvalidateIfRuntimeChanged(new object());
            NavigationInstance.PublishPosition("TheChasm", expected, capturedAt);
            Assert.NotNull(lastMessage);
            Assert.Equal("SendCurrentPosition", lastMessage.PropertyName);
            Assert.Equal(expected, Assert.IsType<Point2f>(lastMessage.NewValue));
            Assert.True(NavigationPositionCache.TryGetNavImagePrior("TheChasm", 10000, out var hit, out _));
            Assert.Equal(expected, hit);
            Assert.False(NavigationPositionCache.TryGetNavImagePrior("Teyvat", 10000, out _, out _));

            NavigationInstance.PublishPosition("Teyvat", new Point2f(400, 800), capturedAt.AddMilliseconds(-500));
            Assert.True(NavigationPositionCache.TryGetNavImagePrior("TheChasm", 10000, out _, out _));
            NavigationPositionCache.Invalidate();
            NavigationInstance.PublishPosition("Teyvat", expected, capturedAt.AddSeconds(-20));
            Assert.False(NavigationPositionCache.TryGetNavImagePrior("Teyvat", 10000, out _, out _));

            WeakReferenceMessenger.Default.Send(new PropertyChangedMessage<object>(
                typeof(Navigation), "SendCurrentPosition", new object(), expected));
            Assert.False(NavigationPositionCache.TryGetNavImagePrior("Teyvat", 10000, out _, out _));
        }
        finally
        {
            NavigationPositionCache.Invalidate();
            WeakReferenceMessenger.Default.UnregisterAll(recipient);
        }
    }

    private static PlanInput CreatePlan()
        => new("Teyvat", "Teyvat", new Point2f(0, 0), 4, 300, 80, "蒙德", 4.4, 6,
            TeleportClickSafeZone.CalibratedMapScaleFactor, .05, true, new Dictionary<string, double[]>(),
            new CostModelParams(595, 280, 80, 215, 10, 55, true, 1.1, .15, GeminiDelayProfile.Default, 1));
}
