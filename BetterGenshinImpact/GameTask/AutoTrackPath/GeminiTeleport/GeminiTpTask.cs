using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Recognition;
using BetterGenshinImpact.Core.Recognition.OpenCv;
using BetterGenshinImpact.Core.Simulator.Extensions;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.AutoTrackPath.Model;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Common.Exceptions;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Common.Map.Maps;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.GameTask.Model.Area;
using BetterGenshinImpact.Helpers;
using BetterGenshinImpact.Helpers.Extensions;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vanara.PInvoke;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>
/// 哈基米快速传送。移植自 AYAPNZ/bettergi-plugins 的 BetterGI.Plugin.GeminiTeleport v1.2.0。
/// 1. 定位：开图并行小地图、传送点网络、已预热的提瓦特索引、局部与全图特征匹配。
/// 2. 耗时代价最短路径规划：基于实机极限机制标定权重在原地直点 / 仅缩放 / 直拖 / 单缩放拖动 / 8 大区跳板 / 二次选点中选期望耗时最小路径；
/// 3. 路径规划与执行器共享独立的操作和识别延时档位，落地检测采用两阶段等待。
/// </summary>
internal sealed class GeminiTpTask
{
    private const double DisplayTpPointZoomLevel = 4.4;
    private const double MoonCanonDisplayTpPointZoomLevel = 3.6;
    private const double AlwaysVisibleTpPointZoomLevel = 6.0;
    private const string NavLocalSource = "L2_BigMapLocal_NavPrior";
    private const string BigMapUiMissingMessage = "当前不在地图界面";
    private const int BigMapOpenPaimonCheckDelayMs = 230;
    private const int MultiPressCleanOpenMinElapsedMs = 420;

    private static readonly IReadOnlyDictionary<string, double[]> CalibratedTeyvatCountryPositions =
        new Dictionary<string, double[]>(StringComparer.Ordinal)
        {
            ["蒙德"] = [-876.53, 2277.53],
            ["璃月"] = [270.11, -665.78],
            ["稻妻"] = [-4400.35, -3050.01],
            ["须弥"] = [2876.45, -374.13],
            ["枫丹"] = [4514.59, 3630.81],
            ["纳塔"] = [8973.89, -1879.04],
            ["挪德卡莱"] = [9451.96, 1661.70],
            ["至冬"] = [6754.45, 9480.74],
        };
    private static readonly IReadOnlyDictionary<string, Point2f> IndependentMapSwitchCenters =
        new Dictionary<string, Point2f>(StringComparer.Ordinal)
        {
            [MapTypes.Enkanomiya.ToString()] = new Point2f(291.59f, 278.25f),
            [MapTypes.AncientSacredMountain.ToString()] = new Point2f(-151.04f, 309.03f),
            [MapTypes.SeaOfBygoneEras.ToString()] = new Point2f(4525.29f, 1548.03f),
            [MapTypes.TempleOfSpace.ToString()] = new Point2f(422.99f, -54.62f),
            [MapTypes.TheChasm.ToString()] = new Point2f(900.43f, 1018.18f),
            [MapTypes.MoonCanon.ToString()] = new Point2f(-2574.78f, -1565.36f),
        };

    private readonly GeminiRuntime _runtime;
    private readonly TpConfig _tpConfig;
    private readonly GeminiTeleportConfig _calibrationConfig;
    private readonly GeminiTeleportSettings _settings;
    private readonly ILogger _logger;
    private readonly ILogger? _detailLogger;
    private readonly CancellationToken _ct;

    private readonly Rect _captureRect;
    private readonly double _zoomOutMax1080PRatio;
    private readonly double _effectiveMapScaleFactor;
    private readonly string _mapMatchingMethod;
    private readonly GeminiDelayProfile _delays;
    private readonly CultureInfo _cultureInfo;

    private readonly GeminiTeleportAssets _assets;
    private readonly SwitchAreaRegionAssets _switchAreaAssets;
    private readonly BlessingOfTheWelkinMoonTask _welkinTask;
    private readonly MapZoomExecutor _zoomExecutor;
    private readonly MapDragExecutor _dragExecutor;
    private readonly AreaSwitchExecutor _areaSwitchExecutor;
    private readonly TeleportConfirmExecutor _confirmExecutor;

    private long _lastBigMapOpenedTick;

    internal GeminiTpTask(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        _runtime = new GeminiRuntime(ct);
        _runtime.EnsureActive();
        NavigationPositionCache.InvalidateIfRuntimeChanged(_runtime.Binding);
        var config = TaskContext.Instance().Config;
        _tpConfig = config.TpConfig;
        _calibrationConfig = _tpConfig.Gemini;
        _settings = new GeminiTeleportSettings(_tpConfig);
        _delays = _settings.CreateDelayProfile();
        _logger = TaskControl.Logger;
        _detailLogger = TeleportProbeSession.DetailLogger(_logger);
        _ct = ct;

        _captureRect = _runtime.SystemInfo.ScaleMax1080PCaptureRect;
        _zoomOutMax1080PRatio = _runtime.SystemInfo.ZoomOutMax1080PRatio;
        _effectiveMapScaleFactor = _settings.MapScaleFactor;
        _mapMatchingMethod = config.PathingConditionConfig.MapMatchingMethod;

        var param = new TpTaskParam();
        _cultureInfo = param.GameCultureInfo;

        _assets = GeminiTeleportAssets.Get(AppContext.BaseDirectory, _captureRect.Width, _captureRect.Height);
        _switchAreaAssets = SwitchAreaRegionAssets.Get(AppContext.BaseDirectory, _captureRect.Width, _captureRect.Height);
        _welkinTask = new BlessingOfTheWelkinMoonTask();

        _zoomExecutor = new MapZoomExecutor(_runtime, _tpConfig, _settings, _delays, TryGetBigMapZoomLevel, _logger, _ct);
        _dragExecutor = new MapDragExecutor(_runtime, _effectiveMapScaleFactor, _settings, _delays, _assets, _mapMatchingMethod, _logger, _ct);
        _areaSwitchExecutor = new AreaSwitchExecutor(_runtime, _delays, _assets, _switchAreaAssets, TryGetBigMapZoomLevel, _cultureInfo, _logger, _ct);
        _confirmExecutor = new TeleportConfirmExecutor(_runtime, config, _delays, _assets, _welkinTask, _logger, _ct);

        _runtime.ReleaseLeft();
    }

    #region 传送入口

    private async Task<bool> OpenBigMapUiInternalAsync(string mapName, Action<ImageRegion, double?> onOpened)
    {
        _ct.ThrowIfCancellationRequested();
        var diagnostics = new BigMapOpenDiagnostics(_settings.UseFastOpenMap);
        _runtime.Input.ReleaseAll();
        await PreciseDelayHelper.DelayAsync(_runtime, 5, _ct);
        await CheckInBigMapUiInternal(0, mapName, diagnostics, onOpened);
        diagnostics.Log(_logger, _ct);
        return diagnostics.OpenedForTask;
    }

    public async Task<(double, double)> Tp(double tpX, double tpY, string mapName = "Teyvat", bool force = false)
    {
        try
        {
            bool lastWasTpPointNotActivate = false;
            Exception? lastFailure = null;
            for (int i = 0; i < 3; i++)
            {
                try
                {
                    _ct.ThrowIfCancellationRequested();
                    return await TpOnceAsync(tpX, tpY, mapName, force, retryTimes: i, requireLoadingScreen: false, pullZoomForEdgeRecognition: lastWasTpPointNotActivate);
                }
                catch (TpPointNotActivate e)
                {
                    _ct.ThrowIfCancellationRequested();
                    lastFailure = e;
                    lastWasTpPointNotActivate = true;
                    await DismissNonMapOverlaySafelyAsync();
                    _logger.LogWarning("{Msg} 重试（{Attempt}/3）", e.Message, i + 1);
                }
                catch (Exception e) when (e is not OperationCanceledException and not NormalEndException)
                {
                    _ct.ThrowIfCancellationRequested();
                    lastFailure = e;
                    lastWasTpPointNotActivate = false;
                    _logger.LogWarning("传送失败，重试 {Attempt}/3 次，原因：{Msg}", i + 1, e.Message);
                    _logger.LogDebug(e, "传送失败异常详情");
                    try
                    {
                        _runtime.ReleaseLeft();
                        await new ReturnMainUiTask().Start(_ct, _runtime);
                    }
                    finally
                    {
                        NavigationPositionCache.Invalidate();
                    }
                }
            }

            throw new InvalidOperationException($"传送失败：{lastFailure?.Message}", lastFailure);
        }
        finally
        {
            NavigationPositionCache.Invalidate();
        }
    }

    private static List<GiTpPosition> GetNearestNTpPoints(double x, double y, string mapName, int n = 1)
    {
        if (n < 1)
        {
            throw new ArgumentException("The value of n must be greater than or equal to 1.", nameof(n));
        }

        return MapLazyAssets.Get().ScenesDic[mapName].Points
            .OrderBy(tp => Math.Pow(tp.X - x, 2) + Math.Pow(tp.Y - y, 2))
            .Take(n)
            .ToList();
    }

    #endregion

    #region 核心调度主链

    // 保留独立像素，供 L1 失败时定位。
    private static Mat RetainFrame(Mat frame) => frame.Clone();

