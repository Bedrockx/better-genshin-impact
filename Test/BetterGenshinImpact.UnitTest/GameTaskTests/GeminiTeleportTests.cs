using System.Text.Json;
using BetterGI.Plugin.GeminiTeleport;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Service;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoPathing;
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
    public void ExistingProfilesKeepOriginalTeleport()
    {
        var config = JsonSerializer.Deserialize<TpConfig>("{}");
        Assert.NotNull(config);
        Assert.False(config.UseGeminiTeleport);
        Assert.True(config.MapZoomEnabled);
        Assert.Equal(100, config.TeleportOperationDelayPercentage);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"gemini":null}""")]
    [InlineData("""{"gemini":{}}""")]
    [InlineData("""{"maxZoomLevel":3.5,"mapScaleFactor":2.661}""")]
    public void OlderProfilesKeepGeminiDefaults(string json)
    {
        var tp = JsonSerializer.Deserialize<TpConfig>(json, ConfigService.JsonOptions)!;
        Assert.False(tp.UseGeminiTeleport);
        AssertGeminiDefaults(new GeminiTeleportSettings(tp));
    }

    [Fact]
    public void NestedSettingsPersistAndResetWithoutChangingCommonSettings()
    {
        const string json = """
            {
              "tpConfig": {
                "useGeminiTeleport": true, "teleportOperationDelayMilliseconds": 31, "maxZoomLevel": 3.5,
                "gemini": {
                  "minZoomLevel": 2.3, "maxZoomLevel": 4.7, "recognitionDelayScale": 1.79,
                  "enableWheelZoom": false, "wheelZoomMaxDelta": 0.8, "allowDragOutsideWindow": false,
                  "useFastOpenMap": true, "useLandmarkPositioning": false, "debugProbeMode": false,
                  "costSwitchAreaMs": 506.1, "costZoomSliderBaseMs": 270.2, "costZoomWheelBaseMs": 90.3,
                  "costDragFixedMs": 225.4, "costDragMsPer100Px": 15.5, "costLocalLocateMs": 55.6,
                  "costSecondarySelectMs": 605.7
                }
              }
            }
            """;
        var options = ConfigService.JsonOptions;
        var config = JsonSerializer.Deserialize<AllConfig>(json, options)!;
        int saves = 0;
        config.OnAnyChangedAction = () => saves++;
        config.InitEvent();
        var tp = config.TpConfig;
        var gemini = tp.Gemini;
        var current = new GeminiTeleportSettings(tp);

        gemini.CostSwitchAreaMs = 527.125;
        gemini.UseLandmarkPositioning = true;
        Assert.Equal(2, saves);
        var saved = JsonSerializer.SerializeToElement(config, options);
        var values = saved.GetProperty("tpConfig").GetProperty("gemini");
        Assert.False(values.TryGetProperty("resetVersion", out _));
        Assert.False(values.TryGetProperty("calibrationLock", out _));
        Assert.False(values.TryGetProperty("operationDelayScale", out _));
        var next = new GeminiTeleportSettings(saved.Deserialize<AllConfig>(options)!.TpConfig);

        int beforeReset = saves;
        gemini.Reset();
        Assert.True(saves > beforeReset);
        Assert.Same(gemini, tp.Gemini);
        Assert.True(tp.UseGeminiTeleport);
        Assert.Equal(31, tp.TeleportOperationDelayMilliseconds);
        Assert.Equal(3.5, tp.MaxZoomLevel);
        var afterReset = new GeminiTeleportSettings(tp);
        AssertGeminiDefaults(afterReset);
        Assert.NotEqual(current.ResetVersion, afterReset.ResetVersion);

        // 已创建的传送快照不受配置修改及重置影响，下一次传送则读取最新值。
        Assert.False(current.UseLandmarkPositioning);
        Assert.Equal(506.1, current.CostSwitchAreaMs);
        Assert.True(next.UseLandmarkPositioning);
        Assert.Equal(527.125, next.CostSwitchAreaMs);
        Assert.Equal(2.3, next.MinZoomLevel);
        Assert.Equal(4.7, next.MaxZoomLevel);
        Assert.False(next.EnableWheelZoom);
        Assert.Equal(0.8, next.WheelZoomMaxDelta);
        Assert.False(next.AllowDragOutsideWindow);
        Assert.True(next.UseFastOpenMap);
        Assert.False(next.DebugProbeMode);
        Assert.Equal(1.55, next.CreateDelayProfile().OperationDelayScale);
        Assert.Equal(1.8, next.CreateDelayProfile().RecognitionDelayScale);
        Assert.Equal(270.2, next.CostZoomSliderBaseMs);
        Assert.Equal(90.3, next.CostZoomWheelBaseMs);
        Assert.Equal(225.4, next.CostDragFixedMs);
        Assert.Equal(15.5, next.CostDragMsPer100Px);
        Assert.Equal(55.6, next.CostLocalLocateMs);
        Assert.Equal(605.7, next.CostSecondarySelectMs);
    }

    [Theory]
    [InlineData("""{"minZoomLevel":5,"maxZoomLevel":2}""", 5, 5)]
    [InlineData("""{"maxZoomLevel":2,"minZoomLevel":5}""", 5, 5)]
    [InlineData("""{"maxZoomLevel":10,"minZoomLevel":-2}""", 1, 6)]
    [InlineData("""{"minZoomLevel":"NaN","maxZoomLevel":"Infinity"}""", 1, 6)]
    public void ZoomBoundsAreConsistentInEitherOrder(string json, double min, double max)
    {
        var config = JsonSerializer.Deserialize<GeminiTeleportConfig>(json, ConfigService.JsonOptions)!;
        Assert.Equal(min, config.MinZoomLevel);
        Assert.Equal(max, config.MaxZoomLevel);
        config.MinZoomLevel = 6;
        config.MaxZoomLevel = 1;
        Assert.Equal(6, config.MaxZoomLevel);
        config.Reset();
        Assert.Equal(1, config.MinZoomLevel);
        Assert.Equal(6, config.MaxZoomLevel);
    }

    [Fact]
    public void InvalidInputsAreNormalizedBeforeSaving()
    {
        var config = new GeminiTeleportConfig
        {
            RecognitionDelayScale = 0.1,
            WheelZoomMaxDelta = double.NaN,
            CostSwitchAreaMs = 1,
            CostZoomSliderBaseMs = 10000,
            CostZoomWheelBaseMs = double.NegativeInfinity,
            CostDragFixedMs = double.PositiveInfinity,
            CostDragMsPer100Px = 0,
            CostLocalLocateMs = double.NaN,
            CostSecondarySelectMs = -1
        };
        Assert.Equal(0.2, config.RecognitionDelayScale);
        Assert.Equal(1.1, config.WheelZoomMaxDelta);
        Assert.Equal(50, config.CostSwitchAreaMs);
        Assert.Equal(3000, config.CostZoomSliderBaseMs);
        Assert.Equal(80, config.CostZoomWheelBaseMs);
        Assert.Equal(290, config.CostDragFixedMs);
        Assert.Equal(1, config.CostDragMsPer100Px);
        Assert.Equal(55, config.CostLocalLocateMs);
        Assert.Equal(595, config.CostSecondarySelectMs);
        config.RecognitionDelayScale = 5;
        config.WheelZoomMaxDelta = -1;
        Assert.Equal(3, config.RecognitionDelayScale);
        Assert.Equal(0.1, config.WheelZoomMaxDelta);
        config.RecognitionDelayScale = double.NaN;
        config.WheelZoomMaxDelta = 5;
        Assert.Equal(1, config.RecognitionDelayScale);
        Assert.Equal(2.5, config.WheelZoomMaxDelta);
    }

    private static void AssertGeminiDefaults(GeminiTeleportSettings settings)
    {
        Assert.Equal(1, settings.MinZoomLevel);
        Assert.Equal(6, settings.MaxZoomLevel);
        Assert.Equal(1, settings.RecognitionDelayScale);
        Assert.True(settings.EnableWheelZoom);
        Assert.Equal(1.1, settings.WheelZoomMaxDelta);
        Assert.True(settings.AllowDragOutsideWindow);
        Assert.False(settings.UseFastOpenMap);
        Assert.True(settings.UseLandmarkPositioning);
        Assert.True(settings.DebugProbeMode);
        Assert.Equal(780, settings.CostSwitchAreaMs);
        Assert.Equal(280, settings.CostZoomSliderBaseMs);
        Assert.Equal(80, settings.CostZoomWheelBaseMs);
        Assert.Equal(290, settings.CostDragFixedMs);
        Assert.Equal(8.5, settings.CostDragMsPer100Px);
        Assert.Equal(55, settings.CostLocalLocateMs);
        Assert.Equal(595, settings.CostSecondarySelectMs);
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
    [InlineData(true, false, "无", false, false)]
    [InlineData(true, false, "", false, false)]
    [InlineData(true, false, null, false, false)]
    [InlineData(true, true, "蒙德", false, false)]
    [InlineData(true, false, "蒙德", true, true)]
    [InlineData(false, false, "无", true, false)]
    [InlineData(false, true, "蒙德", true, false)]
    [InlineData(false, false, "蒙德", true, true)]
    public void OnlyGeminiWithoutDispatchSkipsPathPreOpen(
        bool useGemini, bool fetching, string? country, bool open, bool check)
    {
        Assert.Equal((open, check), PathExecutor.GetDispatchMapPlan(useGemini, fetching, country));
    }

    [Theory]
    [InlineData(false, false, false, nameof(GeminiTpTask.InitialMapState.Closed), 0)]
    [InlineData(true, true, false, nameof(GeminiTpTask.InitialMapState.Ready), 0)]
    [InlineData(false, true, true, nameof(GeminiTpTask.InitialMapState.Ready), 1)]
    [InlineData(false, true, false, nameof(GeminiTpTask.InitialMapState.SliderTimeout), 1)]
    public async Task PreOpenedMapWaitsForSliderInsteadOfPressingMapAgain(
        bool slider, bool mapVisible, bool sliderAppears, string expected, int expectedWaits)
    {
        int waits = 0;
        var state = await GeminiTpTask.ResolveInitialMapAsync(slider, mapVisible, () =>
        {
            waits++;
            return Task.FromResult(sliderAppears);
        });
        Assert.Equal(expected, state.ToString());
        Assert.Equal(expectedWaits, waits);
    }

    [Fact]
    public async Task PreOpenedMapWaitPropagatesCancellation()
    {
        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            GeminiTpTask.ResolveInitialMapAsync(false, true, () => Task.FromCanceled<bool>(cancel.Token)));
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
        bool Press(long now) => attempt.TryPress(280, 0, () => 0, () => count++, () => now);
        Assert.True(Press(100));
        Assert.False(Press(379));
        Assert.True(Press(380));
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
    [InlineData(true, true, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    public void ProbeOnlyReportsSuccessAtInformationLevel(bool debug, bool probeEnabled, bool success)
    {
        var config = new TpConfig { Gemini = { DebugProbeMode = probeEnabled } };
        var logger = new ProbeLogger(debug);
        var probe = new TeleportProbeSession(logger, "Teyvat", new GeminiTeleportSettings(config).DebugProbeMode);
        probe.SetPositionInfo("L2_Landmarks");
        probe.CompleteAndLog(success);

        var info = logger.Entries.Where(entry => entry.Level == LogLevel.Information).ToArray();
        Assert.Equal(success ? 1 : 0, info.Length);
        if (success)
        {
            Assert.Contains("L2_Landmarks", info[0].Message);
            Assert.Contains("ms", info[0].Message);
        }
        Assert.Equal(debug && probeEnabled,
            logger.Entries.Any(entry => entry.Level == LogLevel.Debug && entry.Message.Contains("[GeminiProbe]")));
    }

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    public void ConfirmTimingOnlyCountsDeliveredPressesOnTheFinalClick(bool debug, bool enabled, bool transitioned)
    {
        var logger = new ProbeLogger(debug);
        var probe = new TeleportProbeSession(logger, "Teyvat", enabled);
        var attempt = new TeleportConfirmExecutor.ConfirmAttempt(probe);
        int sent = 0;
        bool Press(long now) => attempt.TryPress(280, 0, () => 0, () => sent++, () => now);
        probe.MarkTargetClicked();
        Assert.True(Press(100));
        probe.MarkTargetClicked();
        Assert.False(Press(379)); // 重新点击不重置限频
        Assert.True(Press(380));
        Assert.True(Press(660));
        if (transitioned) probe.MarkActionCompleted();
        Assert.True(Press(940)); // 过渡后的落地补救独立于点击确认
        Assert.Equal(4, sent);
        probe.CompleteAndLog(transitioned);

        var timings = logger.Entries.Where(e => e.Message.Contains("[GeminiConfirmTiming]")).ToArray();
        if (debug && enabled && transitioned)
        {
            var entry = Assert.Single(timings);
            Assert.Equal(LogLevel.Debug, entry.Level);
            Assert.Contains("clicks=2 presses=2", entry.Message);
        }
        else Assert.Empty(timings);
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

    private sealed class EmptyRecovery(Func<ImageRegion> capture) : JobUiContext
    {
        internal override ImageRegion CaptureToRectArea() => capture();
        internal override DateTimeOffset ServerTime => new(2026, 12, 27, 4, 0, 0, TimeSpan.Zero);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LocalCancellationDuringEmptyFrameRetriesKeepsSuspension(bool welkin)
    {
        var context = RunnerContext.Instance;
        bool original = context.IsSuspend;
        int before = context.AutoPickTriggerStopCount;
        int calls = 0;
        using var cts = new CancellationTokenSource();
        try
        {
            context.IsSuspend = false;
            var ui = new EmptyRecovery(() =>
            {
                using var frame = GeminiRuntime.CaptureWithRetry(() =>
                {
                    if (++calls == 2)
                    {
                        context.IsSuspend = true;
                        cts.CancelAfter(65);
                    }
                    return null;
                }, () => TaskControl.TrySuspend(cts.Token), cts.Token);
                throw new InvalidOperationException("暂停后不应得到有效画面");
            });
            if (welkin)
            {
                await Assert.ThrowsAsync<OperationCanceledException>(() =>
                    new BlessingOfTheWelkinMoonTask().Start(cts.Token, ui));
            }
            else
            {
                Assert.Throws<RetryException>(() => MapZoomExecutor.ReadRequiredZoom(() => null, () => { }));
                await Assert.ThrowsAsync<OperationCanceledException>(() => new ReturnMainUiTask().Start(cts.Token, ui));
            }
            Assert.Equal(2, calls);
            Assert.True(context.IsSuspend);
            Assert.Equal(before, context.AutoPickTriggerStopCount);
        }
        finally
        {
            context.IsSuspend = original;
        }
    }

    [Fact]
    public void CancelingLocalWaitPreservesManualSuspension()
    {
        var context = RunnerContext.Instance;
        bool original = context.IsSuspend;
        int originalStopCount = context.AutoPickTriggerStopCount;
        try
        {
            context.IsSuspend = true;
            using var cts = new CancellationTokenSource();
            cts.CancelAfter(20);
            Assert.True(TaskControl.PauseWaitCanceled(1000, cts.Token));
            Assert.Throws<OperationCanceledException>(() => TaskControl.TrySuspend(cts.Token));
            Assert.True(context.IsSuspend);
            Assert.Equal(originalStopCount, context.AutoPickTriggerStopCount);
        }
        finally
        {
            context.IsSuspend = original;
        }
    }

    private static PlanInput CreatePlan()
        => new("Teyvat", "Teyvat", new Point2f(0, 0), 4, 300, 80, "蒙德", 4.4, 6,
            TeleportClickSafeZone.CalibratedMapScaleFactor, .05, true, new Dictionary<string, double[]>(),
            new CostModelParams(595, 280, 80, 215, 10, 55, true, 1.1, .15, GeminiDelayProfile.Default, 1));
}
