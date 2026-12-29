using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Recognition.OpenCv;
using BetterGenshinImpact.GameTask.Common;
using BetterGenshinImpact.GameTask.Model.Area;
using Microsoft.Extensions.Logging;
using OpenCvSharp;

namespace BetterGenshinImpact.GameTask.AutoPick;

/// <summary>
/// 莫版匹配结果
/// </summary>
public readonly record struct MojangMatchResult(
    string Name, string ItemName, double Score, Rect Region, Rect TemplateRect,
    double JudgeMs, double GrayMs, double NccMs, int TemplateCount, int ColorIndex);

/// <summary>
/// 莫版模板清单项（供黑白名单编辑界面展示）。
/// </summary>
public readonly record struct MojangTemplateInfo(string Name, string Color, int Len);

/// <summary>
/// 莫版匹配：基于文字颜色先验的特化模板匹配，替代 OCR 识别拾取物品。
/// 与原自动拾取逻辑相互独立，仅通过 <see cref="Match"/> 对外提供识别能力。
/// </summary>
public sealed class MojangMatch
{
    /// <summary>线性截断阈值：匹配度 = 255 * max(0, 1 - dE/T)</summary>
    private const double T = 80.0;

    /// <summary>参与颜色判定 / 灰度化归零的最小亮度 V：HSV 中 V 通道百分制 65（0-255 制 ≈166）</summary>
    private const int VoteMinV = 166;

    /// <summary>NCC 匹配度下限（读配置）</summary>
    private static double MinScore => EffectiveThreshold(TaskContext.Instance().Config.AutoPickConfig.MojangMatchThreshold);

    // 文本框或旧配置可能传入 0、负数或非有限值。无效时不让任何分数过线，也不覆写用户原值。
    internal static double EffectiveThreshold(double threshold)
        => threshold is > 0 and <= 1 ? threshold : double.PositiveInfinity;

    /// <summary>满背包自动黑名单：OCR 文本与最近交互背包名匹配度的下限，低于则视为未匹配。</summary>
    private const double BagFullMinMatchRatio = 0.5;

    /// <summary>bin 文件魔数 ("MBMB")</summary>
    private const int BinMagic = 0x4D424D42;

    /// <summary>用户额外模板文件夹（相对启动目录；随程序分发 readme.md，PNG 由用户自备、不入库）</summary>
    private const string ExtraTemplateDir = @"User\mojang_templates";

    /// <summary>种子模式：化种匣下白色物品种子显示为「X」的种子，文字前固定多出「（x4~12，宽9，高23）</summary>
    private const int SeedMarkerDxMin = 4;

    /// <summary>「字形匹配的 x 扫描上限（窗口覆盖 x4~12）</summary>
    private const int SeedMarkerDxMax = 8;

    /// <summary>「字形匹配达标阈值（实测正例≥0.98，普通文字≤0.89）</summary>
    private const double SeedMarkerMinScore = 0.90;

    /// <summary>种子模式下材料名相对行首的偏移扫描起点（「宽9+间距，文字起点 x≈18，允许±1渲染波动）</summary>
    private const int SeedDxMin = 17;

    /// <summary>种子模式下材料名偏移扫描终点</summary>
    private const int SeedDxMax = 20;

    /// <summary>种子模式截断模板最大宽（120 = 140 - 右侧20容差，偏移18 时材料名最大 102）</summary>
    private const int MaxSeedWidth = 102;

    /// <summary>1080p 下文字区域宽度（模板宽，X 方向精确不滑动）</summary>
    private const int RegionWidth = 140;

    /// <summary>1080p 下文字区域高度（模板高 26 + 上下各 1px）</summary>
    private const int RegionHeight = 28;

    /// <summary>1080p 下自动截图保存区域高度（与模板素材规格 140×26 一致）</summary>
    private const int ScreenshotHeight = 26;

    /// <summary>1080p 下文字区域相对 F 键的左侧偏移（模板实际 X）</summary>
    private const int TextLeftOffset = 122;

    /// <summary>5 种参考文字颜色 (名称, R, G, B)</summary>
    private static readonly (string Name, byte R, byte G, byte B)[] Refs =
    [
        ("灰", 204, 204, 204),
        ("绿", 172, 255, 69),
        ("蓝", 79, 244, 255),
        ("紫", 249, 152, 255),
        ("白", 255, 255, 255),
    ];

    private static readonly double[] LinearRgb = Enumerable.Range(0, 256).Select(i => Linearize(i)).ToArray();
    private static readonly (double L, double A, double B)[] RefLabs = Refs.Select(r => RgbToLab(r.R, r.G, r.B)).ToArray();

    // 先估算字数，再左右交替尝试相邻字数。顺序影响同分时的选择和提前结束。
    private static readonly int[][] LengthOrders = [[2, 3, 4, 5], [3, 2, 4, 5], [4, 3, 5, 2], [5, 4, 3, 2]];

    // 仅同步匹配和复检复用固定尺寸数组。借出时清空槽位，同线程重入也不会改写外层的灰度和积分图。
    private sealed class MatchBuffers : IDisposable
    {
        [ThreadStatic] private static MatchBuffers? _idle;

        public readonly byte[] Gray = new byte[RegionWidth * RegionHeight];
        public readonly long[] Sum = new long[(RegionWidth + 1) * (RegionHeight + 1)];
        public readonly long[] Squares = new long[(RegionWidth + 1) * (RegionHeight + 1)];

        public static MatchBuffers? Rent(int width, int height)
        {
            if (width != RegionWidth || height != RegionHeight)
            {
                return null;
            }

            var buffers = _idle ?? new MatchBuffers();
            _idle = null;
            return buffers;
        }

        public void Dispose() => _idle = this;
    }

    /// <summary>「（左书名号）字形模板：化种匣种子文字行首标记，从 140×28 种子截图 x4~12 截取（9×23）。</summary>
    private static readonly MojangTemplate SeedMarkerTemplate = BuildSeedMarkerTemplate();

    /// <summary>颜色展示顺序，与 <see cref="Refs"/> 一致</summary>
    private static readonly string[] ColorOrder = Refs.Select(r => r.Name).ToArray();

    private static readonly Lazy<MojangMatch> LazyInstance = new(Load);

    public static MojangMatch Instance => LazyInstance.Value;

    /// <summary>
    /// 启动时预加载模板，避免首次识别时才触发加载（加载日志随启动输出）。
    /// </summary>
    public static void Preload()
    {
        _ = Instance;
    }

    /// <summary>模板是否已加载完成（供 UI 判断是否需要在后台等待加载）。</summary>
    public static bool IsLoaded => LazyInstance.IsValueCreated;

    private readonly Dictionary<(string Color, int Len), List<MojangTemplate>> _templatesByColorAndLen = [];

    private readonly Dictionary<string, MojangTemplate> _templatesByName = [];

    /// <summary>种子模式截断模板缓存：宽模板（&gt; <see cref="MaxSeedWidth"/>）首次进入种子模式时截断并缓存。</summary>
    private readonly ConcurrentDictionary<MojangTemplate, MojangTemplate> _seedTruncated = new();

    private readonly ILogger _logger;

    private MojangMatch() : this(App.GetLogger<MojangMatch>())
    {
    }

    internal MojangMatch(ILogger<MojangMatch> logger)
    {
        _logger = logger;
    }

