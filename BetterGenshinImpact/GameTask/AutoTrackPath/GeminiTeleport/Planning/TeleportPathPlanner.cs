using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using BetterGenshinImpact.Helpers.Extensions;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using Vanara.PInvoke;

namespace BetterGI.Plugin.GeminiTeleport;

internal enum RouteStrategyKind
{
    DirectClick,
    ZoomOnly,
    DirectDrag,
    ZoomAndDrag,
    SwitchAreaThenPlan,
    RecenterAndClick,
}

internal sealed record CostModelParams(
    double CostSwitchAreaMs,
    double CostZoomSliderBaseMs,
    double CostZoomWheelBaseMs,
    double CostDragFixedMs,
    double CostDragMsPer100Px,
    double CostLocalLocateMs,
    bool EnableWheelZoom,
    double WheelZoomMaxDelta,
    double WheelZoomPerNotch,
    GeminiDelayProfile DelayProfile,
    double DragEfficiencyRatio,
    double CostSecondarySelectMs = GeminiTeleportSettings.DefaultCostSecondarySelectMs,
    double ShortWheelRecoveryMs = 0, double LongWheelRecoveryMs = 0,
    double TieRatio = .04, double DragMargin = 0, GeminiGeometry? Geometry = null)
{
    // 规划与实测使用同一套延时修正。持久化权重始终对应默认档，避免更改倍率后重复计入。
    private static GeminiDelayProfile Default => GeminiDelayProfile.Default;

    // 选区按下之前有两次按下前等待、一次按住和展开等待。第二次按住与收起抽屉在就绪窗内，
    // 实际超过窗口的部分已随 RecordSwitch 计入，不能按延时倍率再加一遍。
    internal static double SwitchDelta(GeminiDelayProfile d) =>
        (d.TeyvatDragReadyAfterClickMs - Default.TeyvatDragReadyAfterClickMs)
        + (d.AreaDrawerOpenInitialDelayMs - Default.AreaDrawerOpenInitialDelayMs)
        + 2.0 * (d.ClickPreDownMs - Default.ClickPreDownMs)
        + (d.ClickHoldMs - Default.ClickHoldMs);

    // 只有快速识别列表、首轮复核成功且无需重选的路径计时，等待的是第二帧复核。
    internal static double SecondaryDelta(GeminiDelayProfile d) =>
        (d.OptionListRetryDelayMs - Default.OptionListRetryDelayMs)
        + (((double)d.OptionListClickPreDownMs + d.ClickHoldMs) - (Default.OptionListClickPreDownMs + Default.ClickHoldMs));

    // 滑块按实际要求的最短停稳时间计价。超时只决定何时放弃，不能当作每次都要等待的成本。
    // 单一权重归一到默认大幅缩放，小幅调整和不回中时分别扣除节省的等待。
    internal static double SliderDelta(GeminiDelayProfile d, double zoomDelta) =>
        4d * (d.OperationStepDelayMs - Default.OperationStepDelayMs)
        + (d.SliderPostMoveSettleMs - Default.SliderPostMoveSettleMs)
        + (d.GetSliderZoomMinSettleMs(MapZoomExecutor.IsLargeSliderChange(zoomDelta)) - Default.SliderZoomMinSettleLongMs);

    internal static double WheelDelta(GeminiDelayProfile d) =>
        ((double)d.WheelPreScrollDelayMs - Default.WheelPreScrollDelayMs) + (d.WheelSettleMs - Default.WheelSettleMs);

    internal static double WheelStepsMs(GeminiDelayProfile d, int notches) =>
        // n 格仅等待 n−1 次，保留默认间隔的常量项以兼容已经校准的基础值。
        (notches - 1d) * d.WheelNotchIntervalMs + notches + Default.WheelNotchIntervalMs;

    internal static double SkippedSliderWait(GeminiDelayProfile d, bool returnCursor) =>
        returnCursor ? 0 : (double)d.OperationStepDelayMs + d.SliderPostMoveSettleMs;

    internal static double DragFixedDelta(GeminiDelayProfile d) =>
        2.0 * (d.DragPreHoldMs - Default.DragPreHoldMs)
        + (d.DragStep0HoldMs - Default.DragStep0HoldMs)
        + (d.DragMinBrakeHoldMs - Default.DragMinBrakeHoldMs);

    // 旧版默认间隔 5 ms、距离权重 10 时每步报价 7 ms，保留这一换算单位。
    // 等待是每步明确执行一次的成本。换倍率只改变这一项，不按学到的比例打折。
    private const double DragStepUnits = 7d / 10;

    internal static double DragDistanceMs(GeminiDelayProfile d, double steps, double price)
    {
        double overhead = Math.Max(0, price * DragStepUnits - Default.DragStepIntervalMs);
        return steps * (d.DragStepIntervalMs + overhead);
    }

    internal static double NormalizeDragDistance(GeminiDelayProfile d, int steps, double movingMs)
    {
        double overhead = Math.Max(0, movingMs / steps - d.DragStepIntervalMs);
        return (Default.DragStepIntervalMs + overhead) / DragStepUnits;
    }
}

