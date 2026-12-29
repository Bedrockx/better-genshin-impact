using System;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace BetterGenshinImpact.GameTask.AutoPick;

/// <summary>已完成的自然操作和合格反馈分开累计。只保存统计，不保存候选值或待执行的输入。</summary>
public readonly record struct MojangTrialProgress(int Operations = 0, int EvidenceCount = 0,
    int FastestMs = 0, bool ConfirmedOnce = false, bool Recovering = false)
{
    // 最慢档单按的失败冷却为 64 × 4 批。饱和后不因无反馈的操作反复写配置。
    internal bool Valid => Operations is >= 0 and <= 256 && EvidenceCount is >= 0 and <= 3
        && EvidenceCount <= Operations && (EvidenceCount == 0 ? FastestMs == 0 : FastestMs is > 0 and <= 460)
        && !(Recovering && ConfirmedOnce);

    internal MojangTrialProgress Count() => this with { Operations = Math.Min(256, Operations + 1) };

    internal MojangTrialProgress Record(int duration) => this with
    {
        EvidenceCount = Math.Min(3, EvidenceCount + 1),
        FastestMs = FastestMs == 0 ? duration : Math.Min(FastestMs, duration)
    };

    internal MojangTrialProgress Invalidate() => new(Operations, Recovering: Recovering);
    internal MojangTrialProgress Consume() => new(ConfirmedOnce: ConfirmedOnce);
    internal MojangTrialProgress Confirm() => new(ConfirmedOnce: !ConfirmedOnce);
}

/// <summary>只持久化估计值与统计，绝不保存屏幕、物品名、输入计划或任务状态。</summary>
public sealed record MojangLearningState
{
    public string Source { get; init; } = "";
    public int InitialInteraction { get; init; }
    public int InitialRepeat { get; init; }
    public int InitialWheel { get; init; }
    public double InteractionMs { get; init; }
    public double RepeatMs { get; init; }
    public int Switches { get; init; }
    public int Repeats { get; init; }
    public int BatchVersion { get; init; }
    public int WheelMs { get; init; }
    // 旧版按单次下滚计数，不能折算为 F 出现到消失的完整轮次。
    public int TimelyRounds { get; init; }
    public int FailedRounds { get; init; }
    public int FailedRoundStreak { get; init; }
    public MojangTrialProgress SingleProgress { get; init; }
    public MojangTrialProgress RepeatProgress { get; init; }
    public MojangTrialProgress WheelProgress { get; init; }

    [JsonIgnore] public int DisplayedSwitches => BatchVersion is 1 or 2 ? Switches : 0;
    [JsonIgnore] public int DisplayedRepeats => BatchVersion is 1 or 2 ? Repeats : 0;
}

/// <summary>使用调度器已有画面学习右侧列表反应。一次观测只能发布一次，不推断物品到账。</summary>
internal sealed class MojangPickLearning
{
    private const int WheelMin = 144;
    private const int WheelMax = 320;
    // 归一化画面实测的 F 键上沿。2 至 5 行分别为 487/559、451/595、415/631、379/667。
    private const int CenterY = 523;
    private const int HalfStep = 36;
    private const int Tolerance = 3;
    private const int MaxResponseMs = 450;
    private const int MaxObservationGap = 120;
    // 原默认等待 96 ms 时，第一张自然帧最迟在 120 ms 内可用，留出相同的 24 ms 调度余量。
    private const int FirstFrameAllowanceMs = 24;

    // 使用同一单调时钟记录采集、按键返回和滚动，避免系统节拍舍入影响学习窗口。
    internal static long NowMs => Stopwatch.GetElapsedTime(0).Ticks / TimeSpan.TicksPerMillisecond;

    private readonly record struct Target(string Name, int Color)
    {
        public Target(MojangMatchResult r) : this(r.Name, r.ColorIndex) { }
    }

    // 频率只取决于同类操作次数，不使用墙钟。档位不改变三份证据和两次独立确认的要求。
    private enum TrialKind { Single, Repeat, Wheel }
    private static readonly (int Single, int Repeat, int Wheel)[] TrialCounts =
        [(64, 32, 15), (48, 24, 12), (32, 16, 9), (24, 12, 6), (16, 8, 3)];

