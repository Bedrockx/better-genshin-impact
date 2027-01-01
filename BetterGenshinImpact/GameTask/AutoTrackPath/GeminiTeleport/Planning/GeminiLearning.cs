using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.Common.Map.Maps.Base;
using System;
using System.Collections.Immutable;
using OpenCvSharp;

namespace BetterGI.Plugin.GeminiTeleport;

/// <summary>各档只调整耗时收敛速度和落地轮询频率。安全门槛、补偿风险与择优容差保持一致。</summary>
internal sealed record GeminiLearning(double Alpha, int PollMs)
{
    internal const double TieRatio = .04;
    // 与设置页的 Off 档一致。新增档位追加在末尾，保留 0 至 5 已保存的档位含义。
    internal const int OffLevel = 6;
    private const double MediumAlpha = .05;
    private const double HighAlpha = .07;
    private const double MaxProfileAlpha = .12;

    // 局部定位与落地中心可跟随全部六档。切区、滑块、二选和拖动合价误估可能引入额外动作，
    // 高档也只按日常档更新。滚轮基础价的低估在更快更新时有所减轻，只放宽到相邻一档。
    internal double RouteCostAlpha => Math.Min(Alpha, MediumAlpha);
    internal double WheelCostAlpha => Math.Min(Alpha, HighAlpha);

    // 冷启动仍按站取均值。历史充分后，不因提高档位而更快撤掉拖动安全余量。
    internal double DragErrorAlpha(int count) => Math.Max(RouteCostAlpha, 1d / (count + 1));

    internal static bool Enabled(int level) => level != OffLevel;

    // Off 档不收敛任何学习结果，落地轮询回退默认间隔。
    internal static GeminiLearning ForLevel(int level) => level switch
    {
        0 => new(.025, 110),
        2 => new(HighAlpha, 80),
        3 => new(.09, 70),
        4 => new(MaxProfileAlpha, 60),
        5 => new(.18, 50),
        OffLevel => new(0, GeminiTeleportSettings.DefaultCompletionPollIntervalMilliseconds),
        _ => new(MediumAlpha, 90)
    };

    internal GeminiLearningState Normalize(GeminiLearningState s)
    {
        static double Bound(double value, double max) => double.IsFinite(value) ? Math.Clamp(value, 0, max) : 0;
        return s with
        {
            CompletionCount = s.CompletionMs is >= 1200 and <= 15000 ? Math.Clamp(s.CompletionCount, 0, 1000) : 0,
            CompletionMs = Bound(s.CompletionMs, 15000),
            CompletionDeviationMs = Bound(s.CompletionDeviationMs, 6900),
            CrossCompletionCount = s.CrossCompletionMs is >= 1200 and <= 15000 ? Math.Clamp(s.CrossCompletionCount, 0, 1000) : 0,
            CrossCompletionMs = Bound(s.CrossCompletionMs, 15000),
            CrossCompletionDeviationMs = Bound(s.CrossCompletionDeviationMs, 6900),
            ShortWheelDeviationMs = Bound(s.ShortWheelDeviationMs, 1500),
            LongWheelDeviationMs = Bound(s.LongWheelDeviationMs, 1500),
            ShortWheelSkipped = Math.Clamp(s.ShortWheelSkipped, 0, 100000),
            LongWheelSkipped = Math.Clamp(s.LongWheelSkipped, 0, 100000),
            DragCount = Math.Clamp(s.DragCount, 0, 1000),
            DragErrorPx = Bound(s.DragErrorPx, 240),
            ShortWheelRecoveryMs = Bound(s.ShortWheelRecoveryMs, 3000),
            LongWheelRecoveryMs = Bound(s.LongWheelRecoveryMs, 3000),
        };
    }

    // 各档用相同权重更新实际损失（成功为零）。平滑标准差单列，不能将风险余量混入平均耗时。
    internal static GeminiLearningState ObserveWheel(GeminiLearningState s, bool small, double? recovery)
    {
        const double gain = .05;
        int age = small ? s.ShortWheelSkipped : s.LongWheelSkipped;
        double mean = small ? s.ShortWheelRecoveryMs : s.LongWheelRecoveryMs;
        double deviation = small ? s.ShortWheelDeviationMs : s.LongWheelDeviationMs;
        if (recovery is null)
        {
            if (mean + deviation == 0) return s;
            age = Math.Min(100000, age + 1);
        }
        else
        {
            if (!double.IsFinite(recovery.Value) || recovery < 0) return s;
            double loss = Math.Min(3000, recovery.Value);
            double delta = loss - mean;
            mean += gain * delta;
            deviation = Math.Min(1500, Math.Sqrt((1 - gain) * (deviation * deviation + gain * delta * delta)));
            // 新失手恢复完整惩罚。新成功不应让陈旧失手突然重新生效。
            if (loss > 0) age = 0;
        }
        return small
            ? s with { ShortWheelRecoveryMs = mean, ShortWheelDeviationMs = deviation, ShortWheelSkipped = age }
            : s with { LongWheelRecoveryMs = mean, LongWheelDeviationMs = deviation, LongWheelSkipped = age };
    }

