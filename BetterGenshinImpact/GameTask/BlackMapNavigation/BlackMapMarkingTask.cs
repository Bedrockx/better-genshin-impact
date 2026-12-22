using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.GameTask.AutoPathing.Handler;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.Common.BgiVision;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Vanara.PInvoke;
using static BetterGenshinImpact.GameTask.Common.TaskControl;

namespace BetterGenshinImpact.GameTask.BlackMapNavigation;

internal sealed class BlackMapMarkingTask(BlackMapRoute route, string fileName, bool deleteStars, bool drawResults) : ISoloTask<bool>
{
    public string Name => "黑图追踪";

    Task ISoloTask.Start(CancellationToken ct) => Start(ct);

    internal static MapTarget? FindRouteTarget(IEnumerable<MapTarget> targets, Point projected, double scale, bool statue)
    {
        if (!statue) return BlackMapRoute.FindStar(targets, projected, scale);
        return targets.Where(t => t.Kind == MapTargetDetector.Statue &&
                                  projected.DistanceTo(new Point(t.X, t.Y)) <= 20 * scale)
            .MinBy(t => projected.DistanceTo(new Point(t.X, t.Y)));
    }

    // 扫描整个可见地图，优先选择远离界面控件、匹配度高的六角星进入批量管理。
    internal static MapTarget? FindCleanupEntry(IEnumerable<MapTarget> targets, int width, int height) =>
        targets.Where(t => t.Kind == MapTargetDetector.Star)
            .OrderByDescending(t => BlackMapRoute.CanClick(new Point(t.X, t.Y), width, height))
            .ThenByDescending(t => t.Score)
            .FirstOrDefault();