    /// <summary>
    /// 获取全部模板清单（按颜色、交互名排序），供黑白名单编辑界面展示。
    /// </summary>
    public IReadOnlyList<MojangTemplateInfo> GetTemplateInfos()
    {
        return _templatesByColorAndLen.Values.SelectMany(list => list)
            .DistinctBy(t => (t.Name, t.Color))
            .OrderBy(t => Array.IndexOf(ColorOrder, t.Color))
            .ThenBy(t => t.Name, StringComparer.Ordinal)
            .Select(t => new MojangTemplateInfo(t.Name, t.Color, t.Len))
            .ToList();
    }

    /// <summary>
    /// 满背包自动加入黑名单：将 OCR 文本（背包名）与最近交互记录匹配，取匹配度最高者，
    /// 返回该物品对应的全部交互名（交互列表显示名，黑名单按此匹配）。
    /// 匹配度低于 <see cref="BagFullMinMatchRatio"/> 时视为未匹配，返回空。
    /// </summary>
    public IReadOnlyList<string> FindInteractNamesForBagFull(string text, IReadOnlyList<AutoPickRecordStore.PickRecord> recent)
        => FindInteractNamesForBagFull(text, recent, 0);

    internal IReadOnlyList<string> FindInteractNamesForBagFull(string text, IReadOnlyList<AutoPickRecordStore.PickRecord> recent, int consumed)
    {
        if (string.IsNullOrWhiteSpace(text) || recent.Count == 0)
        {
            return [];
        }

        var pureText = KeepChinese(text);
        if (pureText.Length == 0)
        {
            return [];
        }

        // 满包会写入全局名单。短名必须完整命中，长名仍允许 OCR 噪音，最高分有歧义时不写入。
        var bestBagName = string.Empty;
        var bestInteractName = string.Empty;
        var bestRatio = 0.0;
        var ambiguous = false;
        for (var i = 0; i < recent.Count; i++)
        {
            var r = recent[i];
            var bagName = KeepChinese(r.Name);
            if (bagName.Length < 2)
            {
                continue;
            }

            // 脚本已取走的旧记录只能凭完整名字补回，不能靠几个相同的字压过之后的新记录。
            var ratio = pureText.Contains(bagName, StringComparison.Ordinal)
                ? 1.0
                : i < consumed || bagName.Length == 2 ? 0.0 : MatchRatio(bagName, pureText);
            if (ratio > bestRatio + 1e-9)
            {
                bestRatio = ratio;
                bestBagName = r.Name;
                bestInteractName = r.InteractName;
                ambiguous = false;
            }
            else if (Math.Abs(ratio - bestRatio) <= 1e-9 && r.Name != bestBagName)
            {
                ambiguous = true;
            }
        }

        if (ambiguous || bestRatio < BagFullMinMatchRatio)
        {
            return [];
        }

        // 只有确有满包提示且已有候选时才核对其他已知背包名。相似前缀不能单独决定全局黑名单。
        var selected = KeepChinese(bestBagName);
        if (bestRatio < 1 && !MatchesWithOneOcrError(selected, pureText)) return [];
        // 「史莱姆清液」可能是「史莱姆凝液」错一字。近期出现的长名能解释提示时，不写入短名。
        if (bestRatio == 1 && recent.Count > 1)
        {
            foreach (var record in recent)
            {
                var other = KeepChinese(record.Name);
                if (other.Length == selected.Length + 1 && MatchesWithOneOcrError(other, pureText)) return [];
            }
        }
        foreach (var template in _templatesByName.Values)
        {
            var known = KeepChinese(string.IsNullOrEmpty(template.ItemName) ? template.Name : template.ItemName);
            if (known.Length < 2 || known == selected) continue;
            if (pureText.Contains(known, StringComparison.Ordinal)
                && (bestRatio < 1 || !selected.Contains(known, StringComparison.Ordinal)))
            {
                return [];
            }

            // 完整名字只排查能解释更多文字的长名。若只见过「铁块」，不能仅因库里有「白铁块」就拒绝它。
            if (bestRatio == 1 && (known.Length <= selected.Length
                || known.Length == selected.Length + 1 && known.Contains(selected, StringComparison.Ordinal))) continue;
            if (MatchesWithOneOcrError(known, pureText)) return [];
        }

        // 背包名与交互名可能不一致（如 背包名"螃蟹" 对应 交互名"黄金蟹/将军蟹/…"）：
        // 将本次交互记录的交互名与该背包名对应的全部交互名一并加入黑名单
        var names = new HashSet<string>();
        if (!string.IsNullOrEmpty(bestInteractName))
        {
            names.Add(bestInteractName);
        }

        if (!string.IsNullOrEmpty(bestBagName))
        {
            foreach (var n in FindInteractNamesByItemName(bestBagName))
            {
                names.Add(n);
            }
        }

        return names.ToList();
    }

    /// <summary>按背包名（itemName）反查全部交互名（Name）。</summary>
    public IReadOnlyList<string> FindInteractNamesByItemName(string itemName)
    {
        return _templatesByName.Values
            .Where(t => string.Equals(t.ItemName, itemName, StringComparison.Ordinal))
            .Select(t => t.Name)
            .Distinct()
            .ToList();
    }

    /// <summary>仅保留中文字符。</summary>
    private static string KeepChinese(string s)
    {
        if (string.IsNullOrEmpty(s))
        {
            return string.Empty;
        }

        if (s.AsSpan().IndexOfAnyExceptInRange('\u4e00', '\u9fff') < 0) return s;
        return new string(s.Where(c => c >= '\u4e00' && c <= '\u9fff').ToArray());
    }

    // 提示可带前后缀。在首个不相同的位置分别试一次漏字、错字，其余部分须全部相同。
    internal static bool MatchesWithOneOcrError(ReadOnlySpan<char> name, ReadOnlySpan<char> text)
    {
        if (name.Length < 3) return false;
        for (var i = 0; i <= text.Length - name.Length + 1; i++)
        {
            var window = text[i..];
            var prefix = name.CommonPrefixLength(window);
            if (prefix >= name.Length - 1) return true;
            var rest = name[(prefix + 1)..];
            if (window[prefix..].StartsWith(rest) || window[(prefix + 1)..].StartsWith(rest)) return true;
        }

        return false;
    }

    /// <summary>子串匹配比例：part 在 text 中滑动，取任意窗口内最长连续匹配字符数 / part 长度。</summary>
    private static double MatchRatio(string part, string text)
    {
        if (string.IsNullOrEmpty(part) || string.IsNullOrEmpty(text) || part.Length > text.Length)
        {
            return 0;
        }

        var len = part.Length;
        var maxMatch = 0;
        for (var i = 0; i <= text.Length - len; i++)
        {
            var match = 0;
            for (var j = 0; j < len; j++)
            {
                // 不连续时清零，统计的是"最长连续匹配段"，而非跨窗口累计
                match = text[i + j] == part[j] ? match + 1 : 0;
                if (match > maxMatch)
                {
                    maxMatch = match;
                }
            }
        }

        return (double)maxMatch / len;
    }

    /// <summary>
    /// 计算 F 键右侧文字识别区域（1080p 坐标按 scale 缩放，供识别与自动截图裁剪共用）。
    /// </summary>
    public Rect GetTextRegion(Region fKeyRegion, double scale)
    {
        var centerY = fKeyRegion.Y + fKeyRegion.Height / 2;
        return new Rect(
            fKeyRegion.X + (int)(TextLeftOffset * scale),
            centerY - (int)(RegionHeight / 2.0 * scale),
            (int)(RegionWidth * scale),
            (int)(RegionHeight * scale));
    }