    internal static double WheelPrice(GeminiLearningState s, bool small)
    {
        double mean = small ? s.ShortWheelRecoveryMs : s.LongWheelRecoveryMs;
        double deviation = small ? s.ShortWheelDeviationMs : s.LongWheelDeviationMs;
        int age = small ? s.ShortWheelSkipped : s.LongWheelSkipped;
        // 模拟中选取偏稳的 0.6 倍标准差。均损每增加 25 ms，证据半衰期增加约 34 次有效机会。
        // 折减只作用于选型，避免固定惩罚下限永久禁用长滚轮，仍须通过原有最小节省门槛。
        double freshness = Math.Pow(.98, age / (1 + mean / 25));
        return (mean + .6 * deviation) * freshness;
    }

    private static (int Count, double Mean, double Deviation) History(GeminiLearningState s, bool cross)
        => cross ? (s.CrossCompletionCount, s.CrossCompletionMs, s.CrossCompletionDeviationMs)
            : (s.CompletionCount, s.CompletionMs, s.CompletionDeviationMs);

    internal int CompletionPoll(GeminiLearningState s, double elapsed, bool cross = false, double checkMs = 0)
    {
        const int normal = GeminiTeleportSettings.DefaultCompletionPollIntervalMilliseconds;
        var (n, mean, deviation) = History(s, cross);
        if (n < 5 || !double.IsFinite(checkMs) || !double.IsFinite(elapsed)) return normal;
        double window = Math.Clamp(2 * deviation + 150, 300, 900);
        if (Math.Abs(elapsed - mean) > window) return normal;
        // 以本次截图和检测的实际耗时约束额外轮询负担。耗时高时最多退回普通间隔。
        return (int)Math.Clamp(Math.Ceiling(3 * checkMs), PollMs, normal);
    }

    internal GeminiLearningState ObserveCompletion(GeminiLearningState s, double ms, bool cross = false)
    {
        if (ms is not (>= 1200 and <= 15000)) return s;
        var (n, mean, deviation) = History(s, cross);
        if (n == 0)
        {
            mean = ms;
            deviation = 150;
        }
        else if (n == 1)
        {
            // 两个样本的均值 ± 半差可无损还原两端，第三次用中位数防止首轮卡顿拖偏。
            deviation = Math.Abs(ms - mean) / 2;
            mean = (mean + ms) / 2;
        }
        else if (n == 2)
        {
            double low = mean - deviation, high = mean + deviation;
            mean = Math.Clamp(ms, Math.Max(1200, low), Math.Min(15000, high));
            deviation = Math.Clamp(Math.Min(mean - Math.Min(low, ms), Math.Max(high, ms) - mean), 150, 900);
        }
        else
        {
            double warmup = 1d / (n + 1);
            double alpha = Math.Max(Alpha, warmup);
            // Persistent 对常规变化跟得更快。极慢或极快的一次加载对中心的影响仍不超过 Max，
            // 冷启动保持原样，历史足够后单次最多移动 1500 × 0.12 = 180 ms。
            double limit = 1500 * Math.Min(1, Math.Max(MaxProfileAlpha, warmup) / alpha);
            double delta = Math.Clamp(ms - mean, -limit, limit);
            mean += delta * alpha;
            deviation += alpha * (Math.Abs(delta) - deviation);
        }
        int count = Math.Min(1000, n + 1);
        return cross
            ? s with { CrossCompletionCount = count, CrossCompletionMs = mean, CrossCompletionDeviationMs = deviation }
            : s with { CompletionCount = count, CompletionMs = mean, CompletionDeviationMs = deviation };
    }
}

/// <summary>随配置实例隔离的进程内标定。成功后替换快照，旧传送和其他实例不能污染重置后的数据。</summary>
internal sealed record GeminiGeometry
{
    internal static readonly GeminiGeometry Default = new();
    internal const double TeyvatLowMin = .78;
    internal const double TeyvatLowMax = 1.08;

    internal double WheelStep { get; init; } = .085;
    private double TeyvatNearSlope { get; init; } = .885;
    internal double SliderBias { get; init; }
    internal ImmutableDictionary<string, double> Slopes { get; init; } = ImmutableDictionary<string, double>.Empty;
    internal ImmutableDictionary<string, Point2f> SwitchCenters { get; init; } = ImmutableDictionary<string, Point2f>.Empty;