    // Reference 为实测基准。0 表示常规操作，试用后记为 -1 表示等待并未真正缩短。
    internal readonly record struct KeyDelays(int After, int Repeat, long Reference = 0);
    private readonly record struct Press(long At, Target Current, int Y, long LastSeen, bool CanLearn, long Reference);
    internal sealed record CompletedBatch(MojangPickBatch Plan, long At, MojangLearningState Timing, long LongestGap, long Reference);
    private CompletedBatch? _batch;

    private readonly record struct Wheel(long At, int Y, Target Current, int Gap, bool Trial, long? UnchangedAt = null);
    private readonly record struct Approach(int Y, Target Row);
    private Approach? _approach;
    // 观测中断只丢弃待核实的画面。调度器跳轮、切档或重建触发器不能替代真实的 F 消失。
    private sealed class PromptState
    {
        public bool Tried;
    }

    private static readonly ConditionalWeakTable<AutoPickConfig, PromptState> Prompts = new();
    private PromptState _prompt = null!;
    private int _misses;
    private bool _failed;
    private bool _checkedBottom;
    private int _fastestInPrompt = int.MaxValue;
    private long _wheelReference;
    private bool _wheelVerified;

    private int Required(TrialKind kind, bool recovering)
    {
        var counts = TrialCounts[_level - 1];
        int normal = kind switch
        {
            TrialKind.Single => counts.Single,
            TrialKind.Repeat => counts.Repeat,
            _ => counts.Wheel
        };
        return recovering ? normal * 4 : normal;
    }

    private bool CanTry(TrialKind kind, MojangTrialProgress progress) =>
        !_prompt.Tried && progress.EvidenceCount == 3 && progress.Operations >= Required(kind, progress.Recovering);

    private long StartTrial(TrialKind kind, MojangTrialProgress progress)
    {
        // 即使后续被打断或没有新画面，也不能再用这批资格。试用本身不计入下一批。
        _prompt.Tried = true;
        var consumed = progress.Consume();
        Publish(kind switch
        {
            TrialKind.Single => Timing with { SingleProgress = consumed },
            TrialKind.Repeat => Timing with { RepeatProgress = consumed },
            _ => Timing with { WheelProgress = consumed }
        });
        return progress.FastestMs;
    }

    private MojangLearningState CoolDown(TrialKind kind)
    {
        // 失败项重新累计四倍次数。其他项撤销资格和首轮确认，不能借此缩短尚未结束的长冷却。
        _wheelVerified = false;
        MojangTrialProgress Restart(TrialKind item, MojangTrialProgress progress) =>
            new(Recovering: item == kind || (progress.Recovering && progress.Operations < Required(item, true)));
        return Timing with
        {
            SingleProgress = Restart(TrialKind.Single, Timing.SingleProgress),
            RepeatProgress = Restart(TrialKind.Repeat, Timing.RepeatProgress),
            WheelProgress = Restart(TrialKind.Wheel, Timing.WheelProgress)
        };
    }

    private Press? _press;
    private Wheel? _wheel;
    private long? _lastScroll;
    private long _previousFrame;
    private object? _project;
    private int _level;
    private bool _persist;
    private AutoPickConfig _config = null!;
    private MojangLearningState _snapshot = null!;

    internal MojangLearningState Timing { get; private set; } = new();
    internal int LastGapMs { get; private set; }
    internal bool Active => _level is >= 1 and <= 5;
    internal bool Current => Active && _config.MojangLearningLevel == _level
        && ReferenceEquals(_config.MojangLearning, _snapshot)
        && _config.MojangMatchEnabled && !_config.TestModeEnabled
        && SameSettings(Timing, _config, Timing.Source);

    private double Alpha => _level switch { 1 => .025, 2 => .05, 3 => .07, 4 => .09, _ => .12 };

    internal void Reset()
    {
        // 停用、切档、失焦或换项目都撤销未完成试用，不能用这些操作跳过冷却。
        _level = 0;
        _previousFrame = 0;
        _project = null;
        ClearPrompt();
    }