    /// <summary>
    /// 最近未知识别区域截图队列（BGR 副本 140×26，最新在队尾），供自动截图复用；
    /// 容量随配置稳定次数变化，最多保留最近 N 张。取走即清空。
    /// </summary>
    private readonly Queue<Mat> _unknownRois = [];

    /// <summary>
    /// 计算自动截图保存区域（140×26，与模板素材规格一致；为识别区域上下各内缩 1px）。
    /// </summary>
    private static Rect GetScreenshotRegion(Region fKeyRegion, double scale)
    {
        var centerY = fKeyRegion.Y + fKeyRegion.Height / 2;
        return new Rect(
            fKeyRegion.X + (int)(TextLeftOffset * scale),
            centerY - (int)(ScreenshotHeight / 2.0 * scale),
            (int)(RegionWidth * scale),
            (int)(ScreenshotHeight * scale));
    }

    /// <summary>
    /// 裁剪自动截图保存区域（BGR 副本 140×26）；区域越界返回 null。
    /// </summary>
    private Mat? GetScreenshotRoi(Mat srcMat, Region fKeyRegion, double scale)
    {
        var rect = GetScreenshotRegion(fKeyRegion, scale);
        if (rect.X < 0 || rect.Y < 0 || rect.X + rect.Width > srcMat.Width || rect.Y + rect.Height > srcMat.Height)
        {
            return null;
        }

        using var roi = new Mat(srcMat, rect);
        return roi.Channels() == 4 ? roi.CvtColor(ColorConversionCodes.BGRA2BGR) : roi.Clone();
    }

    /// <summary>
    /// 取走最近 count 张未知识别区域截图（最旧在前、最新在最后，调用方负责释放）；不足 count 张时返回实际数量。
    /// </summary>
    public List<Mat> TakeUnknownRois(int count)
    {
        var rois = new List<Mat>(count);
        while (rois.Count < count && _unknownRois.Count > 0)
        {
            rois.Add(_unknownRois.Dequeue());
        }

        return rois;
    }

    /// <summary>清空未知识别区域截图缓存。</summary>
    private void ClearUnknownRois()
    {
        while (_unknownRois.Count > 0)
        {
            _unknownRois.Dequeue().Dispose();
        }
    }

    /// <summary>
    /// 计算两张区域截图互相的匹配度（最大 NCC）：颜色以第一张判定为准，第二张按该颜色灰度化后与第一张比较；
    /// 尺寸不一致时先缩放到第一张尺寸。用于自动截图"稳定帧"校验（同一物品不同帧截图应高度相似）。
    /// </summary>
    public double GetSimilarity(Mat a, Mat b)
    {
        using var bgrA = a.Channels() == 4
            ? a.CvtColor(ColorConversionCodes.BGRA2BGR)
            : a.Clone();
        using var bgrB = b.Channels() == 4
            ? b.CvtColor(ColorConversionCodes.BGRA2BGR)
            : b.Clone();
        var (grayA, colorIndex, _, _, _) = ToGray(bgrA);

        byte[] grayB;
        if (bgrB.Width == bgrA.Width && bgrB.Height == bgrA.Height)
        {
            grayB = ToGrayByColor(bgrB, colorIndex);
        }
        else
        {
            using var resized = ResizeHelper.ResizeTo(bgrB, bgrA.Width, bgrA.Height);
            grayB = ToGrayByColor(resized, colorIndex);
        }

        var (sumI, sumI2) = BuildIntegral(grayA, bgrA.Width, bgrA.Height);
        var c = CropTemplate(grayB, bgrA.Width, bgrA.Height);
        var template = new MojangTemplate
        {
            Name = string.Empty,
            Color = string.Empty,
            ItemName = string.Empty,
            Gray = c.Gray,
            Width = c.Width,
            Height = bgrA.Height,
            Len = 0,
            MeanT = c.MeanT,
            VarT = c.VarT,
            NonZero = c.NonZero,
        };

        var (score, _, _) = NccMax(grayA, sumI, sumI2, bgrA.Width, bgrA.Height, template);
        return score;
    }

    /// <summary>
    /// 颜色判定：返回区域图的主颜色索引（0灰/1绿/2蓝/3紫/4白，与 <see cref="Refs"/> 一致）。
    /// </summary>
    public int GetColorIndex(Mat srcBgr)
    {
        using var converted = srcBgr.Channels() == 4 ? srcBgr.CvtColor(ColorConversionCodes.BGRA2BGR) : null;
        using var pixels = new Mat<Vec3b>(converted ?? srcBgr);
        return JudgeColor(pixels.GetIndexer(), pixels.Width, pixels.Height).ColorIndex;
    }

    /// <summary>
    /// 在指定目录中查找与候选截图重复的已有图片。
    /// 已有图片按候选图判定的颜色灰度化后与候选图计算最大 NCC，任一 ≥ 阈值即视为重复。
    /// 尺寸不一致的已有图先缩放到候选图尺寸再比较。
    /// </summary>
    /// <param name="srcBgr">候选截图（BGR/BGRA，按自身颜色灰度化）</param>
    /// <param name="dirPath">目标颜色目录</param>
    /// <param name="threshold">匹配阈值</param>
    /// <returns>是否存在重复图片</returns>
    public bool FindDuplicate(Mat srcBgr, string dirPath, double threshold)
    {
        using var bgr = srcBgr.Channels() == 4
            ? srcBgr.CvtColor(ColorConversionCodes.BGRA2BGR)
            : srcBgr.Clone();
        var (gray, colorIndex, _, _, _) = ToGray(bgr);

        if (!Directory.Exists(dirPath))
        {
            return false;
        }

        var (sumI, sumI2) = BuildIntegral(gray, bgr.Width, bgr.Height);
        foreach (var file in Directory.EnumerateFiles(dirPath, "*.png"))
        {
            try
            {
                using var mat = new Mat(file, ImreadModes.Color);
                if (mat.Empty())
                {
                    continue;
                }

                using var dupBgr = mat.Channels() == 4
                    ? mat.CvtColor(ColorConversionCodes.BGRA2BGR)
                    : mat.Clone();
                using var resized = ResizeHelper.ResizeTo(dupBgr, bgr.Width, bgr.Height);
                var dupGray = ToGrayByColor(resized, colorIndex);
                var c = CropTemplate(dupGray, resized.Width, resized.Height);
                var template = new MojangTemplate
                {
                    Name = string.Empty,
                    Color = string.Empty,
                    ItemName = string.Empty,
                    Gray = c.Gray,
                    Width = c.Width,
                    Height = resized.Height,
                    Len = 0,
                    MeanT = c.MeanT,
                    VarT = c.VarT,
                    NonZero = c.NonZero,
                };

                var (score, _, _) = NccMax(gray, sumI, sumI2, bgr.Width, bgr.Height, template);
                if (score >= threshold)
                {
                    return true;
                }
            }
            catch (Exception e)
            {
                _logger.LogDebug(e, "自动截图去重比较跳过图片：{File}", file);
            }
        }

        return false;
    }

