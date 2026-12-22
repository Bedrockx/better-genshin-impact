using BetterGenshinImpact.Core.Recognition.OpenCv;
using OpenCvSharp;
using System;
using System.Collections.Generic;
using System.Linq;

namespace BetterGenshinImpact.GameTask.BlackMapNavigation;

internal enum PinState
{
    Map, Create, CreateStar, ChooseStar, ChooseStatue, ExistingStar, Manage, Filter, StarsOnly,
    ConfirmDelete, DeleteSuccess, StatueDetails, Other
}

internal enum TrackButton { Unknown, Start, Stop, Teleport }

internal readonly record struct PinScreen(PinState State, Point Button, int FilterX = 0,
    TrackButton Tracking = TrackButton.Unknown, Point TrackAt = default, Point ManageAt = default);

// 标点和清理从不同入口出发，共用返回地图的检查。每一步需要连续两帧，旧帧不得重复触发点击。
internal sealed class PinFlow(bool cleanup)
{
    public PinState Expected { get; private set; } = cleanup ? PinState.ExistingStar : PinState.Create;
    public bool Finished { get; private set; }
    private PinScreen? _last;
    private int _filterX;
    private bool _choseStar;
    private long? _mapSince;

    public bool Advance(PinScreen screen, long now)
    {
        if (Finished) return false;
        var state = screen.State;
        // 确认删除后可能先露出地图，再弹出成功提示。提示出现前不能把地图当成清理完成。
        if (Expected == PinState.DeleteSuccess)
        {
            if (state == PinState.DeleteSuccess) Expected = PinState.Map;
            return false;
        }
        if (cleanup && Expected == PinState.Map)
        {
            if (state != PinState.Map) _mapSince = null;
            else
            {
                _mapSince ??= now;
                Finished = now - _mapSince.Value >= 500;
            }
            return false;
        }

        var allowed = state == Expected ||
                      (Expected == PinState.ExistingStar && !_choseStar && state == PinState.ChooseStar && screen.Button != default) ||
                      (Expected == PinState.Create && state == PinState.CreateStar) ||
                      (Expected == PinState.Manage && state == PinState.Filter);
        if (!allowed || (state == PinState.StarsOnly && Math.Abs(screen.FilterX - _filterX) > 10))
        {
            _last = null;
            return false;
        }
        if (_last != screen)
        {
            _last = screen;
            return false;
        }

        _last = null;
        if (state == PinState.ChooseStar) _choseStar = true;
        if (state == PinState.Filter) _filterX = screen.FilterX;
        if (state == PinState.Map)
        {
            Finished = true;
            return false;
        }

        Expected = state switch
        {
            PinState.Create => PinState.CreateStar,
            PinState.ChooseStar => PinState.ExistingStar,
            PinState.ExistingStar => PinState.Manage,
            PinState.Manage => PinState.Filter,
            PinState.Filter => PinState.StarsOnly,
            PinState.StarsOnly => PinState.ConfirmDelete,
            PinState.ConfirmDelete => PinState.DeleteSuccess,
            PinState.CreateStar => PinState.Map,
            _ => throw new InvalidOperationException("标记操作状态异常")
        };
        return true;
    }
}

// 每一帧只提供当前面板允许的下一步操作。按钮相对侧栏、底栏或对话框定位。
internal sealed class MapMarkerPanel : IDisposable
{
    private readonly Dictionary<string, Mat> _templates = new();

    private Mat Template(string name)
    {
        if (!_templates.TryGetValue(name, out var mat))
        {
            mat = GameTaskManager.LoadAssetImage("BlackMapNavigation", name + ".png", 1920, 1080, ImreadModes.Grayscale);
            _templates.Add(name, mat);
        }
        return mat;
    }