    public async Task<bool> Start(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        WaypointForTrack?[] actions;
        using var navigation = new BlackMapNavigationTask(drawResults);
        using var panel = new MapMarkerPanel();
        var recognition = new BlackMapNavigationConfig { MapRipples = drawResults };
        using var detector = new MapTargetDetector(recognition);
        var locator = LandmarkLocator.ForMap(route.MapName);
        var tp = new TpTask(ct);
        var clock = Stopwatch.StartNew();
        var phase = "校验路线动作";
        int width = 0, height = 0;
        double scale = 1;
        bool? endsAtStatue = null;

        try
        {
            Logger.LogInformation("开始黑图追踪 {File}，地图 {Map}，共 {Count} 个中间点", fileName, route.MapName, route.IntermediatePoints.Length);
            // 传送和清理标记前，先校验本次路线的全部动作。
            actions = route.Legs.Select((leg, i) => leg.PrepareAction(i + 2)).ToArray();
            phase = "起点传送";
            await tp.Tp(route.Start.X, route.Start.Y, route.MapName);
            await Delay(450, ct);
            await tp.OpenBigMapUi(mapName: route.MapName);
            await Delay(600, ct);

            phase = "拟合地标坐标网";
            using (var frame = CaptureToRectArea())
            {
                width = frame.Width;
                height = frame.Height;
                scale = Math.Min(width / 1920d, 1);
            }

            var view = await SelectMarkingView();

            // 仅在第一枚新标记之前检查一次，避免清掉本轮刚创建的标记。
            phase = "标点前清理";
            var entry = view.Pixels.Length == 0 ? null : FindCleanupEntry(view.Targets, width, height);
            if (entry != null)
            {
                await ClearStars(entry);
                // 清除旧星后可能露出此前被遮挡的地标，再检查一次。
                view = ReadView(out var conflict) ?? (conflict != null
                    ? await SelectMarkingView()
                    : throw new InvalidOperationException("清理后地图坐标网不可靠，停止标点。"));
                if (view.Targets.Any(t => t.Kind == MapTargetDetector.Star))
                    throw new InvalidOperationException("重新定位时仍检测到六角星，停止标点，不重复清理。");
            }
            else
            {
                Logger.LogDebug("本次无需标点前清理");
            }

            // 旧星可能遮挡神像。清理后锁定终点类型，后续帧漏识别时不能改变标点数量或追踪对象。
            endsAtStatue = view.EndStatue.HasValue;
            var markerCount = view.Pixels.Length;
            Logger.LogInformation("终点追踪{Kind}，需放置 {Count} 个六角星", endsAtStatue.Value ? "七天神像" : "六角星", markerCount);
            for (int i = 0; i < markerCount; i++)
            {
                phase = $"标记路线第 {i + 2} 点";
                var pixel = view.Pixels[i];
                var existing = BlackMapRoute.FindStar(view.Targets, pixel, scale);
                if (existing != null)
                    throw new InvalidOperationException("标点过程中目标位置出现其他六角星，停止标点，保留已创建的标记。");

                var click = BlackMapRoute.MarkerClick(pixel, scale);
                Logger.LogDebug("{Phase}，投影 {Pixel}，补偿后点击 {Click}", phase, pixel, click);
                using (var frame = CaptureMap())
                {
                    navigation.DrawRouteMap(frame, view.Targets, view.Zoom, view.Pixels, view.EndStatue, pixel);
                    Click(frame, click);
                }
                await RunPanels(cleanup: false);
                await Delay(300, ct);

                // 创建后重读滑块和地标，防止界面切换改变地图位置后沿用原来的投影。
                view = ReadView(out var overlap) ?? throw new InvalidOperationException(overlap == null
                    ? "创建后地图坐标网不可靠，停止标点。"
                    : $"{overlap}可能遮挡，停止标点。");
                if (BlackMapRoute.FindStar(view.Targets, view.Pixels[i], scale) == null)
                    throw new InvalidOperationException("未在目标位置识别到新增六角星，停止标点。");
            }

            phase = "全部标记校验";
            var stars = view.Pixels.Select(p => BlackMapRoute.FindStar(view.Targets, p, scale)).OfType<MapTarget>().ToArray();
            if (stars.Distinct().Count() != markerCount)
                throw new InvalidOperationException("无法逐一对应全部六角星，跳过清理。");

            Logger.LogInformation("已完成 {Count} 个黑图标记", markerCount);
            var reachedEnd = await TrackRoute();
            if (deleteStars && markerCount > 0)
            {
                phase = "结束时清理";
                await tp.OpenBigMapUi(mapName: route.MapName);
                await Delay(550, ct);
                MapTarget? cleanupEntry;
                using (var frame = CaptureMap())
                {
                    var now = detector.Detect(frame.CacheGreyMat, true, default, clock.ElapsedMilliseconds);
                    cleanupEntry = FindCleanupEntry(now, width, height);
                }
                await ClearStars(cleanupEntry);
            }

            // 无追踪选项或执行了清理时，交回脚本前仍可能在地图上。
            phase = "返回主界面";
            await ReturnToMainUi();
            Logger.LogInformation("黑图追踪结束 {File}，{Result}", fileName, reachedEnd ? "已到达终点" : "神像不可追踪");
            return reachedEnd;
        }
        catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
        {
            Logger.LogDebug(ex, "黑图追踪 {File} 在 {Phase} 失败", fileName, phase);
            // 保留带阶段的错误消息，避免脚本引擎仅返回最内层异常。
            throw new InvalidOperationException($"黑图追踪「{fileName}」在「{phase}」失败，{ex.Message}");
        }

        async Task ReturnToMainUi()
        {
            bool closed = false;
            for (int attempt = 0; attempt < 20; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                using var frame = CaptureToRectArea();
                if (Bv.IsInMainUi(frame)) return;
                if (!closed && Bv.IsInBigMapUi(frame) && panel.Read(frame.CacheGreyMat).State == PinState.Map)
                {
                    if (!SystemControl.IsGenshinImpactActive()) throw new InvalidOperationException("游戏失去焦点，停止关图。");
                    InputHub.Foreground.Keyboard.KeyPress(User32.VK.VK_ESCAPE);
                    closed = true;
                    await Delay(550, ct);
                }
                else await Delay(150, ct);
            }
            throw new InvalidOperationException("未能确认返回主界面。");
        }

        async Task<bool> TrackRoute()
        {
            for (int i = 0; i < route.Legs.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                var leg = route.Legs[i];
                var statue = endsAtStatue == true && i == route.Legs.Length - 1;
                var kind = statue ? MapTargetDetector.Statue : MapTargetDetector.Star;
                phase = statue ? "追踪终点七天神像" : $"追踪路线第 {i + 2} 点";
                Logger.LogInformation("{Phase}", phase);
                if (i > 0)
                {
                    await tp.OpenBigMapUi(mapName: route.MapName);
                    await Delay(600, ct);
                }

                // 到点后人物位置改变，重新拟合当前画面，绝不沿用上一张地图的点击坐标。
                MapView? map = null;
                MapTarget? icon = null;
                for (int attempt = 0; attempt < 3 && icon == null; attempt++)
                {
                    if (attempt > 0) await Delay(260, ct);
                    map = ReadView(out _, placing: false);
                    if (map == null) continue;
                    var projected = statue ? map.EndStatue!.Value : map.Pixels[i];
                    icon = FindRouteTarget(map.Targets, projected, scale, statue);
                }
                if (map == null || icon == null || !BlackMapRoute.CanClick(new Point(icon.X, icon.Y), width, height))
                    throw new InvalidOperationException(statue
                        ? $"未能在地图「{route.MapName}」的终点坐标附近确认可点击的七天神像，停止追踪。"
                        : $"未能可靠定位下一处{kind}，停止追踪。");

                var at = new Point(icon.X, icon.Y);
                Logger.LogDebug("黑图第 {Index} 点 {Kind}，位置 {At}，{Type}/{Mode}，到达距离 < {Limit}",
                    i + 2, kind, at, leg.Type, leg.MoveMode, leg.ArrivalDistance);
                using (var frame = CaptureMap())
                {
                    navigation.DrawRouteMap(frame, map.Targets, map.Zoom, map.Pixels, map.EndStatue, at);
                    Click(frame, at);
                }
                var selection = new RouteTrackingPanel(statue);
                bool tracked = await selection.SelectAsync(panel, width, height, ct);
                navigation.ClearRouteDrawing();
                if (!tracked)
                {
                    Logger.LogInformation("终点七天神像无追踪选项，已关闭详情，角色原地停止，不执行传送");
                    return false;
                }

                phase = $"前往路线第 {i + 2} 点";
                var result = await navigation.RunAsync(ct, kind, leg);
                ct.ThrowIfCancellationRequested();
                if (!result.Arrived)
                    throw new InvalidOperationException(result.Distance is double distance
                        ? $"{result.State}，最后距离 {distance:F1} px。" : result.State);

                // 飞行也先在空中完成微调。导航松键并确认到达后，才执行当前点显式配置的动作。
                if (actions[i] is { } waypoint)
                {
                    phase = $"路线第 {i + 2} 点执行 {waypoint.Action}";
                    Logger.LogInformation("{Phase}", phase);
                    var handler = waypoint.Action == ActionEnum.StopFlying.Code
                        ? ActionFactory.GetBeforeHandler(waypoint.Action)
                        : ActionFactory.GetAfterHandler(waypoint.Action!);
                    await handler.RunAsync(ct, waypoint);
                    ct.ThrowIfCancellationRequested();
                    if (waypoint.Action == ActionEnum.CombatScript.Code) await Delay(1000, ct);
                }
                await Delay(350, ct);
            }
            return true;
        }

        async Task ClearStars(MapTarget? star)
        {
            Logger.LogWarning("{Phase}，将批量删除当前场景全部六角星", phase);
            // 仅一个节点时可能被角色箭头完全遮挡，从空白处打开标记管理，不提交新标记。
            using (var frame = CaptureMap())
                Click(frame, star == null ? new Point(width / 2 + (int)(160 * scale), height / 2) : new Point(star.X, star.Y));
            await RunPanels(cleanup: true, fromBlank: star == null);
            using var after = CaptureMap();
            var remaining = detector.Detect(after.CacheGreyMat, true, default, clock.ElapsedMilliseconds)
                .Count(t => t.Kind == MapTargetDetector.Star);
            if (remaining != 0) throw new InvalidOperationException($"清理后当前画面仍检测到 {remaining} 个六角星。");
            Logger.LogInformation("清理后当前画面未检测到六角星");
        }

        ImageRegion CaptureMap()
        {
            ct.ThrowIfCancellationRequested();
            var frame = CaptureToRectArea();
            if (frame.Width == width && frame.Height == height && Bv.IsInBigMapUi(frame) && panel.Read(frame.CacheGreyMat).State == PinState.Map)
                return frame;
            frame.Dispose();
            throw new InvalidOperationException("大地图未就绪、面板未关闭或游戏分辨率发生变化。");
        }

        async Task<MapView> SelectMarkingView()
        {
            // 缩放值越小地图越大。发现遮挡后只尝试放大，每档重新读取滑块和地标。
            string? conflict = null;
            foreach (var level in new[] { 2.0, 2.5, 3.0, 3.5, 4.0, 1.85, 1.65, 1.45, 1.25, 1.1, 1.0 })
            {
                if (level > TpTask.GetDisplayTpPointZoomLevel(route.MapName)) continue;
                if (conflict != null && level > 2) continue;
                if (conflict == null && level < 2) break;
                using var frame = CaptureMap();
                await tp.AdjustMapZoomLevel(tp.GetBigMapZoomLevel(frame), level);
                await Delay(550, ct);
                var candidate = ReadView(out var overlap);
                if (candidate != null) return candidate;
                if (overlap != null) conflict = overlap;
            }
            throw new InvalidOperationException(conflict != null
                ? $"{conflict}可能遮挡，放大后未找到兼顾间距、定位和路线范围的视图，未标点。"
                : "没有找到比例一致、地标可靠且能容纳整条路线的视图，未标点。");
        }

        MapView? ReadView(out string? overlap, bool placing = true)
        {
            using var frame = CaptureMap();
            var zoom = tp.GetBigMapZoomLevel(frame);
            var factor = TaskContext.Instance().Config.TpConfig.MapScaleFactor;
            var slider = factor * scale / zoom;
            var targets = detector.Detect(frame.CacheGreyMat, true, default, clock.ElapsedMilliseconds);
            var grid = locator.EstimateGrid(targets, width, zoom, factor, out var network);
            var difference = Math.Abs((network ?? 0) / slider - 1);
            var map = grid == null ? null : MapView.Project(route, grid, targets, zoom, scale, endsAtStatue);
            overlap = placing && grid != null && map != null
                ? BlackMapRoute.FindMarkerOverlap(map.Pixels, grid.Project(route.Start), map.EndStatue, targets, scale)
                : null;
            var fits = grid != null && map != null && overlap == null && (!placing ||
                map.Pixels.Select(p => BlackMapRoute.MarkerClick(p, scale)).Append(grid.Project(route.Start)).Append(grid.Project(route.End)).All(p => BlackMapRoute.CanClick(p, width, height)));
            Logger.LogDebug("缩放 {Zoom:F2}，滑块比例 {Slider:F4}，地标比例 {Network}，内点 {Count}，拟合误差 {Rms}，{Status}",
                zoom, slider, network.HasValue ? $"{network:F4}（偏差 {difference:P2}）" : "未知",
                grid?.LandmarkIds.Length ?? 0, grid == null ? "未知" : $"{grid.ErrorPx:F2} px",
                fits ? "采纳" : grid == null ? "坐标网不可靠" : overlap != null ? $"{overlap}可能遮挡" : "路线越界");
            if (!fits || map == null) return null;
            navigation.DrawRouteMap(frame, targets, zoom, map.Pixels, map.EndStatue, null);
            return map;
        }

        void Click(ImageRegion frame, Point pixel)
        {
            ct.ThrowIfCancellationRequested();
            if (frame.Width != width || frame.Height != height || pixel == default || !SystemControl.IsGenshinImpactActive())
                throw new InvalidOperationException("游戏窗口变化或失去焦点，停止点击。");
            frame.ClickTo(pixel.X, pixel.Y);
        }

        async Task RunPanels(bool cleanup, bool fromBlank = false)
        {
            var flow = new PinFlow(cleanup);
            var deadline = clock.ElapsedMilliseconds + 3500;
            PinState? last = null;
            await Delay(400, ct);
            while (!flow.Finished)
            {
                ct.ThrowIfCancellationRequested();
                using var frame = CaptureToRectArea();
                var screen = panel.Read(frame.CacheGreyMat, flow.Expected);
                if (fromBlank && flow.Expected == PinState.ExistingStar && screen.ManageAt != default &&
                    screen.State is PinState.Create or PinState.CreateStar)
                    screen = new PinScreen(PinState.ExistingStar, screen.ManageAt);
                if (screen.State == PinState.Map && !Bv.IsInBigMapUi(frame))
                    screen = new PinScreen(PinState.Other, default);
                if (screen.State != last)
                {
                    Logger.LogDebug("{Phase}，等待 {Expected}，当前面板 {Observed}", phase, flow.Expected, screen.State);
                    last = screen.State;
                }
                if (clock.ElapsedMilliseconds >= deadline)
                    throw new InvalidOperationException($"等待标记面板 {flow.Expected} 超时，最后识别为 {last}。");
                if (flow.Advance(screen, clock.ElapsedMilliseconds))
                {
                    Logger.LogDebug("{Phase}，点击 {State} {Button}", phase, screen.State, screen.Button);
                    Click(frame, screen.Button);
                    bool deleting = screen.State == PinState.ConfirmDelete;
                    deadline = clock.ElapsedMilliseconds + (deleting ? 8000 : 3500);
                    await Delay(deleting ? 130 : 400, ct);
                }
                else if (!flow.Finished)
                {
                    await Delay(130, ct);
                }
            }
        }
    }

    internal sealed record MapView(Point[] Pixels, List<MapTarget> Targets, Point? EndStatue, double Zoom)
    {
        // Pixels 与需要放置六角星的节点一一对应。神像没有星标，单独保留其投影。
        internal static MapView Project(BlackMapRoute route, LandmarkGrid grid, List<MapTarget> targets,
            double zoom, double scale, bool? endsAtStatue)
        {
            var end = grid.Project(route.End);
            bool statue = endsAtStatue ?? (FindRouteTarget(targets, end, scale, statue: true) != null);
            var pixels = route.IntermediatePoints.Select(grid.Project).ToArray();
            if (!statue) pixels = [.. pixels, end];
            return new MapView(pixels, targets, statue ? end : null, zoom);
        }
    }
}
