using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterGenshinImpact.GameTask.BlackMapNavigation;

// 坐标、框和波纹半径使用截图像素。小地图距离按 1080P 记录，便于对照不同分辨率。
internal sealed record MapTarget(string Kind, int X, int Y, int Width, int Height, double Score)
{
    public bool Selected { get; init; }
    public bool Tracking { get; set; }
    public Ripple? Wave { get; set; }
    public Ripple? Candidate { get; set; }
    public double? Distance { get; init; }
    public double? Angle { get; init; }
    public bool Edge => Distance >= 88;
}

internal sealed record Ripple(int X, int Y, int Radius, double Coverage,
    double? Distance = null, double? Angle = null, double Spread = 1);

internal sealed class MapTargetDetector(BlackMapNavigationConfig config) : IDisposable
{
    public const string Star = "六角星";
    public const string Statue = "神像";
    public const string Waypoint = "锚点";
    public const string CenterRipple = "中心波纹";
    public const string StandaloneRipple = "独立波纹";

    private readonly Dictionary<string, Mat> _templates = new();
    private readonly MiniRippleGuard _waveGuard = new();
    private MapTarget? _lastTracked;
    private bool _wasBigMap;
    private long _lastSeen;

    private Mat Template(string name)
    {
        if (!_templates.TryGetValue(name, out var value))
        {
            value = GameTaskManager.LoadAssetImage(name == "StatueOfTheSeven" ? "QuickTeleport" : "BlackMapNavigation", name + ".png", 1920, 1080, ImreadModes.Grayscale);
            _templates.Add(name, value);
        }
        return value;
    }

    public void Reset()
    {
        _lastTracked = null;
        _waveGuard.Reset();
    }

    public void Dispose()
    {
        foreach (var image in _templates.Values)
            image.Dispose();
        _templates.Clear();
    }