// 只用于报价，不能替代执行阶段的档位、视口、安全区和遮挡检查。
internal readonly record struct ClickLocateEstimate(
    bool DirectReady, bool AfterZoomReady, IReadOnlyDictionary<string, double[]>? CalibratedCenters)
{
    // 仅记录首次定位框的中心，用于估计已经能预见的终检回中。不能据此授权点击。
    internal Point2f? RecenterFrom { get; init; }

    internal double ExtraCost(string? switchedArea, bool afterZoom, double localCost)
    {
        bool ready = switchedArea is null
            ? (afterZoom ? AfterZoomReady : DirectReady)
            : CalibratedCenters?.ContainsKey(switchedArea) == true;
        return ready ? 0 : localCost;
    }
}

internal sealed record PlanInput(
    string CurrentMapName,
    string TargetMapName,
    Point2f CurrentCenter,
    double CurrentZoom,
    double TargetX,
    double TargetY,
    string? TargetCountry,
    double ClickMaxZoom,
    double MaxAllowedZoom,
    double MapScaleFactor,
    double PrecisionThreshold,
    bool MapZoomEnabled,
    IReadOnlyDictionary<string, double[]> CountryPositions,
    CostModelParams CostParams,
    RECT? RealCaptureRect = null,
    RECT? DragBoundsRect = null,
    bool AllowDragOutsideWindow = true,
    double SecondarySelectMaxZoom = 0,
    bool CanUseSecondarySelect = false,
    DynamicBigMapOcclusions? InitialOcclusions = null,
    Point2f? KnownPlayerWorldPos = null,
    Func<Point2f, double, int?>? EstimateViewportKeyPoints = null,
    ClickLocateEstimate ClickLocate = default);

internal sealed record PlanCandidate(
    RouteStrategyKind Strategy,
    double EstimatedMs,
    int DragSegments,
    int ZoomCount,
    string? SwitchAreaName,
    double? FirstTravelZoom,
    double FinalZoom,
    string Description,
    bool UseSecondarySelect = false);

internal sealed record PlannedRoute(
    PlanCandidate Chosen,
    IReadOnlyList<PlanCandidate> Candidates);

/// <summary>
/// 基于耗时代价模型的最短操作路径规划器，分别计入操作与识别档位相对于默认值的毫秒增量。
/// 枚举原地直点 / 仅缩放 / 保持缩放直拖 / 先缩小再拖(含单次不回放) / 切区跳板 5 类方案，
/// 在预计耗时相近时优先减少额外交互（末段无二次缩放的拖动兼得 Rect，不再重复计入额外定位代价）。
/// </summary>
internal static class TeleportPathPlanner
{
    internal const double MoveArrivalPx = 200.0;

