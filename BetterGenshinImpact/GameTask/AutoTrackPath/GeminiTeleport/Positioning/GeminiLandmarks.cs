using System;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using OpenCvSharp;

namespace BetterGI.Plugin.GeminiTeleport;

internal static class GeminiLandmarks
{
    // 使用同一帧的 1080P 灰度图和滑块读数。中心与范围直接以世界坐标返回。
    internal static bool TryLocate(Mat gray, string mapName, double zoom, out Point2f center, out Rect worldRect)
    {
        center = default;
        worldRect = default;
        if (gray is null || gray.IsDisposed || gray.Empty() || gray.Type() != MatType.CV_8UC1 ||
            gray.Width < 1920 || gray.Height < 1080 || !double.IsFinite(zoom) || zoom is < .95 or > 6.05 ||
            !Enum.TryParse<MapTypes>(mapName, true, out var map) || !Enum.IsDefined(map) ||
            !string.Equals(mapName, map.ToString(), StringComparison.OrdinalIgnoreCase)) return false;

        try
        {
            // 不同地图的滑块行程不同。霜月的网络档位可以超过 6，原始滑块仍按 1 至 6 校验。
            double networkZoom = map switch
            {
                MapTypes.TheChasm or MapTypes.Enkanomiya or MapTypes.SeaOfBygoneEras or
                    MapTypes.AncientSacredMountain or MapTypes.TempleOfSpace => 1 + (zoom - 1) * 3 / 5,
                MapTypes.MoonCanon => 1 + (zoom - 1) * 8 / 5,
                _ => zoom
            };
            var locator = LandmarkLocator.ForMap(map.ToString());
            var icons = MapLandmarkDetector.DetectParallel(gray);
            // 缩放只用于约束候选比例，最终视口使用地标拟合得到的实际比例。
            double scaleFactor = 2.361 * (zoom / networkZoom);
            var grid = locator.EstimateGrid(icons, gray.Width, zoom, scaleFactor, out _, gray.Height);
            if (grid == null) return false;

            var point = grid.WorldCenter(gray.Width, gray.Height);
            var rect = grid.WorldRect(gray.Width, gray.Height);
            if (!float.IsFinite(point.X) || !float.IsFinite(point.Y) || rect.Width <= 0 || rect.Height <= 0) return false;
            center = point;
            worldRect = rect;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not NormalEndException)
        {
            // 识别或资源异常时允许哈基米回退到背景定位，任务停止信号由调用方处理。
            return false;
        }
    }
}
