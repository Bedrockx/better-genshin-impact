using System;
using BetterGenshinImpact.GameTask.Model.Assets;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoFight;

// 衔接下落和再次按 E 使用不同的画面证据。
internal static class KazuhaPickupPolicy
{
    internal enum Signal { Unknown, Ready, Lit, Cooldown, Air, Conflict }
    internal enum Decision { Wait, Plunge, VerifyReady, Stop }
    internal readonly record struct Sample(Signal Signal, int Fingerprint, long Taken, long Returned);

    internal static Signal Classify(string ground, float score, bool space, string right, float rightScore, bool ring)
    {
        var ready = ground == "S Kazuha 01 nocd";
        var cd = ground == "S Kazuha 01 cd";
        var shifted = right == "S Kazuha 01 cd";
        if (space || (shifted && rightScore > .7f))
            return space && shifted && rightScore >= .9f && !((ready || cd) && score > .7f)
                ? Signal.Air : Signal.Conflict;
        if (cd && score > .7f) return score >= .9f ? Signal.Cooldown : Signal.Conflict;
        if (ready && score > .7f && ring) return Signal.Lit;
        if (ready && score >= .9f && !ring) return Signal.Ready;
        return Signal.Unknown;
    }

    // 与战斗识别资源使用同一比例，右下角区域在 1080p 下为 320×152。
    internal static Rect HudRect(CaptureSize size)
    {
        var scale = size.AssetScale;
        var width = (int)(320 * scale);
        return new Rect(size.Width - width, size.Height - (int)(176 * scale), width, (int)(152 * scale));
    }

    // 亮环可以在未施放时出现，绝不据此衔接左键。
    private static readonly (int X, int Y)[] Points = BuildPoints();
    private static (int, int)[] BuildPoints()
    {
        var points = new (int, int)[32 * 3];
        for (var i = 0; i < 32; i++)
        {
            var a = Math.PI * i / 16;
            for (var j = 0; j < 3; j++)
            {
                var radius = j == 0 ? 27 : j == 1 ? 33.3 : 40;
                points[3 * i + j] = ((int)Math.Round(99 + radius * Math.Cos(a)), (int)Math.Round(87.5 + radius * Math.Sin(a)));
            }
        }
        return points;
    }

    internal static bool HasRing(Mat hud)
    {
        if (hud.Width != 320 || hud.Height != 152)
        {
            using var normalized = hud.Resize(new Size(320, 152));
            return HasRing(normalized);
        }
        var three = hud.Type() == MatType.CV_8UC3;
        if (!three && hud.Type() != MatType.CV_8UC4) return false;

        int Red(int n)
        {
            var p = Points[n];
            return three ? hud.At<Vec3b>(p.Y, p.X).Item2 : hud.At<Vec4b>(p.Y, p.X).Item2;
        }
        int sum = 0, hits = 0;
        for (var i = 0; i < Points.Length; i += 3)
        {
            var v = 2 * Red(i + 1) - Red(i) - Red(i + 2);
            sum += v;
            if (v >= 48) hits++;
        }
        return sum >= 32 * 60 && hits >= 22;
    }

    // 使用截图调用的单调时刻，单位微秒。判定截止点还要计入图像返回及识别耗时。
    internal sealed class Before
    {
        private Sample? _last;
        internal bool Feed(Sample s)
        {
            if (s.Signal != Signal.Ready || s.Returned < s.Taken || s.Returned - s.Taken > 180_000)
            {
                _last = null;
                return false;
            }
            var prev = _last;
            _last = s;
            return prev is { } p && s.Fingerprint != p.Fingerprint && s.Taken >= p.Returned &&
                s.Taken - p.Taken is >= 60_000 and <= 260_000;
        }
    }

    internal sealed class After
    {
        private readonly long _released;
        private long _last;
        internal After(long released) => _last = _released = released;
        private int? _fingerprint;
        private int _ready;
        private bool _blocked, _done;

        internal Decision Feed(Sample s)
        {
            if (_done) return Decision.Stop;
            var age = s.Taken - _released;
            var gap = s.Taken - _last;
            if (age < 40_000 || gap <= 0 || s.Returned < s.Taken || s.Returned - _released > 720_000 ||
                s.Returned - s.Taken > 180_000)
            {
                _done = true;
                return Decision.Stop;
            }
            if (s.Signal is Signal.Cooldown or Signal.Air)
            {
                _done = true;
                return Decision.Plunge;
            }
            if (gap > 210_000 || s.Signal == Signal.Conflict || s.Signal == Signal.Unknown ||
                (s.Signal == Signal.Lit && age >= 210_000))
                _blocked = true;
            if (s.Signal != Signal.Ready) _ready = 0;
            else if (gap >= 45_000 && s.Fingerprint != _fingerprint) _ready++;
            _fingerprint = s.Fingerprint;
            _last = s.Taken;
            if (age < 500_000) return Decision.Wait;
            _done = true;
            return !_blocked && _ready >= 3 && s.Signal == Signal.Ready ? Decision.VerifyReady : Decision.Stop;
        }
    }

    internal static bool MayRepeat(int ordinal, Decision decision, bool current, bool verifiedReady) =>
        ordinal == 1 && decision == Decision.VerifyReady && current && verifiedReady;
}