    public static PlannedRoute PlanMapMove(PlanInput input, double targetZoom)
    {
        var candidates = new List<PlanCandidate>(3);
        double startZoom = input.CurrentZoom;
        double finalZoom = input.MapZoomEnabled && Math.Abs(startZoom - targetZoom) > input.PrecisionThreshold
            ? targetZoom : startZoom;

        void Add(double travelZoom)
        {
            bool before = travelZoom != startZoom;
            bool after = Math.Abs(travelZoom - targetZoom) > input.PrecisionThreshold && input.MapZoomEnabled;
            double finish = after ? targetZoom : travelZoom;
            var (dragMs, segments) = EstimateMoveDragPhase(input, travelZoom, finish);
            var cp = input.CostParams;
            double cost = dragMs + (before ? EstimateZoomCostMs(startZoom, travelZoom, cp, returnCursor: false) : 0)
                + (after ? EstimateZoomCostMs(travelZoom, targetZoom, cp, returnCursor: false) : 0)
                + (after || segments == 0 ? cp.CostLocalLocateMs : 0);
            candidates.Add(new PlanCandidate(
                before ? RouteStrategyKind.ZoomAndDrag : RouteStrategyKind.DirectDrag,
                cost, segments, (before ? 1 : 0) + (after ? 1 : 0), null,
                before ? travelZoom : null, finish, $"移图{segments}段(z={travelZoom:0.00}→{finish:0.00})"));
        }

        Add(startZoom);
        if (input.MapZoomEnabled && startZoom < finalZoom)
        {
            Add(finalZoom);
        }

        if (input.MapZoomEnabled && input.MaxAllowedZoom > startZoom + input.PrecisionThreshold
            && Math.Abs(input.MaxAllowedZoom - finalZoom) > input.PrecisionThreshold)
        {
            Add(input.MaxAllowedZoom);
        }

        candidates.Sort(static (a, b) => a.EstimatedMs.CompareTo(b.EstimatedMs));
        return new PlannedRoute(ChooseStable(candidates, input.CostParams.TieRatio), candidates);
    }

    internal static int EstimateRemainingDragSegments(PlanInput input, double finalZoom, bool moveToCenter)
    {
        if (moveToCenter)
        {
            return EstimateMoveDragPhase(input, input.CurrentZoom, finalZoom).Segments;
        }

        double postZoomScale = input.MapZoomEnabled && input.CurrentZoom > finalZoom + input.PrecisionThreshold
            ? Math.Max(1.0, TeleportClickSafeZone.GetEffectiveZoom(input.TargetMapName, input.CurrentZoom)
                / TeleportClickSafeZone.GetEffectiveZoom(input.TargetMapName, finalZoom))
            : 1.0;
        return EstimateDragPhaseCostMs(input, input.CurrentCenter, input.CurrentZoom,
            postZoomScale, input.CostParams, input.InitialOcclusions).Segments;
    }

    internal static double MoveTravelArrivalPx(string mapName, double travelZoom, double finalZoom)
        => MoveArrivalPx * Math.Min(1.0, TeleportClickSafeZone.GetEffectiveZoom(mapName, finalZoom)
            / TeleportClickSafeZone.GetEffectiveZoom(mapName, travelZoom));

    private static (double TotalMs, int Segments) EstimateMoveDragPhase(PlanInput input, double travelZoom, double finalZoom)
        => EstimateDragPhaseCostMs(input, input.CurrentCenter, travelZoom, 1.0, input.CostParams,
            input.InitialOcclusions, MoveTravelArrivalPx(input.TargetMapName, travelZoom, finalZoom));