    private void ClearPrompt()
    {
        _press = null;
        _wheel = null;
        _approach = null;
        _lastScroll = null;
        _batch = null;
        _misses = 0;
        _fastestInPrompt = int.MaxValue;
        _wheelReference = 0;
        _failed = _checkedBottom = _wheelVerified = false;
    }

    internal void Begin(AutoPickConfig config, string source, object? project, long now, bool persist = true)
    {
        int level = config.MojangLearningLevel;
        if (level is < 1 or > 5 || config.TestModeEnabled || !config.MojangMatchEnabled)
        {
            Reset();
            return;
        }

        var stored = config.MojangLearning;
        if (_level == level && _persist == persist && ReferenceEquals(_config, config) && ReferenceEquals(_snapshot, stored)
            && ReferenceEquals(project, _project) && SameSettings(Timing, config, source)
            && now >= _previousFrame && now - _previousFrame <= Math.Max(600L, (long)Timing.WheelMs + 200))
        {
            _previousFrame = now;
            return;
        }

        // 分身只沿用本实例已完成的统计，不能重用主实例或其他配置的进度。
        var saved = persist ? stored : !_persist && ReferenceEquals(_config, config)
            && ReferenceEquals(_snapshot, stored) ? Timing : new MojangLearningState();
        Reset();
        _previousFrame = now;
        _config = config;
        _prompt = Prompts.GetValue(config, static _ => new PromptState());
        _snapshot = stored;
        _level = level;
        _persist = persist;
        _project = project;
        Timing = SameSettings(saved, config, source) && Valid(saved) ? saved : new()
        {
            Source = source,
            BatchVersion = 2,
            InitialInteraction = config.InteractionDelay,
            InitialRepeat = config.RepeatFInterval,
            InitialWheel = config.ScrollAfterInterval,
            InteractionMs = Math.Max(0, config.InteractionDelay),
            RepeatMs = Math.Max(0, config.RepeatFInterval),
            WheelMs = Math.Max(WheelMin, config.ScrollAfterInterval)
        };
        if (Timing.BatchVersion < 2)
        {
            // 旧逐帧单按不提供批次证据。各旧版都没验证过提速，不能直接继承比手动值更短的等待。
            bool batch = Timing.BatchVersion == 1;
            Timing = Timing with
            {
                BatchVersion = 2,
                InteractionMs = Math.Max(Math.Max(0, config.InteractionDelay), batch ? Timing.InteractionMs : 0),
                RepeatMs = Math.Max(Math.Max(0, config.RepeatFInterval), batch ? Timing.RepeatMs : 0),
                WheelMs = Math.Max(Timing.WheelMs, config.ScrollAfterInterval),
                Switches = Timing.DisplayedSwitches, Repeats = Timing.DisplayedRepeats,
                SingleProgress = default, RepeatProgress = default, WheelProgress = default,
                FailedRoundStreak = 0, TimelyRounds = 0, FailedRounds = 0
            };
        }
    }

    private static bool SameSettings(MojangLearningState state, AutoPickConfig config, string source) =>
        state.Source == source && state.InitialInteraction == config.InteractionDelay
        && state.InitialRepeat == config.RepeatFInterval && state.InitialWheel == config.ScrollAfterInterval;

    private static bool ValidDelay(double value, int initial) =>
        initial is > 0 and <= 400 ? value is >= 1 and <= 400 : value == Math.Max(0, initial);

    private static bool Valid(MojangLearningState s) =>
        s.BatchVersion is 0 or 1 or 2 && s.FailedRoundStreak is 0 or 1
        && ValidDelay(s.InteractionMs, s.InitialInteraction) && ValidDelay(s.RepeatMs, s.InitialRepeat)
        && s.WheelMs >= WheelMin && s.WheelMs <= Math.Max(WheelMax, s.InitialWheel)
        && s.SingleProgress.Valid && s.RepeatProgress.Valid && s.WheelProgress.Valid
        && s.Switches >= 0 && s.Repeats >= 0 && s.TimelyRounds >= 0 && s.FailedRounds >= 0;

