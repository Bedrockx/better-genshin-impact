using BetterGenshinImpact.Core.Mask;
using BetterGenshinImpact.GameTask.Common.Element.Assets;
using BetterGenshinImpact.GameTask.Model.Area;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Windows.Media;
using static BetterGenshinImpact.GameTask.BlackMapNavigation.MapTargetDetector;

namespace BetterGenshinImpact.GameTask.BlackMapNavigation;

internal sealed partial class BlackMapNavigationTask
{
    private IMaskWindowDrawingBoard? _routeBoard;

    internal void ClearRouteDrawing()
    {
        _routeBoard?.Clear(Overlay);
        _routeBoard = null;
    }

    internal void DrawRouteMap(ImageRegion frame, List<MapTarget> targets, double zoom, Point[] pixels, Point? end, Point? current)
    {
        if (!drawResults)
        {
            ClearRouteDrawing();
            return;
        }

        Draw(frame, new Sample { Scene = "大地图", Targets = targets, Zoom = zoom }, pixels, end, current);
    }

    private void Draw(ImageRegion frame, Sample sample, Point[]? pixels = null, Point? end = null, Point? current = null)
    {
        _routeBoard = frame.DrawingBoard;
        var shapes = new List<MaskWindowDrawingShape>();
        bool bigMap = sample.Scene == "大地图";
        if (sample.Scene == "主界面")
        {
            var rect = MapAssets.Get(frame).MimiMapRect;
            if (sample.CameraAngle is { } angle && float.IsFinite(angle))
            {
                var origin = new Point(rect.X + rect.Width / 2, rect.Y + rect.Height / 2);
                var radians = angle * Math.PI / 180;
                var tip = Polar(origin, radians, rect.Width * .45);
                Line(origin, tip, Colors.Lime, 2);
                Line(tip, Polar(tip, radians + 2.6, 9), Colors.Lime, 2);
                Line(tip, Polar(tip, radians - 2.6, 9), Colors.Lime, 2);
            }
            var arrow = sample.ArrowContour;
            for (int i = 0; i < arrow.Length; i++)
                Line(arrow[i], arrow[(i + 1) % arrow.Length], Colors.Cyan, 1.5);
        }
        else if (bigMap)
        {
            if (sample.Zoom is double zoom)
            {
                var origin = frame.ToMaskWindowDrawingRect(frame.Width / 16, frame.Height / 2, 1, 1).Bounds.TopLeft;
                shapes.Add(new MaskWindowDrawingText($"缩放 {zoom:F2}", origin, new MaskWindowDrawingTextStyle(Colors.White, 15, Colors.Black)));
            }
        }

        foreach (var target in sample.Targets)
        {
            if (target.Kind is Star or Statue or Waypoint)
            {
                var color = target.Tracking ? Colors.OrangeRed : target.Selected ? Colors.Gold :
                    target.Kind == Star ? Colors.LimeGreen : target.Kind == Statue ? Colors.DeepSkyBlue : Colors.Orchid;
                var box = frame.ToMaskWindowDrawingRect(target.X - target.Width / 2, target.Y - target.Height / 2, target.Width, target.Height);
                bool active = target.Selected || target.Tracking;
                shapes.Add(box with { Stroke = new MaskWindowDrawingStroke(color, active ? 3 : 1.5) });
                if (active)
                {
                    var origin = box.Bounds.TopRight + new System.Windows.Vector(4, 0);
                    var label = (target.Tracking ? "追踪" : "选中") + target.Kind;
                    shapes.Add(new MaskWindowDrawingText(label, origin, new MaskWindowDrawingTextStyle(color, 14, Colors.Black)));
                }
            }
            if ((target.Wave ?? target.Candidate) is { } wave)
            {
                var waveColor = target.Wave == null ? Colors.Gray : Colors.Yellow;
                var center = new Point(wave.X, wave.Y);
                var last = Polar(center, 0, wave.Radius);
                for (int i = 1; i <= 40; i++)
                {
                    var next = Polar(center, i * Math.Tau / 40, wave.Radius);
                    if (target.Wave != null || i % 2 == 0) Line(last, next, waveColor, 1.5);
                    last = next;
                }
                if (target.Wave != null) Cross(wave.X, wave.Y, 5, waveColor);
            }
        }
        if (pixels != null)
        {
            for (int i = 0; i < pixels.Length; i++)
            {
                var point = pixels[i];
                Cross(point.X, point.Y, 6, Colors.White);
                var origin = frame.ToMaskWindowDrawingRect(point.X, point.Y, 1, 1).Bounds.TopLeft;
                shapes.Add(new MaskWindowDrawingText((i + 2).ToString(), origin + new System.Windows.Vector(12, -20),
                    new MaskWindowDrawingTextStyle(Colors.White, 14, Colors.Black)));
            }
            if (end is { } statue) Cross(statue.X, statue.Y, 8, Colors.DeepSkyBlue);
            if (current is { } aim)
            {
                var box = frame.ToMaskWindowDrawingRect(aim.X - 22, aim.Y - 27, 44, 54);
                shapes.Add(box with { Stroke = new MaskWindowDrawingStroke(Colors.OrangeRed, 3) });
            }
        }
        frame.DrawingBoard.Set(Overlay, shapes);

        static Point Polar(Point origin, double angle, double radius) =>
            new(origin.X + (int)Math.Round(radius * Math.Cos(angle)), origin.Y + (int)Math.Round(radius * Math.Sin(angle)));

        void Line(Point a, Point b, Color color, double thickness) =>
            shapes.Add(frame.ToMaskWindowDrawingLine(a.X, a.Y, b.X, b.Y) with { Stroke = new MaskWindowDrawingStroke(color, thickness) });

        void Cross(int x, int y, int r, Color color)
        {
            Line(new Point(x - r, y), new Point(x + r, y), color, 2);
            Line(new Point(x, y - r), new Point(x, y + r), color, 2);
        }
    }
}