    public static PlannedRoute PlanBestRoute(PlanInput input)
    {
        var candidates = new List<PlanCandidate>(16);
        var cp = input.CostParams;
        var d = cp.DelayProfile;
        double switchCost = Math.Max(50.0, cp.CostSwitchAreaMs + CostModelParams.SwitchDelta(d));

        // 跨独立地图：必须切目标独立地图
        if (!string.Equals(input.TargetMapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal)
            && !string.Equals(input.CurrentMapName, input.TargetMapName, StringComparison.Ordinal))
        {
            string areaDesc = MapTypesExtensions.ParseFromName(input.TargetMapName).GetDescription();
            var crossMap = new PlanCandidate(
                RouteStrategyKind.SwitchAreaThenPlan,
                switchCost + 500,
                DragSegments: 1,
                ZoomCount: 0,
                SwitchAreaName: areaDesc,
                FirstTravelZoom: null,
                FinalZoom: input.ClickMaxZoom,
                Description: $"跨图切换至 {areaDesc}");
            candidates.Add(crossMap);
            return new PlannedRoute(crossMap, candidates);
        }

        // 枚举同图策略 1~4（一次直点模式）
        CollectSingleMapCandidates(
            input,
            input.CurrentCenter,
            input.CurrentZoom,
            clickMaxZoom: input.ClickMaxZoom,
            clickExtraMs: 0,
            useSecondarySelect: false,
            switchPrefixArea: null,
            switchPrefixMs: 0,
            candidates);

        bool canCompeteSecondary = input.CanUseSecondarySelect
                                   && input.SecondarySelectMaxZoom > input.ClickMaxZoom + input.PrecisionThreshold;
        double secondaryExtraMs = canCompeteSecondary
            ? Math.Max(50.0, cp.CostSecondarySelectMs + CostModelParams.SecondaryDelta(d))
            : 0;

        if (canCompeteSecondary)
        {
            CollectSingleMapCandidates(
                input,
                input.CurrentCenter,
                input.CurrentZoom,
                clickMaxZoom: input.SecondarySelectMaxZoom,
                clickExtraMs: secondaryExtraMs,
                useSecondarySelect: true,
                switchPrefixArea: null,
                switchPrefixMs: 0,
                candidates);
        }

        // 策略 5（仅提瓦特）：枚举全部 8 个大区跳板，按切区后从该区中心继续的最优子方案竞价（含二次选点档位）
        if (string.Equals(input.TargetMapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal)
            && input.CountryPositions.Count > 0)
        {
            double postSwitchZoom = string.Equals(input.CurrentMapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal)
                ? input.CurrentZoom
                : AreaSwitchExecutor.IndependentToTeyvatResetZoom;

            foreach (var (countryName, pos) in input.CountryPositions)
            {
                if (pos == null || pos.Length < 2)
                {
                    continue;
                }

                var countryCenter = new Point2f((float)pos[0], (float)pos[1]);

                CollectSingleMapCandidates(
                    input,
                    countryCenter,
                    postSwitchZoom,
                    clickMaxZoom: input.ClickMaxZoom,
                    clickExtraMs: 0,
                    useSecondarySelect: false,
                    switchPrefixArea: countryName,
                    switchPrefixMs: switchCost,
                    candidates);

                if (canCompeteSecondary)
                {
                    CollectSingleMapCandidates(
                        input,
                        countryCenter,
                        postSwitchZoom,
                        clickMaxZoom: input.SecondarySelectMaxZoom,
                        clickExtraMs: secondaryExtraMs,
                        useSecondarySelect: true,
                        switchPrefixArea: countryName,
                        switchPrefixMs: switchCost,
                        candidates);
                }
            }
        }

        if (candidates.Count == 0)
        {
            var fallback = new PlanCandidate(
                RouteStrategyKind.DirectDrag,
                1000,
                DragSegments: 1,
                ZoomCount: 0,
                SwitchAreaName: null,
                FirstTravelZoom: null,
                FinalZoom: input.ClickMaxZoom,
                Description: "兜底拖动");
            candidates.Add(fallback);
            return new PlannedRoute(fallback, candidates);
        }

        candidates.Sort(static (a, b) => a.EstimatedMs.CompareTo(b.EstimatedMs));
        return new PlannedRoute(ChooseStable(candidates, input.CostParams.TieRatio), candidates);
    }