    internal KeyDelays SelectDelays(MojangPickBatch plan, bool hasScroll)
    {
        int after = (int)Math.Round(Timing.InteractionMs);
        int repeat = (int)Math.Round(Timing.RepeatMs);
        var stable = new KeyDelays(after, repeat);
        if (!Current || _press != null || _failed) return stable;
        // 只试有机会在下一自然帧核实的单按或恰好两按。无边界的长批次沿用原间隔。
        if (plan.Rows.Count == 1 && hasScroll && plan.Boundary == null && after is > 40 and <= 400
            && CanTry(TrialKind.Single, Timing.SingleProgress))
            return new(Math.Max(40, after - 2), repeat, StartTrial(TrialKind.Single, Timing.SingleProgress));
        if (plan.Rows.Count == 2 && repeat is >= 10 and <= 400 && plan.Boundary is { } boundary
            && plan.Rows[0].Name != plan.Rows[1].Name && plan.Rows[0].Name != boundary.Name
            && plan.Rows[1].Name != boundary.Name && CanTry(TrialKind.Repeat, Timing.RepeatProgress))
            return new(after, repeat - 1, StartTrial(TrialKind.Repeat, Timing.RepeatProgress));
        return stable;
    }

    // 只有整批都实际发完才登记。多按不能贡献单键消退时间，单按也不能训练连点。
    internal void Completed(MojangPickBatch plan, long lastReturn, long longestGap,
        KeyDelays delays = default, long actualWait = -1)
    {
        bool independent = _press is not { } prior || lastReturn - prior.At > MaxResponseMs;
        _press = null;
        _batch = null;
        _lastScroll = null;
        _approach = null;
        _wheel = null;
        _previousFrame = lastReturn;
        if (!Current) return;
        if (delays.Reference == 0)
        {
            // 连按不论发了几键都只计一批。无反馈可以计数，不能充当成功证据。
            var current = plan.Rows.Count == 1 ? Timing.SingleProgress : Timing.RepeatProgress;
            var counted = current.Count();
            if (counted != current)
                Publish(plan.Rows.Count == 1 ? Timing with { SingleProgress = counted } : Timing with { RepeatProgress = counted });
        }
        // 有实际缩短的等待才有资格确认。若调度抖动吃掉了差值，仍保留失败保护。
        long reference = delays.Reference;
        if (reference > 0)
        {
            int requested = plan.Rows.Count == 1 ? delays.After : delays.Repeat;
            double stable = plan.Rows.Count == 1 ? Timing.InteractionMs : Timing.RepeatMs;
            if (actualWait < requested || actualWait >= Math.Round(stable)) reference = -1;
        }
        if (plan.Rows.Count == 1)
        {
            _press = new(lastReturn, new(plan.Rows[0]), plan.Y, lastReturn, independent, reference);
        }
        else if (independent && Timing.InitialRepeat is > 0 and <= 400
            && longestGap > 0 && longestGap >= Timing.RepeatMs - 2 && longestGap <= Timing.RepeatMs + 60)
        {
            // 发键本身耗时过长时，旧间隔不代表本次实际节奏。
            _batch = new(plan, lastReturn, Timing, longestGap, reference);
        }
    }

    internal CompletedBatch? TakeBatch()
    {
        var batch = _batch;
        _batch = null;
        return batch;
    }