    private async Task<(double, double)> TpOnceAsync(
        double tpX,
        double tpY,
        string mapName,
        bool force,
        int retryTimes,
        bool requireLoadingScreen,
        bool pullZoomForEdgeRecognition)
    {
        var nTpPoints = GetNearestNTpPoints(tpX, tpY, mapName, 2);
        var targetTp = nTpPoints[0];
        double x = force ? tpX : targetTp.X;
        double y = force ? tpY : targetTp.Y;
        string? country = force ? null : targetTp.Country;
        double disBetweenTp = nTpPoints.Count >= 2
            ? Math.Sqrt(Math.Pow(nTpPoints[0].X - nTpPoints[1].X, 2) + Math.Pow(nTpPoints[0].Y - nTpPoints[1].Y, 2))
            : 10_000d;

        var probe = new TeleportProbeSession(_logger, mapName, _settings.DebugProbeMode, _detailLogger is not null);
        _runtime.Calibration.BeginAttempt(_delays, _settings, retryTimes > 0);
        var area = _runtime.SystemInfo.CaptureAreaRect;
        _runtime.DragTiming = GeminiDragTiming.Enabled(_settings, mapName, area.Width, area.Height,
            retryTimes, force, _runtime.ActivityVersion)
            ? new GeminiDragTiming(_tpConfig, _settings, _delays.DragStepIntervalMs) : null;

        _runtime.ActionTiming = GeminiActionTiming.Enabled(_settings, area.Width, area.Height,
            retryTimes, force, _runtime.ActivityVersion) && !pullZoomForEdgeRecognition
            ? new GeminiActionTiming(_tpConfig, _settings) : null;

        void FinishTiming(bool success)
        {
            if (_runtime.DragTiming is null && _runtime.ActionTiming is null) return;
            bool uninterrupted = !_ct.IsCancellationRequested && !RunnerContext.Instance.IsSuspend
                && ReferenceEquals(_runtime.Binding, TaskContext.Instance().Runtime)
                && ReferenceEquals(_tpConfig.Gemini, _calibrationConfig) && _tpConfig.UseGeminiTeleport
                && _calibrationConfig.RecognitionDelayScale == _settings.RecognitionDelayScale;
            _runtime.DragTiming?.Complete(success, uninterrupted, _runtime.Calibration.ZoomReadRetries);
            _runtime.ActionTiming?.Complete(success, uninterrupted, _runtime.Calibration.ZoomReadRetries);
        }

        try
        {
            double singleClickMaxZoom = ComputeClickMaxZoom(mapName, targetTp.X, targetTp.Y, disBetweenTp, retryTimes, force ? null : targetTp.Type);
            var (canUseSecondarySelect, secondarySelectMaxZoom) = ComputeSecondarySelectOption(
                mapName,
                targetTp,
                force,
                retryTimes,
                singleClickMaxZoom);
            bool isTeyvat = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal);
            if (isTeyvat)
            {
                WarmUpTeyvatFlann();
            }

            // 空之神殿底图配准有偏移，几何直点只信任实测切区中心。
            bool isTempleOfSpace = string.Equals(mapName, nameof(MapTypes.TempleOfSpace), StringComparison.Ordinal);
            AreaSwitchResult? lastAreaSwitch = null;

            // 1. 主界面有新鲜的导航先验时，让小地图匹配与开图动画并行。
            _ct.ThrowIfCancellationRequested();
            var miniMapTask = MiniMapParallelLocator.TryStartBeforeOpenMap(
                _runtime, _assets, mapName, _mapMatchingMethod, _logger, _ct, out bool alreadyInBigMap);

            Mat? initialUndergroundFrame = null;
            double currentZoom;
            bool pendingGroundSwitch;
            bool openedForTask = false;
            BottomRightAreaResult bottomRight;
            MiniMapLocateResult? miniResult;
            DynamicBigMapOcclusions? latestOcclusions;
            try
            {
                try
                {
                    // 2. 并行打开大地图。在首个大地图帧读取缩放、地下图层和右下角地区。
                    Func<Action<ImageRegion, double?>, Task>? openMap = alreadyInBigMap ? null : async onOpened =>
                    {
                        if (retryTimes > 0)
                            await OpenBigMapUiUntilAppearAsync(mapName, onOpened: onOpened);
                        else
                            openedForTask = await OpenBigMapUiInternalAsync(mapName, onOpened);
                    };
                    bool dismissedPanel;
                    (currentZoom, pendingGroundSwitch, bottomRight, latestOcclusions, dismissedPanel) =
                        await ReadZoomAndDetectUndergroundAsync(mapName, openMap, isTeyvat ? frame =>
                        {
                            initialUndergroundFrame?.Dispose();
                            initialUndergroundFrame = frame is null ? null : RetainFrame(frame);
                        } : null);
                    // 面板可能来自别的任务或手动操作，关闭后画面中心未必是玩家坐标。
                    alreadyInBigMap |= dismissedPanel;
                }
                finally
                {
                    miniResult = await MiniMapParallelLocator.AwaitSafelyAsync(
                        miniMapTask,
                        extraWaitBudgetMs: 120,
                        _logger,
                        _ct);
                }
            }
            catch
            {
                initialUndergroundFrame?.Dispose();
                throw;
            }

            using var ownedInitialUndergroundFrame = initialUndergroundFrame;

            // 3. 依据首帧地图判断是否切换，当前地图匹配时才使用地区先验。
            _runtime.BeginMapPlan();
            probe.SetInitialAreaInfo(bottomRight);
            probe.MarkBigMapReady();
            LogBottomRightAreaRead(bottomRight, mapName);

            bool matchesTargetMap = bottomRight.Kind == BottomRightAreaKind.MatchedKnownArea
                                    && string.Equals(bottomRight.MapName, mapName, StringComparison.Ordinal);
            bool willForceCrossMapSwitch = WillForceCrossMapSwitch(bottomRight, mapName);
            _runtime.Calibration.CrossMap = ClassifyCompletionMap(bottomRight, mapName, alreadyInBigMap || !openedForTask);
            bool returningToTeyvat = willForceCrossMapSwitch && isTeyvat;
            Point2f? areaPriorCenter = matchesTargetMap ? bottomRight.PriorCenter : null;
            double areaPriorRadius = matchesTargetMap ? bottomRight.PriorRadius : 0;
            bool miniMapConflictsWithArea = false;
            void UpdateOcclusions(DynamicBigMapOcclusions? occlusions) => latestOcclusions = occlusions;

            if (willForceCrossMapSwitch)
            {
                miniResult = null;
                pendingGroundSwitch = false;
                latestOcclusions = null;
                _detailLogger?.LogDebug("[GeminiSwitch] 右下角地区 {RawArea}（{MatchedArea}），切换到 {TargetMap}",
                    bottomRight.RawText, bottomRight.AreaName, mapName);
            }
            else if (miniResult is not null && areaPriorCenter is Point2f areaCenter)
            {
                double crossDist = Distance(miniResult.GenshinPos, areaCenter);
                double crossLimit = Math.Max(areaPriorRadius * 1.5, 1800.0);
                if (crossDist > crossLimit)
                {
                    _logger.LogWarning("小地图定位与当前地区不符，改用大地图定位");
                    miniResult = null;
                    miniMapConflictsWithArea = true;
                }
            }

            Task<double> PullZoomForEdgeRecognitionAsync(double zoom)
            {
                if (!pullZoomForEdgeRecognition) return Task.FromResult(zoom);

                return AdjustEdgeZoomAsync(zoom, _tpConfig.PrecisionThreshold, willForceCrossMapSwitch,
                    reason => EnsureBigMapOpenAsync(mapName, reason), IsCurrentlyInBigMapUi,
                    () =>
                    {
                        latestOcclusions = null;
                        return ReadCurrentZoomLevel();
                    },
                    async (from, target) =>
                    {
                        latestOcclusions = null;
                        await EnsureBigMapInputReadyAsync();
                        double adjusted = await _zoomExecutor.AdjustZoomAsync(from, target, ReadCurrentZoomLevel, ZoomPurpose.Recovery, probe);
                        await PreciseDelayHelper.DelayAsync(_runtime, _delays.EdgeZoomSettleMs, _ct);
                        return adjusted;
                    });
            }

            if (!willForceCrossMapSwitch && !pendingGroundSwitch)
            {
                currentZoom = await PullZoomForEdgeRecognitionAsync(currentZoom);
            }

            // 4. 确定开图初始中心点（单状态维护，尽量一次 Rect 定位兼得中心与校验框）
            Point2f currentCenter;
            Rect? verifiedBigMapRect = null;
            bool centerTrustedForGeomClick = false;
            bool initialOriginMeasured = true;
            bool checkInitialProjection = false;
            string currentMap = mapName;
            Point2f? knownPlayerWorldPos = null;

            async Task EnsureGroundLayerBeforeSiftOrDragAsync(double? clickMaxZoom = null)
            {
                if (!pendingGroundSwitch)
                {
                    return;
                }

                var ground = await EnsureGroundLayerAsync(expectedUnderground: true);
                if (ground?.Zoom is double groundZoom)
                {
                    currentZoom = groundZoom;
                }

                pendingGroundSwitch = false;
                verifiedBigMapRect = null;
                latestOcclusions = ground?.Occlusions;
                centerTrustedForGeomClick = false;
                if (clickMaxZoom is double maxZoom && _tpConfig.MapZoomEnabled
                    && currentZoom > maxZoom + _tpConfig.PrecisionThreshold)
                {
                    await EnsureBigMapInputReadyAsync();
                    currentZoom = await _zoomExecutor.AdjustZoomAsync(currentZoom, maxZoom, ReadCurrentZoomLevel, ZoomPurpose.Recovery, probe,
                        maxAllowedZoom: maxZoom + _tpConfig.PrecisionThreshold);
                }
            }

            const string undergroundAreaSource = "L2_UndergroundBrighten_AreaPrior";
            if (willForceCrossMapSwitch)
            {
                if (returningToTeyvat)
                {
                    bool hasNearest = TryFindNearestTeyvatCountry(
                        x, y, out string nearestCountry, out Point2f nearestCenter, preferredCountry: country);
                    string targetArea = hasNearest ? nearestCountry : (country ?? "蒙德");
                    var swRes = await _areaSwitchExecutor.SwitchAreaAsync(
                        targetArea,
                        ReadCurrentZoomLevel,
                        WaitMapStableOrTimeoutAsync,
                        probe,
                        knownZoomBefore: currentZoom,
                        switchKind: AreaSwitchKind.IndependentToTeyvat,
                        fixedCenterMap: hasNearest ? mapName : null);
                    _lastBigMapOpenedTick = 0;
                    lastAreaSwitch = swRes;
                    currentZoom = swRes.ZoomAfter;

                    if (swRes.NeedsPositionCheck)
                    {
                        // 过渡帧的归属或缩放不够可靠。先在提瓦特底图上验证，再允许任何缩放、拖动或点击。
                        await _areaSwitchExecutor.EnsureDirectClickOrLocateReadyAsync(lastAreaSwitch);
                        lastAreaSwitch = null;
                        Point2f? measured = hasNearest
                            ? TryLocateCenterLocal(mapName, nearestCenter, 350, ref currentZoom, out verifiedBigMapRect,
                                out _, updateOcclusions: UpdateOcclusions)
                            : null;
                        measured ??= TryLocateCenterFull(mapName, ref currentZoom, out verifiedBigMapRect,
                            updateOcclusions: UpdateOcclusions);
                        currentCenter = RequireReturnAnchor(measured, verifiedBigMapRect, hasNearest ? nearestCenter : null,
                            swRes.ZoomAfter, currentZoom, _captureRect.Width, _zoomOutMax1080PRatio);
                        if (pullZoomForEdgeRecognition)
                        {
                            verifiedBigMapRect = null;
                            currentZoom = await PullZoomForEdgeRecognitionAsync(currentZoom);
                        }
                        probe.SetPositionInfo("CrossMapReturnVerified");
                    }
                    else
                    {
                        currentZoom = await PullZoomForEdgeRecognitionAsync(currentZoom);
                        if (hasNearest && CalibratedTeyvatCountryPositions.ContainsKey(nearestCountry))
                        {
                            currentCenter = nearestCenter;
                            centerTrustedForGeomClick = true;
                        }
                        else
                        {
                            await _areaSwitchExecutor.EnsureDirectClickOrLocateReadyAsync(lastAreaSwitch);
                            lastAreaSwitch = null;
                            (currentCenter, verifiedBigMapRect, _, currentZoom, initialOriginMeasured) = await LocateInitialBigMapCenterWithRecoveryAsync(
                                mapName, x, y, currentZoom, updateOcclusions: UpdateOcclusions);
                            centerTrustedForGeomClick = initialOriginMeasured && !isTempleOfSpace;
                        }

                        probe.SetPositionInfo("CrossMapReturnSwitch");
                    }
                }
                else
                {
                    string areaDesc = MapTypesExtensions.ParseFromName(mapName).GetDescription();
                    var swRes = await _areaSwitchExecutor.SwitchAreaAsync(
                        areaDesc,
                        ReadCurrentZoomLevel,
                        WaitMapStableOrTimeoutAsync,
                        probe,
                        knownZoomBefore: currentZoom,
                        switchKind: AreaSwitchKind.CrossToIndependentMap,
                        fixedCenterMap: IndependentMapSwitchCenters.ContainsKey(mapName) ? mapName : null);
                    _lastBigMapOpenedTick = 0;
                    lastAreaSwitch = swRes;
                    currentZoom = await PullZoomForEdgeRecognitionAsync(swRes.ZoomAfter);

                    centerTrustedForGeomClick = IndependentMapSwitchCenters.TryGetValue(mapName, out var knownSwitchCenter);
                    if (centerTrustedForGeomClick
                        || _settings.Geometry.SwitchCenters.TryGetValue(mapName, out knownSwitchCenter))
                    {
                        currentCenter = knownSwitchCenter;
                        verifiedBigMapRect = null;
                        probe.SetPositionInfo("CrossMapSwitchFixedCenter");
                    }
                    else
                    {
                        await _areaSwitchExecutor.EnsureDirectClickOrLocateReadyAsync(lastAreaSwitch);
                        lastAreaSwitch = null;
                        string posSource;
                        if (TryLocateNonTeyvatRectWithLearnedPrior(mapName, x, y, ref currentZoom, out var rectAfterSwitch, out posSource, UpdateOcclusions))
                        {
                            verifiedBigMapRect = rectAfterSwitch;
                            currentCenter = new Point2f(
                                rectAfterSwitch.X + rectAfterSwitch.Width / 2f,
                                rectAfterSwitch.Y + rectAfterSwitch.Height / 2f);
                        }
                        else
                        {
                            (currentCenter, verifiedBigMapRect, posSource, currentZoom, initialOriginMeasured) = await LocateInitialBigMapCenterWithRecoveryAsync(
                                mapName,
                                x,
                                y,
                                currentZoom,
                                updateOcclusions: UpdateOcclusions);
                        }

                        centerTrustedForGeomClick = initialOriginMeasured && !isTempleOfSpace;
                        probe.SetPositionInfo(posSource);
                    }
                }
            }
            else if (miniResult is not null && !alreadyInBigMap)
            {
                currentCenter = miniResult.GenshinPos;
                knownPlayerWorldPos = currentCenter;
                centerTrustedForGeomClick = !isTempleOfSpace;
                string l1Name = miniResult.UsedGlobalMatch ? "L1_ParallelMiniMap_Global" : "L1_ParallelMiniMap";
                probe.SetPositionInfo(l1Name, miniResult.ElapsedMs);
            }
            else if (isTeyvat && pendingGroundSwitch && !pullZoomForEdgeRecognition
                     && areaPriorCenter is Point2f undergroundPrior && areaPriorRadius > 0
                     && initialUndergroundFrame is not null
                     && LocateTeyvatUnderground(initialUndergroundFrame, undergroundPrior, areaPriorRadius, currentZoom,
                         undergroundAreaSource, isOpeningFrame: true) is { Found: true } undergroundLocation)
            {
                currentCenter = undergroundLocation.Center;
                verifiedBigMapRect = undergroundLocation.VerifiedRect;
                centerTrustedForGeomClick = true;
                probe.SetPositionInfo(undergroundLocation.UsedLandmarks ? "L2_Landmarks"
                    : undergroundLocation.UsedWarm ? "L2_UndergroundBrighten_WarmFull" : undergroundAreaSource);
                if (!alreadyInBigMap)
                {
                    knownPlayerWorldPos = currentCenter;
                }
            }
            else
            {
                // L1 未命中或任务开始时已处于大地图界面：走 L2 局部 SIFT → L3 全图/自救
                if (pendingGroundSwitch)
                {
                    await EnsureGroundLayerBeforeSiftOrDragAsync();
                    currentZoom = await PullZoomForEdgeRecognitionAsync(currentZoom);
                }

                string posSource;
                (currentCenter, verifiedBigMapRect, posSource, currentZoom, initialOriginMeasured) = await LocateInitialBigMapCenterWithRecoveryAsync(
                    mapName,
                    x,
                    y,
                    currentZoom,
                    areaPriorCenter,
                    areaPriorRadius,
                    skipNavPrior: miniMapConflictsWithArea,
                    updateOcclusions: UpdateOcclusions);
                checkInitialProjection = CheckLocalProjectionFor(mapName, posSource, alreadyInBigMap, matchesTargetMap);
                if (!alreadyInBigMap && posSource != "L3_RecoverySwitch")
                {
                    knownPlayerWorldPos = currentCenter;
                }
                centerTrustedForGeomClick = initialOriginMeasured && !isTempleOfSpace;
                probe.SetPositionInfo(
                    alreadyInBigMap ? $"OpenedInBigMap+{posSource}" : posSource,
                    miniResult?.ElapsedMs);
            }

            probe.MarkLocated();

            // 5. 耗时代价最短操作路径规划
            var countryPositions = GetCalibratedCountryPositions(willForceCrossMapSwitch);
            bool canProject = TeleportClickSafeZone.IsStandard16By9(_captureRect.Width, _captureRect.Height)
                && double.IsFinite(_zoomOutMax1080PRatio) && _zoomOutMax1080PRatio > 0;
            bool trustedProjection = canProject && centerTrustedForGeomClick;
            // 缩放后原定位框失效。只有可信中心可继续投影，此处不为估价增加截图。
            bool directReady = verifiedBigMapRect is Rect knownRect
                ? IsPointInBigMapWindow(mapName, knownRect, x, y, country, ref latestOcclusions, captureIfMissing: false)
                : trustedProjection;
            // 同图开图的局部匹配可能把中心找对却低估视口宽度。分歧过大时两种投影都不授权直点。
            Point2f? recenterFrom = GetDisputedOrigin(checkInitialProjection && canProject, verifiedBigMapRect,
                x, y, currentZoom, mapName);
            bool disputed = recenterFrom.HasValue;
            if (disputed)
            {
                directReady = false;
                trustedProjection = false;
                centerTrustedForGeomClick = false;
                initialOriginMeasured = false;
            }
            var planInput = BuildDragPlanInput(mapName, country, currentCenter, currentZoom, x, y,
                singleClickMaxZoom, latestOcclusions) with
            {
                CurrentMapName = currentMap,
                CountryPositions = countryPositions,
                SecondarySelectMaxZoom = secondarySelectMaxZoom,
                CanUseSecondarySelect = canUseSecondarySelect,
                KnownPlayerWorldPos = knownPlayerWorldPos,
                ClickLocate = new ClickLocateEstimate(directReady, trustedProjection,
                    canProject ? CalibratedTeyvatCountryPositions : null) { RecenterFrom = recenterFrom },
            };

            var planned = TeleportPathPlanner.PlanBestRoute(planInput);
            double effectiveClickMaxZoom = planned.Chosen.UseSecondarySelect
                ? secondarySelectMaxZoom
                : singleClickMaxZoom;
            _runtime.ActionTiming?.SetPlan(planned.Chosen.Strategy, isTeyvat && targetTp.Type == "TeleportWaypoint"
                && !planned.Chosen.UseSecondarySelect && planned.Chosen.SwitchAreaName is null
                && !willForceCrossMapSwitch && !pendingGroundSwitch && lastAreaSwitch is null);
            probe.SetPlanningInfo(planned);
            _detailLogger?.LogDebug("[GeminiPlan] 选中={Desc} 预估={Est:0}ms (候选数={Count})",
                planned.Chosen.Description, planned.Chosen.EstimatedMs, planned.Candidates.Count);

            // 6. 执行规划动作
            // 6.1 切区跳板（提瓦特内仅当确实比直拖更快时才会被规划选中；切区直接切走，无需预先切回地上图层）
            if (!willForceCrossMapSwitch && planned.Chosen.SwitchAreaName is { } switchArea)
            {
                pendingGroundSwitch = false;
                verifiedBigMapRect = null;
                latestOcclusions = null;
                await EnsureBigMapInputReadyAsync();
                var swRes = await _areaSwitchExecutor.SwitchAreaAsync(
                    switchArea,
                    ReadCurrentZoomLevel,
                    WaitMapStableOrTimeoutAsync,
                    probe,
                    knownZoomBefore: currentZoom,
                    switchKind: AreaSwitchKind.TeyvatSameMap);
                _lastBigMapOpenedTick = 0;
                lastAreaSwitch = swRes;
                currentZoom = swRes.ZoomAfter;

                if (countryPositions.TryGetValue(switchArea, out var cPos)
                    && CalibratedTeyvatCountryPositions.ContainsKey(switchArea))
                {
                    currentCenter = new Point2f((float)cPos[0], (float)cPos[1]);
                    centerTrustedForGeomClick = true;
                }
                else
                {
                    await _areaSwitchExecutor.EnsureDirectClickOrLocateReadyAsync(lastAreaSwitch);

                    // 定位解锁后仍需保留同图拖动的就绪门槛。
                    (currentCenter, verifiedBigMapRect, _, currentZoom, initialOriginMeasured) = await LocateInitialBigMapCenterWithRecoveryAsync(
                        mapName, x, y, currentZoom, updateOcclusions: UpdateOcclusions);
                    centerTrustedForGeomClick = initialOriginMeasured && !isTempleOfSpace;
                }
            }

            // 6.2 前置缩放只操作缩放控件，L1 原地直点与 ZoomOnly 均免切层。
            if (_tpConfig.MapZoomEnabled
                && planned.Chosen.FirstTravelZoom is double firstZoom
                && Math.Abs(currentZoom - firstZoom) > _tpConfig.PrecisionThreshold)
            {
                verifiedBigMapRect = null;
                latestOcclusions = null;
                await EnsureBigMapInputReadyAsync();
                currentZoom = await _zoomExecutor.AdjustZoomAsync(currentZoom, firstZoom, ReadCurrentZoomLevel, ZoomPurpose.Planned, probe,
                    moveCursorToCenterAfter: false,
                    maxAllowedZoom: FirstZoomLimit(planned.Chosen, effectiveClickMaxZoom, _tpConfig.PrecisionThreshold),
                    isUndergroundDarkened: isTeyvat && pendingGroundSwitch);
            }

            // 6.3 拖动循环（末段刹车内兼得 VerifiedRect，免除重复 SIFT）
            // 已计价的投影纠偏仍交给原来的终检处理，不能先额外执行一次普通拖动。
            bool useClickGuard = planned.Chosen.Strategy is RouteStrategyKind.DirectClick or RouteStrategyKind.ZoomOnly
                or RouteStrategyKind.RecenterAndClick
                || (lastAreaSwitch is { Kind: AreaSwitchKind.TeyvatSameMap } && planned.Chosen.DragSegments == 0);
            bool canSkipDragLoop = useClickGuard && IsPredictedPointSafelyClickable(
                x, y, mapName, currentCenter, currentZoom, effectiveClickMaxZoom, country,
                TeleportClickSafeZone.DirectClickScreenEdgeMargin,
                TeleportClickSafeZone.DirectClickUiDangerMargin);
            bool forceFirstDrag = false;
            if (canSkipDragLoop && (!_tpConfig.MapZoomEnabled
                    || currentZoom <= effectiveClickMaxZoom + _tpConfig.PrecisionThreshold))
            {
                var (sx, sy) = verifiedBigMapRect is Rect initialRect
                    ? NormalizeClick1080(ConvertToGameRegionPosition(initialRect, x, y))
                    : TeleportClickSafeZone.PredictScreenPoint1080(
                        x, y, currentCenter.X, currentCenter.Y, _effectiveMapScaleFactor, currentZoom, mapName);
                if (latestOcclusions is null && BigMapDynamicOcclusionDetector.NeedsDynamicCheck1080(sx, sy)
                    && TeleportClickSafeZone.IsStandard16By9(_captureRect.Width, _captureRect.Height))
                {
                    await _areaSwitchExecutor.EnsureDirectClickOrLocateReadyAsync(lastAreaSwitch);
                }

                canSkipDragLoop = IsClickOcclusionClear1080((sx, sy), ref latestOcclusions);
                forceFirstDrag = !canSkipDragLoop && latestOcclusions is not null;
            }

            if (!canSkipDragLoop)
            {
                if (!isTeyvat)
                {
                    await EnsureGroundLayerBeforeSiftOrDragAsync();
                }
                centerTrustedForGeomClick = false;
                verifiedBigMapRect = null;
                await EnsureBigMapInputReadyAsync();
                int dragSegments = planned.Chosen.DragSegments;
                if (currentZoom != planInput.CurrentZoom || currentCenter != planInput.CurrentCenter)
                {
                    dragSegments = TeleportPathPlanner.EstimateRemainingDragSegments(
                        planInput with { CurrentCenter = currentCenter, CurrentZoom = currentZoom, InitialOcclusions = latestOcclusions },
                        effectiveClickMaxZoom, moveToCenter: false);
                }

                (currentCenter, currentZoom, verifiedBigMapRect, latestOcclusions) = await RunDragLoopAsync(
                    x,
                    y,
                    mapName,
                    country,
                    currentCenter,
                    currentZoom,
                    effectiveClickMaxZoom,
                    dragSegments,
                    probe,
                    lastAreaSwitch,
                    latestOcclusions,
                    forceFirstDrag,
                    initialOriginMeasured,
                    allowPostZoomLocateSkip: retryTimes == 0 && !pullZoomForEdgeRecognition
                        && planned.Chosen.Strategy == RouteStrategyKind.ZoomAndDrag,
                    switchToGround: isTeyvat && pendingGroundSwitch ? async dragZoom =>
                    {
                        currentZoom = dragZoom;
                        await EnsureGroundLayerBeforeSiftOrDragAsync();
                        return currentZoom;
                    } : null);
                if (lastAreaSwitch is { Kind: AreaSwitchKind.CrossToIndependentMap or AreaSwitchKind.IndependentToTeyvat } sw
                    && Stopwatch.GetElapsedTime(sw.ClickDownTick).TotalMilliseconds
                        < _delays.CrossMapDirectClickOrLocateReadyAfterClickMs)
                {
                    // 拖动已解锁，过渡中的画面仍可能早于点击与定位的稳定门槛。
                    verifiedBigMapRect = null;
                    latestOcclusions = null;
                }
                else if (verifiedBigMapRect is not null)
                {
                    lastAreaSwitch = null;
                }
            }

            // 6.4 点击前确保缩放 <= effectiveClickMaxZoom（保证传送点可见且与同名邻点分离）
            double? clickZoomLimit = _tpConfig.MapZoomEnabled ? effectiveClickMaxZoom + _tpConfig.PrecisionThreshold : null;
            async Task EnsureClickZoomAsync(ZoomPurpose purpose)
            {
                if (KeepClickFrame(currentZoom, clickZoomLimit, ref verifiedBigMapRect, ref latestOcclusions)) return;
                await EnsureBigMapInputReadyAsync();
                currentZoom = await _zoomExecutor.AdjustZoomAsync(currentZoom, effectiveClickMaxZoom, ReadCurrentZoomLevel, purpose, probe,
                    moveCursorToCenterAfter: false, maxAllowedZoom: clickZoomLimit,
                    isUndergroundDarkened: isTeyvat && pendingGroundSwitch);
            }

            await EnsureClickZoomAsync(ZoomPurpose.Planned);

            // 7. 优先复用校验框，其次使用可信中心直接投影，最后精定位。
            Rect bigMapRect = default;
            bool usedGeometricClick = false;
            double geomX = 0, geomY = 0;
            var switchBeforeFinalVerify = lastAreaSwitch;
            await _areaSwitchExecutor.EnsureDirectClickOrLocateReadyAsync(lastAreaSwitch);

            lastAreaSwitch = null;
            var guardFailedStarts = new List<Point2d>();
            bool ProjectionAllowsClick(Rect view)
            {
                if (!disputed) return true;
                var projection = CompareViewport(view, x, y, currentZoom, mapName);
                if (!projection.Disputed) return true;
                _detailLogger?.LogDebug("[GeminiGuard] 视口投影不一致，拒绝直接点击 map={Map} zoom={Zoom:0.000} gap={Gap:0.0}px",
                    mapName, currentZoom, projection.Gap);
                return false;
            }

            for (int guard = 0; guard < 3; guard++)
            {
                if ((guard == 0 || !pendingGroundSwitch) && verifiedBigMapRect is Rect cachedRect
                    && IsPointInBigMapWindow(mapName, cachedRect, x, y, country, ref latestOcclusions)
                    && ProjectionAllowsClick(cachedRect))
                {
                    bigMapRect = cachedRect;
                    _detailLogger?.LogDebug("[GeminiRect] source=\"reuse\" zoom={Z:0.00} ms=0", currentZoom);
                    break;
                }

                if (guard == 0 && verifiedBigMapRect is null && centerTrustedForGeomClick
                    && TeleportClickSafeZone.TryComputeGeometricClick(
                        x, y, currentCenter.X, currentCenter.Y, _effectiveMapScaleFactor, currentZoom,
                        mapName, _captureRect.Width, _captureRect.Height, _zoomOutMax1080PRatio, country,
                        out geomX, out geomY, latestOcclusions)
                    && (latestOcclusions is not null
                        || IsClickOcclusionClear1080(NormalizeClick1080((geomX, geomY)), ref latestOcclusions)))
                {
                    usedGeometricClick = true;
                    _detailLogger?.LogDebug("[GeminiRect] source=\"geom\" zoom={Z:0.00} ms=0", currentZoom);
                    break;
                }

                centerTrustedForGeomClick = false;
                if (guard > 0 && CheckMapReopen(willForceCrossMapSwitch, await EnsureBigMapOpenAsync(mapName, "终检纠偏")))
                {
                    latestOcclusions = null;
                    verifiedBigMapRect = null;
                    currentZoom = ReadCurrentZoomLevel();
                    await EnsureClickZoomAsync(ZoomPurpose.Recovery);
                }

                if (guard == 0 && isTeyvat && pendingGroundSwitch && verifiedBigMapRect is null)
                {
                    var underground = LocateTeyvatUndergroundLive(currentCenter, 600, "UndergroundBrighten_FinalRect");
                    latestOcclusions = underground.Occlusions;
                    if (TryApplyFrameZoom(ref currentZoom, underground.MeasuredZoom) && underground.Found)
                    {
                        currentCenter = underground.Center;
                        if (IsClickZoomValid(currentZoom, clickZoomLimit)
                            && IsPointInBigMapWindow(mapName, underground.VerifiedRect, x, y, country, ref latestOcclusions,
                                captureIfMissing: false))
                        {
                            bigMapRect = underground.VerifiedRect;
                            break;
                        }
                    }
                }

                await EnsureGroundLayerBeforeSiftOrDragAsync(effectiveClickMaxZoom);
                if (verifiedBigMapRect is Rect rectForCorrection)
                {
                    bigMapRect = rectForCorrection;
                }
                else
                {
                    try
                    {
                        bigMapRect = GetBigMapRectInternal(mapName, currentCenter, out latestOcclusions, out currentZoom, clickZoomLimit);
                    }
                    catch (RetryException ex) when (guard < 2 && ex.Message == BigMapUiMissingMessage)
                    {
                        _runtime.InvalidateTiming();
                        latestOcclusions = null;
                        CheckMapReopen(willForceCrossMapSwitch, await EnsureBigMapOpenAsync(mapName, "终检Rect大地图丢失"));
                        currentZoom = ReadCurrentZoomLevel();
                        continue;
                    }

                    if (IsPointInBigMapWindow(mapName, bigMapRect, x, y, country, ref latestOcclusions, captureIfMissing: false)
                        && ProjectionAllowsClick(bigMapRect))
                    {
                        break;
                    }
                }

                _runtime.InvalidateTiming();
                verifiedBigMapRect = null;
                if (guard >= 2)
                {
                    throw new RetryException("传送点不在可点击窗口内，重新传送");
                }

                // 点击前仍未落入安全区且画面极暗，触发切区自救避免盲拖
                if (guard >= 1 && IsMapScreenTooDark(mapName, customThreshold: null, out _))
                {
                    _logger.LogWarning("地图过暗，重新切换区域");
                    latestOcclusions = null;
                    var (jumpedCenter, jumpedZoom) = await ForceJumpToTargetAreaAsync(
                        x, y, mapName, probe, currentZoom, preferredCountry: country);
                    currentZoom = jumpedZoom;
                    if (jumpedCenter is Point2f jc)
                    {
                        currentCenter = jc;
                    }

                    continue;
                }

                // 未落入安全区：以权威 Rect 中心刷新坐标后短拖拉回安全区
                currentCenter = new Point2f(bigMapRect.X + bigMapRect.Width / 2f, bigMapRect.Y + bigMapRect.Height / 2f);
                currentZoom = ReadCurrentZoomLevel(UpdateOcclusions);
                if (_tpConfig.MapZoomEnabled && currentZoom > effectiveClickMaxZoom + _tpConfig.PrecisionThreshold)
                {
                    latestOcclusions = null;
                    await EnsureBigMapInputReadyAsync();
                    currentZoom = await _zoomExecutor.AdjustZoomAsync(currentZoom, effectiveClickMaxZoom, ReadCurrentZoomLevel, ZoomPurpose.Recovery, probe,
                        maxAllowedZoom: clickZoomLimit);
                }

                try
                {
                    if (switchBeforeFinalVerify is not null)
                    {
                        await _areaSwitchExecutor.EnsureDragReadyAsync(switchBeforeFinalVerify);
                        switchBeforeFinalVerify = null;
                    }

                    await EnsureBigMapInputReadyAsync();
                    var guardDrag = await _dragExecutor.ExecuteDragStepAsync(
                        100 + guard,
                        mapName,
                        country,
                        currentCenter,
                        currentZoom,
                        x - currentCenter.X,
                        y - currentCenter.Y,
                        guardFailedStarts,
                        LocateCenterForDrag,
                        startVerified: !disputed,
                        probe: probe,
                        finalTargetWorld: new Point2f((float)x, (float)y),
                        canDeadReckon: false,
                        preferRectOnEnd: true,
                        currentOcclusions: latestOcclusions ?? _dragExecutor.CaptureCurrentOcclusions(_captureRect.Width, _captureRect.Height));

                    latestOcclusions = guardDrag.Occlusions;
                    TryApplyFrameZoom(ref currentZoom, guardDrag.MeasuredZoom);
                    _dragExecutor.RecordConfirmedGeometry(guardDrag, currentZoom);
                    if (guardDrag.ZeroMoveDetected)
                    {
                        guardFailedStarts.Add(guardDrag.Start1080P);
                    }

                    if (guardDrag.Succeeded)
                    {
                        currentCenter = guardDrag.NewCenter;
                        verifiedBigMapRect = guardDrag.VerifiedRect != default ? guardDrag.VerifiedRect : null;
                    }
                    await EnsureClickZoomAsync(ZoomPurpose.Recovery);
                }
                catch (MapPositionNotRecognizedException ex)
                {
                    latestOcclusions = null;
                    _detailLogger?.LogDebug("[GeminiGuard] 点击前纠偏拖动识别异常，继续复核Rect: {Msg}", ex.Message);
                }
            }

            // 8. 点击传送点 + 按 F/二次选点确认（含边缘失手原位拉回重精定位补点）+ 两阶段落地等待
            if (!IsClickZoomValid(currentZoom, clickZoomLimit))
                throw new RetryException("点击前无法确认有效缩放档位");
            var (clickX, clickY) = usedGeometricClick
                ? (geomX, geomY)
                : ConvertToGameRegionPosition(bigMapRect, x, y);
            // 保留最终实际使用的视口诊断，不能用模型坐标替代实测点击。
            if (!isTeyvat && !usedGeometricClick && _settings.DebugProbeMode && _detailLogger is not null
                && TeleportClickSafeZone.IsStandard16By9(_captureRect.Width, _captureRect.Height))
            {
                var projection = CompareViewport(bigMapRect, x, y, currentZoom, mapName);
                _detailLogger?.LogDebug(
                    "[GeminiProjection] map={Map} zoom={Zoom:0.000} world=({W},{H}) fit=({X:0.0},{Y:0.0}) model=({Mx:0.0},{My:0.0}) gap={Gap:0.0}px",
                    mapName, currentZoom, bigMapRect.Width, bigMapRect.Height, projection.X, projection.Y,
                    projection.ModelX, projection.ModelY, projection.Gap);
            }
            Rect latestRect = bigMapRect;
            await EnsureBigMapInputReadyAsync();
            await _confirmExecutor.ClickPointAndConfirmAsync(
                clickX,
                clickY,
                requireLoadingScreen,
                isFallbackClickSafe: (fx, fy) =>
                {
                    DynamicBigMapOcclusions? currentOcclusions = null;
                    return IsClickInSafeZone(fx, fy, country, ref currentOcclusions, captureIfMissing: true);
                },
                probe,
                targetTp: force ? null : targetTp,
                verifiedPoint: !usedGeometricClick,
                prioritizeRecomputeOnMiss: usedGeometricClick || (isTeyvat && pendingGroundSwitch),
                recenterAndRecomputeClickAsync: async () =>
                {
                    try
                    {
                        if (!IsCurrentlyInBigMapUi())
                        {
                            return null;
                        }

                        if (isTeyvat && pendingGroundSwitch)
                        {
                            latestRect = default;
                        }

                        await EnsureGroundLayerBeforeSiftOrDragAsync(effectiveClickMaxZoom);
                        if (latestRect == default)
                        {
                            Rect fallbackRect = GetBigMapRectInternal(mapName, currentCenter, out latestOcclusions, out currentZoom, clickZoomLimit);
                            latestRect = fallbackRect;
                            if (IsPointInBigMapWindow(mapName, fallbackRect, x, y, country, ref latestOcclusions, captureIfMissing: false)
                                && ProjectionAllowsClick(fallbackRect))
                            {
                                _detailLogger?.LogDebug("[GeminiConfirm] 首次点击未命中，已回退局部Rect精定位补点");
                                return ConvertToGameRegionPosition(fallbackRect, x, y);
                            }

                            currentZoom = ReadCurrentZoomLevel(UpdateOcclusions);
                        }

                        await _areaSwitchExecutor.EnsureDragReadyAsync(switchBeforeFinalVerify);
                        Point2f recCenter = new(latestRect.X + latestRect.Width / 2f, latestRect.Y + latestRect.Height / 2f);
                        var failedStarts = new List<Point2d>();
                        Rect recRect = default;
                        for (int recAttempt = 0; recAttempt < 2; recAttempt++)
                        {
                            if (!IsCurrentlyInBigMapUi())
                            {
                                return null;
                            }

                            var recDrag = await _dragExecutor.ExecuteDragStepAsync(
                                200 + recAttempt,
                                mapName,
                                country,
                                recCenter,
                                currentZoom,
                                x - recCenter.X,
                                y - recCenter.Y,
                                failedStarts,
                                LocateCenterForDrag,
                                startVerified: recAttempt == 0 && !disputed,
                                probe: probe,
                                finalTargetWorld: new Point2f((float)x, (float)y),
                                canDeadReckon: false,
                                preferRectOnEnd: true,
                                currentOcclusions: latestOcclusions ?? _dragExecutor.CaptureCurrentOcclusions(_captureRect.Width, _captureRect.Height));
                            latestOcclusions = recDrag.Occlusions;
                            TryApplyFrameZoom(ref currentZoom, recDrag.MeasuredZoom);
                            _dragExecutor.RecordConfirmedGeometry(recDrag, currentZoom);
                            recCenter = recDrag.NewCenter;
                            if (recDrag.Succeeded)
                            {
                                recRect = recDrag.VerifiedRect;
                                break;
                            }

                            if (!recDrag.ZeroMoveDetected || recAttempt != 0)
                            {
                                return null;
                            }

                            failedStarts.Add(recDrag.Start1080P);
                        }

                        if (_tpConfig.MapZoomEnabled && currentZoom > effectiveClickMaxZoom + _tpConfig.PrecisionThreshold)
                        {
                            latestOcclusions = null;
                            currentZoom = await _zoomExecutor.AdjustZoomAsync(currentZoom, effectiveClickMaxZoom, ReadCurrentZoomLevel, ZoomPurpose.Recovery, probe,
                                maxAllowedZoom: clickZoomLimit);
                            recRect = default;
                        }

                        if (recRect == default)
                        {
                            recRect = GetBigMapRectInternal(mapName, recCenter, out latestOcclusions, out currentZoom, clickZoomLimit);
                        }

                        if (!IsClickZoomValid(currentZoom, clickZoomLimit)
                            || !IsPointInBigMapWindow(mapName, recRect, x, y, country, ref latestOcclusions, captureIfMissing: false)
                            || !ProjectionAllowsClick(recRect))
                        {
                            return null;
                        }

                        latestRect = recRect;
                        return ConvertToGameRegionPosition(recRect, x, y);
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
                    {
                        _detailLogger?.LogDebug("[GeminiConfirm] 边缘回中补点异常: {Msg}", ex.Message);
                        return null;
                    }
                });
            if (!_ct.IsCancellationRequested && !RunnerContext.Instance.IsSuspend && ReferenceEquals(_tpConfig.Gemini, _calibrationConfig))
            {
                probe.RecordSamples(_runtime.Calibration);
                _runtime.Calibration.Publish(_calibrationConfig, _settings.ResetVersion);
            }
            FinishTiming(true);
            probe.CompleteAndLog(success: true);
            return (x, y);
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException and not NormalEndException
                && !_ct.IsCancellationRequested && !RunnerContext.Instance.IsSuspend
                && ReferenceEquals(_tpConfig.Gemini, _calibrationConfig))
                _runtime.Calibration.AbortAttempt(_calibrationConfig, _settings.ResetVersion);
            if (ex is not OperationCanceledException and not NormalEndException) FinishTiming(false);
            probe.CompleteAndLog(success: false);
            throw;
        }
        finally
        {
            _runtime.DragTiming = null;
            _runtime.ActionTiming = null;
            _runtime.EndMapPlan();
        }
    }

    private PlanInput BuildDragPlanInput(string mapName, string? country, Point2f center, double zoom,
        double targetX, double targetY, double finalZoom, DynamicBigMapOcclusions? occlusions)
    {
        var costs = _settings.Costs(_delays, MapDragExecutor.GetDragPhysics(mapName, zoom, _settings.Geometry).Slope, mapName == nameof(MapTypes.Teyvat));
        var (capture, dragBounds) = _dragExecutor.GetCurrentWindowAndDragBounds();
        return new PlanInput(mapName, mapName, center, zoom, targetX, targetY, country, finalZoom,
            _settings.MaxZoomLevel, _effectiveMapScaleFactor, _tpConfig.PrecisionThreshold, _tpConfig.MapZoomEnabled,
            new Dictionary<string, double[]>(), costs, capture, dragBounds, _settings.AllowDragOutsideWindow,
            InitialOcclusions: occlusions,
            EstimateViewportKeyPoints: mapName == nameof(MapTypes.Teyvat) ? EstimateTeyvatViewportKeyPoints : null);
    }

    private async Task<(Point2f Center, double Zoom, Rect? VerifiedRect, DynamicBigMapOcclusions? Occlusions)> RunDragLoopAsync(
        double targetX,
        double targetY,
        string mapName,
        string? country,
        Point2f currentCenter,
        double currentZoom,
        double finalZoom,
        int plannedDragSegments,
        TeleportProbeSession? probe,
        AreaSwitchResult? lastAreaSwitch,
        DynamicBigMapOcclusions? currentOcclusions,
        bool forceFirstDrag,
        bool initialOriginMeasured,
        bool allowPostZoomLocateSkip,
        Func<double, Task<double>>? switchToGround,
        bool moveToCenter = false,
        Rect? initialRect = null)
    {
        allowPostZoomLocateSkip &= lastAreaSwitch is null && !forceFirstDrag;
        var failedStarts = new List<Point2d>();
        var triedRecoveryAreas = new HashSet<string>(StringComparer.Ordinal);
        bool isTeyvatMap = mapName == nameof(MapTypes.Teyvat);
        var progress = new DragProgress(plannedDragSegments, _tpConfig.MaxIterations);
        int zeroMoveStreak = 0;
        int anomalyCount = 0;
        int recoverySwitchCount = 0;
        bool triedRecoveryZoom = false;
        bool zoomResyncedAfterScaleMismatch = false;
        bool needsVerification = !initialOriginMeasured || (moveToCenter && initialRect is null);
        bool measuredOrigin = !needsVerification && lastAreaSwitch is null;
        bool verifyAtCurrentZoom = moveToCenter && needsVerification;
        double moveZoomTolerance = _tpConfig.PrecisionThreshold;
        Rect? verifiedRect = initialRect;
        var finalTargetWorld = new Point2f((float)targetX, (float)targetY);
        Point2f dragPrior = currentCenter;
        double dragPriorRadius = 600;

        DragLocateResult LocateDrag(string map, Point2f prior, double radius, double zoom, double oneNnLimit,
            bool allowDeadReckon, bool preferRect, ImageRegion? frame)
        {
            dragPrior = prior;
            dragPriorRadius = radius;
            return switchToGround is null
                ? LocateCenterForDrag(map, prior, radius, zoom, oneNnLimit, allowDeadReckon, preferRect, frame)
                : LocateTeyvatUndergroundLive(prior, radius, "UndergroundBrighten_Drag", frame);
        }

        void UpdateOcclusions(DynamicBigMapOcclusions? occlusions) => currentOcclusions = occlusions;

        bool HasArrived()
        {
            if (forceFirstDrag && progress.EffectiveDragCount == 0)
            {
                return false;
            }

            if (moveToCenter)
            {
                double travelPx = Distance(finalTargetWorld, currentCenter) * _effectiveMapScaleFactor
                    / TeleportClickSafeZone.GetEffectiveZoom(mapName, currentZoom);
                double arrivalZoom = _tpConfig.MapZoomEnabled && Math.Abs(currentZoom - finalZoom) > moveZoomTolerance
                    ? finalZoom : currentZoom;
                return travelPx < TeleportPathPlanner.MoveTravelArrivalPx(mapName, currentZoom, arrivalZoom);
            }

            return verifiedRect is Rect rect
                ? IsQuickRectSafelyClickableAfterPostZoom(mapName, rect, currentCenter, targetX, targetY,
                    currentZoom, finalZoom, country, currentOcclusions)
                : IsPredictedPointSafelyClickable(targetX, targetY, mapName, currentCenter, currentZoom, finalZoom,
                    country, dynamicOcclusions: currentOcclusions, requireDynamicSnapshot: true);
        }

        void ClearPositionCache()
        {
            verifiedRect = null;
            currentOcclusions = null;
            needsVerification = true;
            measuredOrigin = false;
        }

        bool TryVerifyPosition(Point2f? prior, bool constrainFullToPrior = true)
        {
            ClearPositionCache();
            try
            {
                if (prior is Point2f hint)
                {
                    var hit = switchToGround is not null
                        ? LocateTeyvatUndergroundLive(hint, dragPriorRadius, "UndergroundBrighten_Verify")
                        : LocateCenterForDrag(mapName, hint, 600, currentZoom, 220,
                            allowDeadReckon: false, preferRect: true, settledFrame: null);
                    currentOcclusions = hit.Occlusions;
                    if (TryApplyFrameZoom(ref currentZoom, hit.MeasuredZoom)
                        && hit.Found && !hit.UsedDeadReckon && hit.VerifiedRect != default)
                    {
                        verifiedRect = hit.VerifiedRect;
                    }
                }

                if (verifiedRect is null && switchToGround is null)
                {
                    var center = TryLocateCenterFull(mapName, ref currentZoom, out var rect, updateOcclusions: UpdateOcclusions);
                    if (center is Point2f measured && rect is Rect validRect
                        && (!constrainFullToPrior || prior is null || Distance(measured, prior.Value) <= dragPriorRadius))
                    {
                        verifiedRect = validRect;
                    }
                }
            }
            catch (MapPositionNotRecognizedException ex)
            {
                _detailLogger?.LogDebug("[GeminiDrag] 真定位未通过: {Msg}", ex.Message);
            }

            if (verifiedRect is not Rect confirmed)
            {
                return false;
            }

            currentCenter = new Point2f(confirmed.X + confirmed.Width / 2f, confirmed.Y + confirmed.Height / 2f);
            needsVerification = false;
            measuredOrigin = true;
            progress.MarkVerified();
            return true;
        }

        void RefreshPlan()
        {
            var input = BuildDragPlanInput(mapName, country, currentCenter, currentZoom, targetX, targetY, finalZoom, currentOcclusions);
            int remaining = TeleportPathPlanner.EstimateRemainingDragSegments(input, finalZoom, moveToCenter);
            progress.Refresh(remaining);
            failedStarts.Clear();
            zeroMoveStreak = 0;
        }

        async Task ChangeZoomAsync(double targetZoom, ZoomPurpose purpose, double? maxAllowed = null)
        {
            ClearPositionCache();
            await EnsureBigMapInputReadyAsync();
            currentZoom = await _zoomExecutor.AdjustZoomAsync(currentZoom, targetZoom, ReadCurrentZoomLevel, purpose, probe,
                moveCursorToCenterAfter: false, maxAllowedZoom: maxAllowed, isUndergroundDarkened: switchToGround is not null);
        }

        async Task VerifyOrRecoverAsync(Point2f prior, bool limitReached)
        {
            bool changedLayer = switchToGround is not null;
            if (switchToGround is not null)
            {
                // 鼠标拖动已经结束，可以切回地上层重新定位。
                currentZoom = await switchToGround(currentZoom);
                switchToGround = null;
            }

            bool zoomRecovered = false;
            bool areaRecovered = false;
            bool recovered = await ConfirmOrRecoverDragAnchorAsync(
                () => TryVerifyPosition(prior) && (HasArrived() || (!limitReached && anomalyCount < 3)),
                async () =>
                {
                    double widerZoom = Math.Min(_settings.MaxZoomLevel, Math.Max(currentZoom + 0.8, DisplayTpPointZoomLevel));
                    if (triedRecoveryZoom || anomalyCount >= 3 || !_tpConfig.MapZoomEnabled
                        || widerZoom <= currentZoom + _tpConfig.PrecisionThreshold)
                    {
                        return false;
                    }

                    triedRecoveryZoom = true;
                    _detailLogger?.LogDebug("[GeminiDrag] 拉远视口恢复定位 {Old:0.00}->{New:0.00}", currentZoom, widerZoom);
                    try
                    {
                        await ChangeZoomAsync(widerZoom, ZoomPurpose.Recovery);
                    }
                    catch (RetryException ex)
                    {
                        currentZoom = ReadCurrentZoomLevel();
                        _detailLogger?.LogDebug("[GeminiDrag] 拉远视口未完成: {Msg}", ex.Message);
                        return false;
                    }

                    zoomRecovered = TryVerifyPosition(prior);
                    return zoomRecovered;
                },
                async () =>
                {
                    bool dark = IsMapScreenTooDark(mapName, customThreshold: null, out double brightness);
                    while (recoverySwitchCount < 3 && (isTeyvatMap || recoverySwitchCount == 0))
                    {
                        recoverySwitchCount++;
                        ClearPositionCache();
                        _detailLogger?.LogDebug("[GeminiDrag] 切区恢复定位 (异常={Count}, 暗区={Dark}, 亮度={Brightness:0.0})",
                            anomalyCount, dark, brightness);
                        var (anchor, zoom) = await ForceJumpToTargetAreaAsync(
                            targetX, targetY, mapName, probe, currentZoom, preferredCountry: country, triedAreas: triedRecoveryAreas);
                        currentZoom = zoom;
                        if (TryVerifyPosition(anchor, constrainFullToPrior: false))
                        {
                            areaRecovered = true;
                            return true;
                        }
                    }

                    return false;
                });
            if (!recovered)
            {
                throw new MapPositionNotRecognizedException("多段拖动后无法确认大地图目标位置");
            }

            if (areaRecovered)
            {
                anomalyCount = 0;
                triedRecoveryZoom = false;
            }

            if (changedLayer || zoomRecovered || areaRecovered)
            {
                RefreshPlan();
            }
            zeroMoveStreak = 0;
        }

        while (true)
        {
            _ct.ThrowIfCancellationRequested();
            bool arrived = HasArrived();
            bool limitReached = progress.IsExhausted;
            if (arrived || limitReached || verifyAtCurrentZoom)
            {
                if (needsVerification || (moveToCenter && verifiedRect is null) || (limitReached && !arrived))
                {
                    await VerifyOrRecoverAsync(currentCenter, limitReached);
                    arrived = HasArrived();
                }

                if (verifyAtCurrentZoom)
                {
                    verifyAtCurrentZoom = false;
                    RefreshPlan();
                }

                if (arrived)
                {
                    if (moveToCenter && _tpConfig.MapZoomEnabled
                        && Math.Abs(currentZoom - finalZoom) > moveZoomTolerance)
                    {
                        await ChangeZoomAsync(finalZoom, ZoomPurpose.Planned, finalZoom + _tpConfig.PrecisionThreshold);
                        moveZoomTolerance = Math.Max(_tpConfig.PrecisionThreshold, 0.12);
                        if (Math.Abs(currentZoom - finalZoom) > moveZoomTolerance)
                        {
                            throw new RetryException("移图完成后未达到目标缩放档");
                        }

                        verifyAtCurrentZoom = true;
                        continue;
                    }

                    return (currentCenter, currentZoom, verifiedRect, currentOcclusions);
                }
            }

            if (lastAreaSwitch is not null)
            {
                await _areaSwitchExecutor.EnsureDragReadyAsync(lastAreaSwitch);
                lastAreaSwitch = null;
            }

            if (currentOcclusions is null)
            {
                currentOcclusions = _dragExecutor.CaptureCurrentOcclusions(_captureRect.Width, _captureRect.Height);
                if (!needsVerification && HasArrived() && !moveToCenter)
                {
                    return (currentCenter, currentZoom, verifiedRect, currentOcclusions);
                }
            }

            verifiedRect = null;
            double effCurrentZoom = TeleportClickSafeZone.GetEffectiveZoom(mapName, currentZoom);
            double effClickZoom = TeleportClickSafeZone.GetEffectiveZoom(mapName, finalZoom);
            double postZoomScale = NeedsPostZoom(_tpConfig.MapZoomEnabled, currentZoom, finalZoom, _tpConfig.PrecisionThreshold)
                ? Math.Max(1.0, effCurrentZoom / effClickZoom)
                : 1.0;
            double rawDx1080 = _effectiveMapScaleFactor * (targetX - currentCenter.X) / effCurrentZoom;
            double rawDy1080 = _effectiveMapScaleFactor * (targetY - currentCenter.Y) / effCurrentZoom;
            double rawDist1080 = Math.Sqrt(rawDx1080 * rawDx1080 + rawDy1080 * rawDy1080);
            double needWorldDx = targetX - currentCenter.X;
            double needWorldDy = targetY - currentCenter.Y;

            // 按当前方向实测最大单步跑道自适应停靠偏移：
            // 1) 首步若单步可轻松带到内圈(margin=165)，优先拉进舒适区防止擦边欠拖拆出第 2 段；
            // 2) 首步若处于单步临界距离，改用紧凑偏移(margin=90)尽量压成一步长拖；
            // 3) 补拖阶段只要单步够直拉中心就不再贴边试探，杜绝连续 2~3 次短拖。
            if (!moveToCenter && rawDist1080 > 240)
            {
                var (realCapRect, dragBoundsRect) = _dragExecutor.GetCurrentWindowAndDragBounds();
                var (dragSlope, dragDeadzone) = MapDragExecutor.GetDragPhysics(mapName, currentZoom, _settings.Geometry);
                double clampedSlope = Math.Clamp(dragSlope, 0.55, 1.15);
                double physProbeScale = (rawDist1080 / clampedSlope + dragDeadzone) / rawDist1080;
                var runwayProbe = DragRunwayPlanner.SelectBestDragRunway(
                    rawDx1080 * physProbeScale,
                    rawDy1080 * physProbeScale,
                    country,
                    iconCenters1080P: null,
                    failedStarts1080P: failedStarts,
                    realCaptureRect: realCapRect,
                    dragBoundsRect: dragBoundsRect,
                    zoomOutMax1080PRatio: _zoomOutMax1080PRatio,
                    dpiAmplify: 1.0,
                    allowRandomizeTopCandidates: false,
                    allowDragOutsideWindow: _settings.AllowDragOutsideWindow,
                    dynamicOcclusions: currentOcclusions,
                    useConservativeFallbackWhenNoOcclusions: true);
                double maxSingleRunwayPx = runwayProbe.Found ? runwayProbe.MaxAvailableRunwayPx1080 : 0;

                bool FitsSingleDrag(double targetPx, double factor = 1.0)
                    => maxSingleRunwayPx > 150
                       && (targetPx / clampedSlope + dragDeadzone) <= maxSingleRunwayPx * factor;

                double dragMargin = isTeyvatMap ? _settings.DragMargin : 0;
                double chosenOffset = 0;
                if (progress.EffectiveDragCount == 0)
                {
                    double comfortOffset = TeleportClickSafeZone.ComputeDragTargetOffset(
                        rawDx1080,
                        rawDy1080,
                        safeMarginPx: 165.0 + dragMargin,
                        country: country,
                        postZoomScale: postZoomScale,
                        dynamicOcclusions: currentOcclusions);
                    double comfortNeed = Math.Max(120.0, rawDist1080 - comfortOffset);
                    chosenOffset = FitsSingleDrag(comfortNeed, 0.96)
                        ? comfortOffset
                        : TeleportClickSafeZone.ComputeDragTargetOffset(
                            rawDx1080,
                            rawDy1080,
                            safeMarginPx: 90.0 + dragMargin,
                            country: country,
                            postZoomScale: postZoomScale,
                            dynamicOcclusions: currentOcclusions);
                }
                else if (!FitsSingleDrag(rawDist1080, 0.96))
                {
                    chosenOffset = TeleportClickSafeZone.ComputeDragTargetOffset(
                        rawDx1080,
                        rawDy1080,
                        safeMarginPx: 140.0 + dragMargin,
                        country: country,
                        postZoomScale: postZoomScale,
                        dynamicOcclusions: currentOcclusions);
                }

                if (chosenOffset > 40 && rawDist1080 - chosenOffset >= 120)
                {
                    if (isTeyvatMap)
                    {
                        (chosenOffset, _) = TeleportPathPlanner.SelectDragLandingOffset(
                            currentCenter, targetX, targetY, currentZoom, rawDist1080, chosenOffset,
                            EstimateTeyvatViewportKeyPoints);
                    }

                    double ratio = (rawDist1080 - chosenOffset) / rawDist1080;
                    needWorldDx *= ratio;
                    needWorldDy *= ratio;
                }
            }


            try
            {
                int attemptIter = progress.BeginAttempt();
                dragPrior = currentCenter;
                bool skipLocateBeforePostZoom = switchToGround is null && allowPostZoomLocateSkip && isTeyvatMap
                    && failedStarts.Count == 0 && anomalyCount == 0 && !needsVerification
                    && recoverySwitchCount == 0 && !zoomResyncedAfterScaleMismatch
                    && NeedsPostZoom(_tpConfig.MapZoomEnabled, currentZoom, finalZoom, _tpConfig.PrecisionThreshold);
                var outcome = await _dragExecutor.ExecuteDragStepAsync(
                    attemptIter, mapName, country, currentCenter, currentZoom, needWorldDx, needWorldDy, failedStarts, LocateDrag,
                    startVerified: measuredOrigin,
                    probe: probe,
                    finalTargetWorld: finalTargetWorld,
                    canDeadReckon: switchToGround is null && progress.CanUseBlindDrag,
                    preferRectOnEnd: !progress.CanUseBlindDrag || rawDist1080 < 1200,
                    currentOcclusions: currentOcclusions,
                    canSkipLocateBeforePostZoom: skipLocateBeforePostZoom
                        ? (predictedCenter, occlusions) => IsPredictedPointSafelyClickable(
                            targetX, targetY, mapName, predictedCenter, currentZoom, finalZoom, country,
                            dynamicOcclusions: occlusions, requireDynamicSnapshot: true, requirePostZoomInnerZone: true)
                        : null,
                    isUndergroundDarkened: switchToGround is not null);
                currentOcclusions = outcome.Occlusions;
                TryApplyFrameZoom(ref currentZoom, outcome.MeasuredZoom);
                progress.Apply(outcome);

                if (outcome.ZeroMoveDetected)
                {
                    currentCenter = outcome.NewCenter;
                    measuredOrigin = false;
                    failedStarts.Add(outcome.Start1080P);
                    if (++zeroMoveStreak > 3)
                    {
                        throw new MapPositionNotRecognizedException("多次拖动地图未生效");
                    }

                    continue;
                }

                zeroMoveStreak = 0;
                currentCenter = outcome.NewCenter;
                needsVerification = outcome.UsedDeadReckon || outcome.SkippedLocateBeforePostZoom;
                measuredOrigin = !needsVerification;
                if (outcome.SkippedLocateBeforePostZoom)
                {
                    allowPostZoomLocateSkip = false;
                    _detailLogger?.LogDebug("[GeminiDrag] 画布已有效位移并停稳，回缩后精定位 zoom={Zoom:0.00}->{Target:0.00}",
                        currentZoom, finalZoom);
                    await ChangeZoomAsync(finalZoom, ZoomPurpose.Planned, finalZoom + _tpConfig.PrecisionThreshold);
                    verifyAtCurrentZoom = true;
                    continue;
                }

                if (outcome.UsedDeadReckon)
                {
                    // 已抵达或超限时在循环顶部真定位；仍需推进的末段由执行器强制定位。
                    continue;
                }

                verifiedRect = outcome.VerifiedRect != default ? outcome.VerifiedRect : null;
                if (!zoomResyncedAfterScaleMismatch && outcome.Cosine >= 0.90 && outcome.ExpectedWorldDist >= 150
                    && (outcome.Ratio < 0.78 || outcome.Ratio > 1.28))
                {
                    zoomResyncedAfterScaleMismatch = true;
                    double liveZoom = ReadCurrentZoomLevel(UpdateOcclusions);
                    // 即使只差一格滑块像素，也可能跨过点击上限。冲突时舍弃本段旧框并重新定位。
                    if (Math.Abs(liveZoom - currentZoom) > 1e-6)
                    {
                        _detailLogger?.LogDebug(
                            "[GeminiDrag] 拖动比例异常(ratio={Ratio:0.00},cos={Cos:0.00})，校正缩放 {Old:0.00}->{New:0.00}",
                            outcome.Ratio, outcome.Cosine, currentZoom, liveZoom);
                        currentZoom = liveZoom;
                        ClearPositionCache();
                        verifyAtCurrentZoom = true;
                    }
                }

                if (!needsVerification && verifiedRect is null
                    && ((outcome.Ratio < 0.48 && outcome.Cosine > 0.30) || (!isTeyvatMap && rawDist1080 < 980)))
                {
                    Rect quickRect = TryGetBigMapRectQuick(mapName, currentCenter, ref currentZoom, out currentOcclusions);
                    if (quickRect != default)
                    {
                        currentCenter = new Point2f(quickRect.X + quickRect.Width / 2f, quickRect.Y + quickRect.Height / 2f);
                        verifiedRect = quickRect;
                    }
                }

                _dragExecutor.RecordConfirmedGeometry(outcome, currentZoom);
            }
            catch (MapPositionNotRecognizedException ex)
            {
                anomalyCount++;
                ClearPositionCache();
                _detailLogger?.LogDebug("[GeminiDrag] 拖动后识别异常(累计{Total}): {Msg}", anomalyCount, ex.Message);
                await VerifyOrRecoverAsync(dragPrior, progress.IsExhausted);
            }
        }
    }

    internal static async Task<bool> ConfirmOrRecoverDragAnchorAsync(
        Func<bool> verify, Func<Task<bool>> zoomAndVerify, Func<Task<bool>> switchAndVerify)
        => verify() || await zoomAndVerify() || await switchAndVerify();

    private bool IsMapScreenTooDark(string mapName, double? customThreshold, out double brightness)
    {
        brightness = 255.0;
        try
        {
            using var raBright = _runtime.CaptureToRectArea();
            var mean = Cv2.Mean(raBright.SrcMat);
            brightness = 0.114 * mean.Val0 + 0.587 * mean.Val1 + 0.299 * mean.Val2;
            bool isDarkAbyssMap = string.Equals(mapName, MapTypes.SeaOfBygoneEras.ToString(), StringComparison.Ordinal)
                                  || string.Equals(mapName, MapTypes.Enkanomiya.ToString(), StringComparison.Ordinal);
            double threshold = customThreshold ?? (isDarkAbyssMap ? 24.0 : 36.0);
            return brightness < threshold;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
        {
            return false;
        }
    }

    private bool IsQuickRectSafelyClickableAfterPostZoom(
        string mapName,
        Rect quickRect,
        Point2f quickCenter,
        double targetX,
        double targetY,
        double currentZoom,
        double clickMaxZoom,
        string? country,
        DynamicBigMapOcclusions? currentOcclusions)
    {
        if (!quickRect.Contains(targetX, targetY))
        {
            return false;
        }

        var (clickX, clickY) = ConvertToGameRegionPosition(quickRect, targetX, targetY);
        if (!TeleportClickSafeZone.IsSafelyClickable(
                clickX,
                clickY,
                _zoomOutMax1080PRatio,
                TeleportClickSafeZone.DragEarlyStopScreenEdgeMargin,
                TeleportClickSafeZone.DragEarlyStopUiDangerMargin,
                country))
        {
            return false;
        }

        if (!IsClickOcclusionClear1080(NormalizeClick1080((clickX, clickY)), ref currentOcclusions, captureIfMissing: false))
        {
            return false;
        }

        if (_tpConfig.MapZoomEnabled && currentZoom > clickMaxZoom + _tpConfig.PrecisionThreshold)
        {
            return IsPredictedPointSafelyClickable(targetX, targetY, mapName, quickCenter, currentZoom, clickMaxZoom, country,
                dynamicOcclusions: currentOcclusions, requireDynamicSnapshot: true);
        }

        return true;
    }

    // 两次缩放之间即使不需要拖动，第一步也是途中档位。只有末次缩放必须达到点击上限。
    internal static double? FirstZoomLimit(PlanCandidate plan, double clickMaxZoom, double precision)
        => plan.ZoomCount == 1 && plan.FirstTravelZoom is double first && first <= clickMaxZoom + precision
            ? clickMaxZoom + precision : null;

    // 视口和档位必须来自同一帧。滑块失读时，不允许前一帧的档位为新视口背书。
    internal static bool TryApplyFrameZoom(ref double currentZoom, double? measuredZoom)
    {
        if (measuredZoom is not (>= 1 and <= 6)) return false;
        currentZoom = measuredZoom.Value;
        return true;
    }

    internal static bool IsClickZoomValid(double zoom, double? limit)
        => zoom is >= 1 and <= 6 && (limit is null || zoom <= limit);

    internal static bool KeepClickFrame(double zoom, double? limit, ref Rect? viewport,
        ref DynamicBigMapOcclusions? occlusions)
    {
        if (IsClickZoomValid(zoom, limit)) return true;
        viewport = null;
        occlusions = null;
        if (limit is null) throw new RetryException("无法确认手动缩放档位");
        return false;
    }

    internal static bool NeedsPostZoom(bool mapZoomEnabled, double currentZoom, double clickMaxZoom, double precision)
        => mapZoomEnabled && currentZoom > clickMaxZoom + precision;

    private bool IsPredictedPointSafelyClickable(
        double targetX,
        double targetY,
        string mapName,
        Point2f currentCenter,
        double currentZoom,
        double clickMaxZoom,
        string? country,
        double? screenEdgeMargin = null,
        double? uiDangerMargin = null,
        DynamicBigMapOcclusions? dynamicOcclusions = null,
        bool requireDynamicSnapshot = false,
        bool requirePostZoomInnerZone = false)
    {
        double effZoom = TeleportClickSafeZone.GetEffectiveZoom(mapName, currentZoom);
        double effClickZoom = TeleportClickSafeZone.GetEffectiveZoom(mapName, clickMaxZoom);
        if (effZoom <= 0 || !double.IsFinite(effZoom))
        {
            return false;
        }

        double postZoomScale = _tpConfig.MapZoomEnabled
                               && currentZoom > clickMaxZoom + _tpConfig.PrecisionThreshold
                               && effClickZoom > 0
            ? Math.Max(1.0, effZoom / effClickZoom)
            : 1.0;

        var (sx, sy) = TeleportClickSafeZone.PredictScreenPoint1080(
            targetX,
            targetY,
            currentCenter.X,
            currentCenter.Y,
            _effectiveMapScaleFactor,
            currentZoom,
            mapName);

        double finalX = 960.0 + (sx - 960.0) * postZoomScale;
        double finalY = 540.0 + (sy - 540.0) * postZoomScale;
        double edgeMargin = screenEdgeMargin ?? TeleportClickSafeZone.DragEarlyStopScreenEdgeMargin;
        double uiMargin = uiDangerMargin ?? TeleportClickSafeZone.DragEarlyStopUiDangerMargin;
        bool inSafeZone = requirePostZoomInnerZone
            ? IsPostZoomLandingInInnerZone(finalX, finalY, postZoomScale, country)
            : TeleportClickSafeZone.IsSafelyClickable(finalX, finalY, 1.0, edgeMargin, uiMargin, country);
        return inSafeZone
            && (!requireDynamicSnapshot || IsClickOcclusionClear1080((finalX, finalY), ref dynamicOcclusions, captureIfMissing: false));
    }

    internal static bool IsPostZoomLandingInInnerZone(double x, double y, double postZoomScale, string? country)
    {
        // 给拖动终点的预测误差留出 110px，再按回缩倍率换算到实际点击档。
        double margin = 110.0 * postZoomScale;
        return TeleportClickSafeZone.IsSafelyClickable(x, y, 1.0,
            TeleportClickSafeZone.DragEarlyStopScreenEdgeMargin + margin,
            TeleportClickSafeZone.DragEarlyStopUiDangerMargin + margin, country);
    }

    #endregion

    #region 定位与先验调度

    private readonly record struct FastLocation(Point2f Center, Rect WorldRect, bool UsedWarm)
    {
        public string Source => UsedWarm ? "L2_BigMapWarmFull" : "L2_Landmarks";
    }

    // 同一帧只跑一次热索引与地标定位。这里和调用方交接的矩形均为世界坐标，无需经过底图配准。
    private FastLocation? TryLocateFast(
        string mapName, ImageRegion frame, double? measuredZoom, BigMapRegionMatcher.SiftQueryCache queries,
        Point2f? prior = null, double? maxDistance = null)
    {
        _ct.ThrowIfCancellationRequested();
        if (measuredZoom is not (>= 1 and <= 6))
        {
            // 不用规划档位或读数失败时的 4.4 猜测视口。
            return null;
        }

        if (TryLocateLandmarks(frame.CacheGreyMat, mapName, measuredZoom.Value, prior, maxDistance) is { } hit)
        {
            return hit;
        }

        if (mapName == nameof(MapTypes.Teyvat))
        {
            try
            {
                if (MapManager.GetMap(mapName, _mapMatchingMethod) is SceneBaseMap scene
                    && BigMapRegionMatcher.TryTeyvatWarmPosition(scene, queries, includeRect: true, out var warm)
                    && ValidateFullBigMapRect(warm.Rect, mapName, scene, frame.Width, frame.Height,
                        measuredZoom.Value, prior, maxDistance)
                    && ToGenshinRect(scene, warm.Rect, isTeyvat: true) is Rect rect
                    && ToGenshinFrom256(scene, warm.Center) is Point2f center
                    && IsWithinPrior(center, prior, maxDistance))
                {
                    _ct.ThrowIfCancellationRequested();
                    return new FastLocation(center, rect, UsedWarm: true);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
            {
                _detailLogger?.LogDebug(ex, "[GeminiLocate] 热索引不可用，尝试局部匹配");
            }
        }

        return null;
    }

    private FastLocation? TryLocateLandmarks(Mat gray, string mapName, double zoom, Point2f? prior, double? maxDistance)
    {
        _ct.ThrowIfCancellationRequested();
        // 地表、地下和拖图复核共用此入口，关闭时完全跳过地标检测，沿用后续背景匹配。
        if (!_settings.UseLandmarkPositioning)
        {
            return null;
        }

        long start = Stopwatch.GetTimestamp();
        bool found = GeminiLandmarks.TryLocate(gray, mapName, zoom, out var center, out var rect);
        _ct.ThrowIfCancellationRequested();
        bool accepted = found && IsWithinPrior(center, prior, maxDistance);
        _detailLogger?.LogDebug(
            "[GeminiLocate] map={Map} zoom={Zoom:0.00} source=landmarks hit={Hit} ms={Ms:0.0}",
            mapName, zoom, accepted, Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        return accepted ? new FastLocation(center, rect, UsedWarm: false) : null;
    }

    private static bool IsWithinPrior(Point2f center, Point2f? prior, double? maxDistance)
        => prior is null || maxDistance is null || Distance(center, prior.Value) <= maxDistance.Value;

    private bool TryLocateNonTeyvatRectWithLearnedPrior(
        string mapName,
        double targetX,
        double targetY,
        ref double currentZoom,
        out Rect rectGenshin,
        out string source,
        Action<DynamicBigMapOcclusions?> updateOcclusions)
    {
        rectGenshin = default;
        source = string.Empty;

        try
        {
            using var ra = _runtime.CaptureToRectArea();
            using var scaleBtn = ra.Find(_assets.MapScaleButtonRo);
            if (!scaleBtn.IsExist())
            {
                return false;
            }

            updateOcclusions(BigMapDynamicOcclusionDetector.DetectFrame(ra.SrcMat));
            using var queries = new BigMapRegionMatcher.SiftQueryCache(ra.CacheGreyMat);
            currentZoom = 6 - 5 * GetBigMapScaleFromSlider(scaleBtn);
            if (TryLocateFast(mapName, ra, currentZoom, queries) is { } hit)
            {
                source = hit.Source;
                rectGenshin = hit.WorldRect;
                _runtime.Calibration.RecordGeometry(s => s with { SwitchCenters = s.SwitchCenters.SetItem(mapName, hit.Center) });
                return true;
            }

            var scene = MapManager.GetMap(mapName, _mapMatchingMethod);
            if (scene is not SceneBaseMap sb)
            {
                return false;
            }

            Rect rectImg = default;
            if (_settings.Geometry.SwitchCenters.TryGetValue(mapName, out var learned))
            {
                rectImg = BigMapRegionMatcher.TryNonTeyvatLocalRect(sb, ra.CacheGreyMat, learned, 450, currentZoom, queries);
                if (rectImg != default)
                {
                    source = "L2_BigMapLocal_LearnedSwitch";
                }
            }

            if (rectImg == default)
            {
                var targetPt = new Point2f((float)targetX, (float)targetY);
                rectImg = BigMapRegionMatcher.TryNonTeyvatLocalRect(sb, ra.CacheGreyMat, targetPt, 500, currentZoom, queries);
                if (rectImg != default)
                {
                    source = "L2_BigMapLocal_Target";
                }
            }

            if (rectImg == default)
            {
                rectImg = BigMapRegionMatcher.TryNonTeyvatFullKnnRect(sb, ra.CacheGreyMat, queries);
                if (rectImg != default)
                {
                    source = "L3_BigMapFullRect";
                }
            }

            if (rectImg == default && sb is SeaOfBygoneErasMap)
            {
                rectImg = sb.GetBigMapRect(ra.CacheGreyMat);
                if (rectImg != default)
                {
                    source = "L3_SeaOfBygoneErasNative";
                }
            }

            if (rectImg == default)
            {
                return false;
            }

            if ((source is "L3_BigMapFullRect" or "L3_SeaOfBygoneErasNative")
                && !ValidateFullBigMapRect(rectImg, mapName, sb, ra.Width, ra.Height, currentZoom,
                    priorCenter: null, maxCenterDistGenshin: null))
            {
                return false;
            }

            var converted = sb.ConvertImageCoordinatesToGenshinMapCoordinates(rectImg);
            if (converted is not { Width: > 0, Height: > 0 } res)
            {
                return false;
            }

            rectGenshin = res;
            var center = new Point2f(res.X + res.Width / 2f, res.Y + res.Height / 2f);
            _runtime.Calibration.RecordGeometry(s => s with { SwitchCenters = s.SwitchCenters.SetItem(mapName, center) });
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
        {
            return false;
        }
    }

    private void LogBottomRightAreaRead(BottomRightAreaResult area, string targetMap)
    {
        if (area.OcrPath == "SkipCulture" || _detailLogger is null)
        {
            return;
        }

        if (area.Kind == BottomRightAreaKind.MatchedKnownArea)
        {
            string priorText = area.PriorCenter is Point2f c
                ? $"({c.X:0},{c.Y:0},r={area.PriorRadius:0})"
                : "-";
            _detailLogger?.LogDebug(
                "[GeminiArea] OCR原始={Raw} -> 地区={Area} 地图={Map} 目标={TargetMap} 匹配={Mode} 通道={Path} 先验={Prior} 耗时={Ms:0}ms",
                area.RawText ?? string.Empty,
                area.AreaName,
                area.MapName,
                targetMap,
                area.MatchMode ?? "-",
                area.OcrPath ?? "-",
                priorText,
                area.ElapsedMs);
        }
        else
        {
            _detailLogger?.LogDebug(
                "[GeminiArea] OCR原始={Raw} -> 状态={Kind} 地区={Area} 目标={TargetMap} 匹配={Mode} 通道={Path} 耗时={Ms:0}ms",
                area.RawText ?? string.Empty,
                area.Kind,
                area.AreaName ?? "-",
                targetMap,
                area.MatchMode ?? "-",
                area.OcrPath ?? "-",
                area.ElapsedMs);
        }
    }

    internal static Point2f RequireReturnAnchor(Point2f? position, Rect? viewport, Point2f? prior,
        double settledZoom, double measuredZoom, int captureWidth, double zoomOutMax1080PRatio)
    {
        if (position is not Point2f center || !float.IsFinite(center.X) || !float.IsFinite(center.Y)
            || viewport is not { Width: > 0, Height: > 0 }
            || settledZoom is not (>= 1 and <= 6) || measuredZoom is not (>= 1 and <= 6)
            || Math.Abs(settledZoom - measuredZoom) > .05
            || (prior is Point2f expected && Distance(center, expected) > 350))
            throw new RetryException("未能在稳定档位确认切回提瓦特后的实际位置");

        Rect rect = viewport.Value;
        // 只有跨图返回的弱证据分支需要额外比对。两次滑块可能同步滞后于底图，
        // 实测宽度与滑块预期的比例相差超过 1.25 倍时，不能按旧档规划滚轮或点击。
        double expectedWidth = captureWidth / zoomOutMax1080PRatio * measuredZoom / TeleportClickSafeZone.CalibratedMapScaleFactor;
        if (captureWidth <= 0 || zoomOutMax1080PRatio <= 0 || rect.Width / expectedWidth is not (>= .80 and <= 1.25))
            throw new RetryException("切回提瓦特后的实测视口大小与档位不符");

        var frameCenter = new Point2f(rect.X + rect.Width / 2f, rect.Y + rect.Height / 2f);
        if (Distance(center, frameCenter) > 350 || (prior is Point2f hint && Distance(frameCenter, hint) > 350))
            throw new RetryException("切回提瓦特后的定位框偏离目标区域");
        return frameCenter;
    }

    // 自救切区的已知中心只提供导航先验。只有同帧定位给出有效视口，才可授权直点或作为几何学习的起点。
    internal static (Point2f Center, Rect? VerifiedRect, string Source, double ZoomAfter, bool Measured)?
        ResolveSwitchLocation(Point2f? measured, Rect? viewport, Point2f? prior, double zoom)
    {
        if (measured is Point2f center && viewport is { Width: > 0, Height: > 0 })
            return (center, viewport, "L3_RecoverySwitch", zoom, true);

        return prior is Point2f hint ? (hint, null, "L3_RecoverySwitch", zoom, false) : null;
    }

    private async Task<(Point2f Center, Rect? VerifiedRect, string Source, double ZoomAfter, bool Measured)> LocateInitialBigMapCenterWithRecoveryAsync(
        string mapName,
        double targetX,
        double targetY,
        double currentZoom,
        Point2f? areaPriorCenter = null,
        double areaPriorRadius = 0,
        bool skipNavPrior = false,
        Action<DynamicBigMapOcclusions?>? updateOcclusions = null)
    {
        var totalSw = _detailLogger is null ? null : Stopwatch.StartNew();
        var trace = _detailLogger is null ? null : new List<string>(6);

        void LogLocateSummary(string source, double zoomUsed)
        {
            if (trace is null || totalSw is null) return;
            double elapsedMs = totalSw.Elapsed.TotalMilliseconds;
            _detailLogger?.LogDebug(
                "[GeminiLocate] map={Map} zoom={Zoom:0.00} result={Source} total={Ms:0}ms steps={Steps}",
                mapName,
                zoomUsed,
                source,
                elapsedMs,
                string.Join(" -> ", trace));
        }

        (Point2f Center, Rect? VerifiedRect, string Source)? TryLocateStandard(ref double zoomForLocal)
        {
            using var frame = _runtime.CaptureToRectArea();
            if (!TryDetectBigMapAndZoomViaAssets(frame, out var measuredZoom)
                || !TryApplyFrameZoom(ref zoomForLocal, measuredZoom))
            {
                return null;
            }

            updateOcclusions?.Invoke(BigMapDynamicOcclusionDetector.DetectFrame(frame.SrcMat));
            using var queries = new BigMapRegionMatcher.SiftQueryCache(frame.CacheGreyMat);
            var sw = Stopwatch.StartNew();
            if (TryLocateFast(mapName, frame, measuredZoom, queries) is { } hit)
            {
                _runtime.Calibration.RecordLocalLocate(sw.Elapsed.TotalMilliseconds);
                trace?.Add($"{hit.Source}:hit({sw.ElapsedMilliseconds}ms)");
                return (hit.Center, hit.WorldRect, hit.Source);
            }

            trace?.Add($"Fast:miss({sw.ElapsedMilliseconds}ms)");
            var scene = MapManager.GetMap(mapName, _mapMatchingMethod);
            return TryLocatePriors(zoomForLocal, scene, frame, queries)
                ?? TryFull(zoomForLocal, frame, queries);
        }

        (Point2f Center, Rect? VerifiedRect, string Source)? TryLocatePriors(
            double zoomForLocal, ISceneMap scene, ImageRegion? frame = null, BigMapRegionMatcher.SiftQueryCache? queries = null)
        {
            // L2a：新鲜导航先验（<= 5000ms）作局部搜索
            if (!skipNavPrior
                && NavigationPositionCache.TryGetNavImagePrior(mapName, 5_000, out var navImg, out _)
                && scene is SceneBaseMap sbNav)
            {
                var navGenshin = sbNav.ConvertImageCoordinatesToGenshinMapCoordinates(navImg);
                if (navGenshin is Point2f gpNav)
                {
                    var sw = Stopwatch.StartNew();
                    var pNav = TryLocateCenterLocal(mapName, gpNav, radiusGenshin: 250, ref zoomForLocal, out var navRect, out string navReason,
                        updateOcclusions: updateOcclusions, frame: frame, queryCache: queries);
                    if (pNav is Point2f hitNav)
                    {
                        _runtime.Calibration.RecordLocalLocate(sw.Elapsed.TotalMilliseconds);
                        trace?.Add($"NavPrior:hit({sw.ElapsedMilliseconds}ms)");
                        return (hitNav, navRect, NavLocalSource);
                    }

                    trace?.Add($"NavPrior:miss({navReason},{sw.ElapsedMilliseconds}ms)");
                }
            }

            // L2b：用首帧识别的地区范围作局部 SIFT 搜索。
            if (areaPriorCenter is Point2f areaCenter)
            {
                var sw = Stopwatch.StartNew();
                if (TryLocateCenterLocal(mapName, areaCenter, areaPriorRadius, ref zoomForLocal, out var areaRect, out string areaReason,
                        updateOcclusions: updateOcclusions, frame: frame, queryCache: queries, allowOneNnFallback: frame is not null) is Point2f hitArea)
                {
                    _runtime.Calibration.RecordLocalLocate(sw.Elapsed.TotalMilliseconds);
                    trace?.Add($"AreaPrior(r={areaPriorRadius:0}):hit({sw.ElapsedMilliseconds}ms)");
                    return (hitArea, areaRect, "L2_BigMapLocal_AreaPrior");
                }

                trace?.Add($"AreaPrior(r={areaPriorRadius:0}):miss({areaReason},{sw.ElapsedMilliseconds}ms)");
            }
            else
            {
                trace?.Add("AreaPrior:skip");
            }

            // L2c：目标坐标周边（半径 500）
            var swTarget = Stopwatch.StartNew();
            var pTarget = TryLocateCenterLocal(
                mapName, new Point2f((float)targetX, (float)targetY), radiusGenshin: 500, ref zoomForLocal, out var targetRect, out string targetReason,
                updateOcclusions: updateOcclusions, frame: frame, queryCache: queries, allowOneNnFallback: frame is not null);
            if (pTarget is Point2f hitTarget)
            {
                _runtime.Calibration.RecordLocalLocate(swTarget.Elapsed.TotalMilliseconds);
                trace?.Add($"Target(r=500):hit({swTarget.ElapsedMilliseconds}ms)");
                return (hitTarget, targetRect, "L2_BigMapLocal_Target");
            }

            trace?.Add($"Target(r=500):miss({targetReason},{swTarget.ElapsedMilliseconds}ms)");
            return null;
        }

        (Point2f Center, Rect? VerifiedRect, string Source)? TryFull(double zoomForLocal, ImageRegion frame, BigMapRegionMatcher.SiftQueryCache queries)
        {
            // 局部先验均失败后，复用相同灰度图和 SIFT 查询特征进行全图匹配。
            var swFull = Stopwatch.StartNew();
            var full = TryLocateCenterFullCore(mapName, ref zoomForLocal, out var fullRect, out bool usedWarm, true, updateOcclusions, frame, queries);
            string step = usedWarm ? "WarmFull" : "Full";
            if (full is Point2f hitFull)
            {
                trace?.Add($"{step}:hit({swFull.ElapsedMilliseconds}ms)");
                return (hitFull, fullRect, usedWarm ? "L2_BigMapWarmFull" : "L3_BigMapFull");
            }

            trace?.Add($"{step}:miss({swFull.ElapsedMilliseconds}ms)");
            return null;
        }

        if (TryLocateStandard(ref currentZoom) is { } hit)
        {
            LogLocateSummary(hit.Source, currentZoom);
            return (hit.Center, hit.VerifiedRect, hit.Source, currentZoom, true);
        }

        double zoomNow = currentZoom;
        if (await EnsureBigMapOpenAsync(mapName, "初始定位失败自救"))
        {
            _runtime.InvalidateTiming();
            trace?.Add("ReopenBigMap");
            updateOcclusions?.Invoke(null);
            zoomNow = ReadCurrentZoomLevel();
            if (TryLocateStandard(ref zoomNow) is { } hitAfterReopen)
            {
                LogLocateSummary(hitAfterReopen.Source, zoomNow);
                return (hitAfterReopen.Center, hitAfterReopen.VerifiedRect, hitAfterReopen.Source, zoomNow, true);
            }
        }

        // 自救 1：缩放到最佳识别档（4.4 / 霜月 3.6）重试全图
        double recZoom = GetDisplayTpPointZoomLevel(mapName);
        if (_tpConfig.MapZoomEnabled && Math.Abs(zoomNow - recZoom) > 0.3 && IsCurrentlyInBigMapUi())
        {
            var swRecZoom = Stopwatch.StartNew();
            updateOcclusions?.Invoke(null);
            await EnsureBigMapInputReadyAsync();
            zoomNow = await _zoomExecutor.AdjustZoomAsync(zoomNow, recZoom, ReadCurrentZoomLevel, ZoomPurpose.Recovery);
            await PreciseDelayHelper.DelayAsync(_runtime, 140, _ct);
            if (IsCurrentlyInBigMapUi() && TryLocateCenterFull(mapName, ref zoomNow, out var rectAfterZoom,
                    updateOcclusions: updateOcclusions) is Point2f hitAfterZoom)
            {
                trace?.Add($"RecZoom({recZoom:0.0}):hit({swRecZoom.ElapsedMilliseconds}ms)");
                LogLocateSummary("L3_RecoveryZoom", zoomNow);
                return (hitAfterZoom, rectAfterZoom, "L3_RecoveryZoom", zoomNow, true);
            }

            trace?.Add($"RecZoom({recZoom:0.0}):miss({swRecZoom.ElapsedMilliseconds}ms)");
        }

        // 自救 2：强制切换到目标区域再定位
        if (await EnsureBigMapOpenAsync(mapName, "强制切区自救"))
        {
            _runtime.InvalidateTiming();
            trace?.Add("ReopenBeforeSwitch");
            updateOcclusions?.Invoke(null);
            zoomNow = ReadCurrentZoomLevel();
            if (TryLocateStandard(ref zoomNow) is { } hitBeforeSwitch)
            {
                LogLocateSummary(hitBeforeSwitch.Source, zoomNow);
                return (hitBeforeSwitch.Center, hitBeforeSwitch.VerifiedRect, hitBeforeSwitch.Source, zoomNow, true);
            }
        }

        var swSwitch = Stopwatch.StartNew();
        updateOcclusions?.Invoke(null);
        var (jumpedCenter, afterSwitchZoom) = await ForceJumpToTargetAreaAsync(targetX, targetY, mapName, probe: null, zoomNow);
        Rect? rectAfterSwitch = null;
        var afterSwitch = jumpedCenter is Point2f jc
            ? TryLocateCenterLocal(mapName, jc, radiusGenshin: 350, ref afterSwitchZoom, out rectAfterSwitch, out _,
                updateOcclusions: updateOcclusions)
            : null;
        afterSwitch ??= TryLocateCenterFull(mapName, ref afterSwitchZoom, out rectAfterSwitch, updateOcclusions: updateOcclusions);
        if (ResolveSwitchLocation(afterSwitch, rectAfterSwitch, jumpedCenter, afterSwitchZoom) is { } resolved)
        {
            trace?.Add($"RecSwitch:{(resolved.Measured ? "hit" : "prior")}({swSwitch.ElapsedMilliseconds}ms)");
            LogLocateSummary(resolved.Source, afterSwitchZoom);
            return resolved;
        }

        trace?.Add($"RecSwitch:fail({swSwitch.ElapsedMilliseconds}ms)");
        LogLocateSummary("Failed", afterSwitchZoom);
        throw new MapPositionNotRecognizedException("大地图初始位置定位与脱困均失败");
    }

    private DragLocateResult LocateTeyvatUndergroundLive(Point2f prior, double radius, string source, ImageRegion? settledFrame = null)
    {
        long start = Stopwatch.GetTimestamp();
        using var ownedFrame = settledFrame is null ? _runtime.CaptureToRectArea() : null;
        var frame = settledFrame ?? ownedFrame!;
        if (!TryDetectBigMapAndZoomViaAssets(frame, out double? zoom) || zoom is not (>= 1 and <= 6)
            || !IsBigMapUndergroundViaAssets(frame).IsUnderground)
        {
            _detailLogger?.LogDebug("[GeminiLocate] pos={Pos} miss=layer_or_zoom ms={Ms:0.00}", source,
                Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            return default;
        }

        var result = LocateTeyvatUnderground(frame.SrcMat, prior, radius, zoom.Value, source, isOpeningFrame: false);
        return result with
        {
            MeasuredZoom = zoom,
            Occlusions = result.Found ? BigMapDynamicOcclusionDetector.DetectFrame(frame.SrcMat) : null
        };
    }

    private DragLocateResult LocateTeyvatUnderground(
        Mat frame, Point2f prior, double radius, double zoom, string source, bool isOpeningFrame = false)
    {
        long start = Stopwatch.GetTimestamp();
        try
        {
            using var gray = new Mat();
            Cv2.CvtColor(frame, gray, frame.Channels() == 4 ? ColorConversionCodes.BGRA2GRAY : ColorConversionCodes.BGR2GRAY);
            if (TryLocateLandmarks(gray, nameof(MapTypes.Teyvat), zoom, prior, radius) is { } hit)
            {
                return new DragLocateResult(true, hit.Center, UsedDeadReckon: false,
                    VerifiedRect: hit.WorldRect, UsedLandmarks: true);
            }

            if (MapManager.GetMap(nameof(MapTypes.Teyvat), _mapMatchingMethod) is SceneBaseMap scene)
            {
                var (viewport, match, usedWarm, warmRejection) = BigMapRegionMatcher.TryMatchTeyvatUndergroundRectInRange(
                    scene, frame, prior, radius, zoom, _effectiveMapScaleFactor, isOpeningFrame, gray);
                double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                string matchSource = usedWarm ? "warm_full" : "area_prior";
                string positionSource = usedWarm && source == "L2_UndergroundBrighten_AreaPrior"
                    ? "L2_UndergroundBrighten_WarmFull" : source;
                if (match.Rejection is null)
                {
                    const int scale = TeyvatMap.BigMap256ScaleTo2048;
                    var center = scene.ConvertImageCoordinatesToGenshinMapCoordinates(
                        new Point2f((float)match.Center.X * scale, (float)match.Center.Y * scale))!.Value;
                    double worldPerFeature = scale / BigMapRegionMatcher.GetMapImageBlockWidthScale(scene);
                    int width = (int)Math.Round(viewport.Width * worldPerFeature);
                    int height = (int)Math.Round(viewport.Height * worldPerFeature);
                    var rect = new Rect((int)Math.Round(center.X - width / 2d), (int)Math.Round(center.Y - height / 2d), width, height);
                    _detailLogger?.LogDebug("[GeminiLocate] pos={Pos} votes={Votes} scaleErr={ScaleError:0.00}% ms={Ms:0.00} center=({X:0.00},{Y:0.00}) source={Source} warmMiss={WarmMiss}",
                        positionSource, match.Votes, match.ScaleErrorPct, ms, center.X, center.Y, matchSource, warmRejection);
                    return new DragLocateResult(true, center, UsedDeadReckon: false, VerifiedRect: rect, UsedWarm: usedWarm);
                }

                _detailLogger?.LogDebug("[GeminiLocate] pos={Pos} miss={Reason} votes={Votes} ms={Ms:0.00} source={Source} warmMiss={WarmMiss}",
                    positionSource, match.Rejection, match.Votes, ms, matchSource, warmRejection);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
        {
            _detailLogger?.LogDebug("[GeminiLocate] pos={Pos} miss={Reason} ms={Ms:0.00}", source, ex.Message,
                Stopwatch.GetElapsedTime(start).TotalMilliseconds);
        }

        return default;
    }

    private DragLocateResult LocateCenterForDrag(
        string mapName,
        Point2f priorCenter,
        double priorRadius,
        double currentZoom,
        double strictOneNnMaxDist,
        bool allowDeadReckon,
        bool preferRect,
        ImageRegion? settledFrame)
    {
        return TryLocateBigMapCenterCore(
            mapName,
            priorCenter,
            priorRadius,
            currentZoom,
            strictOneNnMaxDist,
            allowDeadReckon,
            preferRect,
            throwIfNotFound: false,
            settledFrame);
    }

    private DragLocateResult TryLocateBigMapCenterCore(
        string mapName,
        Point2f? priorCenter,
        double priorRadius,
        double currentZoom,
        double? strictOneNnMaxDist,
        bool allowDeadReckon,
        bool preferRect,
        bool throwIfNotFound,
        ImageRegion? settledFrame = null)
    {
        Point2f imgPos = default;
        DynamicBigMapOcclusions? occlusions = null;
        bool inMapUi = false;
        bool usedLocal = false;
        bool retried = false;
        double startingZoom = currentZoom;
        bool zoomChanged = false;
        bool isTeyvat = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal);
        const int maxAttempts = 2;
        const int waitMs = 40;

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            _ct.ThrowIfCancellationRequested();
            var reused = attempt == 0 ? settledFrame : null;
            using var ownedFrame = reused is null ? _runtime.CaptureToRectArea() : null;
            var ra = reused ?? ownedFrame!;
            occlusions = null;
            bool inMap = TryDetectBigMapAndZoomViaAssets(ra, out var measuredZoom);
            if (inMap && TryApplyFrameZoom(ref currentZoom, measuredZoom))
            {
                inMapUi = true;
                zoomChanged |= Math.Abs(currentZoom - startingZoom) > 1e-6;
                occlusions = BigMapDynamicOcclusionDetector.DetectFrame(ra.SrcMat);
                try
                {
                    var grey = ra.CacheGreyMat;
                    using var queryCache = new BigMapRegionMatcher.SiftQueryCache(grey);
                    double limit = preferRect ? Math.Max(priorRadius, 600) * 1.25 : priorRadius;
                    if (TryLocateFast(mapName, ra, measuredZoom, queryCache, priorCenter, limit) is { } hit)
                    {
                        _detailLogger?.LogDebug("[GeminiLocate] pos={Source} (drag)", hit.Source);
                        return new DragLocateResult(true, hit.Center, UsedDeadReckon: false,
                            VerifiedRect: hit.WorldRect, Occlusions: occlusions, UsedWarm: hit.UsedWarm, UsedLandmarks: !hit.UsedWarm,
                            Retried: retried, MeasuredZoom: currentZoom, ZoomChanged: zoomChanged);
                    }

                    var scene = MapManager.GetMap(mapName, _mapMatchingMethod);
                    if (priorCenter is Point2f pc && priorRadius > 0 && scene is SceneBaseMap sb)
                    {
                        if (preferRect)
                        {
                            long rectStart = Stopwatch.GetTimestamp();
                            bool usedWarm = false;
                            double rectRadius = Math.Max(priorRadius, 600);
                            Rect rectRaw = isTeyvat
                                ? BigMapRegionMatcher.GetBigMapRectInRange(sb, grey, pc, rectRadius, currentZoom, out usedWarm, queryCache, tryWarm: false)
                                : BigMapRegionMatcher.TryNonTeyvatLocalRect(sb, grey, pc, rectRadius, currentZoom, queryCache);
                            if (rectRaw != default)
                            {
                                int s = isTeyvat ? TeyvatMap.BigMap256ScaleTo2048 : 1;
                                var scaled = isTeyvat
                                    ? new Rect(rectRaw.X * s, rectRaw.Y * s, rectRaw.Width * s, rectRaw.Height * s)
                                    : rectRaw;
                                var converted = sb.ConvertImageCoordinatesToGenshinMapCoordinates(scaled);
                                if (converted is { Width: > 0, Height: > 0 } rectGenshin)
                                {
                                    var rectCenter = new Point2f(
                                        rectGenshin.X + rectGenshin.Width / 2f,
                                        rectGenshin.Y + rectGenshin.Height / 2f);
                                    if (Distance(rectCenter, pc) <= rectRadius * 1.25)
                                    {
                                        _detailLogger?.LogDebug("[GeminiRect] source={Source} zoom={Zoom:0.00} ms={Ms:0} (drag)",
                                            usedWarm ? "warm_full" : "local", currentZoom, Stopwatch.GetElapsedTime(rectStart).TotalMilliseconds);
                                        return new DragLocateResult(true, rectCenter, UsedDeadReckon: false,
                                            VerifiedRect: rectGenshin, Occlusions: occlusions, UsedWarm: usedWarm, UsedLocal: !usedWarm,
                                            Retried: retried, MeasuredZoom: currentZoom, ZoomChanged: zoomChanged);
                                    }
                                }
                            }
                        }

                        if (isTeyvat)
                        {
                            var local256 = BigMapRegionMatcher.GetBigMapPositionInRange(
                                sb,
                                grey,
                                pc,
                                priorRadius,
                                currentZoom,
                                allowOneNnFallback: true,
                                out bool usedOneNn,
                                queryCache: queryCache).Center;
                            if (!local256.IsEmpty())
                            {
                                var g = ToGenshinFrom256(sb, local256);
                                double maxDist = usedOneNn && strictOneNnMaxDist.HasValue
                                    ? Math.Min(priorRadius, strictOneNnMaxDist.Value)
                                    : priorRadius;
                                if (g is Point2f gp && Distance(gp, pc) <= maxDist)
                                {
                                    imgPos = local256;
                                    usedLocal = !usedOneNn;
                                }
                            }
                        }
                        else
                        {
                            imgPos = BigMapRegionMatcher.TryNonTeyvatLocalPosition(sb, grey, pc, priorRadius, currentZoom, queryCache: queryCache).Center;
                            usedLocal = !imgPos.IsEmpty();
                        }
                    }

                    // 全图 Knn 仅在末次尝试执行最多 1 次，避免卡暗帧连续空转 6 次
                    if (imgPos.IsEmpty() && !allowDeadReckon && attempt == maxAttempts - 1)
                    {
                        if (isTeyvat && scene is SceneBaseMap sbTeyvatFull)
                        {
                            imgPos = BigMapRegionMatcher.TryTeyvatFullKnnPosition(sbTeyvatFull, grey, out _, queryCache: queryCache, tryWarm: false).Center;
                        }
                        else if (!isTeyvat && scene is SceneBaseMap sbFull)
                        {
                            imgPos = BigMapRegionMatcher.TryNonTeyvatFullKnnPosition(sbFull, grey, queryCache: queryCache).Center;
                        }

                        if (imgPos.IsEmpty() && ((!isTeyvat && priorCenter is null) || scene is SeaOfBygoneErasMap))
                        {
                            imgPos = scene.GetBigMapPosition(ra.CacheGreyMat);
                        }
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
                {
                    if (throwIfNotFound)
                    {
                        throw new MapPositionNotRecognizedException("大地图特征点匹配异常：" + ex.Message, ex);
                    }

                    return new DragLocateResult(false, default, false, Occlusions: occlusions, MeasuredZoom: currentZoom, ZoomChanged: zoomChanged);
                }

                if (!imgPos.IsEmpty())
                {
                    break;
                }
            }

            if (attempt + 1 < maxAttempts)
            {
                retried = true;
                _ct.WaitHandle.WaitOne(waitMs);
                _ct.ThrowIfCancellationRequested();
            }
        }

        if (!inMapUi)
        {
            if (throwIfNotFound)
            {
                throw new InvalidOperationException("当前不在地图界面");
            }

            return new DragLocateResult(false, default, false);
        }

        if (imgPos.IsEmpty())
        {
            if (throwIfNotFound)
            {
                throw new MapPositionNotRecognizedException("大地图特征点匹配识别位置失败");
            }

            return new DragLocateResult(false, default, false, Occlusions: occlusions, MeasuredZoom: currentZoom, ZoomChanged: zoomChanged);
        }

        var mapObj = MapManager.GetMap(mapName, _mapMatchingMethod);
        if (isTeyvat)
        {
            imgPos = new Point2f(imgPos.X * TeyvatMap.BigMap256ScaleTo2048, imgPos.Y * TeyvatMap.BigMap256ScaleTo2048);
        }

        var genshin = mapObj.ConvertImageCoordinatesToGenshinMapCoordinates(imgPos);
        if (!genshin.HasValue)
        {
            if (throwIfNotFound)
            {
                throw new MapPositionNotRecognizedException("大地图特征点坐标转换失败");
            }

            return new DragLocateResult(false, default, false, Occlusions: occlusions, MeasuredZoom: currentZoom, ZoomChanged: zoomChanged);
        }

        return new DragLocateResult(true, genshin.Value, UsedDeadReckon: false, Occlusions: occlusions, UsedLocal: usedLocal,
            Retried: retried, MeasuredZoom: currentZoom, ZoomChanged: zoomChanged);
    }

    private Point2f? TryLocateCenterLocal(
        string mapName,
        Point2f centerGenshin,
        double radiusGenshin,
        ref double currentZoom,
        out Rect? verifiedRect,
        out string failReason,
        bool includeRect = true,
        Action<DynamicBigMapOcclusions?>? updateOcclusions = null,
        ImageRegion? frame = null,
        BigMapRegionMatcher.SiftQueryCache? queryCache = null,
        bool allowOneNnFallback = false)
    {
        verifiedRect = null;
        failReason = "ok";
        try
        {
            using var ownedFrame = frame is null ? _runtime.CaptureToRectArea() : null;
            var ra = frame ?? ownedFrame!;
            using var scaleBtn = ownedFrame?.Find(_assets.MapScaleButtonRo);
            if (scaleBtn is not null && !scaleBtn.IsExist())
            {
                failReason = "notInBigMap";
                updateOcclusions?.Invoke(null);
                return null;
            }

            using var ownedQueries = ownedFrame is null ? null : new BigMapRegionMatcher.SiftQueryCache(ra.CacheGreyMat);
            if (ownedQueries is not null && scaleBtn is not null)
            {
                queryCache = ownedQueries;
                updateOcclusions?.Invoke(BigMapDynamicOcclusionDetector.DetectFrame(ra.SrcMat));
                currentZoom = 6 - 5 * GetBigMapScaleFromSlider(scaleBtn);
                if (TryLocateFast(mapName, ra, currentZoom, ownedQueries, centerGenshin, radiusGenshin) is { } hit)
                {
                    verifiedRect = hit.WorldRect;
                    return hit.Center;
                }
            }

            var scene = MapManager.GetMap(mapName, _mapMatchingMethod);
            if (scene is not SceneBaseMap sb)
            {
                failReason = "noScene";
                return null;
            }

            bool isTeyvat = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal);
            bool usedOneNn = false;
            var (pos, rect) = isTeyvat
                ? BigMapRegionMatcher.GetBigMapPositionInRange(
                    sb, ra.CacheGreyMat, centerGenshin, radiusGenshin, currentZoom, allowOneNnFallback, out usedOneNn, includeRect, queryCache)
                : BigMapRegionMatcher.TryNonTeyvatLocalPosition(sb, ra.CacheGreyMat, centerGenshin, radiusGenshin, currentZoom, includeRect, queryCache);
            if (pos.IsEmpty())
            {
                failReason = "siftEmpty";
                return null;
            }

            var g = isTeyvat ? ToGenshinFrom256(sb, pos) : sb.ConvertImageCoordinatesToGenshinMapCoordinates(pos);
            if (g is not Point2f gp)
            {
                failReason = "convNull";
                return null;
            }

            // 局部 SIFT 按缩放扩大取样窗口，距离校验也使用同一范围。
            double fetchRadius = BigMapRegionMatcher.GetLocalPositionFetchRadius(sb, currentZoom);
            double acceptRadius = usedOneNn ? Math.Min(radiusGenshin, 220) : Math.Max(radiusGenshin, fetchRadius) * 1.15;
            double d = Distance(gp, centerGenshin);
            if (d <= acceptRadius)
            {
                if (rect != default && BigMapRegionMatcher.IsLocalRectValid(
                        rect, sb, new Size(ra.Width, ra.Height), centerGenshin,
                        BigMapRegionMatcher.GetLocalRectRadius(sb, radiusGenshin, currentZoom), isTeyvat))
                {
                    verifiedRect = ToGenshinRect(sb, rect, isTeyvat);
                }

                if (includeRect && verifiedRect is null)
                {
                    failReason = "unverifiedViewport";
                    return null;
                }
                return gp;
            }

            failReason = $"outOfRadius(d={d:0}>r={acceptRadius:0})";
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
        {
            failReason = "exception";
            return null;
        }
    }

    private int? EstimateTeyvatViewportKeyPoints(Point2f center, double zoom)
    {
        try
        {
            var teyvat = MapManager.GetMap(MapTypes.Teyvat, _mapMatchingMethod) as SceneBaseMap;
            return BigMapRegionMatcher.TryCountTeyvatViewportKeyPoints(teyvat, center, zoom, _effectiveMapScaleFactor, out int count)
                ? count
                : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
        {
            return null;
        }
    }

    private Point2f? TryLocateCenterFull(
        string mapName, ref double currentZoom, out Rect? verifiedRect, bool includeRect = true,
        Action<DynamicBigMapOcclusions?>? updateOcclusions = null)
        => TryLocateCenterFullCore(mapName, ref currentZoom, out verifiedRect, out _, includeRect, updateOcclusions);

    private Point2f? TryLocateCenterFullCore(
        string mapName, ref double currentZoom, out Rect? verifiedRect, out bool usedWarm, bool includeRect,
        Action<DynamicBigMapOcclusions?>? updateOcclusions,
        ImageRegion? frame = null, BigMapRegionMatcher.SiftQueryCache? queries = null)
    {
        verifiedRect = null;
        usedWarm = false;
        try
        {
            using var ownedFrame = frame is null ? _runtime.CaptureToRectArea() : null;
            var ra = frame ?? ownedFrame!;
            using var ownedQueries = queries is null ? new BigMapRegionMatcher.SiftQueryCache(ra.CacheGreyMat) : null;
            queries ??= ownedQueries!;
            if (ownedFrame is not null)
            {
                if (!TryDetectBigMapAndZoomViaAssets(ra, out double? measuredZoom)
                    || !TryApplyFrameZoom(ref currentZoom, measuredZoom))
                {
                    updateOcclusions?.Invoke(null);
                    return null;
                }

                updateOcclusions?.Invoke(BigMapDynamicOcclusionDetector.DetectFrame(ra.SrcMat));
                if (TryLocateFast(mapName, ra, measuredZoom, queries) is { } hit)
                {
                    verifiedRect = hit.WorldRect;
                    usedWarm = hit.UsedWarm;
                    return hit.Center;
                }
            }

            if (MapManager.GetMap(mapName, _mapMatchingMethod) is not SceneBaseMap scene)
            {
                return null;
            }

            bool isTeyvat = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal);
            var (p, rect) = isTeyvat
                ? BigMapRegionMatcher.TryTeyvatFullKnnPosition(scene, ra.CacheGreyMat, out usedWarm, includeRect, queries, tryWarm: false)
                : BigMapRegionMatcher.TryNonTeyvatFullKnnPosition(scene, ra.CacheGreyMat, includeRect, queries);
            var center = ConvertFullPosition(mapName, currentZoom, scene, ra, (p, rect), out verifiedRect);
            if (includeRect && verifiedRect is null)
            {
                // 无效视口不能变成几何直点的可信中心。旧日之海还有原生的锚点构型兜底。
                if (scene is not SeaOfBygoneErasMap)
                {
                    return null;
                }

                var native = scene.GetBigMapRect(ra.CacheGreyMat);
                if (!ValidateFullBigMapRect(native, mapName, scene, ra.Width, ra.Height, currentZoom, null, null)
                    || ToGenshinRect(scene, native, isTeyvat: false) is not Rect world)
                {
                    return null;
                }

                verifiedRect = world;
                return new Point2f(world.X + world.Width / 2f, world.Y + world.Height / 2f);
            }

            return center;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
        {
            return null;
        }
    }

    private Point2f? ConvertFullPosition(string mapName, double zoom, SceneBaseMap scene, ImageRegion frame,
        (Point2f Center, Rect Rect) position, out Rect? verifiedRect)
    {
        verifiedRect = null;
        if (position.Center.IsEmpty())
        {
            return null;
        }

        bool isTeyvat = mapName == nameof(MapTypes.Teyvat);
        var center = isTeyvat ? ToGenshinFrom256(scene, position.Center) : scene.ConvertImageCoordinatesToGenshinMapCoordinates(position.Center);
        if (center.HasValue && position.Rect != default
            && ValidateFullBigMapRect(position.Rect, mapName, scene, frame.Width, frame.Height, zoom,
                priorCenter: center, maxCenterDistGenshin: GetFullRectMaxCenterDistance(mapName, frame.Width, zoom)))
        {
            verifiedRect = ToGenshinRect(scene, position.Rect, isTeyvat);
        }

        return center;
    }

    private void WarmUpTeyvatFlann()
    {
        try
        {
            _ = BigMapRegionMatcher.TryWarmUpTeyvatFlannAsync(MapManager.GetMap(MapTypes.Teyvat, _mapMatchingMethod) as SceneBaseMap);
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
        {
            _detailLogger?.LogDebug(ex, "[GeminiLocate] WarmFull warm-up unavailable");
        }
    }

    // 拖动后快检、点击前终检与恢复缩放后的复核共用同一个入口，避免混用底图矩形和世界矩形。
    private Rect LocateWorldRect(ImageRegion frame, string mapName, double zoom, Point2f? prior,
        out string source, bool recovering = false, double? distanceLimit = null)
    {
        using var queries = new BigMapRegionMatcher.SiftQueryCache(frame.CacheGreyMat);
        double? maxDistance = distanceLimit ?? (prior is null
            ? null : GetFullRectMaxCenterDistance(mapName, frame.Width, zoom) * (recovering ? 1.5 : 1));
        if (TryLocateFast(mapName, frame, zoom, queries, prior, maxDistance) is { } hit)
        {
            source = hit.Source;
            return hit.WorldRect;
        }

        _ct.ThrowIfCancellationRequested();
        var scene = MapManager.GetMap(mapName, _mapMatchingMethod);
        bool isTeyvat = mapName == nameof(MapTypes.Teyvat);
        if (!recovering && prior is Point2f pc && scene is SceneBaseMap sb)
        {
            var local = isTeyvat
                ? BigMapRegionMatcher.GetBigMapRectInRange(sb, frame.CacheGreyMat, pc, 600, zoom, out _, queries, tryWarm: false)
                : BigMapRegionMatcher.TryNonTeyvatLocalRect(sb, frame.CacheGreyMat, pc, 600, zoom, queries);
            if (local != default && ToGenshinRect(sb, local, isTeyvat) is Rect world)
            {
                source = "local";
                return world;
            }
        }

        _ct.ThrowIfCancellationRequested();
        source = "full";
        var rect = !isTeyvat && scene is SceneBaseMap sbFull
            ? BigMapRegionMatcher.TryNonTeyvatFullKnnRect(sbFull, frame.CacheGreyMat, queries)
            : default;
        if (rect == default)
        {
            rect = scene.GetBigMapRect(frame.CacheGreyMat);
        }

        return ValidateFullBigMapRect(rect, mapName, scene as SceneBaseMap, frame.Width, frame.Height, zoom, prior, maxDistance)
            ? ToGenshinRect(scene, rect, isTeyvat) ?? default
            : default;
    }

    private Rect TryGetBigMapRectQuick(string mapName, Point2f? priorCenter, ref double currentZoom, out DynamicBigMapOcclusions? occlusions)
    {
        long rectStart = Stopwatch.GetTimestamp();
        occlusions = null;
        try
        {
            using var ra = _runtime.CaptureToRectArea();
            if (!TryDetectBigMapAndZoomViaAssets(ra, out double? zoom) || !TryApplyFrameZoom(ref currentZoom, zoom))
            {
                return default;
            }

            occlusions = BigMapDynamicOcclusionDetector.DetectFrame(ra.SrcMat);
            var rect = LocateWorldRect(ra, mapName, currentZoom, priorCenter, out string source);
            if (rect != default && source != "full")
            {
                _runtime.Calibration.RecordLocalLocate(Stopwatch.GetElapsedTime(rectStart).TotalMilliseconds);
            }
            _detailLogger?.LogDebug("[GeminiRect] source={Source} zoom={Zoom:0.00} ms={Ms:0} (quick)",
                source, zoom, Stopwatch.GetElapsedTime(rectStart).TotalMilliseconds);
            return rect;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
        {
            return default;
        }
    }

    private bool ValidateFullBigMapRect(
        Rect rawRect,
        string mapName,
        SceneBaseMap? scene,
        int captureWidth,
        int captureHeight,
        double zoomForCheck,
        Point2f? priorCenter,
        double? maxCenterDistGenshin)
    {
        return scene is not null && BigMapRegionMatcher.IsBigMapRectPlausible(
            rawRect,
            string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal),
            captureWidth,
            captureHeight,
            _zoomOutMax1080PRatio,
            zoomForCheck,
            _effectiveMapScaleFactor,
            scene,
            priorCenter,
            maxCenterDistGenshin ?? 0);
    }

    private double GetFullRectMaxCenterDistance(string mapName, int captureWidth, double zoom)
    {
        double expectedWorldWidth = 2000.0;
        if ((string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal)
             || string.Equals(mapName, MapTypes.MoonCanon.ToString(), StringComparison.Ordinal))
            && double.IsFinite(zoom) && zoom > 0 && _effectiveMapScaleFactor > 0)
        {
            double effectiveZoom = TeleportClickSafeZone.GetEffectiveZoom(mapName, zoom);
            expectedWorldWidth = captureWidth / _zoomOutMax1080PRatio * effectiveZoom / _effectiveMapScaleFactor;
        }

        return Math.Max(2400.0, expectedWorldWidth * 1.5);
    }

    internal static Rect RestoreAndVerifyClickRect(Rect temporary, double targetZoom, double precision,
        double? maxAllowedZoom, Func<double> readZoom, Action<double> restore,
        Func<Point2f, (double? Zoom, Rect Rect)> verify)
    {
        double zoom = readZoom();
        if (zoom is not (>= 1 and <= 6)) throw new RetryException("恢复定位前无法读取缩放档位");
        if (!MapZoomExecutor.IsZoomAtTarget(zoom, targetZoom, precision, maxAllowedZoom))
            restore(zoom);

        var prior = new Point2f(temporary.X + temporary.Width / 2f, temporary.Y + temporary.Height / 2f);
        var final = verify(prior);
        if (!MapZoomExecutor.IsZoomAtTarget(final.Zoom, targetZoom, Math.Max(precision, .15), maxAllowedZoom)
            || final.Rect.Width <= 0 || final.Rect.Height <= 0)
            throw new RetryException("复原缩放后无法确认点击档位或位置");

        return final.Rect;
    }

    private Rect GetBigMapRectInternal(
        string mapName, Point2f? priorCenter, out DynamicBigMapOcclusions? occlusions,
        out double verifiedZoom, double? maxAllowedZoom = null)
    {
        var rectSw = Stopwatch.StartNew();
        Rect rect = default;
        DynamicBigMapOcclusions? frameOcclusions = null;
        bool layerSwitchedOnce = false;
        bool zoomChangedForRecover = false;
        double savedZoomLevel = 0;
        double frameZoom = 0;
        int attempt = 0;

        NewRetry.Do(() =>
        {
            attempt++;
            if (attempt > 1) _runtime.InvalidateTiming();
            _ct.ThrowIfCancellationRequested();
            using var ra = _runtime.CaptureToRectArea();
            using var scaleBtn = ra.Find(_assets.MapScaleButtonRo);
            if (!scaleBtn.IsExist())
            {
                throw new RetryException(BigMapUiMissingMessage);
            }

            string source = "unknown";
            double effectiveZoomCheck = 6 - 5 * GetBigMapScaleFromSlider(scaleBtn);
            if (!zoomChangedForRecover && !IsClickZoomValid(effectiveZoomCheck, maxAllowedZoom))
            {
                throw new RetryException("点击前定位帧的实测缩放超过允许档位");
            }

            try
            {
                rect = LocateWorldRect(ra, mapName, effectiveZoomCheck, priorCenter, out source, zoomChangedForRecover);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
            {
                rect = default;
            }

            if (rect != default)
            {
                frameZoom = effectiveZoomCheck;
                frameOcclusions = BigMapDynamicOcclusionDetector.DetectFrame(ra.SrcMat);
                double elapsedMs = rectSw.Elapsed.TotalMilliseconds;
                if (attempt == 1 && source != "full")
                {
                    _runtime.Calibration.RecordLocalLocate(elapsedMs);
                }
                if (zoomChangedForRecover)
                {
                    _detailLogger?.LogDebug("[GeminiRect] source={Src} zoom={Z:0.00} ms={Ms:0} (recoverZoom)", source, effectiveZoomCheck, elapsedMs);
                }
                else
                {
                    _detailLogger?.LogDebug("[GeminiRect] source={Src} zoom={Z:0.00} ms={Ms:0}", source, effectiveZoomCheck, elapsedMs);
                }
            }
            else
            {
                double zoomNow = effectiveZoomCheck;
                if (!layerSwitchedOnce && IsBigMapUndergroundViaAssets(ra) is { IsUnderground: true, GroundButton: Rect button })
                {
                    ClickGroundLayerAsync(ra, button).GetAwaiter().GetResult();
                    layerSwitchedOnce = true;
                }

                double recoverZoom = zoomNow < 5.0 ? 5.5 : 4.4;
                if (!zoomChangedForRecover && Math.Abs(zoomNow - recoverZoom) > _tpConfig.PrecisionThreshold)
                {
                    savedZoomLevel = zoomNow;
                    zoomChangedForRecover = true;
                    EnsureBigMapInputReadyAsync().GetAwaiter().GetResult();
                    _zoomExecutor.AdjustBySliderAsync(zoomNow, recoverZoom, ZoomPurpose.Recovery).GetAwaiter().GetResult();
                    _runtime.Sleep(150, _ct);
                }

                throw new RetryException("识别大地图位置失败");
            }
        }, TimeSpan.FromMilliseconds(50), 5);

        if (zoomChangedForRecover)
        {
            // 临时拉远的矩形只提供图心。即使复原失败，也不能将拉远时的坐标交给点击流程。
            double targetZoom = maxAllowedZoom is double limit
                ? Math.Min(savedZoomLevel, limit)
                : GetDisplayTpPointZoomLevel(mapName);
            rect = RestoreAndVerifyClickRect(rect, targetZoom, _tpConfig.PrecisionThreshold, maxAllowedZoom,
                ReadCurrentZoomLevel,
                zoom => _zoomExecutor.AdjustZoomAsync(zoom, targetZoom, ReadCurrentZoomLevel, ZoomPurpose.Recovery,
                    maxAllowedZoom: maxAllowedZoom).GetAwaiter().GetResult(),
                prior =>
                {
                    using var finalFrame = _runtime.CaptureToRectArea();
                    double? zoom = TryGetBigMapZoomLevel(finalFrame);
                    if (zoom is not (>= 1 and <= 6) || zoom > maxAllowedZoom)
                        return (zoom, default);

                    frameZoom = zoom.Value;
                    var verified = LocateWorldRect(finalFrame, mapName, zoom.Value, prior, out _, distanceLimit: 2400);
                    frameOcclusions = BigMapDynamicOcclusionDetector.DetectFrame(finalFrame.SrcMat);
                    return (zoom, verified);
                });
        }

        if (rect == default)
        {
            throw new RetryException("多次重试后，识别当前缩放的大地图位置失败");
        }

        occlusions = frameOcclusions;
        verifiedZoom = frameZoom;
        return rect;
    }

    #endregion

    #region 辅助操作与界面检测

    private async Task DismissNonMapOverlaySafelyAsync()
    {
        using (var ra = _runtime.CaptureToRectArea())
        {
            if (!IsInBigMapUiViaAssets(ra))
            {
                return;
            }

            using var mapClose = ra.Find(RecognitionAssets.Get("QuickTeleport", "MapCloseButton", ra));
            using var whiteClose = ra.Find(_assets.MapCloseButtonWhiteRo);
            using var tpBtn = ra.Find(_assets.TeleportButtonRo);
            if (mapClose.IsExist() && !whiteClose.IsExist() && !tpBtn.IsExist())
            {
                _detailLogger?.LogDebug("[GeminiConfirm] 大地图已处于干净状态，跳过冗余 ESC 避免误关大地图");
                return;
            }
        }

        await DismissMapOverlayAsync();
    }

    private Task DismissMapOverlayAsync(Action<ImageRegion>? onDismissed = null)
    {
        _ct.ThrowIfCancellationRequested();
        _runtime.Input.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
        return _confirmExecutor.WaitForMapOverlayDismissalAsync(
            100,
            Math.Max(_delays.PopupDismissAfterEscDelayMs + 150, 400),
            checkTeleportButton: true, onDismissed: onDismissed);
    }

    private bool IsCurrentlyInBigMapUi()
    {
        using var ra = _runtime.CaptureToRectArea();
        return IsInBigMapUiViaAssets(ra);
    }

    private async Task EnsureBigMapInputReadyAsync()
    {
        _ct.ThrowIfCancellationRequested();
        if (_lastBigMapOpenedTick <= 0)
        {
            return;
        }

        long openedTick = _lastBigMapOpenedTick;
        await WaitForBigMapInputReadyCoreAsync(_delays.BigMapInputReadyDelayMs, _ct,
            () => Stopwatch.GetElapsedTime(openedTick).TotalMilliseconds, ms => _runtime.Delay(ms, _ct),
            samples =>
            {
                using var ra = _runtime.CaptureToRectArea();
                return IsInBigMapUiViaAssets(ra) && MapDragExecutor.TryCaptureCentralMapSamples(ra.SrcMat, samples);
            });

        _lastBigMapOpenedTick = 0;
    }

    internal static async Task WaitForBigMapInputReadyCoreAsync(
        int readyDelayMs, CancellationToken ct, Func<double> getElapsedMs, Func<int, Task> delay,
        Func<Vec3b[], bool> tryCaptureSamples)
    {
        const int pollMs = 10;
        int maxWaitMs = Math.Max(readyDelayMs + 150, 200);
        var cur = new Vec3b[MapDragExecutor.MapSamplePointCount];
        var prev = new Vec3b[MapDragExecutor.MapSamplePointCount];
        bool hasPrev = false;
        int hits = 0;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (getElapsedMs() >= maxWaitMs)
            {
                return;
            }

            bool captured;
            try
            {
                captured = tryCaptureSamples(cur);
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
            {
                captured = false;
            }

            hits = captured && hasPrev && MapDragExecutor.CountCloseMapSamples(cur, prev, maxChannelDiff: 3) >= 10
                ? hits + 1
                : 0;
            if (captured)
            {
                (cur, prev) = (prev, cur);
            }
            hasPrev = captured;

            ct.ThrowIfCancellationRequested();
            double elapsedMs = getElapsedMs();
            if (elapsedMs >= maxWaitMs || (elapsedMs >= readyDelayMs && hits >= 2))
            {
                return;
            }

            int nextDeadlineMs = hits >= 2 ? readyDelayMs : maxWaitMs;
            await delay((int)Math.Min(pollMs, Math.Ceiling(nextDeadlineMs - elapsedMs)));
        }
    }

    // 重新打开大地图可能回到角色所在图。跨图后的档位、中心和定位框必须一起失效。
    internal static bool CheckMapReopen(bool switchedMap, bool reopened)
    {
        if (switchedMap && reopened)
            throw new RetryException("切区后大地图已重新打开，需要重新确认地图与位置");
        return reopened;
    }

    internal static async Task<double> AdjustEdgeZoomAsync(double zoom, double precision, bool switchedMap,
        Func<string, Task<bool>> ensureOpen, Func<bool> isOpen, Func<double> readZoom,
        Func<double, double, Task<double>> adjust)
    {
        if (CheckMapReopen(switchedMap, await ensureOpen("重试边缘拉远缩放")))
            zoom = readZoom();

        const double target = 5.5;
        if (Math.Abs(zoom - target) <= precision) return zoom;
        zoom = await adjust(zoom, target);
        if (!isOpen())
        {
            CheckMapReopen(switchedMap, await ensureOpen("边缘拉远缩放后大地图丢失"));
            zoom = readZoom();
        }

        return zoom;
    }

    private async Task<bool> EnsureBigMapOpenAsync(string mapName, string stageReason)
    {
        if (IsCurrentlyInBigMapUi())
        {
            return false;
        }

        _logger.LogWarning("{Reason:l}前未检测到大地图，重新打开", stageReason);
        await OpenBigMapUiUntilAppearAsync(mapName);
        return true;
    }

    private async Task CheckInBigMapUiInternal(
        int retryCount, string? mapName, BigMapOpenDiagnostics diagnostics, Action<ImageRegion, double?>? onOpened = null)
    {
        if (!await TryToOpenBigMapUiAsync(retryCount, mapName, diagnostics, onOpened))
        {
            await new ReturnMainUiTask().Start(_ct, _runtime);
            await _runtime.Delay(_delays.ReturnMainUiPostDelayMs, _ct);
            if (!await TryToOpenBigMapUiAsync(retryCount, mapName, diagnostics, onOpened))
            {
                if (!_settings.UseFastOpenMap) diagnostics.LogOpenFailure(_logger, 0);
                throw new RetryException(_settings.UseFastOpenMap
                    ? "快速开图失败，请检查按键绑定中「打开聊天框」和「打开地图」的设置是否与原神游戏一致！"
                    : "未确认进入大地图，详见 [GeminiOpen] 按键与画面记录。");
            }
        }
    }

    // 普通开图补按后可能先收到上次按键的画面，不能只靠耗时判断地图已经稳定。
    internal static bool NeedsMultiPressConfirm(int pressCount, double elapsedSinceLastPressMs, bool fastOpen) =>
        pressCount >= 2 && (!fastOpen || elapsedSinceLastPressMs < MultiPressCleanOpenMinElapsedMs);

    private void PressOpenMap(BigMapOpenDiagnostics diagnostics)
    {
        _ct.ThrowIfCancellationRequested();
        _runtime.Input.Foreground.SimulateAction(GIActions.OpenMap);
        diagnostics.RecordPress(Stopwatch.GetTimestamp());
    }

    internal enum InitialMapState { Closed, Ready, SliderTimeout }

    internal static async Task<InitialMapState> ResolveInitialMapAsync(
        bool sliderReady, bool mapVisible, Func<Task<bool>> waitForSlider)
    {
        if (sliderReady) return InitialMapState.Ready;
        if (!mapVisible) return InitialMapState.Closed;

        // 旧开图流程可能刚看到设置按钮就返回，此时再按 M 会把已经打开的地图关闭。
        return await waitForSlider() ? InitialMapState.Ready : InitialMapState.SliderTimeout;
    }

    // 开图动画中设置按钮可能先于缩放滑块出现。
    private static bool MapSettingsVisible(ImageRegion frame)
    {
        if (!GeminiVision.HasPixels(frame)) return false;
        using var button = frame.Find(RecognitionAssets.Get("QuickTeleport", "MapSettingsButton", frame));
        return button?.IsExist() == true;
    }

    private async Task<InitialMapState> InspectInitialMapAsync(
        int renderToleranceMs, Action<ImageRegion, double?>? onOpened, BigMapOpenDiagnostics diagnostics)
    {
        bool sliderReady;
        bool mapVisible;
        using (var frame = _runtime.CaptureToRectArea())
        {
            sliderReady = TryInspectOpenedMapFrame(frame, onOpened, diagnostics);
            mapVisible = sliderReady || MapSettingsVisible(frame);
            diagnostics.InspectInitialFrame(mapVisible);
        }

        var state = await ResolveInitialMapAsync(sliderReady, mapVisible,
            () => WaitForBigMapUiOrTimeoutAsync(renderToleranceMs, onOpened, diagnostics));
        if (!sliderReady && state == InitialMapState.Ready)
        {
            _lastBigMapOpenedTick = Stopwatch.GetTimestamp();
        }

        return state;
    }

    private async Task<bool> TryToOpenBigMapUiAsync(
        int retryCount, string? mapName, BigMapOpenDiagnostics diagnostics, Action<ImageRegion, double?>? onOpened)
    {
        _ct.ThrowIfCancellationRequested();
        int swallowProbeMs = _delays.SwallowProbeMs;
        int confirmWindowMs = Math.Clamp(swallowProbeMs, 220, 320);

        int renderToleranceMs = _delays.GetBigMapRenderToleranceMs(retryCount) + GetExtraBigMapRenderMs(mapName);
        var initial = await InspectInitialMapAsync(renderToleranceMs, onOpened, diagnostics);
        if (initial == InitialMapState.SliderTimeout)
        {
            _logger.LogWarning("[GeminiOpen] 已识别地图设置按钮，等待缩放滑块超时");
            return false;
        }

        if (initial == InitialMapState.Ready && await ConfirmOpenedMapIfNeededAsync())
        {
            return true;
        }

        async Task<bool> ConfirmOpenedMapIfNeededAsync() =>
            !diagnostics.NeedsConfirm || await diagnostics.TimeConfirmationAsync(
                () => ConfirmBigMapStaysOpenAfterMultiPressAsync(
                    confirmWindowMs, renderToleranceMs, diagnostics, onOpened: onOpened));

        if (_settings.UseFastOpenMap)
        {
            const int maxFastAttempts = 20;
            for (int attempt = 0; attempt < maxFastAttempts; attempt++)
            {
                _ct.ThrowIfCancellationRequested();
                bool alreadyOpened = false;
                if (attempt > 0)
                {
                    try
                    {
                        using var ra = _runtime.CaptureToRectArea();
                        alreadyOpened = TryInspectOpenedMapFrame(ra, onOpened, diagnostics);
                    }
                    catch (Exception ex) when (!diagnostics.AcceptedFrame && ex is not OperationCanceledException and not NormalEndException)
                    {
                        _detailLogger?.LogDebug(ex, "[GeminiOpen] fastOpen=True 重试快速开图前探测大地图失败");
                    }
                }

                if ((alreadyOpened || await TryFastOpenBigMapAsync(renderToleranceMs, swallowProbeMs, onOpened, diagnostics))
                    && await ConfirmOpenedMapIfNeededAsync())
                {
                    return true;
                }
            }

            _logger.LogWarning("快速开图 {Attempts} 次未成功，尝试重新打开地图", maxFastAttempts);
            return false;
        }

        const int maxPress = 16;
        int pressCount = 0;
        int noResponse = 0;
        while (pressCount < maxPress)
        {
            PressOpenMap(diagnostics);
            pressCount++;

            var (inBigMap, leftMainUi) = await ProbeBigMapAfterPressAsync(swallowProbeMs, onOpened, diagnostics);
            if (!inBigMap && !leftMainUi)
            {
                // 连续无响应时，每次多等一个探测周期，相应减半补按次数。
                if (++noResponse >= maxPress / 2 || pressCount == maxPress)
                {
                    _logger.LogWarning("[GeminiOpen] 已请求开图 {Count} 次，最后一次仍只看到主界面", pressCount);
                    return false;
                }

                continue;
            }

            noResponse = 0;
            if (!inBigMap && !await WaitForBigMapUiOrTimeoutAsync(renderToleranceMs, onOpened, diagnostics))
            {
                using var raEnd = _runtime.CaptureToRectArea();
                if (!TryInspectOpenedMapFrame(raEnd, onOpened, diagnostics))
                {
                    if (Bv.IsInMainUi(raEnd) && !MapSettingsVisible(raEnd))
                    {
                        continue;
                    }

                    return false;
                }
            }

            if (await ConfirmOpenedMapIfNeededAsync())
            {
                return true;
            }
        }

        return false;
    }

    private async Task<bool> TryFastOpenBigMapAsync(
        int renderToleranceMs, int swallowProbeMs, Action<ImageRegion, double?>? onOpened,
        BigMapOpenDiagnostics diagnostics, long totalDeadline = long.MaxValue)
    {
        var opener = new FastBigMapOpener(_runtime, _logger, _ct);
        var result = await opener.ExecuteAsync(totalDeadline,
            frame => TryInspectOpenedMapFrame(frame, onOpened, diagnostics), diagnostics.RecordPress);
        if (result != FastBigMapOpener.Result.Triggered)
        {
            return result == FastBigMapOpener.Result.AlreadyInBigMap;
        }

        const int pollMs = 10;
        int paimonCheckDelayMs = Math.Max(BigMapOpenPaimonCheckDelayMs, swallowProbeMs);
        long renderDeadline = Math.Min(Environment.TickCount64 + renderToleranceMs, totalDeadline);
        while (Environment.TickCount64 < renderDeadline)
        {
            _ct.ThrowIfCancellationRequested();
            try
            {
                using var frame = _runtime.CaptureToRectArea();
                if (TryInspectOpenedMapFrame(frame, onOpened, diagnostics))
                {
                    return true;
                }

                if (Stopwatch.GetElapsedTime(diagnostics.LastPressTick).TotalMilliseconds >= paimonCheckDelayMs
                    && GeminiVision.HasPaimonMenuFast(frame))
                {
                    return false;
                }
            }
            catch (Exception ex) when (!diagnostics.AcceptedFrame && ex is not OperationCanceledException and not NormalEndException)
            {
                _detailLogger?.LogDebug(ex, "[GeminiOpen] fastOpen=True 快速开图后探测大地图失败");
            }

            int remainingMs = (int)Math.Clamp(renderDeadline - Environment.TickCount64, 0, pollMs);
            await PreciseDelayHelper.DelayAsync(_runtime, remainingMs, _ct);
        }

        return false;
    }

    private async Task<(bool InBigMap, bool LeftMainUi)> ProbeBigMapAfterPressAsync(
        int swallowProbeMs, Action<ImageRegion, double?>? onOpened, BigMapOpenDiagnostics diagnostics,
        long totalDeadline = long.MaxValue)
    {
        int checkDelayMs = Math.Max(BigMapOpenPaimonCheckDelayMs, swallowProbeMs);
        checkDelayMs = (int)Math.Clamp(totalDeadline - Environment.TickCount64, 0, checkDelayMs);
        await PreciseDelayHelper.DelayAsync(_runtime, checkDelayMs, _ct);
        // 迟到的首帧可能仍有派蒙。再次按 M 会把正在打开的地图关掉。
        // 只为这个分支增加观察时间，普通成功、已转场和快速开图沿用原流程。
        long until = Math.Min(totalDeadline, Environment.TickCount64 + checkDelayMs);
        bool sawMain = false;
        while (true)
        {
            _ct.ThrowIfCancellationRequested();
            if (Environment.TickCount64 >= totalDeadline) return (false, false);
            using (var frame = _runtime.CaptureToRectArea())
            {
                if (TryInspectOpenedMapFrame(frame, onOpened, diagnostics))
                {
                    if (sawMain) diagnostics.RecordLateResponse(_logger);
                    return (true, false);
                }

                bool paimon = GeminiVision.HasPaimonMenuFast(frame);
                bool settings = MapSettingsVisible(frame);
                diagnostics.ObserveProbe(paimon, settings, Environment.TickCount64);
                if (!paimon || settings)
                {
                    if (sawMain) diagnostics.RecordLateResponse(_logger);
                    return (false, true);
                }
                sawMain = true;
            }

            long remaining = until - Environment.TickCount64;
            if (remaining <= 0) return (false, false);
            await PreciseDelayHelper.DelayAsync(_runtime, (int)Math.Min(50L, remaining), _ct);
        }
    }

    private async Task<bool> ConfirmBigMapStaysOpenAfterMultiPressAsync(
        int confirmWindowMs, int renderWaitMs, BigMapOpenDiagnostics diagnostics,
        long deadlineTick = long.MaxValue, Action<ImageRegion, double?>? onOpened = null)
    {
        const int pollMs = 25;
        long? confirmDeadline = Environment.TickCount64 + confirmWindowMs;
        long recoveryDeadline = 0;
        bool waitingForSlider = false;
        while (true)
        {
            _ct.ThrowIfCancellationRequested();
            long pollDeadline = Math.Min(confirmDeadline ?? recoveryDeadline, deadlineTick);
            long remainingMs = pollDeadline - Environment.TickCount64;
            await PreciseDelayHelper.DelayAsync(_runtime, (int)Math.Clamp(remainingMs, 0, pollMs), _ct);
            _ct.ThrowIfCancellationRequested();
            if (Environment.TickCount64 >= deadlineTick)
            {
                return false;
            }

            using var ra = _runtime.CaptureToRectArea();
            double? zoom = null;
            bool inBigMap = onOpened is null ? IsInBigMapUiViaAssets(ra) : TryDetectBigMapAndZoomViaAssets(ra, out zoom);
            long now = Environment.TickCount64;
            if (now >= deadlineTick)
            {
                return false;
            }

            if (inBigMap)
            {
                if (now >= confirmDeadline)
                {
                    _lastBigMapOpenedTick = 0;
                    diagnostics.AcceptedFrame = true;
                    onOpened?.Invoke(ra, zoom);
                    return true;
                }

                // 模板重新出现后，从当前帧重新计时确认。
                confirmDeadline ??= now + confirmWindowMs;
                continue;
            }

            if (recoveryDeadline == 0)
            {
                _logger.LogDebug("确认开图时缩放滑块消失，等待画面恢复");
                recoveryDeadline = now + 400;
            }

            // 补按后滑块可能先闪一下。看到设置按钮时，只延长一次恢复窗口，避免反复续期。
            if (!waitingForSlider && !_settings.UseFastOpenMap &&
                diagnostics.WaitingForSlider(MapSettingsVisible(ra), now, renderWaitMs))
            {
                waitingForSlider = true;
                recoveryDeadline = Math.Max(recoveryDeadline, now + renderWaitMs);
            }

            if (now >= recoveryDeadline && waitingForSlider && MapSettingsVisible(ra))
            {
                throw new RetryException("大地图已打开，但等待缩放滑块超时");
            }
            if (now >= recoveryDeadline || (!waitingForSlider && Bv.IsInMainUi(ra)))
            {
                return false;
            }

            confirmDeadline = null;
        }
    }

    private bool TryInspectOpenedMapFrame(
        ImageRegion frame, Action<ImageRegion, double?>? onOpened, BigMapOpenDiagnostics? diagnostics = null)
    {
        double? zoom = null;
        bool inBigMap = onOpened is null
            ? IsInBigMapUiViaAssets(frame)
            : TryDetectBigMapAndZoomViaAssets(frame, out zoom);
        if (!inBigMap)
        {
            return false;
        }

        if (diagnostics is not null)
        {
            diagnostics.RecordHit();
            if (diagnostics.NeedsConfirm)
            {
                return true;
            }

            if (diagnostics.PressCount > 0)
            {
                _lastBigMapOpenedTick = Stopwatch.GetTimestamp();
            }

            diagnostics.AcceptedFrame = true;
        }

        onOpened?.Invoke(frame, zoom);
        return true;
    }

    private async Task<bool> WaitForBigMapUiOrTimeoutAsync(
        int timeoutMs, Action<ImageRegion, double?>? onOpened, BigMapOpenDiagnostics diagnostics)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            _ct.ThrowIfCancellationRequested();
            try
            {
                using var ra = _runtime.CaptureToRectArea();
                if (TryInspectOpenedMapFrame(ra, onOpened, diagnostics))
                {
                    return true;
                }
            }
            catch (Exception ex) when (!diagnostics.AcceptedFrame && ex is not OperationCanceledException and not NormalEndException)
            {
                _detailLogger?.LogDebug("[GeminiOpen] OpenBigMapUi 探测异常: {Msg}", ex.Message);
            }

            await PreciseDelayHelper.DelayAsync(_runtime, 10, _ct);
        }

        return false;
    }

    private async Task OpenBigMapUiUntilAppearAsync(
        string? mapName, int timeoutMs = 12_000, Action<ImageRegion, double?>? onOpened = null)
    {
        _ct.ThrowIfCancellationRequested();
        var diagnostics = new BigMapOpenDiagnostics(_settings.UseFastOpenMap);
        int renderWaitMs = _delays.RetryOpenRenderWaitMs + GetExtraBigMapRenderMs(mapName);
        var initial = await InspectInitialMapAsync(renderWaitMs, onOpened, diagnostics);
        if (initial == InitialMapState.SliderTimeout)
        {
            throw new RetryException("大地图已打开，但等待缩放滑块超时");
        }

        if (initial == InitialMapState.Ready)
        {
            diagnostics.Log(_logger, _ct);
            return;
        }

        _ct.ThrowIfCancellationRequested();
        _runtime.Input.ReleaseAll();
        await PreciseDelayHelper.DelayAsync(_runtime, 5, _ct);

        var sw = Stopwatch.StartNew();
        long totalDeadline = Environment.TickCount64 + _delays.GetRetryOpenTotalTimeoutMs(timeoutMs) + GetExtraBigMapRenderMs(mapName);
        int escRecoveryCount = 0;
        long nonMainUiSinceTick = 0;
        bool triedMapInUnknownUi = false;

        int swallowProbeMs = _delays.SwallowProbeMs;
        int confirmWindowMs = Math.Clamp(swallowProbeMs, 220, 320);
        int unknownTryMapDelayMs = _delays.UnknownUiTryMapDelayMs;
        int unknownEscDelayMs = _delays.UnknownUiEscDelayMs;
        double scale = _runtime.SystemInfo.ScaleTo1080PRatio;

        bool InspectRetryMapFrame(ImageRegion frame) => TryInspectOpenedMapFrame(frame, onOpened, diagnostics);

        // 同一次按键后，设置按钮偶尔漏识别一两帧时仍要给滑块留出渲染时间。
        bool WaitingForSlider(ImageRegion frame) => !_settings.UseFastOpenMap &&
            diagnostics.WaitingForSlider(MapSettingsVisible(frame), Environment.TickCount64, renderWaitMs);

        async Task<bool> TryConfirmBigMapOpenAsync(long confirmationDeadline)
        {
            if (diagnostics.NeedsConfirm && !await diagnostics.TimeConfirmationAsync(
                    () => ConfirmBigMapStaysOpenAfterMultiPressAsync(
                        confirmWindowMs, renderWaitMs, diagnostics, confirmationDeadline, onOpened)))
            {
                nonMainUiSinceTick = 0;
                triedMapInUnknownUi = false;
                return false;
            }

            diagnostics.Log(_logger, _ct, escRecoveryCount);
            return true;
        }

        while (Environment.TickCount64 < totalDeadline)
        {
            _ct.ThrowIfCancellationRequested();

            bool inBigMap;
            bool inMainUi;
            bool isLoading;
            bool waitingForSlider;
            using (var ra = _runtime.CaptureToRectArea())
            {
                inBigMap = InspectRetryMapFrame(ra);
                inMainUi = !inBigMap && Bv.IsInMainUi(ra);
                waitingForSlider = !inBigMap && WaitingForSlider(ra);
                isLoading = !inBigMap && !inMainUi && TeleportLoadingDetector.IsLoadingScreen(ra.SrcMat, scale);
            }

            // 地图设置已经出现时，不进入主界面补按或未知界面清障分支。
            if (waitingForSlider)
            {
                nonMainUiSinceTick = 0;
                triedMapInUnknownUi = false;
                int waitMs = (int)Math.Clamp(totalDeadline - Environment.TickCount64, 0L, 50L);
                await PreciseDelayHelper.DelayAsync(_runtime, waitMs, _ct);
                continue;
            }

            if (inBigMap)
            {
                if (await TryConfirmBigMapOpenAsync(totalDeadline))
                {
                    return;
                }

                continue;
            }

            if (inMainUi)
            {
                nonMainUiSinceTick = 0;
                triedMapInUnknownUi = false;

                if (_settings.UseFastOpenMap)
                {
                    if (await TryFastOpenBigMapAsync(renderWaitMs, swallowProbeMs, onOpened, diagnostics, totalDeadline)
                        && await TryConfirmBigMapOpenAsync(totalDeadline))
                    {
                        return;
                    }

                    continue;
                }

                PressOpenMap(diagnostics);
                var (probeBigMap, leftMainUi) = await ProbeBigMapAfterPressAsync(swallowProbeMs, onOpened, diagnostics, totalDeadline);

                if (probeBigMap)
                {
                    if (await TryConfirmBigMapOpenAsync(totalDeadline))
                    {
                        return;
                    }

                    continue;
                }

                if (leftMainUi)
                {
                    long renderDeadline = Math.Min(Environment.TickCount64 + renderWaitMs, totalDeadline);
                    while (Environment.TickCount64 < renderDeadline)
                    {
                        _ct.ThrowIfCancellationRequested();
                        bool waitBigMap;
                        bool waitMainUi;
                        using (var raW = _runtime.CaptureToRectArea())
                        {
                            waitBigMap = InspectRetryMapFrame(raW);
                            waitMainUi = !waitBigMap && !WaitingForSlider(raW) && GeminiVision.HasPaimonMenuFast(raW);
                        }

                        if (waitBigMap)
                        {
                            if (await TryConfirmBigMapOpenAsync(totalDeadline))
                            {
                                return;
                            }

                            break;
                        }

                        if (waitMainUi)
                        {
                            break;
                        }

                        await PreciseDelayHelper.DelayAsync(_runtime, 15, _ct);
                    }
                }

                continue;
            }

            if (isLoading)
            {
                nonMainUiSinceTick = 0;
                triedMapInUnknownUi = false;
                await PreciseDelayHelper.DelayAsync(_runtime, 80, _ct);
                continue;
            }

            long now = Environment.TickCount64;
            if (nonMainUiSinceTick == 0)
            {
                nonMainUiSinceTick = now;
            }

            long unknownElapsed = now - nonMainUiSinceTick;
            if (!triedMapInUnknownUi && unknownElapsed >= unknownTryMapDelayMs)
            {
                triedMapInUnknownUi = true;
                if (_settings.UseFastOpenMap)
                {
                    if (await TryFastOpenBigMapAsync(renderWaitMs, swallowProbeMs, onOpened, diagnostics, totalDeadline)
                        && await TryConfirmBigMapOpenAsync(totalDeadline))
                    {
                        return;
                    }

                    continue;
                }

                PressOpenMap(diagnostics);
                long unknownPollDeadline = Math.Min(Environment.TickCount64 + _delays.UnknownUiPollTimeoutMs, totalDeadline);
                // 从未知界面退回主界面也可能只看到上一帧派蒙，沿用同样的补按判断。
                var (opened, _) = await ProbeBigMapAfterPressAsync(swallowProbeMs, onOpened, diagnostics, unknownPollDeadline);
                if (opened)
                {
                    if (await TryConfirmBigMapOpenAsync(totalDeadline))
                    {
                        return;
                    }
                    continue;
                }

                while (Environment.TickCount64 < unknownPollDeadline)
                {
                    _ct.ThrowIfCancellationRequested();
                    bool uBigMap;
                    bool waitForMapOrMainUi;
                    using (var raU = _runtime.CaptureToRectArea())
                    {
                        uBigMap = InspectRetryMapFrame(raU);
                        waitForMapOrMainUi = !uBigMap && (WaitingForSlider(raU) || Bv.IsInMainUi(raU));
                    }

                    if (uBigMap)
                    {
                        if (await TryConfirmBigMapOpenAsync(totalDeadline))
                        {
                            return;
                        }

                        break;
                    }

                    if (waitForMapOrMainUi)
                    {
                        nonMainUiSinceTick = 0;
                        triedMapInUnknownUi = false;
                        break;
                    }

                    await PreciseDelayHelper.DelayAsync(_runtime, 20, _ct);
                }
            }
            else if (triedMapInUnknownUi && unknownElapsed >= unknownEscDelayMs)
            {
                if (escRecoveryCount % 3 == 0)
                {
                    await _welkinTask.Start(_ct, _runtime);
                }

                bool checkBigMap;
                bool skipEscape;
                using (var raCheck = _runtime.CaptureToRectArea())
                {
                    checkBigMap = InspectRetryMapFrame(raCheck);
                    // 清障期间地图可能刚刚出现，按 Esc 前再核对当前帧。
                    skipEscape = !checkBigMap && (WaitingForSlider(raCheck) || Bv.IsInMainUi(raCheck));
                }

                if (checkBigMap)
                {
                    if (await TryConfirmBigMapOpenAsync(totalDeadline))
                    {
                        return;
                    }

                    continue;
                }

                if (skipEscape)
                {
                    nonMainUiSinceTick = 0;
                    triedMapInUnknownUi = false;
                    continue;
                }

                _runtime.Input.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
                escRecoveryCount++;
                nonMainUiSinceTick = 0;
                triedMapInUnknownUi = false;
                await PreciseDelayHelper.DelayAsync(_runtime, _delays.UnknownUiPostEscDelayMs, _ct);
            }
            else
            {
                await PreciseDelayHelper.DelayAsync(_runtime, 40, _ct);
            }
        }

        _ct.ThrowIfCancellationRequested();
        bool finalBigMap;
        using (var raFinal = _runtime.CaptureToRectArea())
        {
            finalBigMap = InspectRetryMapFrame(raFinal);
        }

        // 最后一帧已命中时，仍给疑似补按撞车留出完整的稳态确认窗口。
        if (finalBigMap && await TryConfirmBigMapOpenAsync(long.MaxValue))
        {
            return;
        }

        if (_settings.UseFastOpenMap)
        {
            _detailLogger?.LogDebug(
                "[GeminiOpen] fastOpen=True 重试开图持续尝试 {Ms:0}ms（快速开图触发 {PressCount} 次，清障 {EscCount} 次）仍未进入大地图",
                sw.Elapsed.TotalMilliseconds, diagnostics.PressCount, escRecoveryCount);
            throw new RetryException("重试快速开图超时，请检查按键绑定中「打开聊天框」和「打开地图」的设置是否与原神游戏一致！");
        }

        diagnostics.LogOpenFailure(_logger, escRecoveryCount);
        throw new RetryException("重试开图超时，详见 [GeminiOpen] 按键与画面记录。");
    }

    internal sealed class BigMapOpenDiagnostics(bool fastOpen)
    {
        private readonly long _startTick = Stopwatch.GetTimestamp();
        private bool? _alreadyOpen;
        private double? _firstHitMs;
        private double? _confirmMs;
        private double? _sinceLastPressMs;
        // 与重试截止时间统一使用 TickCount64，和记录按键耗时的 Stopwatch 分开。
        private long? _settingsSeenAtMs;

        public long LastPressTick { get; private set; }
        public int PressCount { get; private set; }
        public bool AcceptedFrame { get; set; }
        private int _mainOnly, _settingsSeen, _other;
        private bool _reportedLate;

        // 只统计按下开图键后、尚未识别到滑块的探测帧。
        public void ObserveProbe(bool paimon, bool settings, long nowMs)
        {
            if (settings)
            {
                _settingsSeen++;
                _settingsSeenAtMs = nowMs;
            }
            else if (paimon) _mainOnly++;
            else _other++;
        }

        // 以最后一次看到设置按钮为准。漏识别时不续期，也不延长本轮开图的总时限。
        public bool WaitingForSlider(bool settingsVisible, long nowMs, int renderWaitMs)
        {
            if (settingsVisible) _settingsSeenAtMs = nowMs;
            return _settingsSeenAtMs is long seen && nowMs - seen < renderWaitMs;
        }

        // 一次开图只记录首次迟到的画面变化。
        public void RecordLateResponse(ILogger logger)
        {
            if (_reportedLate) return;
            _reportedLate = true;
            logger.LogDebug("[GeminiOpen] 首帧仍有派蒙，暂缓补按后界面变化，距上次按键 {Ms:0}ms",
                Stopwatch.GetElapsedTime(LastPressTick).TotalMilliseconds);
        }

        // 正式构建关闭了逐帧调试日志，失败时仍保留一条摘要。
        public void LogOpenFailure(ILogger logger, int escCount)
        {
            logger.LogWarning("[GeminiOpen] 开图未确认 pressRequests={PressRequests} mainOnlyProbes={MainOnly} " +
                "settingsProbes={Settings} otherProbes={Other} sliderSeen={SliderSeen} escCount={EscCount}",
                PressCount, _mainOnly, _settingsSeen, _other, _firstHitMs.HasValue, escCount);
        }

        // 没有近期导航先验时，小地图定位器不会截图。仍需由开图首帧确认不是用户预开的地图。
        public bool OpenedForTask => _alreadyOpen == false && PressCount > 0;
        public bool NeedsConfirm => _sinceLastPressMs is double elapsedMs &&
                                    NeedsMultiPressConfirm(PressCount, elapsedMs, fastOpen);

        public void InspectInitialFrame(bool inBigMap) => _alreadyOpen ??= inBigMap;

        public void RecordPress(long tick)
        {
            _settingsSeenAtMs = null;
            LastPressTick = tick;
            PressCount++;
        }

        public void RecordHit()
        {
            long hitTick = Stopwatch.GetTimestamp();
            _firstHitMs ??= Stopwatch.GetElapsedTime(_startTick, hitTick).TotalMilliseconds;
            _sinceLastPressMs = PressCount > 0 ? Stopwatch.GetElapsedTime(LastPressTick, hitTick).TotalMilliseconds : null;
            _confirmMs = null;
        }

        public async Task<bool> TimeConfirmationAsync(Func<Task<bool>> confirm)
        {
            long start = Stopwatch.GetTimestamp();
            try
            {
                return await confirm();
            }
            finally
            {
                _confirmMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            }
        }

        public void Log(ILogger logger, CancellationToken ct, int escCount = 0)
        {
            ct.ThrowIfCancellationRequested();
            if (TeleportProbeSession.DetailLogger(logger) is null) return;
            string message = "[GeminiOpen] total={TotalMs:0}ms pressCount={PressCount} alreadyOpen={AlreadyOpen} firstHit={FirstHitMs:0}ms multiPressConfirm={MultiPressConfirm} confirm={ConfirmMs:0}ms escCount={EscCount}";
            if (fastOpen)
            {
                message += " fastOpen=True";
            }

            double totalMs = Stopwatch.GetElapsedTime(_startTick).TotalMilliseconds;
            if (PressCount > 0)
            {
                logger.LogDebug(message + " sinceLastPress={SinceLastPressMs:0}ms",
                    totalMs, PressCount, _alreadyOpen == true, _firstHitMs, _confirmMs.HasValue, _confirmMs ?? 0,
                    escCount, _sinceLastPressMs);
            }
            else
            {
                logger.LogDebug(message, totalMs, PressCount, _alreadyOpen == true,
                    _firstHitMs, _confirmMs.HasValue, _confirmMs ?? 0, escCount);
            }
        }
    }

    private async Task WaitMapStableOrTimeoutAsync(int timeoutMs)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        var prev = new Vec3b[MapDragExecutor.MapSamplePointCount];
        var cur = new Vec3b[MapDragExecutor.MapSamplePointCount];
        bool hasPrev = false;
        int hits = 0;

        while (Environment.TickCount64 < deadline)
        {
            _ct.ThrowIfCancellationRequested();
            try
            {
                using var ra = _runtime.CaptureToRectArea();
                if (IsInBigMapUiViaAssets(ra) && MapDragExecutor.TryCaptureCentralMapSamples(ra.SrcMat, cur))
                {
                    if (hasPrev && MapDragExecutor.AreMapSamplesClose(cur, prev, maxChannelDiff: 2))
                    {
                        if (++hits >= 2)
                        {
                            return;
                        }
                    }
                    else
                    {
                        hits = 0;
                    }

                    Array.Copy(cur, prev, MapDragExecutor.MapSamplePointCount);
                    hasPrev = true;
                }
                else
                {
                    hits = 0;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
            {
                hits = 0;
            }

            await PreciseDelayHelper.DelayAsync(_runtime, 15, _ct);
        }
    }

    private async Task<GroundLayerResult?> EnsureGroundLayerAsync(bool expectedUnderground = false)
    {
        using var frame = _runtime.CaptureToRectArea();
        if (!TryDetectBigMapAndZoomViaAssets(frame, out double? zoom))
        {
            throw new RetryException(BigMapUiMissingMessage);
        }

        var layer = IsBigMapUndergroundViaAssets(frame);
        if (layer.IsGroundConfirmed)
        {
            return expectedUnderground
                ? new GroundLayerResult(zoom, BigMapDynamicOcclusionDetector.DetectFrame(frame.SrcMat))
                : null;
        }

        if (layer.GroundButton is not Rect groundAnchor)
        {
            return expectedUnderground ? new GroundLayerResult(zoom) : null;
        }

        await ClickGroundLayerAsync(frame, groundAnchor);
        // 切回地上不改变缩放滑块；清空旧遮挡交由后续按需刷新。
        return new GroundLayerResult(zoom);
    }

    // 手动打开的地图可能并非角色所在地图。未知地区照常传送，只跳过落地分组与更新。
    internal static bool? ClassifyCompletionMap(BottomRightAreaResult area, string targetMap, bool alreadyOpen)
        => !alreadyOpen && area.Kind == BottomRightAreaKind.MatchedKnownArea && !string.IsNullOrEmpty(area.MapName)
            ? !string.Equals(area.MapName, targetMap, StringComparison.Ordinal) : null;

    private static bool WillForceCrossMapSwitch(BottomRightAreaResult bottomRight, string? targetMapName)
        => !string.IsNullOrEmpty(targetMapName)
           && (bottomRight.Kind == BottomRightAreaKind.OtherNonStandardArea
               || (bottomRight.Kind == BottomRightAreaKind.MatchedKnownArea
                   && !string.Equals(bottomRight.MapName, targetMapName, StringComparison.Ordinal)));

    private async Task<(double Zoom, bool PendingGroundSwitch,
        BottomRightAreaResult BottomRightArea, DynamicBigMapOcclusions? InitialOcclusions, bool DismissedPanel)>
        ReadZoomAndDetectUndergroundAsync(
            string? mapName,
            Func<Action<ImageRegion, double?>, Task>? openMap,
            Action<Mat?>? retainUndergroundFrame = null)
    {
        double? zoom = null;
        bool pendingGroundSwitch = false;
        var bottomRight = BottomRightAreaResult.Unknown;
        DynamicBigMapOcclusions? initialOcclusions = null;
        bool inBigMap = false;
        bool justOpened = openMap is not null;
        bool hasPanel = false;

        void InspectFrame(ImageRegion frame, double? measuredZoom)
        {
            inBigMap = true;
            hasPanel = _assets.HasOpenPanel(frame);
            if (hasPanel)
            {
                return;
            }

            initialOcclusions = BigMapDynamicOcclusionDetector.DetectFrame(frame.SrcMat);
            bottomRight = BigMapBottomRightAreaReader.TryRead(frame, _cultureInfo, _logger);
            bool crossMap = WillForceCrossMapSwitch(bottomRight, mapName);
            pendingGroundSwitch = !crossMap && IsBigMapUndergroundViaAssets(frame).IsUnderground;
            retainUndergroundFrame?.Invoke(pendingGroundSwitch && measuredZoom is >= 1 and <= 6
                && bottomRight.PriorCenter is not null && bottomRight.PriorRadius > 0
                ? frame.SrcMat : null);
            zoom = measuredZoom;
        }

        if (openMap is not null)
        {
            await openMap(InspectFrame);
        }

        if (!inBigMap)
        {
            using var frame = _runtime.CaptureToRectArea();
            TryInspectOpenedMapFrame(frame, InspectFrame);
        }

        if (!inBigMap)
        {
            _logger.LogWarning("未检测到大地图，重新打开后读取缩放");
            justOpened = true;
            await OpenBigMapUiUntilAppearAsync(mapName, onOpened: InspectFrame);
            if (!inBigMap)
            {
                using var retryFrame = _runtime.CaptureToRectArea();
                if (!TryInspectOpenedMapFrame(retryFrame, InspectFrame))
                {
                    throw new RetryException("重新打开大地图后仍未处于大地图界面，中止后续操作");
                }
            }
        }

        if (!hasPanel && ShouldResampleOpenedMap(justOpened, _cultureInfo, bottomRight.Kind, layerUndetermined: false))
        {
            await EnsureBigMapInputReadyAsync();
            using var readyFrame = _runtime.CaptureToRectArea();
            TryInspectOpenedMapFrame(readyFrame, InspectFrame);
        }

        bool dismissedPanel = hasPanel;
        if (hasPanel)
        {
            _detailLogger?.LogDebug("[GeminiOpen] 大地图已有详情面板，关闭后重新读取缩放和地区");
            await DismissMapOverlayAsync(frame => InspectFrame(frame, TryGetBigMapZoomLevel(frame)));
            if (hasPanel)
            {
                throw new RetryException("大地图原有面板未关闭或地图已退出，不能继续选点");
            }
        }

        return (zoom ?? ReadCurrentZoomLevel(), pendingGroundSwitch, bottomRight, initialOcclusions, dismissedPanel);
    }

    internal static bool ShouldResampleOpenedMap(
        bool justOpened, CultureInfo? culture, BottomRightAreaKind areaKind, bool layerUndetermined)
        => justOpened && (layerUndetermined
                          || (areaKind == BottomRightAreaKind.Unknown && BigMapBottomRightAreaReader.IsSimplifiedChinese(culture)));

    private readonly record struct GroundLayerResult(
        double? Zoom = null, DynamicBigMapOcclusions? Occlusions = null);

    private async Task ClickGroundLayerAsync(ImageRegion frame, Rect button)
    {
        await FastInputHelper.FastClickCaptureAsync(
            _runtime, frame.Width, frame.Height, button.X + button.Width / 2.0, button.Y + button.Height / 2.0,
            _delays.ClickPreDownMs, _delays.ClickHoldMs, _ct);
        int delayMs = _delays.UndergroundToGroundDelayMs;
        await PreciseDelayHelper.DelayAsync(_runtime, delayMs, _ct);
        _detailLogger?.LogDebug("[GeminiLocate] 已点击切回地上图层 delay={Ms}ms", delayMs);
    }

    private double? TryGetBigMapZoomLevel(ImageRegion region)
    {
        try
        {
            double s = GetBigMapScaleViaAssets(region);
            return (-5 * s) + 6;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
        {
            return null;
        }
    }

    internal static IReadOnlyDictionary<string, double[]> GetCalibratedCountryPositions(bool alreadySwitchedMap)
    {
        // 跨图后执行器不会再走同图跳板，不能让无法执行的二次切区方案参与竞价。
        if (alreadySwitchedMap) return new Dictionary<string, double[]>();

        var positions = new Dictionary<string, double[]>(MapLazyAssets.Get().CountryPositions, StringComparer.Ordinal);
        foreach (var (country, center) in CalibratedTeyvatCountryPositions)
        {
            positions[country] = center;
        }

        return positions;
    }

    private static bool TryFindNearestTeyvatCountry(
        double x, double y, out string countryName, out Point2f center,
        string? preferredCountry = null, IReadOnlySet<string>? excludedCountries = null)
    {
        countryName = string.Empty;
        center = default;
        double minDist = double.MaxValue;

        double DistanceTo(double[] pos) => Math.Sqrt(Math.Pow(pos[0] - x, 2) + Math.Pow(pos[1] - y, 2));

        foreach (var (country, pos) in CalibratedTeyvatCountryPositions)
        {
            if (excludedCountries?.Contains(country) == true)
            {
                continue;
            }

            double d = DistanceTo(pos);
            if (d < minDist)
            {
                minDist = d;
                countryName = country;
                center = new Point2f((float)pos[0], (float)pos[1]);
            }
        }

        if (string.IsNullOrEmpty(countryName) && excludedCountries is { Count: > 0 })
        {
            return TryFindNearestTeyvatCountry(x, y, out countryName, out center);
        }

        if (preferredCountry is not null && excludedCountries?.Contains(preferredCountry) != true
            && CalibratedTeyvatCountryPositions.TryGetValue(preferredCountry, out var preferredCenter)
            && DistanceTo(preferredCenter) <= minDist * 1.25)
        {
            countryName = preferredCountry;
            center = new Point2f((float)preferredCenter[0], (float)preferredCenter[1]);
        }

        return !string.IsNullOrEmpty(countryName);
    }

    private async Task<(Point2f? Center, double ZoomAfter)> ForceJumpToTargetAreaAsync(
        double x,
        double y,
        string mapName,
        TeleportProbeSession? probe,
        double? knownZoomBefore = null,
        string? preferredCountry = null,
        ISet<string>? triedAreas = null)
    {
        if (await EnsureBigMapOpenAsync(mapName, "强制切区"))
        {
            knownZoomBefore = ReadCurrentZoomLevel();
        }

        if (string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal))
        {
            var excludedCountries = triedAreas as IReadOnlySet<string>
                ?? (triedAreas is null ? null : new HashSet<string>(triedAreas, StringComparer.Ordinal));
            if (TryFindNearestTeyvatCountry(x, y, out string targetCountry, out Point2f targetCenter, preferredCountry, excludedCountries))
            {
                var swRes = await _areaSwitchExecutor.SwitchAreaAsync(
                    targetCountry,
                    ReadCurrentZoomLevel,
                    WaitMapStableOrTimeoutAsync,
                    probe,
                    knownZoomBefore);
                _lastBigMapOpenedTick = 0;

                triedAreas?.Add(targetCountry);
                return (targetCenter, swRes.ZoomAfter);
            }

            return (null, knownZoomBefore ?? ReadCurrentZoomLevel());
        }
        else
        {
            var swRes = await _areaSwitchExecutor.SwitchAreaAsync(
                MapTypesExtensions.ParseFromName(mapName).GetDescription(),
                ReadCurrentZoomLevel,
                WaitMapStableOrTimeoutAsync,
                probe,
                knownZoomBefore,
                resetIfAlreadySelected: string.Equals(mapName, MapTypes.MoonCanon.ToString(), StringComparison.Ordinal));
            _lastBigMapOpenedTick = 0;
            Point2f? knownCenter = IndependentMapSwitchCenters.TryGetValue(mapName, out var fixedCenter)
                ? fixedCenter
                : _settings.Geometry.SwitchCenters.TryGetValue(mapName, out var learnedCenter)
                    ? learnedCenter
                    : null;
            return (knownCenter, swRes.ZoomAfter);
        }
    }

    private double ReadCurrentZoomLevel() => ReadCurrentZoomLevel(null);

    private double ReadCurrentZoomLevel(Action<DynamicBigMapOcclusions?>? updateOcclusions)
    {
        return MapZoomExecutor.ReadRequiredZoom(() =>
        {
            using var frame = _runtime.CaptureToRectArea();
            double? zoom = TryGetBigMapZoomLevel(frame);
            if (zoom.HasValue)
                updateOcclusions?.Invoke(BigMapDynamicOcclusionDetector.DetectFrame(frame.SrcMat));
            return zoom;
        }, () =>
        {
            _runtime.Calibration.NoteZoomReadRetry();
            _runtime.Sleep(60, _ct);
        });
    }

    private double GetBigMapScaleViaAssets(ImageRegion region)
    {
        using var scaleRa = region.Find(_assets.MapScaleButtonRo);
        if (scaleRa.IsEmpty())
        {
            throw new Exception("当前未处于大地图界面，不能读取缩放滑块");
        }

        return GetBigMapScaleFromSlider(scaleRa);
    }

    private bool TryDetectBigMapAndZoomViaAssets(ImageRegion region, out double? zoomLevel)
    {
        zoomLevel = null;
        if (!GeminiVision.HasPixels(region))
        {
            return false;
        }

        using var scaleRa = region.Find(_assets.MapScaleButtonRo);
        if (!scaleRa.IsExist())
        {
            return false;
        }

        try
        {
            double normalized = GetBigMapScaleFromSlider(scaleRa);
            zoomLevel = (-5 * normalized) + 6;
        }
        catch (InvalidOperationException)
        {
            // 大地图已识别，缩放读数无效时由调用方回退。
        }

        return true;
    }

    private double GetBigMapScaleFromSlider(Region scaleRa)
    {
        int start = _tpConfig.ZoomStartY;
        int end = _tpConfig.ZoomEndY;
        if (end <= start)
        {
            throw new InvalidOperationException($"缩放区间无效：start={start}, end={end}");
        }

        double cur = (scaleRa.Y + scaleRa.Height / 2.0) * _zoomOutMax1080PRatio;
        double normalized = (end - cur) / (end - start);
        if (!double.IsFinite(normalized))
        {
            throw new InvalidOperationException($"大地图缩放结果无效：current={cur}");
        }

        return Math.Clamp(normalized, 0.0, 1.0);
    }

    private bool IsInBigMapUiViaAssets(ImageRegion region)
    {
        if (!GeminiVision.HasPixels(region))
        {
            return false;
        }

        using var scaleRa = region.Find(_assets.MapScaleButtonRo);
        return scaleRa.IsExist();
    }

    internal readonly record struct MapLayerDetection(Rect? GroundButton, bool HasGroundRing, double UndergroundCyanCoverage = 0d)
    {
        public bool IsUnderground => GroundButton is not null && !HasGroundRing;
        public bool IsGroundConfirmed => GroundButton is not null && HasGroundRing;
        public bool NeedsGroundCheck => IsUnderground;
    }

    private MapLayerDetection IsBigMapUndergroundViaAssets(ImageRegion region, Rect? priorGroundButton = null)
        => DetectUndergroundLayer(region.SrcMat, _assets.MapUndergroundToGroundButtonRo,
            _assets.MapUndergroundSwitchButtonRo.RegionOfInterest, priorGroundButton);

    internal static MapLayerDetection DetectUndergroundLayer(
        Mat frame, RecognitionObject ground, Rect undergroundRoi, Rect? priorGroundButton = null)
    {
        _ = undergroundRoi;
        var bounds = new Rect(0, 0, frame.Width, frame.Height);
        Rect? groundButton = priorGroundButton;
        if (groundButton is null)
        {
            var search = ground.RegionOfInterest & bounds;
            using var converted = new Mat();
            if (frame.Type() == MatType.CV_8UC4 && search.Width > 0 && search.Height > 0)
            {
                // 只转换山峰模板的搜索区域，青环采样直接读取原帧。
                using var patch = new Mat(frame, search);
                Cv2.CvtColor(patch, converted, ColorConversionCodes.BGRA2BGR);
                groundButton = MatchLayerButton(converted, ground, new Rect(0, 0, search.Width, search.Height)) + search.Location;
            }
            else
            {
                groundButton = MatchLayerButton(frame, ground, search);
            }
        }

        if (groundButton is not Rect anchor)
        {
            return default;
        }

        // 仅依据山峰按钮顶弧+左弧是否存在青色选中环判断当前是否位于地上层级，天然兼容所有地下/空中多层且不受地图内蓝色元素干扰。
        return new MapLayerDetection(anchor, HasGroundSelectionRing(frame, anchor));
    }

    private static Rect? MatchLayerButton(Mat frame, RecognitionObject recognition, Rect search)
    {
        var template = recognition.TemplateImageMat;
        if (template is null || search.Width < template.Width || search.Height < template.Height)
        {
            return null;
        }

        using var patch = new Mat(frame, search);
        var matches = MatchTemplateHelper.MatchOnePicForOnePic(patch, template, recognition.TemplateMatchMode,
            recognition.MaskMat, recognition.Threshold, maxCount: 1);
        return matches.Count > 0 ? matches[0] + search.Location : null;
    }

    private static bool HasGroundSelectionRing(Mat frame, Rect button)
    {
        var (top, left) = MeasureGroundSelectionRing(frame, button);
        return top >= 0.15 && left >= 0.15;
    }

    internal static (double Top, double Left) MeasureGroundSelectionRing(Mat frame, Rect button)
    {
        var bounds = new Rect(0, 0, frame.Width, frame.Height);
        int topPad = (int)Math.Round(button.Height * 0.30);
        int inset = button.Width / 5;
        var top = new Rect(button.X + inset, button.Y - topPad, button.Width - 2 * inset, topPad) & bounds;
        int leftPad = button.Width / 4;
        var left = new Rect(button.X - leftPad, button.Y + button.Height / 10,
            leftPad + button.Width / 10, button.Height * 3 / 4) & bounds;
        return (MeasureBand(top), MeasureBand(left));

        double MeasureBand(Rect rect)
        {
            if (rect.Width <= 0 || rect.Height <= 0)
            {
                return 0;
            }

            using var band = new Mat(frame, rect);
            return MeasureCyanCoverage(band);
        }
    }

    private static double MeasureCyanCoverage(Mat patch)
    {
        if (!TryGetColorChannels(patch, out int channels))
        {
            return 0;
        }

        int cyan = 0;
        for (int y = 0; y < patch.Rows; y++)
        {
            for (int x = 0; x < patch.Cols; x++)
            {
                if (IsLayerCyan(patch, y, x, channels, minGreen: 75))
                {
                    cyan++;
                }
            }
        }

        return cyan / (double)(patch.Rows * patch.Cols);
    }

    private static bool TryGetColorChannels(Mat patch, out int channels)
    {
        channels = patch.Channels();
        return !patch.Empty() && patch.Depth() == MatType.CV_8U && channels is 3 or 4;
    }

    private static bool IsLayerCyan(Mat patch, int y, int x, int channels, int minGreen)
    {
        var (b, g, r) = channels == 3
            ? GetBgr(patch.At<Vec3b>(y, x))
            : GetBgr4(patch.At<Vec4b>(y, x));
        int peak = Math.Max(b, g);
        return b >= 85 && g >= minGreen && b - r >= 32 && g - r >= 23
               && (peak - r) * 5 >= peak && Math.Abs(b - g) * 2 <= peak;

        static (byte, byte, byte) GetBgr(Vec3b pixel) => (pixel.Item0, pixel.Item1, pixel.Item2);
        static (byte, byte, byte) GetBgr4(Vec4b pixel) => (pixel.Item0, pixel.Item1, pixel.Item2);
    }

    private bool IsPointInBigMapWindow(
        string mapName, Rect bigMapRect, double x, double y, string? country, ref DynamicBigMapOcclusions? latestOcclusions,
        bool captureIfMissing = true)
    {
        if (!bigMapRect.Contains(x, y))
        {
            return false;
        }

        var (clickX, clickY) = ConvertToGameRegionPosition(bigMapRect, x, y);
        return IsClickInSafeZone(clickX, clickY, country, ref latestOcclusions, captureIfMissing);
    }

    private bool IsClickInSafeZone(double clickX, double clickY, string? country,
        ref DynamicBigMapOcclusions? latestOcclusions, bool captureIfMissing)
    {
        if (!TeleportClickSafeZone.IsSafelyClickable(clickX, clickY, _zoomOutMax1080PRatio,
                TeleportClickSafeZone.DirectClickScreenEdgeMargin, TeleportClickSafeZone.DirectClickUiDangerMargin, country))
        {
            return false;
        }

        return IsClickOcclusionClear1080(NormalizeClick1080((clickX, clickY)), ref latestOcclusions, captureIfMissing);
    }

    private (double X, double Y) NormalizeClick1080((double X, double Y) click)
        => (click.X * TeleportClickSafeZone.ScreenWidth1080 / _captureRect.Width,
            click.Y * TeleportClickSafeZone.ScreenHeight1080 / _captureRect.Height);

    private bool IsClickOcclusionClear1080(
        (double X, double Y) point1080, ref DynamicBigMapOcclusions? latestOcclusions, bool captureIfMissing = true)
    {
        if (!BigMapDynamicOcclusionDetector.NeedsDynamicCheck1080(point1080.X, point1080.Y)
            || !TeleportClickSafeZone.IsStandard16By9(_captureRect.Width, _captureRect.Height))
        {
            return true;
        }

        if (captureIfMissing && latestOcclusions is null)
        {
            latestOcclusions = _dragExecutor.CaptureCurrentOcclusions(_captureRect.Width, _captureRect.Height);
        }

        return latestOcclusions is not null
            && !BigMapDynamicOcclusionDetector.IsPointOccluded1080(point1080.X, point1080.Y, latestOcclusions);
    }

    private (double ClickX, double ClickY) ConvertToGameRegionPosition(Rect bigMapRect, double x, double y)
        => ProjectWorldPoint(bigMapRect, x, y, _captureRect.Width, _captureRect.Height);

    internal static bool CheckLocalProjectionFor(string map, string source, bool alreadyOpen, bool matched) =>
        !alreadyOpen && matched && map != nameof(MapTypes.Teyvat) && source == NavLocalSource;

    internal static Point2f? GetDisputedOrigin(bool check, Rect? viewport, double x, double y, double zoom, string map) =>
        check && viewport is Rect view && view.Contains(x, y) && CompareViewport(view, x, y, zoom, map).Disputed
            ? new Point2f(view.X + view.Width / 2f, view.Y + view.Height / 2f)
            : null;

    internal readonly record struct ViewportProjection(double X, double Y, double ModelX, double ModelY)
    {
        internal double Gap => Math.Sqrt((X - ModelX) * (X - ModelX) + (Y - ModelY) * (Y - ModelY));

        // 按 1080p 归一。实测直点在约 20 px 分歧时仍可成功，连续未命中的回放下界约 39 px。
        internal bool Disputed => Gap is not (>= 0 and < 32);
    }

    internal static ViewportProjection CompareViewport(Rect view, double x, double y, double zoom, string map)
    {
        var (fitX, fitY) = ProjectWorldPoint(view, x, y, 1920, 1080);
        var (modelX, modelY) = TeleportClickSafeZone.PredictScreenPoint1080(x, y,
            view.X + view.Width / 2d, view.Y + view.Height / 2d,
            TeleportClickSafeZone.CalibratedMapScaleFactor, zoom, map);
        return new ViewportProjection(fitX, fitY, modelX, modelY);
    }

    // 世界坐标的两轴均与屏幕方向相反，直接使用拟合出的视口，避免二次映射到底图的舍入误差。
    internal static (double ClickX, double ClickY) ProjectWorldPoint(Rect world, double x, double y, int width, int height)
    {
        if (world.Width <= 0 || world.Height <= 0)
        {
            throw new MapPositionNotRecognizedException("大地图视口无效");
        }

        return ((world.Right - x) * width / world.Width, (world.Bottom - y) * height / world.Height);
    }

    private double ComputeClickMaxZoom(string mapName, double tpX, double tpY, double disBetweenTp, int retryTimes, string? pointType = null)
    {
        double displayZoom = GetMaxVisibleZoomForTpPoint(mapName, pointType);
        double neighborZoom = Math.Clamp(Math.Max(disBetweenTp / 30.0, _settings.MinZoomLevel), 1.0, displayZoom);

        try
        {
            var (hitSpecial, specialZoom) = SpecialAdjacentTpPointDecisions.IsSpecialAdjacentPoint(
                SpecialAdjacentTpPointBuiltins.List,
                tpX,
                tpY,
                tolerance: 50.0,
                defaultZoom: 1.5);
            if (hitSpecial)
            {
                neighborZoom = Math.Clamp(Math.Min(neighborZoom, specialZoom), 1.0, displayZoom);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
        {
            _detailLogger?.LogDebug(ex, "白名单判定异常");
        }

        if (string.Equals(mapName, MapTypes.SeaOfBygoneEras.ToString(), StringComparison.Ordinal))
        {
            neighborZoom = Math.Max(neighborZoom, 2.0);
        }

        if (retryTimes >= 2)
        {
            bool isTeyvatMap = string.Equals(mapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal);
            double retryClamp = (isTeyvatMap || disBetweenTp < 150.0) ? 2.0 : 3.0;
            neighborZoom = Math.Min(neighborZoom, retryClamp);
        }

        return Math.Clamp(neighborZoom, 1.0, displayZoom);
    }

    private (bool CanUseSecondarySelect, double SecondarySelectMaxZoom) ComputeSecondarySelectOption(
        string mapName,
        GiTpPosition targetTp,
        bool force,
        int retryTimes,
        double singleClickMaxZoom)
    {
        if (force || retryTimes > 0 || !TeleportConfirmExecutor.HasKnownChooseIconType(targetTp.Type))
        {
            return (false, singleClickMaxZoom);
        }

        double nearestIndistinguishableDist = 10_000d;
        if (MapLazyAssets.Get().ScenesDic.TryGetValue(mapName, out var sceneInfo))
        {
            foreach (var other in sceneInfo.Points)
            {
                if (string.Equals(other.Id, targetTp.Id, StringComparison.Ordinal)
                    || !TeleportConfirmExecutor.ArePointsIndistinguishableInOptionList(targetTp, other))
                {
                    continue;
                }

                double dist = Math.Sqrt(Math.Pow(other.X - targetTp.X, 2) + Math.Pow(other.Y - targetTp.Y, 2));
                if (dist < nearestIndistinguishableDist)
                {
                    nearestIndistinguishableDist = dist;
                }
            }
        }

        double displayZoom = GetMaxVisibleZoomForTpPoint(mapName, targetTp.Type);
        double secZoom = Math.Clamp(Math.Max(nearestIndistinguishableDist / 30.0, _settings.MinZoomLevel), 1.0, displayZoom);
        if (string.Equals(mapName, MapTypes.SeaOfBygoneEras.ToString(), StringComparison.Ordinal))
        {
            secZoom = Math.Max(secZoom, 2.0);
        }

        secZoom = Math.Clamp(secZoom, 1.0, displayZoom);
        return (secZoom > singleClickMaxZoom + _tpConfig.PrecisionThreshold, secZoom);
    }

    private static Point2f? ToGenshinFrom256(SceneBaseMap teyvat, Point2f p256)
    {
        if (p256.IsEmpty())
        {
            return null;
        }

        return teyvat.ConvertImageCoordinatesToGenshinMapCoordinates(
            new Point2f(p256.X * TeyvatMap.BigMap256ScaleTo2048, p256.Y * TeyvatMap.BigMap256ScaleTo2048));
    }

    private static Rect? ToGenshinRect(ISceneMap scene, Rect rect, bool isTeyvat)
    {
        if (isTeyvat)
        {
            const int s = TeyvatMap.BigMap256ScaleTo2048;
            rect = new Rect(rect.X * s, rect.Y * s, rect.Width * s, rect.Height * s);
        }

        var converted = scene.ConvertImageCoordinatesToGenshinMapCoordinates(rect);
        return converted is { Width: > 0, Height: > 0 } ? converted : null;
    }

    private static double Distance(Point2f a, Point2f b)
        => Math.Sqrt(Math.Pow(a.X - b.X, 2) + Math.Pow(a.Y - b.Y, 2));

    private static double GetDisplayTpPointZoomLevel(string? mapName)
        => string.Equals(mapName, MapTypes.MoonCanon.ToString(), StringComparison.Ordinal)
            ? MoonCanonDisplayTpPointZoomLevel
            : DisplayTpPointZoomLevel;

    private static double GetMaxVisibleZoomForTpPoint(string? mapName, string? pointType)
    {
        if (string.Equals(mapName, MapTypes.Enkanomiya.ToString(), StringComparison.Ordinal)
            || string.Equals(mapName, MapTypes.TheChasm.ToString(), StringComparison.Ordinal)
            || string.Equals(mapName, MapTypes.AncientSacredMountain.ToString(), StringComparison.Ordinal))
        {
            return AlwaysVisibleTpPointZoomLevel;
        }

        string canonicalType = TeleportConfirmExecutor.GetCanonicalTargetType(pointType);
        if (canonicalType is "Goddess" or "Domain" or "StygianOnslaught" or "Train")
        {
            return AlwaysVisibleTpPointZoomLevel;
        }

        return GetDisplayTpPointZoomLevel(mapName);
    }

    private int GetExtraBigMapRenderMs(string? mapName)
        => string.Equals(mapName, MapTypes.MoonCanon.ToString(), StringComparison.Ordinal)
            ? _delays.MoonCanonExtraBigMapRenderMs
            : 0;

    #endregion
}