    public PinScreen Read(Mat gray, PinState expected = PinState.Map)
    {
        var scale = Math.Min(gray.Width / 1920d, 1);
        using var resized = new Mat();
        if (scale != 1)
            Cv2.Resize(gray, resized, new Size((int)Math.Round(gray.Width / scale), (int)Math.Round(gray.Height / scale)));
        var image = scale == 1 ? gray : resized;
        int w = image.Width, h = image.Height;

        PinScreen Button(PinState state, int x, int y) =>
            new(state, new Point((int)Math.Round(x * scale), (int)Math.Round(y * scale)));

        Point? Find(string name, int x, int y, int dx = 10, int dy = 9)
        {
            var template = Template(name);
            var rect = new Rect(x - dx - template.Width / 2, y - dy - template.Height / 2,
                template.Width + 2 * dx, template.Height + 2 * dy) & new Rect(0, 0, w, h);
            if (rect.Width < template.Width || rect.Height < template.Height) return null;
            using var crop = new Mat(image, rect);
            using var scores = new Mat();
            Cv2.MatchTemplate(crop, template, scores, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(scores, out _, out var score, out _, out var at);
            return score < .88 ? null : new Point(rect.X + at.X + template.Width / 2, rect.Y + at.Y + template.Height / 2);
        }

        PinScreen WithTracking(PinScreen screen, int x, bool statue)
        {
            // “停止追踪”中也有“追踪”二字。先识别完整按钮，开始按钮只在预期中心附近查找。
            int y = h - 72;
            if (statue && Find("PinTeleport", x, y, 20, 12) != null)
                return screen with { Tracking = TrackButton.Teleport };
            if (Find("StopTracking", x, y, 16, 12) != null)
                return screen with { Tracking = TrackButton.Stop };
            if (Find("PinTrack", x, y, 12, 10) != null)
                return screen with { Tracking = TrackButton.Start, TrackAt = Button(screen.State, x, y).Button };
            return screen;
        }

        if (Find("PinDeleteSuccess", w / 2, h / 2, 12, 20) != null)
            return new(PinState.DeleteSuccess, default);
        if (Find("PinDeleteDialog", w / 2, h / 2 - 237) != null)
            return Button(PinState.ConfirmDelete, w / 2 + 220, h / 2 + 217);

        if (Find("PinBatch", w - 307, h - 60) != null)
        {
            var empty = Find("PinNone", 209, h - 49, 4, 5) != null;
            // 按数量排序，不能假定六角星固定在第几列。
            int half = (w - 390) / 2;
            var selected = Find("PinFilterOn", 360 + half, h - 164, half, 6);
            if (selected is { } chip && !empty)
            {
                // 核对高亮位置，其他类型的按钮背景都必须是深色。
                int selectedCount = 0;
                for (int x = 425; x < w - 50; x += 166)
                {
                    bool bright = image.At<byte>(h - 164, x) > 175;
                    if (!bright) continue;
                    if (Math.Abs(x - chip.X - 43) >= 20) return new(PinState.Other, default);
                    selectedCount++;
                }
                if (selectedCount != 1) return new(PinState.Other, default);
                return Button(PinState.StarsOnly, w - 190, h - 60) with { FilterX = chip.X };
            }
            if (!empty || selected != null) return new(PinState.Other, default);
            var star = Find("PinFilterStar", 360 + half, h - 163, half, 7);
            return star is { } filter
                ? Button(PinState.Filter, filter.X, filter.Y) with { FilterX = filter.X }
                : Button(PinState.Manage, w - 440, h - 60);
        }

        if (Find("PinManage", w - 46, h - 149) != null)
        {
            bool star = Find("PinStarChosen", w - 246, 135) != null;
            if (Find("PinExisting", w - 448, h - 72) != null)
                return star ? WithTracking(Button(PinState.ExistingStar, w - 46, h - 149), w - 108, false)
                    : new(PinState.Other, default);
            if (Find("PinCreate", w - 228, h - 72) == null) return new(PinState.Other, default);
            var create = star ? Button(PinState.CreateStar, w - 228, h - 72) : Button(PinState.Create, w - 246, 135);
            return create with { ManageAt = Button(PinState.Manage, w - 46, h - 149).Button };
        }
        if (Find("PinStatueTitle", w - 371, 36, 28, 12) != null)
            return WithTracking(new PinScreen(PinState.StatueDetails, default), w - 228, true);
        if (expected is PinState.ExistingStar or PinState.StatueDetails)
        {
            // 列表中只查当前目标类型。六角星按图标识别，神像按行内标题识别，兼容不同解锁状态。
            bool statue = expected == PinState.StatueDetails;
            var template = Template(statue ? "PinChoiceStatue" : "PinChoiceStar");
            int x = w - (statue ? 537 : 623);
            var roi = new Rect(x - template.Width / 2 - 12, 100, template.Width + 24, h - 200);
            if (roi.Height < template.Height || roi.X < 0) return new(PinState.Other, default);
            using var strip = new Mat(image, roi);
            var rows = MatchTemplateHelper.MatchOnePicForOnePic(strip, template, threshold: .86);
            foreach (var row in rows.OrderBy(r => r.Y))
            {
                int y = roi.Y + row.Y + row.Height / 2;
                int labelX = w - 564 + row.X - 12;
                if (!statue)
                {
                    // 地图本身也可能有六角星落在这一列，右侧必须同时存在选项文字。
                    using var label = new Mat(image, new Rect(labelX - 30, y - 16, 60, 32));
                    using var white = new Mat();
                    Cv2.InRange(label, new Scalar(210), new Scalar(255), white);
                    if (Cv2.CountNonZero(white) < 40) continue;
                }
                return Button(statue ? PinState.ChooseStatue : PinState.ChooseStar, labelX, y);
            }
        }
        return new(PinState.Map, default);
    }

    public void Dispose()
    {
        foreach (var template in _templates.Values) template.Dispose();
        _templates.Clear();
    }
}