    // 只使用下一轮本来就要识别的右侧列表。看不到 F 或新列表，不能视为已经拾完。
    internal void ObserveBatch(CompletedBatch sent, long now, int y, MojangPickBatch? next, MojangMatchResult? blocked)
    {
        var s = Timing;
        if (!Current || !ReferenceEquals(sent.Timing, s)) return;
        long age = now - sent.At;
        if (age < Math.Max(35, Math.Round(s.InteractionMs) - 2)
            || age > Math.Min(MaxResponseMs, Math.Round(s.InteractionMs) + MaxObservationGap)) return;

        var plan = sent.Plan;
        var rows = plan.Rows;
        // 同名堆叠（包括同名异色）无法确定哪个物品还在，不据此调速。
        for (int i = 0; i < rows.Count; i++)
        {
            if (rows[i].Name == plan.Boundary?.Name) return;
            for (int j = 0; j < i; j++)
                if (rows[i].Name == rows[j].Name) return;
        }

        int remaining = next?.Rows.Count ?? 0;
        int removed = rows.Count - remaining;
        int shift = y - plan.Y;
        // 被选中的行可能下移半行（列表缩短）或整行（列表仍满）。位置不符不训练。
        if (removed < 1 || shift < removed * HalfStep - Tolerance || shift > removed * HalfStep * 2 + Tolerance)
            return;

        if (next != null)
        {
            if (blocked != null || next.Y != y) return;
            for (int i = 0; i < remaining; i++)
                if (new Target(next.Rows[i]) != new Target(rows[i + removed])) return;

            // 只有一行同名时需同时匹配其后的禁止项。多行也必须保留已知的边界。
            if (plan.Boundary is { } expected)
            {
                if (next.Boundary is not { } actual || new Target(actual) != new Target(expected)) return;
            }
            else if (remaining < 2 || next.Boundary != null) return;
        }
        else
        {
            // 首行必须恰好到达原先已识别的禁止项。未知、名单变化和单纯消失均不能加速。
            if (blocked is not { } current || plan.Boundary is not { } boundary
                || new Target(current) != new Target(boundary)) return;
        }

        // 试用只持续一个批次。明确残留就撤回并冷却，不能在试用失败后再把稳定值加长。
        double interval = s.RepeatMs;
        var updated = s;
        var progress = s.RepeatProgress;
        if (remaining > 0)
        {
            if (sent.Reference != 0)
            {
                updated = CoolDown(TrialKind.Repeat);
                progress = updated.RepeatProgress;
            }
            else
            {
                interval = Math.Min(400, interval + _level);
                progress = progress.Invalidate();
            }
        }
        else if (sent.Reference != 0)
        {
            if (sent.LongestGap < sent.Reference)
            {
                if (progress.ConfirmedOnce) interval--;
                progress = progress.Confirm();
            }
        }
        else if (rows.Count == 2)
        {
            progress = progress.Record((int)sent.LongestGap);
        }
        Publish(updated with { RepeatMs = interval, Repeats = Increment(s.Repeats), RepeatProgress = progress });
    }

    // 559 也可能是四行的第三行，595 也可能是五行的第四行。
    // 这些位置只能用实际回顶确认，未匹配到下一行不能作为停底的证据。
    internal static bool AmbiguousBottom(int y) =>
        Math.Abs(y - CenterY - HalfStep) <= Tolerance || Math.Abs(y - CenterY - 2 * HalfStep) <= Tolerance;

    internal static int BottomAnchor(int y, bool knownRowBelow)
    {
        if (knownRowBelow) return 0;
        int steps = (int)Math.Round((y - CenterY) / (double)HalfStep);
        return steps is >= 1 and <= 4 && Math.Abs(y - (CenterY + steps * HalfStep)) <= Tolerance ? y : 0;
    }

    private int ShortWheel => Math.Max(WheelMin, Timing.WheelMs - 4);

    // 本次单步下滚即将选中已知的禁止底行时，才允许下一张自然帧试用略短的等待。
    // 只使用能核实停底的四、五行布局。等待被切档或失焦打断时，外层原截止时间仍有效。
    internal void ExpectBottom(int y, MojangMatchResult row, long now)
    {
        if (!Current || _lastScroll != now || _failed || Timing.WheelMs is <= WheelMin or > WheelMax
            || !CanTry(TrialKind.Wheel, Timing.WheelProgress) || BottomAnchor(y, false) == 0 || AmbiguousBottom(y)) return;
        _approach = new(y, new(row));
    }

    internal bool CanCheckBottom(long now, int y) => Current && _approach is { } expected
        && CanTry(TrialKind.Wheel, Timing.WheelProgress)
        && _lastScroll is { } end && now - end >= ShortWheel && now - end < Timing.WheelMs
        && Math.Abs(y - expected.Y) <= Tolerance && !AmbiguousBottom(y) && BottomAnchor(y, false) != 0;