    private static void CollectSingleMapCandidates(
        PlanInput input,
        Point2f startCenter,
        double startZoom,
        double clickMaxZoom,
        double clickExtraMs,
        bool useSecondarySelect,
        string? switchPrefixArea,
        double switchPrefixMs,
        List<PlanCandidate> sink)
    {
        var cp = input.CostParams;
        var d = cp.DelayProfile;
        double locateCost = cp.CostLocalLocateMs;
        string prefixDesc = switchPrefixArea is null ? string.Empty : $"切区[{switchPrefixArea}]→";
        string secSuffix = useSecondarySelect ? "[二次选点]" : string.Empty;
        RouteStrategyKind WrapKind(RouteStrategyKind inner)
            => switchPrefixArea is null ? inner : RouteStrategyKind.SwitchAreaThenPlan;

        bool isTeyvatSameMapSwitch = switchPrefixArea is not null
            && string.Equals(input.CurrentMapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal)
            && string.Equals(input.TargetMapName, MapTypes.Teyvat.ToString(), StringComparison.Ordinal);
        double teyvatSwitchDragLockWindowMs = isTeyvatSameMapSwitch
            ? Math.Min(
                Math.Max(0, d.TeyvatDragReadyAfterClickMs - d.TeyvatDirectClickOrZoomReadyAfterClickMs),
                switchPrefixMs * 0.55)
            : 0;
        double switchBeforeDirectClickMs = switchPrefixMs - teyvatSwitchDragLockWindowMs;

        bool zoomAlreadyClickable = startZoom <= clickMaxZoom + input.PrecisionThreshold;
        var (curClickX, curClickY) = TeleportClickSafeZone.PredictScreenPoint1080(
            input.TargetX,
            input.TargetY,
            startCenter.X,
            startCenter.Y,
            input.MapScaleFactor,
            startZoom,
            input.TargetMapName);
        var currentClickOcclusions = GetClickOcclusions(curClickX, curClickY, startZoom);
        var clickZoomOcclusions = currentClickOcclusions;

        // 1. 原地直点（0 缩放、0 拖动）
        if (zoomAlreadyClickable
            && TeleportClickSafeZone.IsSafelyClickable(
                curClickX,
                curClickY,
                1.0,
                TeleportClickSafeZone.DirectClickScreenEdgeMargin,
                TeleportClickSafeZone.DirectClickUiDangerMargin,
                input.TargetCountry,
                currentClickOcclusions))
        {
            if (switchPrefixArea is null && input.ClickLocate.RecenterFrom is Point2f origin
                && input.CurrentMapName == input.TargetMapName && input.TargetMapName != nameof(MapTypes.Teyvat))
            {
                // 该档位已满足点选条件，但两种投影不一致。沿用终检的回中与定位，
                // 不用零段直拖重复报价，也不为了绕过分歧而试探其他缩放档位。
                var (correctionMs, corrections) = EstimateDragPhaseCostMs(
                    input, origin, startZoom, 1, cp, currentClickOcclusions, centerArrivalPx: 0);
                sink.Add(new PlanCandidate(
                    RouteStrategyKind.RecenterAndClick,
                    correctionMs + (corrections > 0 ? 0 : locateCost) + clickExtraMs,
                    DragSegments: corrections,
                    ZoomCount: 0,
                    SwitchAreaName: null,
                    FirstTravelZoom: null,
                    FinalZoom: startZoom,
                    Description: $"终检回中后点选(z={startZoom:0.00}){secSuffix}",
                    UseSecondarySelect: useSecondarySelect));
                return;
            }

            sink.Add(new PlanCandidate(
                WrapKind(RouteStrategyKind.DirectClick),
                switchBeforeDirectClickMs + input.ClickLocate.ExtraCost(switchPrefixArea, false, locateCost) + clickExtraMs,
                DragSegments: 0,
                ZoomCount: 0,
                SwitchAreaName: switchPrefixArea,
                FirstTravelZoom: null,
                FinalZoom: startZoom,
                Description: $"{prefixDesc}原地直点(z={startZoom:0.00}){secSuffix}",
                UseSecondarySelect: useSecondarySelect));
        }

        // 2. 仅缩放后直点（1 缩放、0 拖动）：涵盖放大显示以及缩小把近屏外点拉进安全区
        if (input.MapZoomEnabled && Math.Abs(startZoom - clickMaxZoom) > input.PrecisionThreshold)
        {
            double targetZoom = clickMaxZoom;
            var (zClickX, zClickY) = TeleportClickSafeZone.PredictScreenPoint1080(
                input.TargetX,
                input.TargetY,
                startCenter.X,
                startCenter.Y,
                input.MapScaleFactor,
                targetZoom,
                input.TargetMapName);
            clickZoomOcclusions = GetClickOcclusions(zClickX, zClickY, targetZoom);

            if (TeleportClickSafeZone.IsSafelyClickable(
                    zClickX,
                    zClickY,
                    1.0,
                    TeleportClickSafeZone.DirectClickScreenEdgeMargin,
                    TeleportClickSafeZone.DirectClickUiDangerMargin,
                    input.TargetCountry,
                    clickZoomOcclusions))
            {
                double zoomCost = EstimateZoomCostMs(startZoom, targetZoom, cp, returnCursor: false);
                sink.Add(new PlanCandidate(
                    WrapKind(RouteStrategyKind.ZoomOnly),
                    switchBeforeDirectClickMs + zoomCost + input.ClickLocate.ExtraCost(switchPrefixArea, true, locateCost) + clickExtraMs,
                    DragSegments: 0,
                    ZoomCount: 1,
                    SwitchAreaName: switchPrefixArea,
                    FirstTravelZoom: targetZoom,
                    FinalZoom: targetZoom,
                    Description: $"{prefixDesc}单缩放直点({startZoom:0.00}→{targetZoom:0.00}){secSuffix}",
                    UseSecondarySelect: useSecondarySelect));
            }
        }

        DynamicBigMapOcclusions? GetClickOcclusions(double clickX, double clickY, double zoom)
        {
            if (!BigMapDynamicOcclusionDetector.NeedsDynamicCheck1080(clickX, clickY))
            {
                return null;
            }

            if (switchPrefixArea is null)
            {
                return input.InitialOcclusions;
            }

            if (input.KnownPlayerWorldPos is Point2f player
                && BigMapDynamicOcclusionDetector.PredictOwnPlayerIndicator1080(
                    player, startCenter, input.MapScaleFactor, zoom, input.TargetMapName) is { } indicator)
            {
                return new DynamicBigMapOcclusions([indicator], HasJoinWorldBanner: false);
            }

            return null;
        }

        // 3. 保持当前缩放直接拖动 K 段（若 z0 > clickMaxZoom 则末尾补缩放到 clickMaxZoom）
        {
            double needPostZoom = !zoomAlreadyClickable && input.MapZoomEnabled ? 1 : 0;
            double effStart = TeleportClickSafeZone.GetEffectiveZoom(input.TargetMapName, startZoom);
            double effClick = TeleportClickSafeZone.GetEffectiveZoom(input.TargetMapName, clickMaxZoom);
            double postZoomScale = needPostZoom > 0 && effClick > 0 ? Math.Max(1.0, effStart / effClick) : 1.0;
            var (dragCost, segments) = EstimateDragPhaseCostMs(
                input,
                startCenter,
                startZoom,
                postZoomScale,
                cp,
                needPostZoom > 0 ? clickZoomOcclusions : currentClickOcclusions);

            double postZoomCost = needPostZoom > 0
                ? EstimateZoomCostMs(startZoom, clickMaxZoom, cp, returnCursor: false)
                : 0;
            double finalZoom = needPostZoom > 0 ? clickMaxZoom : startZoom;
            // 无后置缩放且存在拖动时，末段刹车内直接取 Rect，免除额外 FinalRectVerify
            double tailLocateCost = segments > 0 && needPostZoom == 0 ? 0 : locateCost;

            sink.Add(new PlanCandidate(
                WrapKind(RouteStrategyKind.DirectDrag),
                switchPrefixMs + dragCost + postZoomCost + tailLocateCost + clickExtraMs,
                DragSegments: segments,
                ZoomCount: (int)needPostZoom,
                SwitchAreaName: switchPrefixArea,
                FirstTravelZoom: null,
                FinalZoom: finalZoom,
                Description: $"{prefixDesc}直拖{segments}段(z={startZoom:0.00}){secSuffix}",
                UseSecondarySelect: useSecondarySelect));
        }

        // 4. 先缩小 → 拖动 → 必要时再放大
        if (input.MapZoomEnabled)
        {
            // 4a：缩放到 clickMaxZoom（单次缩放不回放，末段刹车内直接兼得 Rect）
            if (startZoom < clickMaxZoom - 0.15)
            {
                double travelZoom = clickMaxZoom;
                double preZoomCost = EstimateZoomCostMs(startZoom, travelZoom, cp, returnCursor: false);
                double overlappedZoomMs = Math.Min(preZoomCost, teyvatSwitchDragLockWindowMs);
                var (dragCost, segments) = EstimateDragPhaseCostMs(
                    input,
                    startCenter,
                    travelZoom,
                    postZoomScale: 1.0,
                    cp,
                    clickZoomOcclusions);
                double tailLocateCost = segments > 0 ? 0 : locateCost;

                sink.Add(new PlanCandidate(
                    WrapKind(RouteStrategyKind.ZoomAndDrag),
                    switchPrefixMs + preZoomCost - overlappedZoomMs + dragCost + tailLocateCost + clickExtraMs,
                    DragSegments: segments,
                    ZoomCount: 1,
                    SwitchAreaName: switchPrefixArea,
                    FirstTravelZoom: travelZoom,
                    FinalZoom: travelZoom,
                    Description: $"{prefixDesc}缩至{travelZoom:0.00}拖{segments}段(不回放){secSuffix}",
                    UseSecondarySelect: useSecondarySelect));
            }

            // 4b：极限缩放到 MaxAllowedZoom 拖动再放回 clickMaxZoom（2 次缩放）
            if (input.MaxAllowedZoom > clickMaxZoom + 0.25
                && Math.Abs(startZoom - input.MaxAllowedZoom) > input.PrecisionThreshold)
            {
                double travelZoom = input.MaxAllowedZoom;
                double preZoomCost = EstimateZoomCostMs(startZoom, travelZoom, cp, returnCursor: false);
                double overlappedZoomMs = Math.Min(preZoomCost, teyvatSwitchDragLockWindowMs);
                double effTravel = TeleportClickSafeZone.GetEffectiveZoom(input.TargetMapName, travelZoom);
                double effClick = TeleportClickSafeZone.GetEffectiveZoom(input.TargetMapName, clickMaxZoom);
                double postZoomScale = effClick > 0 ? Math.Max(1.0, effTravel / effClick) : 1.0;
                var (dragCost, segments) = EstimateDragPhaseCostMs(
                    input,
                    startCenter,
                    travelZoom,
                    postZoomScale,
                    cp,
                    clickZoomOcclusions);
                double backZoomCost = EstimateZoomCostMs(travelZoom, clickMaxZoom, cp, returnCursor: false);

                sink.Add(new PlanCandidate(
                    WrapKind(RouteStrategyKind.ZoomAndDrag),
                    switchPrefixMs + preZoomCost - overlappedZoomMs + dragCost + backZoomCost + locateCost + clickExtraMs,
                    DragSegments: segments,
                    ZoomCount: 2,
                    SwitchAreaName: switchPrefixArea,
                    FirstTravelZoom: travelZoom,
                    FinalZoom: clickMaxZoom,
                    Description: $"{prefixDesc}缩至{travelZoom:0.00}拖{segments}段→回{clickMaxZoom:0.00}{secSuffix}",
                    UseSecondarySelect: useSecondarySelect));
            }
        }
    }