    public List<MapTarget> Detect(Mat gray, bool bigMap, Rect miniRect, long time, bool locate = false, bool navigating = false)
    {
        if (_wasBigMap != bigMap) Reset();
        _wasBigMap = bigMap;
        var hits = new List<MapTarget>();
        var area = bigMap ? new Rect(0, 0, gray.Width, gray.Height) : miniRect;
        double scale = bigMap ? Math.Min(gray.Width / 1920d, 1) : area.Width / 212d;
        using var crop = new Mat(gray, area);
        using var resized = new Mat();
        if (scale != 1)
            Cv2.Resize(crop, resized, new Size((int)Math.Round(area.Width / scale), (int)Math.Round(area.Height / scale)));
        var image = scale == 1 ? crop : resized;

        if (bigMap)
        {
            if (config.MapStars || config.MapRipples)
            {
                Search("MapStarSelected", Star, .86, 40, 44, selected: true);
                Search("MapStar", Star, .89, 32, 36);
                // 带层级角标的实拍模板向右下扩展，坐标仍取图标主体中心。
                Search("MapStarLayer", Star, .89, 32, 36, -3, -4);
            }
            if (config.MapStatues || config.MapRipples || locate)
            {
                Search("MapStatueSelected", Statue, .84, 44, 62, selected: true);
                // 仅匹配主体上部，避开右下角的层级徽标，锚点仍取完整图标中心。
                Search("MapStatue", Statue, .86, 36, 54, 10);
                Search("MapStatueLockedLayer", Statue, .88, 36, 54, -3, -4);
                Search("MapStatueLayer", Statue, .88, 36, 54, -3, -4);
                Search("MapStatueLayerBlue", Statue, .88, 36, 54, -3, -4);
                // 六角星紧贴未解锁神像时，窄模板避开两侧的相邻图标。
                Search("MapStatueCore", Statue, .91, 36, 54, 10);
                Search("StatueOfTheSeven", Statue, .84, 36, 54, 5, 3);
            }
            if (config.MapWaypoints || locate)
            {
                Search("MapWaypoint", Waypoint, .82, 28, 42, 9);
                // 放大后可用地标较少，补充浅色背景上的完整锚点。
                Search("MapWaypointCore", Waypoint, .91, 28, 42);
                Search("MapWaypointLayer", Waypoint, .88, 28, 42, -3, -5);
                Search("MapWaypointLockedLayer", Waypoint, .85, 28, 42, -3, -5);
                Search("MapWaypointLayerBlue", Waypoint, .86, 28, 42, -3, -5);
                Search("MapWaypointLockedLayerBlue", Waypoint, .86, 28, 42, -3, -5);
            }
        }
        else
        {
            if (navigating || config.MiniStars || config.MiniRipples)
            {
                Search("MiniStar", Star, .85, 20, 22);
                Search("MiniStarLayer", Star, .86, 20, 22, -2, -3);
            }
            if (navigating || config.MiniStatues || config.MiniRipples)
            {
                Search("MiniStatue", Statue, .80, 22, 32);
                // 角标向右突出 4 像素，方向和波纹仍以神像主体为中心。
                Search("MiniStatueLayer", Statue, .86, 22, 32, offsetX: -2);
                Search("MiniStatueLayerLight", Statue, .86, 22, 32, offsetX: -2);
            }
        }

        MarkActive(image, hits, bigMap, area, scale, time, navigating);
        return hits;

        void Search(string name, string kind, double threshold, int width, int height, int offsetY = 0, int offsetX = 0, bool selected = false)
        {
            var template = Template(name);
            using var scores = new Mat();
            Cv2.MatchTemplate(image, template, scores, TemplateMatchModes.CCoeffNormed);
            // 每个阈值连通域只取最高点，保留同类的多个目标。
            using var peaks = new Mat();
            Cv2.InRange(scores, new Scalar(threshold), new Scalar(1.001), peaks);
            Cv2.FindContours(peaks, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
            foreach (var contour in contours)
            {
                var bounds = Cv2.BoundingRect(contour);
                using var local = new Mat(scores, bounds);
                Cv2.MinMaxLoc(local, out _, out var score, out _, out var peak);
                int x = bounds.X + peak.X + template.Width / 2 + offsetX;
                int y = bounds.Y + peak.Y + template.Height / 2 + offsetY;
                int dx = x - 106, dy = y - 106;
                double distance = Math.Sqrt(dx * dx + dy * dy);
                if (!bigMap && distance > 94) continue;
                if (bigMap && kind == Star)
                {
                    // 编辑面板的星形按钮及批量筛选图标不能作为路线点。
                    if (Math.Abs(x - (image.Width - 246)) < 8 && Math.Abs(y - 136) < 8 && image.At<byte>(83, image.Width - 250) > 160)
                        continue;
                    if (Math.Abs(x - 551) < 8 && Math.Abs(y - (image.Height - 163)) < 8 && image.At<byte>(image.Height - 15, 355) < 105)
                        continue;
                    if (image.At<byte>(y, x) < 130) continue;
                }
                int px = area.X + (int)Math.Round(x * scale);
                int py = area.Y + (int)Math.Round(y * scale);
                if (hits.Any(t => t.Kind == kind && Math.Abs(t.X - px) < 10 * scale && Math.Abs(t.Y - py) < 10 * scale))
                    continue;
                hits.Add(new MapTarget(kind, px, py, (int)Math.Round(width * scale), (int)Math.Round(height * scale), Math.Round(score, 3))
                {
                    Selected = selected,
                    Distance = bigMap ? null : Math.Round(distance, 1),
                    Angle = bigMap || distance == 0 ? null : Math.Round((Math.Atan2(dy, dx) * 180 / Math.PI + 360) % 360, 1)
                });
            }
        }
    }

    private void MarkActive(Mat image, List<MapTarget> hits, bool bigMap, Rect area, double scale, long time, bool navigating)
    {
        var selected = hits.FirstOrDefault(t => t.Selected);
        if (selected != null)
        {
            // 详情面板中的“停止追踪”能确认追踪状态，仅有选中框时不作此推断。
            var button = new Rect(image.Width - 330, image.Height - 102, 315, 60);
            using var roi = new Mat(image, button);
            using var scores = new Mat();
            Cv2.MatchTemplate(roi, Template("StopTracking"), scores, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(scores, out _, out double max);
            selected.Tracking = max > .88;
        }

        bool waves = bigMap ? config.MapRipples : config.MiniRipples || navigating;
        // 波纹描边和目标高亮独立。即使关闭描边，也可用图标附近的波纹确认追踪目标。
        foreach (var target in hits)
        {
            if (target.Kind is not (Star or Statue)) continue;
            var x = (int)Math.Round((target.X - area.X) / scale);
            var y = (int)Math.Round((target.Y - area.Y) / scale);
            target.Wave = FindRipple(image, x, y, 1, bigMap, area, scale, target.Selected);
        }
        int midX = image.Width / 2, midY = image.Height / 2;
        if (bigMap && waves && !hits.Any(h => (h.Wave != null || h.Selected) &&
                Math.Abs(h.X - area.X - midX * scale) <= 12 * scale && Math.Abs(h.Y - area.Y - midY * scale) <= 12 * scale))
        {
            var wave = FindRipple(image, midX, midY, 8, true, area, scale);
            if (wave != null)
                hits.Add(new MapTarget(CenterRipple, wave.X, wave.Y, 0, 0, wave.Coverage) { Wave = wave });
        }
        else if (!bigMap && waves && !hits.Any(h => h.Wave != null))
        {
            // 同时只有一个追踪目标。图标被遮挡时，在整个小地图找圆心，不凭空指定图标类型。
            var wave = FindMiniRipple(image, area, scale);
            if (wave != null)
                hits.Add(new MapTarget(StandaloneRipple, wave.X, wave.Y, 0, 0, wave.Coverage)
                {
                    Wave = wave, Distance = wave.Distance, Angle = wave.Angle
                });
        }

        if (!bigMap)
        {
            foreach (var hit in hits)
            {
                if (hit.Wave is not { } wave) continue;
                // 路边弧线不能在两次真实波纹之间抢走远处已锁定的图标。
                bool conflicts = hit.Kind == StandaloneRipple &&
                    _lastTracked is { Kind: Star or Statue, Distance: > 30 } last && time - _lastSeen <= 2300 &&
                    (Math.Abs(last.X - hit.X) > 20 * scale || Math.Abs(last.Y - hit.Y) > 20 * scale);
                if (!conflicts && _waveGuard.Confirm(hit.Kind, wave, time, scale)) continue;
                hit.Candidate = wave;
                hit.Wave = null;
            }
        }

        // 波纹约每两秒出现一次。间歇期间只延续邻近的同类检测，绝不补画已消失的图标。
        var active = hits.FirstOrDefault(h => h.Tracking)
            ?? hits.Where(h => h.Wave != null).MaxBy(h => h.Wave!.Coverage);
        if (active != null)
        {
            _lastSeen = time;
        }
        else if (_lastTracked != null && _lastTracked.Kind != StandaloneRipple && time - _lastSeen <= 2300)
        {
            var last = _lastTracked;
            active = hits.Where(h => !h.Selected && h.Kind == last.Kind &&
                       Math.Abs(h.X - last.X) <= (bigMap ? 4 : 14) * scale &&
                       Math.Abs(h.Y - last.Y) <= (bigMap ? 4 : 14) * scale)
                .MinBy(h => Math.Abs(h.X - last.X) + Math.Abs(h.Y - last.Y));
        }
        if (active != null) active.Tracking = true;
        _lastTracked = active;
        if (!waves)
        {
            foreach (var target in hits)
                target.Wave = null;
        }
    }

    private const int RayCount = 96;
    private static readonly Point[,] Rays = BuildRays();
    private static readonly (double Sin, double Cos)[] Directions =
        Enumerable.Range(0, RayCount).Select(i => Math.SinCos(i * Math.Tau / RayCount)).ToArray();

    private static Point[,] BuildRays()
    {
        var rays = new Point[64, RayCount];
        for (int i = 0; i < RayCount; i++)
        {
            var (sin, cos) = Math.SinCos(i * Math.Tau / RayCount);
            for (int r = 0; r < rays.GetLength(0); r++)
                rays[r, i] = new Point((int)Math.Floor(r * cos), (int)Math.Floor(r * sin));
        }
        return rays;
    }

    // 先在整个圆形小地图按 2 像素步长、每圈 16 个方向选点，再用原来的 96 个方向精定位。
    internal static Ripple? FindMiniRipple(Mat image, Rect area, double scale) =>
        FindRipple(image, image.Width / 2, image.Height / 2, image.Width / 2, false, area, scale, scanMiniMap: true);

    private static Ripple? FindRipple(Mat image, int x, int y, int range, bool bigMap, Rect area, double scale,
        bool selected = false, bool scanMiniMap = false)
    {
        int outer = bigMap ? 58 : 34;
        // 大地图选中框的固定圆边半径约 32 像素，只检测它外侧的追踪波纹。
        int inner = selected ? 38 : bigMap ? 32 : 17;
        int margin = outer + range + 4;
        var rect = new Rect(x - margin, y - margin, margin * 2, margin * 2)
            .Intersect(new Rect(0, 0, image.Width, image.Height));
        using var patch = new Mat(image, rect);
        patch.GetArray(out byte[] pixels);
        var candidates = scanMiniMap ? new PriorityQueue<Point, double>() : null;
        double best = 0;
        int bestX = 0, bestY = 0, radius = 0;
        double coverage = 0, spread = 1;
        if (candidates != null)
        {
            for (int cy = 0; cy < image.Height; cy += 2)
            for (int cx = 0; cx < image.Width; cx += 2)
            {
                if ((cx - x) * (cx - x) + (cy - y) * (cy - y) > range * range) continue;
                double score = SearchCenter(cx, cy, 6);
                if (score <= 0) continue;
                candidates.Enqueue(new Point(cx, cy), score);
                if (candidates.Count > 8) candidates.Dequeue();
            }
            foreach (var candidate in candidates.UnorderedItems)
                Refine(candidate.Element.X, candidate.Element.Y, 1);
        }
        else
        {
            Refine(x, y, range);
        }

        if (best == 0) return null;
        int dx = bestX - image.Width / 2, dy = bestY - image.Height / 2;
        return new Ripple(area.X + (int)Math.Round(bestX * scale), area.Y + (int)Math.Round(bestY * scale),
            (int)Math.Round(radius * scale), Math.Round(coverage, 3),
            bigMap ? null : Math.Round(Math.Sqrt(dx * dx + dy * dy), 1),
            bigMap || (dx == 0 && dy == 0) ? null : Math.Round((Math.Atan2(dy, dx) * 180 / Math.PI + 360) % 360, 1),
            Math.Round(spread, 3));

        void Refine(int centerX, int centerY, int span)
        {
            for (int cy = Math.Max(0, centerY - span); cy <= Math.Min(image.Height - 1, centerY + span); cy++)
            for (int cx = Math.Max(0, centerX - span); cx <= Math.Min(image.Width - 1, centerX + span); cx++)
                SearchCenter(cx, cy, 1);
        }

        double SearchCenter(int cx, int cy, int step)
        {
            int p = (cy - rect.Y) * rect.Width + cx - rect.X;
            double peak = 0;
            for (int r = inner; r <= outer; r++)
            {
                int visible = 0, bright = 0, sum = 0;
                double cos = 0, sin = 0, cos2 = 0, sin2 = 0;
                for (int i = 0; i < RayCount; i += step)
                {
                    var outside = Rays[r + 3, i];
                    if (!rect.Contains(cx + outside.X, cy + outside.Y)) continue;
                    var mid = Rays[r, i];
                    var inside = Rays[r - 3, i];
                    int contrast = 2 * pixels[p + mid.Y * rect.Width + mid.X]
                                 - pixels[p + inside.Y * rect.Width + inside.X]
                                 - pixels[p + outside.Y * rect.Width + outside.X];
                    visible++;
                    if (contrast > 14)
                    {
                        bright++;
                        if (step == 1 && !bigMap)
                        {
                            var direction = Directions[i];
                            var second = Directions[i * 2 % RayCount];
                            cos += direction.Cos;
                            sin += direction.Sin;
                            cos2 += second.Cos;
                            sin2 += second.Sin;
                        }
                    }
                    sum += Math.Clamp(contrast, -20, 80);
                }
                if (visible < RayCount / step / 2) continue;
                if (step > 1)
                {
                    if (bright >= visible * .5)
                        peak = Math.Max(peak, (double)sum * bright / (visible * visible));
                    continue;
                }
                if (bright < visible * .60 || sum <= visible * 14) continue;
                var distribution = bigMap ? 1 : MiniRippleGuard.Spread(bright, cos, sin, cos2, sin2);
                double score = (double)sum / visible * (.35 + .65 * distribution);
                if (score <= best) continue;
                best = score;
                bestX = cx;
                bestY = cy;
                radius = r;
                coverage = (double)bright / visible;
                spread = distribution;
            }
            return peak;
        }
    }
}
