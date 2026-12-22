using BetterGenshinImpact.GameTask.AutoPathing;
using BetterGenshinImpact.GameTask.AutoPathing.Model;
using BetterGenshinImpact.GameTask.AutoPathing.Model.Enum;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace BetterGenshinImpact.GameTask.BlackMapNavigation;

// 移动模式和到点动作属于本段的终点，含最后一个神像，起始传送点不参与。
internal sealed record BlackMapLeg(Point2d Position, string Type, string MoveMode, string? Action,
    [property: Newtonsoft.Json.JsonIgnore] string? ActionParams, double WorldLength = 0, MapTypes Map = MapTypes.Teyvat)
{
    public double ArrivalDistance => Type == WaypointType.Target.Code ? 2 : 8;

    public WaypointForTrack? PrepareAction(int index, string? matchingMethod = null)
    {
        if (Action != ActionEnum.CombatScript.Code &&
            !(MoveMode == MoveModeEnum.Fly.Code && Action == ActionEnum.StopFlying.Code)) return null;
        if (Action == ActionEnum.CombatScript.Code && string.IsNullOrWhiteSpace(ActionParams))
            throw new InvalidDataException($"路线第 {index} 点缺少 combat_script 的 action_params。");

        // 复用地图追踪对 action_params 的解析，构造时只做坐标换算，不获取人物位置。
        var waypoint = new WaypointForTrack(new Waypoint
        {
            Type = Type, MoveMode = MoveMode, X = Position.X, Y = Position.Y,
            Action = Action, ActionParams = ActionParams
        }, Map.ToString(), matchingMethod);
        if (waypoint.CombatScript?.CombatCommands.Count == 0)
            throw new InvalidDataException($"路线第 {index} 点没有可执行的战斗指令。");
        return waypoint;
    }
}

internal sealed record BlackMapRoute(Point2d Start, BlackMapLeg[] Legs)
{
    public Point2d End => Legs[^1].Position;
    public Point2d[] IntermediatePoints { get; } = Legs.SkipLast(1).Select(p => p.Position).ToArray();
    public string MapName => Legs[0].Map.ToString();

    // 仅读取需要的字段，避免构造依赖运行配置的 PathingTaskInfo。
    private sealed record RouteData(RouteInfo? Info, RoutePoint[]? Positions);
    private sealed record RouteInfo(string? MapName);
    private sealed record RoutePoint(string? Type, double? X, double? Y, string? MoveMode, string? Action, JsonElement ActionParams);

    internal static BlackMapRoute Parse(string json)
    {
        var route = JsonSerializer.Deserialize<RouteData>(json, PathRecorder.JsonOptions);
        var points = route?.Positions;
        var mapName = route?.Info?.MapName ?? nameof(MapTypes.Teyvat);
        // 只接受地图名称，避免 Enum.TryParse 把数字或拼接的名称解析成其他场景。
        if (!Enum.TryParse<MapTypes>(mapName, true, out var map) ||
            !Enum.IsDefined(map) || !map.ToString().Equals(mapName, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"黑图追踪不支持地图「{mapName}」，请检查 info.map_name。");
        if (points == null || points.Length < 2)
            throw new InvalidDataException("路线至少应包含起点传送点和终点。");
        for (int i = 0; i < points.Length; i++)
        {
            var point = points[i];
            if (point == null || !double.IsFinite(point.X ?? double.NaN) || !double.IsFinite(point.Y ?? double.NaN))
                throw new InvalidDataException($"路线第 {i + 1} 点坐标无效。");
            if (i == 0 && point.Type != WaypointType.Teleport.Code)
                throw new InvalidDataException("路线第 1 点必须为传送点。");
            if (i > 0 && point.Type == WaypointType.Teleport.Code)
                throw new InvalidDataException($"路线第 {i + 1} 点不能再次传送。");
        }

        static Point2d Position(RoutePoint point) => new(point.X!.Value, point.Y!.Value);
        var legs = points.Skip(1).Select((p, i) =>
        {
            var mode = string.IsNullOrWhiteSpace(p.MoveMode) ? MoveModeEnum.Walk.Code : p.MoveMode;
            if (mode != MoveModeEnum.Walk.Code && mode != MoveModeEnum.Run.Code && mode != MoveModeEnum.Dash.Code &&
                mode != MoveModeEnum.Jump.Code && mode != MoveModeEnum.Fly.Code && mode != MoveModeEnum.Swim.Code)
                throw new InvalidDataException($"路线第 {i + 2} 点不支持移动模式 {mode}。");
            var position = Position(p);
            return new BlackMapLeg(position, p.Type ?? WaypointType.Path.Code, mode, p.Action,
                p.ActionParams.ValueKind == JsonValueKind.String ? p.ActionParams.GetString() : null,
                position.DistanceTo(Position(points[i])), map);
        }).ToArray();
        return new BlackMapRoute(Position(points[0]), legs);
    }

    // 实测 1080p 标记中心比点击位置左偏 2、下偏 1 像素。仅创建时反向补偿。
    internal static Point MarkerClick(Point pixel, double scale) =>
        new(pixel.X + (int)Math.Round(2 * scale, MidpointRounding.AwayFromZero),
            pixel.Y - (int)Math.Round(scale, MidpointRounding.AwayFromZero));

    public static bool CanClick(Point pixel, int width, int height)
    {
        double scale = Math.Min(width / 1920d, 1);
        return pixel.X > 105 * scale && pixel.X < width - 100 * scale &&
               pixel.Y > 110 * scale && pixel.Y < height - 140 * scale &&
               (pixel.X > 400 * scale || pixel.Y > 435 * scale);
    }

    // 地图放大只拉开中心距离。图标保持固定像素大小，框之间额外留出 2 像素。
    internal static string? FindMarkerOverlap(Point[] pixels, Point start, Point? endStatue, List<MapTarget> targets, double scale)
    {
        for (int i = 0; i < pixels.Length; i++)
        {
            var p = pixels[i];
            bool Overlaps(Point q, double width, double height) =>
                Math.Abs(p.X - q.X) < 18 * scale + width / 2 &&
                Math.Abs(p.Y - q.Y) < 20 * scale + height / 2;

            for (int j = 0; j < i; j++)
                if (Overlaps(pixels[j], 32 * scale, 36 * scale)) return $"第 {i + 2} 点与第 {j + 2} 点";
            // 普通终点已经在标记列表内，只有神像终点需要额外检查投影。
            if (Overlaps(start, 28 * scale, 42 * scale)) return $"第 {i + 2} 点与起点锚点";
            if (endStatue is Point statue && Overlaps(statue, 36 * scale, 54 * scale)) return $"第 {i + 2} 点与终点神像";
            foreach (var t in targets)
                if ((t.Kind is MapTargetDetector.Statue or MapTargetDetector.Waypoint) &&
                    Overlaps(new Point(t.X, t.Y), t.Width, t.Height))
                    return $"第 {i + 2} 点与{t.Kind} ({t.X}, {t.Y})";
        }
        return null;
    }

    public static MapTarget? FindStar(IEnumerable<MapTarget> targets, Point pixel, double scale)
    {
        // 只认点击位置附近的六角星，避免把相邻节点的图标当成本次结果。
        double limit = 14 * scale;
        return targets.Where(t => t.Kind == MapTargetDetector.Star &&
                                  Math.Abs(t.X - pixel.X) <= limit && Math.Abs(t.Y - pixel.Y) <= limit)
            .MinBy(t => Math.Abs(t.X - pixel.X) + Math.Abs(t.Y - pixel.Y));
    }
}