    private static (double TotalMs, int Segments) EstimateDragPhaseCostMs(
        PlanInput input,
        Point2f startCenter,
        double travelZoom,
        double postZoomScale,
        CostModelParams cp,
        DynamicBigMapOcclusions? dynamicOcclusions,
        double? centerArrivalPx = null)
    {
        double effectiveZoom = TeleportClickSafeZone.GetEffectiveZoom(input.TargetMapName, travelZoom);
        double rawDx = input.MapScaleFactor * (input.TargetX - startCenter.X) / effectiveZoom;
        double rawDy = input.MapScaleFactor * (input.TargetY - startCenter.Y) / effectiveZoom;
        double rawDist = Math.Sqrt(rawDx * rawDx + rawDy * rawDy);
        if (centerArrivalPx is double arrival ? rawDist < arrival : rawDist <= 5.0)
        {
            return (0, 0);
        }

        double safeOffset = centerArrivalPx is double centerRadius
            ? Math.Min(centerRadius, Math.Max(0, rawDist - 5.01))
            : TeleportClickSafeZone.ComputeDragTargetOffset(
                rawDx, rawDy, safeMarginPx: 90.0 + cp.DragMargin, country: input.TargetCountry,
                postZoomScale: postZoomScale, dynamicOcclusions: dynamicOcclusions);

        int? landingKeyPoints = null;
        if (input.EstimateViewportKeyPoints is { } estimate)
        {
            (safeOffset, landingKeyPoints) = SelectDragLandingOffset(
                startCenter, input.TargetX, input.TargetY, travelZoom, rawDist, safeOffset, estimate);
        }

        double needDist = Math.Max(0, rawDist - safeOffset);
        if (needDist <= 5.0)
        {
            return (0, 0);
        }

        double scale = needDist / rawDist;
        var (slope, deadzone) = MapDragExecutor.GetDragPhysics(input.TargetMapName, travelZoom, cp.Geometry);
        var (segments, avgSegPx) = DragRunwayPlanner.EstimateDragSegments(
            rawDx * scale,
            rawDy * scale,
            input.TargetCountry,
            slope,
            deadzone,
            input.RealCaptureRect,
            input.DragBoundsRect,
            input.AllowDragOutsideWindow);

        if (segments <= 0)
        {
            return (0, 0);
        }

        var d = cp.DelayProfile;
        double dragFixedMs = Math.Max(40.0, cp.CostDragFixedMs + CostModelParams.DragFixedDelta(d));
        double effectiveSteps = Math.Clamp(
            avgSegPx / MapDragExecutor.MoveStepDivisorPx,
            3.0,
            MapDragExecutor.MaxMoveSteps);
        double perSegMs = dragFixedMs + CostModelParams.DragDistanceMs(d, effectiveSteps, cp.CostDragMsPer100Px);
        // 拖动固定项已包含定位超出刹车的时间，段间只保留一次换手开销。
        double multiSegmentPenaltyMs = segments > 1 ? (segments - 1) * 35.0 : 0;
        double lowFeaturePenaltyMs = landingKeyPoints switch
        {
            < BigMapRegionMatcher.CriticalLowTeyvatViewportKeyPoints => 1200.0,
            < BigMapRegionMatcher.MinReliableTeyvatViewportKeyPoints => 600.0,
            _ => 0.0,
        };
        return (segments * perSegMs + multiSegmentPenaltyMs + lowFeaturePenaltyMs, segments);
    }