    internal bool AcceptBottom(long now, int y, MojangMatchResult row)
    {
        bool accepted = CanCheckBottom(now, y) && _approach?.Row == new Target(row);
        _approach = null;
        if (accepted) _wheelReference = StartTrial(TrialKind.Wheel, Timing.WheelProgress);
        return accepted;
    }

    // 调用方在真正下滚前记下时刻。评估的是本次下滚之前的间隔，不能把之后的等待当成原因。
    internal void Scrolled(long start, long end, int y, MojangMatchResult? current, bool bottomDown, bool trial = false)
    {
        _press = null;
        _batch = null;
        _wheel = null;
        _approach = null;
        long gap = start - (_lastScroll ?? start);
        int minimum = trial ? ShortWheel : Timing.WheelMs - 2;
        if (bottomDown && BottomAnchor(y, false) != 0 && current is { } r && gap >= minimum
            && gap <= (long)Timing.WheelMs + 100 && Timing.WheelMs <= WheelMax)
        {
            _wheel = new(end, y, new(r), (int)gap, trial);
        }
        else if (bottomDown)
        {
            _misses = 0;
        }
        LastGapMs = (int)Math.Clamp(gap, 0, int.MaxValue);
        _lastScroll = end;
        _previousFrame = end;
    }

    /// <summary>仅滚轮停底复核需要等待下一帧。连按批内不经过此方法。</summary>
    internal bool Observe(long now, int y, MojangMatchResult? result, bool hasScroll, bool allowed)
    {
        if (!Current) return false;
        _previousFrame = now;
        if (_wheel is { } wheel)
        {
            _wheel = null;
            long age = now - wheel.At;
            if (hasScroll && result is { } row && age >= Timing.WheelMs - 2 && age <= Timing.WheelMs + 220)
            {
                var target = new Target(row);
                // 同名可能来自不同品质，单凭颜色变化不能缩短滚后等待。
                if (Math.Abs(y + wheel.Y - 2 * CenterY) <= 2 * Tolerance && target.Name != wheel.Current.Name)
                {
                    LearnWheel(true, wheel);
                    return false;
                }
                if (!AmbiguousBottom(wheel.Y) && Math.Abs(y - wheel.Y) <= Tolerance && target == wheel.Current)
                {
                    // 首帧原地可能只是延迟，留给下一张调度帧核实，不重滚、不阻塞截图。
                    if (wheel.UnchangedAt is not { } first)
                    {
                        _wheel = wheel with { UnchangedAt = now };
                        return true;
                    }
                    if (now - first < 30)
                    {
                        _wheel = wheel;
                        return true;
                    }
                    if (now - first <= 120)
                    {
                        LearnWheel(false, wheel);
                        return false;
                    }
                }
            }
            // 夹有无法核实的底部下滚，前后两段不能拼成三次连续停底。
            _misses = 0;
        }

        if (_press is not { } press) return false;
        long elapsed = now - press.At;
        if (elapsed is < 0 or > MaxResponseMs)
        {
            _press = null;
            return false;
        }

        // 试用只有紧邻的一次观察机会。无结果、同名或超窗都不采用短间隔。
        if (press.Reference != 0) _press = null;
        if (result is not { } r) return false;
        if (new Target(r) == press.Current)
        {
            if (press.Reference != 0)
            {
                if (Math.Abs(y - press.Y) <= Tolerance && elapsed >= 35) Publish(CoolDown(TrialKind.Single));
                _press = press with { CanLearn = false, Reference = 0 };
                return false;
            }
            _press = Math.Abs(y - press.Y) <= Tolerance
                ? press with { LastSeen = now }
                : press with { CanLearn = false };
            return false;
        }

        _press = null;
        // 首图包含末键后的主动等待，后续两次看见列表之间才是纯观测间隔。
        // 仍受上方 450 ms 总时限、实发等待、试用必须更早换行和重发不可归因等限制。
        var maxGap = press.LastSeen == press.At
            ? Math.Max(MaxObservationGap, Math.Round(Timing.InteractionMs) + FirstFrameAllowanceMs)
            : MaxObservationGap;
        var gap = now - press.LastSeen;
        if (press.CanLearn && allowed && elapsed >= 35 && r.Name != press.Current.Name
            && Math.Abs(y - press.Y) <= 90 && gap > 0 && gap <= maxGap
            && Timing.InitialInteraction is > 0 and <= 400)
        {
            double ready = (press.LastSeen - press.At + elapsed) * .5;
            double delay = Timing.InteractionMs;
            var progress = Timing.SingleProgress;
            if (press.Reference != 0)
            {
                if (elapsed < press.Reference)
                {
                    if (progress.ConfirmedOnce) delay = Math.Max(40, Math.Round(delay) - 2);
                    progress = progress.Confirm();
                }
            }
            else if (press.LastSeen == press.At)
            {
                // 首张新图已经换行，只能证明当前节奏可用，不能用区间中点推断能节省一半。
                if (elapsed >= Math.Round(delay) - 2) progress = progress.Record((int)elapsed);
            }
            else
            {
                progress = progress.Invalidate();
                // 至少再看见过一次原行，才用实测区间平滑增加等待。
                double step = Math.Clamp((Math.Clamp(ready, 40, 400) - delay) * Alpha, 0, 8);
                delay = Math.Min(400, delay + step);
            }
            Publish(Timing with { InteractionMs = delay, Switches = Increment(Timing.Switches), SingleProgress = progress });
        }
        return false;
    }