    /// <summary>
    /// 识别 F 键右侧文字区域对应的物品。
    /// </summary>
    /// <param name="srcMat">捕获区域源图（BGR）</param>
    /// <param name="fKeyRegion">F 键识别结果区域</param>
    /// <param name="scale">分辨率缩放系数</param>
    /// <param name="cacheUnknownRoi">识别为未知时是否缓存区域截图（供自动截图复用，默认缓存）</param>
    /// <returns>识别结果；未识别到或区域越界返回 null</returns>
    public MojangMatchResult? Match(Mat srcMat, Region fKeyRegion, double scale, bool cacheUnknownRoi = true)
    {
        var rect = GetTextRegion(fKeyRegion, scale);

        var minScore = MinScore;
        if (double.IsPositiveInfinity(minScore) || rect.X < 0 || rect.Y < 0
            || rect.X + rect.Width > srcMat.Width || rect.Y + rect.Height > srcMat.Height)
        {
            ClearUnknownRois();
            return null;
        }

        using var roiMat = new Mat(srcMat, rect);
        using var converted = roiMat.Channels() == 4 ? roiMat.CvtColor(ColorConversionCodes.BGRA2BGR) : null;
        var bgrMat = converted ?? roiMat;
        var width = rect.Width;
        var height = rect.Height;
        using var buffers = MatchBuffers.Rent(width, height);
        var (gray, colorIndex, judgeMs, grayMs, maxX) = ToGray(bgrMat, buffers?.Gray);
        var colorName = Refs[colorIndex].Name;

        // 用 V>=65% 像素的最大 x 估算字数
        var estLen = maxX <= 65 ? 2 : maxX <= 94 ? 3 : maxX <= 122 ? 4 : 5;

        var lens = LengthOrders[estLen - 2];
        var (sumI, sumI2) = BuildIntegral(gray, width, height, buffers);

        // 种子模式：检测行首「（化种匣下白色物品种子样式）
        var isSeed = IsSeedMarker(gray, sumI, sumI2, width, height);

        var nccStart = Stopwatch.GetTimestamp();
        MojangTemplate? best = null;
        var bestScore = -1.0;
        var bestDx = 0;
        var bestDy = 0;
        var matchedCount = 0;

        // 正常模式：按估算字数逐类匹配，x 方向固定对齐（截图与模板 x 相同）
        void MatchNormal()
        {
            foreach (var len in lens)
            {
                if (!_templatesByColorAndLen.TryGetValue((colorName, len), out var list) || list.Count == 0)
                {
                    continue;
                }

                // 识别完当前字数类后，若该类最高分已达标则提前退出
                var lenBestScore = -1.0;
                foreach (var t in list)
                {
                    var (score, dx, dy) = NccMax(gray, sumI, sumI2, width, height, t);
                    matchedCount++;
                    if (score > lenBestScore)
                    {
                        lenBestScore = score;
                    }

                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = t;
                        bestDx = dx;
                        bestDy = dy;
                    }
                }

                if (lenBestScore > minScore)
                {
                    break;
                }
            }
        }