    internal static (double Offset, int? LandingKeyPoints) SelectDragLandingOffset(
        Point2f startCenter, double targetX, double targetY, double zoom, double rawDist, double safeOffset,
        Func<Point2f, double, int?> estimate)
    {
        int? CountAtOffset(double offset)
        {
            double stopRatio = offset / rawDist;
            var landing = new Point2f(
                (float)(targetX - (targetX - startCenter.X) * stopRatio),
                (float)(targetY - (targetY - startCenter.Y) * stopRatio));
            return estimate(landing, zoom);
        }

        int? landingKeyPoints = CountAtOffset(safeOffset);
        if (safeOffset > 0 && landingKeyPoints is < BigMapRegionMatcher.MinReliableTeyvatViewportKeyPoints)
        {
            for (int divisor = 2; divisor <= 4; divisor *= 2)
            {
                double offset = safeOffset / divisor;
                int? count = CountAtOffset(offset);
                if (count is >= BigMapRegionMatcher.MinReliableTeyvatViewportKeyPoints)
                {
                    return (offset, count);
                }
            }

            return (0, CountAtOffset(0));
        }

        return (safeOffset, landingKeyPoints);
    }

    // 仅在最快方案附近比较，避免两两比较造成容差逐项累积。
    internal static PlanCandidate ChooseStable(IReadOnlyList<PlanCandidate> sorted, double tieRatio)
    {
        static int Steps(PlanCandidate p) => p.DragSegments + p.ZoomCount +
            (p.UseSecondarySelect ? 1 : 0) + (p.SwitchAreaName is null ? 0 : 1);
        var best = sorted[0];
        double limit = best.EstimatedMs + Math.Min(50, best.EstimatedMs * tieRatio);
        foreach (var next in sorted)
        {
            if (next.EstimatedMs > limit) break;
            if (Steps(next) < Steps(best)) best = next;
        }
        return best;
    }