    private void LearnWheel(bool wrapped, Wheel wheel)
    {
        _checkedBottom = true;
        _fastestInPrompt = Math.Min(_fastestInPrompt, wheel.Gap);
        _misses = wrapped ? 0 : Math.Min(3, _misses + 1);
        if (_misses == 3) _failed = true;
        if (!wheel.Trial) return;
        // 一次短试停底就暂停探索。整轮仍按三次连续停底判负。
        if (!wrapped) Publish(CoolDown(TrialKind.Wheel));
        // 短试帧必须在原截止之前开始采图。再对比含截图、匹配开销的实际两滚间隔。
        else if (wheel.Gap < _wheelReference) _wheelVerified = true;
    }

    internal void EndPrompt(long now)
    {
        if (!Current) return;
        _previousFrame = now;
        if (_checkedBottom)
        {
            var s = Timing;
            int streak = _failed ? s.FailedRoundStreak + 1 : 0;
            int ms = s.WheelMs;
            // 仅结算可核实的完整 F 轮。一次轮内多次下滚、空轮及试用轮都不会多计。
            var updated = s;
            var progress = s.WheelProgress;
            if (_wheelReference == 0) progress = progress.Count();
            if (_failed)
            {
                if (_wheelReference != 0 && !progress.Recovering)
                {
                    updated = CoolDown(TrialKind.Wheel);
                    progress = updated.WheelProgress;
                }
                progress = progress.Invalidate();
                if (streak == 2) ms = Math.Min(WheelMax, ms + 8);
            }
            else if (_wheelReference == 0)
            {
                progress = progress.Record(_fastestInPrompt);
            }
            else if (_wheelVerified)
            {
                if (progress.ConfirmedOnce) ms = ShortWheel;
                progress = progress.Confirm();
            }
            Publish(updated with
            {
                WheelMs = ms, WheelProgress = progress, FailedRoundStreak = streak % 2,
                TimelyRounds = _failed ? s.TimelyRounds : Increment(s.TimelyRounds),
                FailedRounds = _failed ? Increment(s.FailedRounds) : s.FailedRounds
            });
        }
        _prompt.Tried = false;
        ClearPrompt();
    }

    private static int Increment(int count) => count == int.MaxValue ? count : count + 1;

    private void Publish(MojangLearningState next)
    {
        if (!Current) return;
        // 分身共享配置文件。只更新本实例内存，不能触发把旧的整份配置写回磁盘。
        if (!_persist)
        {
            Timing = next;
        }
        else if (_config.PublishLearning(_snapshot, next))
        {
            Timing = _snapshot = next;
        }
    }
}