        // 种子模式：材料名被「右移约 18px 且字数估算失效（整行含「」的种子），跨字数按固定偏移扫描
        void MatchSeed()
        {
            for (var len = 2; len <= 5; len++)
            {
                if (!_templatesByColorAndLen.TryGetValue((colorName, len), out var list) || list.Count == 0)
                {
                    continue;
                }

                var lenBestScore = -1.0;
                foreach (var t in list)
                {
                    var st = GetSeedTemplate(t);
                    var (score, dx, dy) = NccSeed(gray, sumI, sumI2, width, height, st);
                    matchedCount++;
                    if (score > lenBestScore)
                    {
                        lenBestScore = score;
                    }

                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = t;
                        bestDx = dx;
                        bestDy = dy;
                    }
                }

                if (lenBestScore > minScore)
                {
                    break;
                }
            }
        }

        if (isSeed)
        {
            MatchSeed();
            if (bestScore < minScore)
            {
                MatchNormal(); // 种子模式未达标时回退正常匹配，避免「误判导致正常物品漏识别
            }
        }
        else
        {
            MatchNormal();
        }

        var nccMs = Stopwatch.GetElapsedTime(nccStart).TotalMilliseconds;

        if (best is null || bestScore < minScore)
        {
            if (TaskContext.Instance().Config.AutoPickConfig.TestModeEnabled
                || TaskContext.Instance().Config.AutoPickConfig.PickLogLevel >= 2)
            {
                _logger.LogInformation(
                    "莫版测试未识别到：颜色={Color} 估算字数={EstLen} 种子模式={IsSeed} 最高分={BestScore:F3} 判定={JudgeMs:F2}ms 灰度={GrayMs:F2}ms NCC={NccMs:F2}ms 模板={TemplateCount}",
                    colorName, estLen, isSeed, best is null ? 0 : bestScore, judgeMs, grayMs, nccMs, matchedCount);
            }

            // 识别为未知：缓存本帧截图区域（140×26，与模板素材规格一致）供自动截图复用，只保留最近 N 张（N=配置稳定次数，至少 1）
            if (cacheUnknownRoi)
            {
                var roi = GetScreenshotRoi(srcMat, fKeyRegion, scale);
                if (roi is not null)
                {
                    var capacity = Math.Max(1, TaskContext.Instance().Config.AutoPickConfig.AutoScreenshotStreak);
                    _unknownRois.Enqueue(roi);
                    while (_unknownRois.Count > capacity)
                    {
                        _unknownRois.Dequeue().Dispose();
                    }
                }
            }

            return null;
        }

        var templateRect = new Rect(rect.X + bestDx, rect.Y + bestDy, best.Width, best.Height);
        return new MojangMatchResult(best.Name, best.ItemName, bestScore, rect, templateRect,
            judgeMs, grayMs, nccMs, matchedCount, colorIndex);
    }

    /// <summary>
    /// 二次确认：对已有确认帧使用和首帧相同的识别规则，并核实胜出的交互名与颜色。
    /// </summary>
    /// <param name="srcMat">重新截图的捕获区域源图（BGR）</param>
    /// <param name="fKeyRegion">重新检测到的 F 键区域</param>
    /// <param name="scale">分辨率缩放系数</param>
    /// <param name="name">第一次匹配到的模板名（交互名）</param>
    /// <param name="colorIndex">第一次判定的颜色索引</param>
    /// <returns>确认帧是否仍然选中同一物品</returns>
    public bool ConfirmMatch(Mat srcMat, Region fKeyRegion, double scale, string name, int colorIndex)
        => ConfirmRow(srcMat, fKeyRegion, scale, name, colorIndex).HasValue;

    internal MojangMatchResult? ConfirmRow(Mat srcMat, Region fKeyRegion, double scale, string name, int colorIndex)
    {
        // 只检查首帧同名模板会漏掉同名异色的另一张模板，也可能放过分数达标但已经换行的相似物品。
        var current = Match(srcMat, fKeyRegion, scale, cacheUnknownRoi: false);
        return SameTarget(current, name, colorIndex, MinScore) ? current : null;
    }

    // 复检独立保留正向达标条件。NaN 和任意分数比较时，小于和大于等于都会返回 false。
    internal static bool SameTarget(MojangMatchResult? current, string name, int colorIndex, double threshold)
        => threshold is > 0 and <= 1 && current is { } row && row.Score >= threshold
            && row.Name == name && row.ColorIndex == colorIndex;

    /// <summary>
    /// 使用指定颜色做灰度化（不重新判定颜色）。
    /// </summary>
    private static byte[] ToGrayByColor(Mat bgrMat, int colorIndex, byte[]? destination = null)
    {
        using var pixels = new Mat<Vec3b>(bgrMat);
        return ConvertToGray(pixels.GetIndexer(), pixels.Width, pixels.Height, colorIndex, destination);
    }

    private static byte[] ConvertToGray(MatIndexer<Vec3b> indexer, int w, int h, int colorIndex, byte[]? destination)
    {
        var gray = destination ?? new byte[w * h];
        var refLab = RefLabs[colorIndex];
        for (var y = 0; y < h; y++)
        {
            var rowOffset = y * w;
            for (var x = 0; x < w; x++)
            {
                var px = indexer[y, x];
                var b = px.Item0;
                var g = px.Item1;
                var r = px.Item2;
                var v = Max3(b, g, r);
                if (v < VoteMinV)
                {
                    gray[rowOffset + x] = 0;
                    continue;
                }

                var lab = LinearRgbToLab(LinearRgb[r], LinearRgb[g], LinearRgb[b]);
                var dE = LabDist(lab, refLab);
                gray[rowOffset + x] = (byte)(Math.Clamp(1.0 - dE / T, 0.0, 1.0) * 255.0);
            }
        }

        return gray;
    }

    /// <summary>
    /// 颜色判定 + 灰度化。与预处理脚本（autopick_preprocess.py）保持完全一致。
    /// </summary>
    private static (byte[] Gray, int ColorIndex, double JudgeMs, double GrayMs, int MaxX) ToGray(Mat bgrMat, byte[]? destination = null)
    {
        var start = Stopwatch.GetTimestamp();
        // 用强类型索引器按实际行距读 ROI，两次遍历共用一个 Mat 头，避免通用索引器的逐像素分配。
        using var pixels = new Mat<Vec3b>(bgrMat);
        var indexer = pixels.GetIndexer();
        var w = pixels.Width;
        var h = pixels.Height;
        var (colorIndex, maxX, count) = JudgeColor(indexer, w, h);
        var judgeMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        if (count == 0)
        {
            var empty = destination ?? new byte[w * h];
            if (destination != null)
            {
                Array.Clear(empty);
            }
            return (empty, 0, judgeMs, 0, 0);
        }

        start = Stopwatch.GetTimestamp();
        var gray = ConvertToGray(indexer, w, h, colorIndex, destination);
        return (gray, colorIndex, judgeMs, Stopwatch.GetElapsedTime(start).TotalMilliseconds, maxX);
    }

    private static (int ColorIndex, int MaxX, int Count) JudgeColor(MatIndexer<Vec3b> indexer, int w, int h)
    {
        // V 只有 166..255 共 90 种亮度。按桶累计原始 RGB 和，避免复制三个通道、排序、再次筛选像素。
        Span<(int Count, long R, long G, long B)> bins = stackalloc (int, long, long, long)[256 - VoteMinV];
        bins.Clear();
        var count = 0;
        var maxX = 0;
        for (var y = 0; y < h; y++)
        {
            for (var x = 0; x < w; x++)
            {
                var px = indexer[y, x];
                var v = Max3(px.Item0, px.Item1, px.Item2);
                if (v < VoteMinV)
                {
                    continue;
                }

                ref var bin = ref bins[v - VoteMinV];
                bin.Count++;
                bin.R += px.Item2;
                bin.G += px.Item1;
                bin.B += px.Item0;
                count++;
                maxX = Math.Max(maxX, x);
            }
        }

        if (count == 0)
        {
            return (0, 0, 0);
        }

        // 保留原 70% 分位的线性插值。同一亮度必须整桶保留，不能直接截取固定数量的像素。
        var idx = 0.7 * (count - 1);
        var lower = (int)Math.Floor(idx);
        var upper = (int)Math.Ceiling(idx);
        var seen = 0;
        var lo = -1;
        var hi = -1;
        for (var i = 0; i < bins.Length; i++)
        {
            seen += bins[i].Count;
            if (lo < 0 && seen > lower)
            {
                lo = i + VoteMinV;
            }
            if (seen > upper)
            {
                hi = i + VoteMinV;
                break;
            }
        }

        var threshold = lo + (idx - lower) * (hi - lo);
        double sumR = 0, sumG = 0, sumB = 0;
        var cnt = 0;
        for (var i = bins.Length - 1; i + VoteMinV >= threshold; i--)
        {
            sumR += bins[i].R;
            sumG += bins[i].G;
            sumB += bins[i].B;
            cnt += bins[i].Count;
        }

        var coreLab = RgbToLab(sumR / cnt, sumG / cnt, sumB / cnt);
        var colorIndex = 0;
        var minDist = double.MaxValue;
        for (var i = 0; i < RefLabs.Length; i++)
        {
            var d = LabDist(coreLab, RefLabs[i]);
            if (d < minDist)
            {
                minDist = d;
                colorIndex = i;
            }
        }
        return (colorIndex, maxX, count);
    }

    /// <summary>在截图灰度图上滑动模板（仅 y 方向，x 方向固定对齐），返回最大 NCC 及其位置。</summary>
    private static (double Score, int Dx, int Dy) NccMax(byte[] img, long[] sumI, long[] sumI2, int imgW, int imgH, MojangTemplate t)
    {
        var dxMax = imgW - t.Width + 1;
        var dyMax = imgH - t.Height + 1;
        if (dxMax <= 0 || dyMax <= 0)
        {
            return (0, 0, 0);
        }

        // x 方向固定对齐（截图与模板 x 相同），仅 y 方向上下滑动
        var best = -1.0;
        var bestDy = 0;
        if (imgW == RegionWidth && imgH == RegionHeight && t.Height == ScreenshotHeight)
        {
            // 140×28 中的 26 行模板只有三个纵向位置。一次读取非零点，同时累加三组整数点积。
            // 单组最大 140×26×255² < int.MaxValue。仍按原次序算分，平分时保留靠上位置。
            Span<int> dots = stackalloc int[3] { 0, 0, 0 };
            foreach (var point in t.NonZero)
            {
                var offset = point.Offset;
                dots[0] += img[offset] * point.Gray;
                dots[1] += img[offset + RegionWidth] * point.Gray;
                dots[2] += img[offset + 2 * RegionWidth] * point.Gray;
            }

            for (var dy = 0; dy < dots.Length; dy++)
            {
                var score = NccScore(sumI, sumI2, imgW, t, 0, dy, dots[dy]);
                if (score > best)
                {
                    best = score;
                    bestDy = dy;
                }
            }
            return (best, 0, bestDy);
        }

        for (var dy = 0; dy < dyMax; dy++)
        {
            var s = NccAt(img, sumI, sumI2, imgW, t, 0, dy);
            if (s > best)
            {
                best = s;
                bestDy = dy;
            }
        }

        return (best, 0, bestDy);
    }

    /// <summary>在 (dx, dy) 位置计算模板与截图窗口的归一化互相关（NCC）。窗口和/平方和由积分图 O(1) 查询。</summary>
    private static double NccAt(byte[] img, long[] sumI, long[] sumI2, int imgW, MojangTemplate t, int dx, int dy)
    {
        double sumIT = 0;
        var origin = dy * imgW + dx;
        foreach (var point in t.NonZero)
        {
            sumIT += img[origin + point.GetOffset(imgW)] * point.Gray;
        }

        return NccScore(sumI, sumI2, imgW, t, dx, dy, sumIT);
    }

    private static double NccScore(long[] sumI, long[] sumI2, int imgW, MojangTemplate t, int dx, int dy, double sumIT)
    {
        var n = t.Width * t.Height;
        var sI = (double)WindowSum(sumI, imgW, dx, dy, t.Width, t.Height);
        var sI2 = (double)WindowSum(sumI2, imgW, dx, dy, t.Width, t.Height);

        var meanI = sI / n;
        var numerator = sumIT - n * meanI * t.MeanT;
        var denom = Math.Sqrt((sI2 - n * meanI * meanI) * t.VarT);
        if (denom < 1e-9)
        {
            return 0;
        }

        return numerator / denom;
    }

    /// <summary>
    /// 检测截图是否处于化种匣种子模式：行首 x4~12 出现「字形（用「模板做 NCC），
    /// 且「两侧（x0~3、x13~17）无文字笔画（种子文字自 x18 起，普通文字 x0 起即有笔画）。
    /// </summary>
    private static bool IsSeedMarker(byte[] gray, long[] sumI, long[] sumI2, int w, int h)
    {
        // 「 两侧为空是必要条件。普通物品行首已有文字时可省去标记模板的滑动匹配。
        if (w < 18 || h < SeedMarkerTemplate.Height)
        {
            return false;
        }

        var limitY = Math.Min(26, h);
        for (var y = 0; y < limitY; y++)
        {
            var row = y * w;
            for (var x = 0; x < 4; x++)
            {
                if (gray[row + x] > 0)
                {
                    return false;
                }
            }

            for (var x = 13; x < 18; x++)
            {
                if (gray[row + x] > 0)
                {
                    return false;
                }
            }
        }

        for (var dy = 0; dy <= h - SeedMarkerTemplate.Height; dy++)
        {
            for (var dx = SeedMarkerDxMin; dx <= SeedMarkerDxMax; dx++)
            {
                if (NccAt(gray, sumI, sumI2, w, SeedMarkerTemplate, dx, dy) >= SeedMarkerMinScore)
                {
                    return true;
                }
            }
        }

        return false;
    }

    /// <summary>
    /// 种子模式匹配：材料名被「右移约 18px，按固定偏移（<see cref="SeedDxMin"/>~<see cref="SeedDxMax"/>）
    /// 扫描 x 方向（y 方向沿用上下滑动），返回最大 NCC 及其位置。
    /// </summary>
    private static (double Score, int Dx, int Dy) NccSeed(byte[] img, long[] sumI, long[] sumI2, int imgW, int imgH, MojangTemplate t)
    {
        var dyMax = imgH - t.Height + 1;
        if (dyMax <= 0)
        {
            return (0, 0, 0);
        }

        var best = -1.0;
        var bestDx = 0;
        var bestDy = 0;
        for (var dx = SeedDxMin; dx <= SeedDxMax; dx++)
        {
            if (dx + t.Width > imgW)
            {
                continue;
            }

            for (var dy = 0; dy < dyMax; dy++)
            {
                var s = NccAt(img, sumI, sumI2, imgW, t, dx, dy);
                if (s > best)
                {
                    best = s;
                    bestDx = dx;
                    bestDy = dy;
                }
            }
        }

        return (best, bestDx, bestDy);
    }

    /// <summary>获取种子模式用模板：宽模板（&gt; <see cref="MaxSeedWidth"/>）返回截断到 102px 的缓存变体，否则返回原模板。</summary>
    private MojangTemplate GetSeedTemplate(MojangTemplate t)
    {
        if (t.Width <= MaxSeedWidth)
        {
            return t;
        }

        return _seedTruncated.GetOrAdd(t, static template => BuildTruncated(template, MaxSeedWidth));
    }

    /// <summary>将模板截断到指定宽度（保留左侧 maxWidth 列）并重算统计量与非零列表。</summary>
    private static MojangTemplate BuildTruncated(MojangTemplate t, int maxWidth)
    {
        var w = Math.Min(t.Width, maxWidth);
        var gray = new byte[w * t.Height];
        for (var y = 0; y < t.Height; y++)
        {
            Array.Copy(t.Gray, y * t.Width, gray, y * w, w);
        }

        double sumT = 0, sumT2 = 0;
        foreach (var v in gray)
        {
            sumT += v;
            sumT2 += v * v;
        }

        var meanT = sumT / gray.Length;
        return new MojangTemplate
        {
            Name = t.Name,
            Color = t.Color,
            ItemName = t.ItemName,
            Gray = gray,
            Width = w,
            Height = t.Height,
            Len = t.Len,
            MeanT = meanT,
            VarT = sumT2 - gray.Length * meanT * meanT,
            NonZero = BuildNonZero(gray, w, t.Height),
        };
    }

    /// <summary>构建「（左书名号）字形模板：从化种匣种子截图（140×28 白色文字）行首 x4~12 截取的 9×23 像素。</summary>
    private static MojangTemplate BuildSeedMarkerTemplate()
    {
        byte[] gray =
        [
            0, 0, 0, 0, 0, 0, 0, 0, 0,
            138, 225, 225, 225, 225, 225, 225, 204, 0,
            182, 255, 255, 255, 255, 255, 255, 233, 13,
            182, 255, 255, 242, 138, 129, 129, 111, 0,
            182, 255, 255, 209, 0, 0, 0, 0, 0,
            182, 255, 255, 194, 0, 0, 0, 0, 0,
            182, 255, 255, 194, 0, 0, 0, 0, 0,
            182, 255, 255, 194, 0, 0, 0, 0, 0,
            182, 255, 255, 194, 0, 0, 0, 0, 0,
            182, 255, 255, 194, 0, 0, 0, 0, 0,
            182, 255, 255, 194, 0, 0, 0, 0, 0,
            182, 255, 255, 194, 0, 0, 0, 0, 0,
            182, 255, 255, 194, 0, 0, 0, 0, 0,
            182, 255, 255, 194, 0, 0, 0, 0, 0,
            182, 255, 255, 194, 0, 0, 0, 0, 0,
            182, 255, 255, 194, 0, 0, 0, 0, 0,
            182, 255, 255, 194, 0, 0, 0, 0, 0,
            182, 255, 255, 194, 0, 0, 0, 0, 0,
            182, 255, 255, 194, 0, 0, 0, 0, 0,
            182, 255, 255, 194, 0, 0, 0, 0, 0,
            182, 255, 255, 194, 0, 0, 0, 0, 0,
            182, 255, 255, 194, 0, 0, 0, 0, 0,
            182, 255, 255, 194, 0, 0, 0, 0, 0,
        ];

        double sumT = 0, sumT2 = 0;
        foreach (var v in gray)
        {
            sumT += v;
            sumT2 += v * v;
        }

        var meanT = sumT / gray.Length;
        return new MojangTemplate
        {
            Name = string.Empty,
            Color = string.Empty,
            ItemName = string.Empty,
            Gray = gray,
            Width = 9,
            Height = 23,
            Len = 0,
            MeanT = meanT,
            VarT = sumT2 - gray.Length * meanT * meanT,
            NonZero = BuildNonZero(gray, 9, 23),
        };
    }

    /// <summary>构建灰度图的求和积分图与平方和积分图（尺寸 (h+1)x(w+1)）。</summary>
    private static (long[] SumI, long[] SumI2) BuildIntegral(byte[] img, int w, int h, MatchBuffers? buffers = null)
    {
        var stride = w + 1;
        // 固定尺寸复用时，首行和首列始终为零，其余元素每次都覆盖。
        var sumI = buffers?.Sum ?? new long[(h + 1) * stride];
        var sumI2 = buffers?.Squares ?? new long[(h + 1) * stride];
        for (var y = 0; y < h; y++)
        {
            var rowOffset = y * w;
            var cur = y * stride;
            var next = (y + 1) * stride;
            long sum = 0, squares = 0;
            for (var x = 0; x < w; x++)
            {
                var v = img[rowOffset + x];
                sum += v;
                squares += v * v;
                sumI[next + x + 1] = sum + sumI[cur + x + 1];
                sumI2[next + x + 1] = squares + sumI2[cur + x + 1];
            }
        }

        return (sumI, sumI2);
    }

    /// <summary>积分图窗口求和：区域 [x0, x0+w) x [y0, y0+h)。</summary>
    private static long WindowSum(long[] integral, int imgW, int x0, int y0, int w, int h)
    {
        var stride = imgW + 1;
        var a = integral[y0 * stride + x0];
        var b = integral[y0 * stride + x0 + w];
        var c = integral[(y0 + h) * stride + x0];
        var d = integral[(y0 + h) * stride + x0 + w];
        return d - b - c + a;
    }

    private static double Linearize(double channel)
    {
        var v = channel / 255.0;
        return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4);
    }

    // 平均色可能含小数，只给原始字节通道查表。
    private static (double L, double A, double B) RgbToLab(double r, double g, double b)
        => LinearRgbToLab(Linearize(r), Linearize(g), Linearize(b));

    private static (double L, double A, double B) LinearRgbToLab(double linR, double linG, double linB)
    {
        var x = 0.4124564 * linR + 0.3575761 * linG + 0.1804375 * linB;
        var y = 0.2126729 * linR + 0.7151522 * linG + 0.0721750 * linB;
        var z = 0.0193339 * linR + 0.1191920 * linG + 0.9503041 * linB;

        const double xn = 0.95047, yn = 1.0, zn = 1.08883;
        var fx = LabF(x / xn);
        var fy = LabF(y / yn);
        var fz = LabF(z / zn);

        var L = 116.0 * fy - 16.0;
        var a = 500.0 * (fx - fy);
        var bb = 200.0 * (fy - fz);
        return (L, a, bb);
    }

    private static double LabF(double t)
    {
        const double d = 6.0 / 29.0;
        return t > d * d * d ? Math.Cbrt(t) : t / (3.0 * d * d) + 4.0 / 29.0;
    }

    private static double LabDist((double L, double A, double B) a, (double L, double A, double B) b)
    {
        var dL = a.L - b.L;
        var da = a.A - b.A;
        var db = a.B - b.B;
        return Math.Sqrt(dL * dL + da * da + db * db);
    }

    private static int Max3(byte a, byte b, byte c) => Math.Max(a, Math.Max(b, c));

    private static MojangMatch Load()
    {
        var assetsDir = Global.Absolute(@"GameTask\AutoPick\Assets");
        var binPath = Path.Combine(assetsDir, "莫版模板.bin");
        MojangMatch matcher;
        if (File.Exists(binPath))
        {
            matcher = LoadFromBin(binPath);
        }
        else
        {
            matcher = LoadFromJsonAndPng(Path.Combine(assetsDir, "莫版模板"));
        }

        // 内置模板加载完成后，追加加载用户额外模板（同名时用户模板优先）
        LoadFromExtraFolder(matcher);
        return matcher;
    }

    private static MojangMatch LoadFromBin(string binPath)
    {
        var matcher = new MojangMatch();
        using var fs = File.OpenRead(binPath);
        using var br = new BinaryReader(fs);
        if (br.ReadInt32() != BinMagic || br.ReadInt32() != 1)
        {
            return matcher;
        }

        var count = br.ReadInt32();
        for (var i = 0; i < count; i++)
        {
            var name = ReadString(br);
            var color = ReadString(br);
            var itemName = ReadString(br);
            var len = br.ReadInt32();
            var width = br.ReadInt32();
            var height = br.ReadInt32();
            var gray = br.ReadBytes(width * height);
            var c = CropTemplate(gray, width, height);
            var template = new MojangTemplate
            {
                Name = name,
                Color = color,
                ItemName = itemName,
                Gray = c.Gray,
                Width = c.Width,
                Height = height,
                Len = len,
                MeanT = c.MeanT,
                VarT = c.VarT,
                NonZero = c.NonZero,
            };

            AddTemplate(matcher, template);
        }

        LogLoaded(matcher);
        return matcher;
    }

    private static MojangMatch LoadFromJsonAndPng(string baseDir)
    {
        var matcher = new MojangMatch();
        var jsonPath = Path.Combine(baseDir, "templates.json");
        if (!File.Exists(jsonPath))
        {
            return matcher;
        }

        var entries = JsonSerializer.Deserialize<List<TemplateEntry>>(File.ReadAllText(jsonPath)) ?? [];
        foreach (var e in entries)
        {
            var imgPath = Path.Combine(baseDir, e.File.Replace('/', Path.DirectorySeparatorChar));
            if (!File.Exists(imgPath))
            {
                continue;
            }

            using var mat = new Mat(imgPath, ImreadModes.Grayscale);
            byte[] gray = new byte[mat.Rows * mat.Cols];
            mat.GetArray<byte>(out gray);

            var c = CropTemplate(gray, mat.Cols, mat.Rows);
            var template = new MojangTemplate
            {
                Name = e.Name,
                Color = e.Color,
                ItemName = e.ItemName,
                Gray = c.Gray,
                Width = c.Width,
                Height = mat.Rows,
                Len = e.Len > 0 ? e.Len : Math.Min(e.Name.Length, 5),
                MeanT = c.MeanT,
                VarT = c.VarT,
                NonZero = c.NonZero,
            };

            AddTemplate(matcher, template);
        }

        LogLoaded(matcher);
        return matcher;
    }

    /// <summary>
    /// 加载用户额外模板：递归扫描 <see cref="ExtraTemplateDir"/> 下全部 PNG，
    /// 处理方式与 generate_templates.py 一致（尺寸校验、颜色判定、灰度化、文件名归一化）。
    /// 与内置模板同名（同颜色、同字数）时以用户模板为准（覆盖）。
    /// </summary>
    private static void LoadFromExtraFolder(MojangMatch matcher)
    {
        var dir = Global.Absolute(ExtraTemplateDir);
        if (!Directory.Exists(dir))
        {
            return;
        }

        var logger = App.GetLogger<MojangMatch>();
        var loaded = 0;
        var skipped = 0;
        foreach (var file in Directory.EnumerateFiles(dir, "*.png", SearchOption.AllDirectories)
                     .OrderBy(f => f, StringComparer.Ordinal))
        {
            try
            {
                if (TryLoadExtraTemplate(matcher, file))
                {
                    loaded++;
                }
                else
                {
                    skipped++;
                }
            }
            catch (Exception e)
            {
                logger.LogDebug(e, "额外模板加载失败：{File}", file);
                skipped++;
            }
        }

        if (loaded > 0 || skipped > 0)
        {
            logger.LogInformation("额外模板加载完成：{Loaded} 个，跳过 {Skipped} 个（{Dir}）", loaded, skipped, dir);
        }
    }

    /// <summary>加载单个额外模板 PNG（彩色图，自动做颜色判定与灰度化），返回是否成功加入。</summary>
    private static bool TryLoadExtraTemplate(MojangMatch matcher, string filePath)
    {
        using var mat = new Mat(filePath, ImreadModes.Color);
        if (mat.Empty())
        {
            return false;
        }

        var height = mat.Height;
        if (height != 26 && height != 28)
        {
            return false; // 仅允许 140×26 或 140×28
        }

        // 140×28：裁掉上下各一行像素后按 140×26 处理；140×26 直接使用
        using var roiMat = new Mat(mat, new Rect(0, height == 28 ? 1 : 0, mat.Width, 26));
        if (roiMat.Width > 140)
        {
            return false; // 宽度超过 140
        }

        using var bgr = roiMat.Channels() == 4
            ? roiMat.CvtColor(ColorConversionCodes.BGRA2BGR)
            : roiMat.Clone();

        // 颜色判定 + 灰度化（与 generate_templates.py 一致）；无亮像素视为无效
        var (gray, colorIndex, _, _, maxX) = ToGray(bgr);
        if (maxX == 0)
        {
            return false;
        }

        var name = NormalizeTemplateName(Path.GetFileNameWithoutExtension(filePath));
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        var c = CropTemplate(gray, bgr.Width, bgr.Height);
        var template = new MojangTemplate
        {
            Name = name,
            Color = Refs[colorIndex].Name,
            ItemName = name,
            Gray = c.Gray,
            Width = c.Width,
            Height = bgr.Height,
            Len = Math.Min(name.Length, 5),
            MeanT = c.MeanT,
            VarT = c.VarT,
            NonZero = c.NonZero,
        };

        AddExtraTemplate(matcher, template);
        return true;
    }

    /// <summary>
    /// 文件名归一化（与 generate_templates.py 一致）：剥离 Windows 副本后缀 " (N)" 与 "_N"（连同前导空格/下划线），
    /// 再去掉尾随空格/下划线。
    /// </summary>
    private static string NormalizeTemplateName(string stem)
    {
        stem = Regex.Replace(stem, @"[ _]*\(\d+\)$", "");
        stem = Regex.Replace(stem, @"[ _]*_\d+$", "");
        return stem.TrimEnd(' ', '_');
    }

    /// <summary>添加用户额外模板：同 key（颜色、字数）下同名模板先移除再加入，_templatesByName 直接覆盖，保证用户模板优先。</summary>
    private static void AddExtraTemplate(MojangMatch matcher, MojangTemplate template)
    {
        var key = (template.Color, template.Len);
        if (!matcher._templatesByColorAndLen.TryGetValue(key, out var list))
        {
            list = [];
            matcher._templatesByColorAndLen[key] = list;
        }

        list.RemoveAll(t => string.Equals(t.Name, template.Name, StringComparison.Ordinal));
        list.Add(template);

        matcher._templatesByName[template.Name] = template;
    }

    private static string ReadString(BinaryReader br)
    {
        var len = br.ReadInt32();
        return System.Text.Encoding.UTF8.GetString(br.ReadBytes(len));
    }

    /// <summary>
    /// 按有效宽度裁剪模板并重算统计量。有效宽度 = 亮度&gt;0 像素的最大 x - 2（自动过滤最右边缘）。
    /// 截图与模板 x 方向对齐，右侧超出部分无需参与计算，直接丢弃。
    /// 同时构建非零像素列表，供 NCC 分子只遍历非零区域。
    /// </summary>
    private static CroppedTemplate CropTemplate(byte[] gray, int width, int height)
    {
        var maxX = 0;
        for (var y = 0; y < height; y++)
        {
            var row = y * width;
            for (var x = 0; x < width; x++)
            {
                if (gray[row + x] > 0 && x > maxX)
                {
                    maxX = x;
                }
            }
        }

        var effW = Math.Max(1, maxX - 2);
        var cropped = new byte[effW * height];
        for (var y = 0; y < height; y++)
        {
            Array.Copy(gray, y * width, cropped, y * effW, effW);
        }

        double sumT = 0, sumT2 = 0;
        foreach (var v in cropped)
        {
            sumT += v;
            sumT2 += v * v;
        }

        var meanT = sumT / cropped.Length;
        return new CroppedTemplate(cropped, effW, meanT, sumT2 - cropped.Length * meanT * meanT, BuildNonZero(cropped, effW, height));
    }

    // 预先按常用的 140 像素行宽计算偏移。其他尺寸的截图按所在行修正，仍支持任意宽度。
    private readonly struct TemplatePixel(int y, int x, byte gray)
    {
        private readonly int _row = y;
        public readonly int Offset = y * RegionWidth + x;
        public readonly byte Gray = gray;
        public int GetOffset(int width) => Offset + _row * (width - RegionWidth);
    }

    /// <summary>构建模板非零像素列表，跳过共同为 0 的区域。</summary>
    private static TemplatePixel[] BuildNonZero(byte[] gray, int width, int height)
    {
        var list = new List<TemplatePixel>(gray.Length / 2);
        for (var y = 0; y < height; y++)
        {
            var row = y * width;
            for (var x = 0; x < width; x++)
            {
                var v = gray[row + x];
                if (v > 0)
                {
                    list.Add(new TemplatePixel(y, x, v));
                }
            }
        }

        return list.ToArray();
    }

    private sealed record CroppedTemplate(byte[] Gray, int Width, double MeanT, double VarT, TemplatePixel[] NonZero);

    private static void AddTemplate(MojangMatch matcher, MojangTemplate template)
    {
        var key = (template.Color, template.Len);
        if (!matcher._templatesByColorAndLen.TryGetValue(key, out var list))
        {
            list = [];
            matcher._templatesByColorAndLen[key] = list;
        }

        list.Add(template);

        if (!matcher._templatesByName.ContainsKey(template.Name))
        {
            matcher._templatesByName[template.Name] = template;
        }
    }

    private static void LogLoaded(MojangMatch matcher)
    {
        var total = matcher._templatesByColorAndLen.Values.Sum(v => v.Count);
        App.GetLogger<MojangMatch>().LogInformation("莫版匹配模板加载完成，共 {Total} 个模板", total);
    }

    private sealed class MojangTemplate
    {
        public required string Name { get; init; }
        public required string Color { get; init; }
        public required string ItemName { get; init; }
        public required byte[] Gray { get; init; }
        public int Width { get; init; }
        public int Height { get; init; }
        public int Len { get; init; }
        public double MeanT { get; init; }
        public double VarT { get; init; }
        public required TemplatePixel[] NonZero { get; init; }
    }

    private sealed class TemplateEntry
    {
        [JsonPropertyName("name")] public string Name { get; set; } = "";
        [JsonPropertyName("color")] public string Color { get; set; } = "";
        [JsonPropertyName("file")] public string File { get; set; } = "";
        [JsonPropertyName("itemName")] public string ItemName { get; set; } = "";
        [JsonPropertyName("len")] public int Len { get; set; }
    }
}
