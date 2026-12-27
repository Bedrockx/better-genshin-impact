using System;
using System.Collections.Generic;
using System.IO;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoPathing;

/// <summary>只匹配获取列表的图标列。模板为 1080p 图标缩小一半后的中心区域。</summary>
internal sealed class MoraIconReader : IDisposable
{
    private readonly Mat _experience;
    private readonly Mat _mora;
    private readonly Mat _previous = new();
    private readonly Mat _scores = new();

    public MoraIconReader()
    {
        try
        {
            _experience = Load("reward_exp_icon.png");
            _mora = Load("reward_mora_icon.png");
        }
        catch
        {
            _experience?.Dispose();
            _previous.Dispose();
            _scores.Dispose();
            throw;
        }
    }

    private static Mat Load(string name)
    {
        var icon = GameTaskManager.LoadAssetImage("AutoFight", name, 1920, 1080);
        if (icon.Width == 14 && icon.Height == 14) return icon;
        icon.Dispose();
        throw new InvalidDataException($"获取提示图标尺寸异常：{name}");
    }

    internal static Rect IconColumn(int width, int height)
    {
        var scale = Math.Min(width / 1920d, height / 1080d);
        return new Rect((int)Math.Round(112 * scale), height / 2 - (int)Math.Round(40 * scale),
            (int)Math.Round(44 * scale), (int)Math.Round(364 * scale));
    }

    public (string Icons, bool Duplicate) Read(Mat frame)
    {
        using var column = new Mat(frame, IconColumn(frame.Width, frame.Height));
        using var small = column.Resize(new Size(22, 182), 0, 0, InterpolationFlags.Area);
        if (small.Channels() == 4) Cv2.CvtColor(small, small, ColorConversionCodes.BGRA2BGR);

        if (!_previous.Empty() && Cv2.Norm(small, _previous, NormTypes.L1) == 0) return (string.Empty, true);
        small.CopyTo(_previous);
        var matches = new List<(int Y, char Kind, double Score)>(8);
        Find(_experience, 'E');
        Find(_mora, 'M');
        matches.Sort((a, b) => a.Y.CompareTo(b.Y));
        return (string.Create(matches.Count, matches, (chars, rows) =>
        {
            for (var i = 0; i < rows.Count; i++) chars[i] = rows[i].Kind;
        }), false);

        void Find(Mat template, char kind)
        {
            Cv2.MatchTemplate(small, template, _scores, TemplateMatchModes.CCoeffNormed);
            for (var i = 0; i < 8; i++)
            {
                Cv2.MinMaxLoc(_scores, out _, out var score, out _, out var point);
                if (score < 0.70) break;

                // 连续扫描高度，避免提示动画中漏掉格点之间的图标。同一行只保留最高分。
                var index = matches.FindIndex(row => Math.Abs(row.Y - point.Y) <= 11);
                if (index < 0) matches.Add((point.Y, kind, score));
                else if (matches[index].Score < score) matches[index] = (point.Y, kind, score);

                var top = Math.Max(0, point.Y - 12);
                var bottom = Math.Min(_scores.Height, point.Y + 13);
                Cv2.Rectangle(_scores, new Rect(0, top, _scores.Width, bottom - top), Scalar.Black, -1);
            }
        }
    }

    public void Dispose()
    {
        _scores.Dispose();
        _previous.Dispose();
        _mora.Dispose();
        _experience.Dispose();
    }
}