    private const double WheelGain = .25;
    private const double WheelChangeLimit = .05;

    internal static bool CanLearnWheelStep(int count, double travel, double zoomPerPixel)
    {
        if (count is < 2 or > MapZoomExecutor.MaxWheelNotchesSingleShot
            || travel is not (> 0 and <= 5) || zoomPerPixel is not (> 0 and <= 5))
            return false;

        // 起止各有半像素量化误差。用固定的出厂步距划分可采信的两种相邻读数，
        // 避免某次向上舍入抬高估值后，同样的读数反而不能再学。
        double expectedPixels = count * Default.WheelStep / zoomPerPixel;
        double lower = Math.Floor(expectedPixels) * zoomPerPixel;
        double upper = Math.Ceiling(expectedPixels) * zoomPerPixel;
        const double epsilon = 1e-8;
        if (Math.Abs(travel - lower) > epsilon && Math.Abs(travel - upper) > epsilon) return false;

        // 以出厂值上浮 20%（原单笔增益 .25 未触发 5% 限幅的上沿）筛查少一格的可能。
        // 较小读数也必须能区分，否则两种读数都不用。此筛选不证明每格都已接收。
        double upperStep = Default.WheelStep * (1 + WheelChangeLimit / WheelGain);
        return lower - zoomPerPixel > (count - 1) * upperStep + epsilon;
    }

    // 正负格数区分方向。每个方向和格数只保留一笔，配置重置时随几何快照一并清除。
    private ImmutableDictionary<int, (double Travel, double Pixel)> PendingWheels { get; init; }
        = ImmutableDictionary<int, (double, double)>.Empty;

    internal GeminiGeometry ObserveWheelStep(int count, double movement, double pixel)
    {
        int key = Math.Sign(movement) * count;
        double travel = Math.Abs(movement);
        if (!PendingWheels.TryGetValue(key, out var previous) || previous.Pixel != pixel)
            return this with { PendingWheels = PendingWheels.SetItem(key, (travel, pixel)) };

        // 两次独立成功传送的合计位移只更新一次，避免单次像素舍入立即改变下一站的滚轮分组。
        return WithWheelStep((previous.Travel + travel) / (2 * count)) with
        {
            PendingWheels = PendingWheels.Remove(key)
        };
    }

    internal GeminiGeometry WithWheelStep(double observed)
    {
        // 单像素噪声和丢格均会影响步距，单次最多改变 5%。
        double delta = WheelGain * (Math.Clamp(observed, .02, .25) - WheelStep);
        double limit = WheelChangeLimit * WheelStep;
        return this with { WheelStep = Math.Clamp(WheelStep + Math.Clamp(delta, -limit, limit), .02, .25) };
    }

    // 提瓦特低档在 3.2 到 4.4 间插值，范围外取端点，避免向样本稀少的极端缩放外推。
    private static double NearWeight(double zoom) =>
        double.IsFinite(zoom) && zoom > 0 ? Math.Clamp((4.4 - zoom) / 1.2, 0, 1) : 0;

    internal double GetSlope(string key, double initial, double zoom)
    {
        if (string.IsNullOrEmpty(key)) return initial;
        double current = Slopes.TryGetValue(key, out double value) ? value : initial;
        if (key != nameof(MapTypes.Teyvat)) return current;
        double near = NearWeight(zoom);
        return (1 - near) * current + near * TeyvatNearSlope;
    }

    internal GeminiGeometry WithSlope(string key, double initial, double measured, double travel, double zoom)
    {
        bool known = Slopes.TryGetValue(key, out double value);
        double current = known ? value : initial;
        double alpha = !known && travel > 350 ? .5 : .25;
        if (key != nameof(MapTypes.Teyvat))
            return this with { Slopes = Slopes.SetItem(key, current + alpha * (measured - current)) };

        // 两端按对本次预测的贡献分摊残差。按权重平方和归一后，未触发限幅时本档更新量恰为 α × 残差。
        double near = NearWeight(zoom), far = 1 - near;
        double step = alpha * (measured - GetSlope(key, initial, zoom)) / (far * far + near * near);
        static double Adjust(double slope, double change) =>
            Math.Clamp(slope + Math.Clamp(change, -.035, .035), TeyvatLowMin, TeyvatLowMax);
        return this with
        {
            Slopes = Slopes.SetItem(key, Adjust(current, far * step)),
            TeyvatNearSlope = Adjust(TeyvatNearSlope, near * step)
        };
    }
}