    internal static (bool Wheel, double Cost, int Notches) ChooseZoom(double delta, CostModelParams cp, bool returnCursor = true)
    {
        var d = cp.DelayProfile;
        double slider = Math.Max(30, cp.CostZoomSliderBaseMs + CostModelParams.SliderDelta(d, delta)
            - CostModelParams.SkippedSliderWait(d, returnCursor));
        int notches = Math.Max(1, (int)Math.Round(delta / Math.Max(.02, cp.WheelZoomPerNotch)));
        if (!cp.EnableWheelZoom || delta > cp.WheelZoomMaxDelta || notches > MapZoomExecutor.MaxWheelNotchesSingleShot)
            return (false, slider, 0);

        double wheel = Math.Max(20, cp.CostZoomWheelBaseMs + CostModelParams.WheelDelta(d))
            + CostModelParams.WheelStepsMs(d, notches);
        double margin = Math.Max(10, slider * cp.TieRatio);
        // 即使无惩罚也不会使用滚轮，不属于可以消退旧惩罚的机会。
        if (wheel + margin >= slider) return (false, slider, 0);
        wheel += notches <= 4 ? cp.ShortWheelRecoveryMs : cp.LongWheelRecoveryMs;
        return wheel + margin < slider ? (true, wheel, notches) : (false, slider, notches);
    }

    public static double EstimateZoomCostMs(double fromZoom, double toZoom, CostModelParams cp, bool returnCursor = true)
    {
        double delta = Math.Abs(toZoom - fromZoom);
        return delta <= .05 ? 0 : ChooseZoom(delta, cp, returnCursor).Cost;
    }
}
