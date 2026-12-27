using System.Reflection;
using System.Text.Json;
using BetterGenshinImpact.Core.Mask;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.Runtime;
using Fischless.GameCapture;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.Core.Input;
using BetterGenshinImpact.Core.Script.Group;
using BetterGenshinImpact.GameTask.AutoPick;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class MojangPickLearningTests
{
    private static MojangMatchResult Row(string name, int color = 1)
        => new(name, name, .97, default, default, 0, 0, 0, 1, color);

    private static readonly MojangMatchResult First = Row("混沌模块");
    private static readonly MojangMatchResult Second = Row("混沌容器");
    private static readonly MojangMatchResult Blocked = Row("隙间之核");

    [Fact]
    public void LegacyValuesAndExplicitOffSurviveMigration()
    {
        var config = JsonSerializer.Deserialize<AutoPickConfig>(
            """{"RepeatFInterval":0,"InteractionDelay":112,"MojangMatchThreshold":0.91,"ScrollAfterInterval":205,"ScrollInterval":0}""")!;
        Assert.True(config.MigrateMojangPickDefaults());
        Assert.False(config.MigrateMojangPickDefaults());
        Assert.Equal(0, config.MojangLearningLevel);
        Assert.Equal(0, config.RepeatFInterval);
        Assert.Equal(0, config.ScrollInterval);
        Assert.Equal(112, config.InteractionDelay);
        Assert.Equal(205, config.ScrollAfterInterval);
        Assert.Equal(.91, config.MojangMatchThreshold);
    }

    [Theory]
    [InlineData(int.MinValue, 20)]
    [InlineData(-120, 20)]
    [InlineData(0, 20)]
    [InlineData(1, 20)]
    [InlineData(19, 20)]
    [InlineData(20, 20)]
    [InlineData(21, 21)]
    [InlineData(120, 120)]
    [InlineData(240, 240)]
    public void ScrollDistanceIsClampedBeforeUseAndPersistence(int requested, int expected)
    {
        var c = new AutoPickConfig { ScrollInterval = 0, RepeatFInterval = 0 };
        Assert.Equal(120, c.ScrollDistance);
        c.ScrollDistance = requested;
        Assert.Equal(expected, c.ScrollDistance);
        Assert.Equal(expected, MojangPickScope.Create(null, c, new object()).Distance);
        var json = JsonSerializer.Serialize(c);
        Assert.Equal(expected, JsonSerializer.Deserialize<AutoPickConfig>(json)!.ScrollDistance);
        var old = JsonSerializer.Deserialize<AutoPickConfig>(JsonSerializer.Serialize(
            new { ScrollDistance = requested, MojangPickDefaultsMigrated = true }))!;
        Assert.False(old.MigrateMojangPickDefaults());
        Assert.Equal(expected, old.ScrollDistance);
        Assert.Equal(0, c.ScrollInterval);
        Assert.Equal(0, c.RepeatFInterval);
    }

    [Fact]
    public void InvalidLegacyDelaysCannotTurnIntoInfiniteSleep()
    {
        var config = new AutoPickConfig { InteractionDelay = -1, ScrollAfterInterval = -1, RepeatFInterval = 0 };
        Assert.True(config.MigrateMojangPickDefaults());
        Assert.Equal(96, config.InteractionDelay);
        Assert.Equal(160, config.ScrollAfterInterval);
        Assert.Equal(0, config.RepeatFInterval);
    }

    [Theory]
    [InlineData(0, true, false)]
    [InlineData(5, false, false)]
    [InlineData(1, true, true)]
    [InlineData(6, true, false)]
    [InlineData(-1, true, false)]
    public void DisabledTestOrOriginalNeverLearn(int level, bool mojang, bool test)
    {
        var config = new AutoPickConfig { MojangLearningLevel = level, MojangMatchEnabled = mojang, TestModeEnabled = test };
        var l = new MojangPickLearning();
        l.Begin(config, "环境甲", null, 0);
        Assert.False(l.Active);
        Assert.False(l.Observe(80, 450, First, true, true));
        Assert.Equal(new MojangLearningState(), config.MojangLearning);
    }

    private static readonly MojangMatchResult Third = Row("混沌炉心", 2);

    private static MojangPickBatch Plan(int y, params MojangMatchResult[] items) =>
        MojangPickBatch.Plan(items[0], y, items.Length - 1, k => items[k], name => name != Blocked.Name);

    [Theory]
    [InlineData(0, 0, 1)]
    [InlineData(0, 16, 3)]
    [InlineData(1, 0, 1)]
    [InlineData(1, 16, 3)]
    [InlineData(2, 32, 3)]
    [InlineData(3, 16, 3)]
    [InlineData(4, 128, 3)]
    [InlineData(5, 80, 3)]
    public void OneScanThenEveryKeyAndOnlyOnePostBatchWait(int level, int interval, int count)
    {
        var c = new AutoPickConfig { MojangLearningLevel = level, RepeatFInterval = interval };
        var learner = new MojangPickLearning();
        learner.Begin(c, "同帧批次", null, 0);
        var input = new[] { First, Second, Third, Blocked, First };
        var pressed = new List<string>();
        var waits = new List<int>();
        int reads = 0;
        var plan = MojangPickBatch.Plan(input[0], 379, interval > 0 ? 4 : 0, k =>
        {
            Assert.Empty(pressed);
            reads++;
            return input[k];
        }, n => n != Blocked.Name);
        long now = 0;
        Assert.True(plan.Send(learner.Active ? (int)learner.Timing.RepeatMs : interval, 96, item =>
        {
            pressed.Add(item.Name);
            now++;
            return (now - 1, now);
        }, ms =>
        {
            waits.Add(ms);
            now += ms;
            return true;
        }, out var last, out var gap));
        Assert.Equal(interval == 0 ? 0 : 3, reads);
        Assert.Equal(input.Take(count).Select(x => x.Name), pressed);
        Assert.Equal(Enumerable.Repeat(interval, count - 1).Append(96), waits);
        Assert.Equal((long)count + interval * (count - 1), last);
        Assert.Equal(last + 96, now);
        Assert.Equal(count > 1 ? interval + 1L : 0L, gap);
        Assert.Equal(0, c.MojangLearning.Repeats);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BlockedOrMissingRowsStopPlanningWithoutSkipping(bool denied)
    {
        int reads = 0;
        var plan = MojangPickBatch.Plan(First, 451, 3, k =>
        {
            reads++;
            return k == 1 ? Second : k == 2 ? (denied ? Blocked : null) : Third;
        }, n => n != Blocked.Name);
        Assert.Equal(2, reads);
        Assert.Equal(2, plan.Rows.Count);
        Assert.Equal(denied, plan.Boundary.HasValue);
        Assert.Equal(Second, plan.Rows[1]);
    }

    [Theory]
    [InlineData("暂停", 1)]
    [InlineData("拒绝", 1)]
    [InlineData("末键等待取消", 3)]
    public void InterruptedBatchIsIncompleteAndCannotResume(string reason, int expectedCount)
    {
        var plan = Plan(451, First, Second, Third);
        int sent = 0;
        Assert.False(plan.Send(16, 96, row =>
        {
            if (reason == "拒绝" && row == Second) return null;
            sent++;
            return (sent * 17L, sent * 17L + 1);
        }, ms => reason != "暂停" && (reason != "末键等待取消" || ms != 96), out _, out _));
        Assert.Equal(expectedCount, sent);
    }

    [Fact]
    public void ManualZeroDoesNotReenableRepeats()
    {
        var c = new AutoPickConfig { MojangLearningLevel = 2, RepeatFInterval = 0, InteractionDelay = 96 };
        var learner = new MojangPickLearning();
        learner.Begin(c, "手动禁用连点", null, 0);
        learner.Completed(Plan(523, First), 0, 0);
        Assert.False(learner.Observe(110, 523, Second, false, true));
        Assert.Equal(1, c.MojangLearning.Switches);
        Assert.Equal(0, c.MojangLearning.Repeats);
        Assert.Equal(0, c.MojangLearning.RepeatMs);
        Assert.Equal(0, c.RepeatFInterval);
        Assert.False(Plan(487, First, Second).Send(0, 96, _ => throw new Exception("不应发键"),
            _ => true, out _, out _));
    }

    // 每次只模拟一次可核验的底部下滚。是否结算这一轮取决于随后是否看见 F 消失。
    private static void Bottom(MojangPickLearning l, int gap, int y, MojangMatchResult? after,
        bool icon = true, long start = 0)
    {
        l.Scrolled(start, start, 0, null, false);
        l.Scrolled(start + gap, start + gap, 631, Blocked, true);
        long at = start + gap + l.Timing.WheelMs + 20;
        if (l.Observe(at, y, after, icon, false)) l.Observe(at + 50, y, after, icon, false);
    }

    private static void WheelRound(MojangPickLearning l, long start, params bool[] wraps)
    {
        foreach (bool wrapped in wraps)
        {
            Bottom(l, l.Timing.WheelMs + 5, wrapped ? 415 : 631, wrapped ? Second : Blocked, start: start);
            start += 900;
        }
        l.EndPrompt(start);
    }

    [Theory]
    [InlineData("", 0, 0)]
    [InlineData("成", 1, 0)]
    [InlineData("败", 1, 0)]
    [InlineData("败败", 1, 0)]
    [InlineData("成成成成", 1, 0)]
    [InlineData("败败成败败", 1, 0)]
    [InlineData("败败败", 0, 1)]
    [InlineData("败败败成", 0, 1)]
    [InlineData("成败败败败成败败败", 0, 1)]
    public void PromptIsSettledOnlyOnceEvenIfTheLastAttemptWraps(string attempts, int timely, int failed)
    {
        var c = new AutoPickConfig { MojangLearningLevel = 5 };
        var l = new MojangPickLearning();
        l.Begin(c, "整轮", null, 0);
        long time = 0;
        foreach (char result in attempts)
        {
            bool wrapped = result == '成';
            Bottom(l, 165, wrapped ? 415 : 631, wrapped ? Second : Blocked, start: time);
            time += 800;
            Assert.Equal(0, l.Timing.TimelyRounds + l.Timing.FailedRounds);
        }
        l.EndPrompt(time);
        l.EndPrompt(time + 40);
        Assert.Equal(timely, l.Timing.TimelyRounds);
        Assert.Equal(failed, l.Timing.FailedRounds);
        Assert.Equal(160, l.Timing.WheelMs);
    }

    [Fact]
    public void OnlyTwoConsecutiveFailedPromptsIncreaseDelayAndEmptyPromptsAreSkipped()
    {
        var c = new AutoPickConfig { MojangLearningLevel = 1 };
        var l = new MojangPickLearning();
        l.Begin(c, "整轮", null, 0);
        WheelRound(l, 0, false, false, false);
        Assert.Equal(160, l.Timing.WheelMs);
        WheelRound(l, 3000, true);
        WheelRound(l, 4000, false, false, false, true);
        l.Completed(Plan(523, First), 8000, 0);
        l.EndPrompt(8100);
        Assert.Equal(160, l.Timing.WheelMs);
        Assert.Equal(1, l.Timing.FailedRoundStreak);
        WheelRound(l, 9000, false, false, false);
        Assert.Equal(168, l.Timing.WheelMs);
        Assert.Equal(0, l.Timing.FailedRoundStreak);
        Assert.Equal(1, l.Timing.TimelyRounds);
        Assert.Equal(3, l.Timing.FailedRounds);
        Assert.Equal(160, c.ScrollAfterInterval);
    }

    [Fact]
    public void UnknownOrLateBottomCannotCreateAStallOrJoinTwoSequences()
    {
        var c = new AutoPickConfig { MojangLearningLevel = 1 };
        var l = new MojangPickLearning();
        l.Begin(c, "整轮", null, 0);
        Bottom(l, 500, 631, Blocked);
        Bottom(l, 209, 0, null, start: 1000);
        Bottom(l, 215, 415, First, false, 2000);
        Bottom(l, 215, 631, Second, start: 3000);
        Bottom(l, 215, 415, Blocked, start: 4000);
        Bottom(l, 215, 540, Second, start: 5000);
        l.EndPrompt(6000);
        Assert.Equal(0, l.Timing.TimelyRounds + l.Timing.FailedRounds);
        Bottom(l, 199, 631, Blocked, start: 7000);
        Bottom(l, 199, 631, Blocked, start: 8000);
        Bottom(l, 199, 0, null, start: 9000);
        Bottom(l, 199, 631, Blocked, start: 10000);
        l.EndPrompt(11000);
        Assert.Equal(1, l.Timing.TimelyRounds);
        Assert.Equal(0, l.Timing.FailedRounds);
    }

    [Fact]
    public void BottomWithoutPreviousWheelOrWithoutARecognizedRowIsUnknown()
    {
        var c = new AutoPickConfig { MojangLearningLevel = 1, ScrollAfterInterval = 80 };
        var l = new MojangPickLearning();
        l.Begin(c, "环境甲", null, 0);
        Assert.Equal(144, l.Timing.WheelMs);
        l.Scrolled(200, 200, 631, Blocked, true);
        l.Observe(380, 367, Second, true, true);
        l.Scrolled(381, 381, 631, null, true);
        l.Observe(539, 415, Second, true, true);
        Assert.Equal(0, l.Timing.TimelyRounds);
        Assert.Equal(0, l.Timing.FailedRounds);
    }

    [Fact]
    public void RoundTripAndResetDoNotChangePreferencesOrRevivePendingSample()
    {
        var c = new AutoPickConfig { MojangLearningLevel = 2, ScrollAfterInterval = 180 };
        var l = new MojangPickLearning();
        l.Begin(c, "环境甲", null, 0);
        Bottom(l, 187, 631, Blocked);
        l.EndPrompt(500);
        var copy = JsonSerializer.Deserialize<AutoPickConfig>(JsonSerializer.Serialize(c))!;
        Assert.Equal(c.MojangLearning, copy.MojangLearning);
        l.Begin(copy, "环境甲", null, 600);
        Assert.Equal(180, l.Timing.WheelMs);
        Assert.Equal(1, l.Timing.TimelyRounds);
        l.Completed(Plan(520, First, Second), 610, 22);
        var old = copy.MojangLearning;
        copy.ClearMojangLearning();
        Assert.False(copy.PublishLearning(old, old with { TimelyRounds = 200 }));
        l.Observe(710, 540, Second, false, true);
        Assert.Equal(new MojangLearningState(), copy.MojangLearning);
        Assert.Equal(2, copy.MojangLearningLevel);
        Assert.Equal(180, copy.ScrollAfterInterval);
    }

    [Fact]
    public void ChangingManualValueProjectOrEnvironmentInvalidatesPendingObservation()
    {
        var c = new AutoPickConfig { MojangLearningLevel = 2, ScrollAfterInterval = 180 };
        var l = new MojangPickLearning();
        l.Begin(c, "环境甲", null, 0);
        Bottom(l, 187, 631, Blocked);
        l.EndPrompt(500);
        Assert.Equal(1, l.Timing.TimelyRounds);
        Assert.Equal(180, l.Timing.WheelMs);
        l.Begin(c, "环境乙", null, 511);
        Assert.Equal(180, l.Timing.WheelMs);
        l.Completed(Plan(430, First, Second), 520, 25);
        l.Begin(c, "环境乙", new object(), 580);
        l.Observe(580, 430, Second, false, true);
        Assert.Equal(0, l.Timing.Repeats);
        c.InteractionDelay = 201;
        l.Begin(c, "环境甲", null, 601);
        Assert.Equal(201, l.Timing.InteractionMs);
    }

    [Theory]
    [InlineData(559, 487)]
    [InlineData(595, 451)]
    [InlineData(631, 415)]
    [InlineData(667, 379)]
    public void OnlyMatchingLayoutAndOneDownwardStepCountAsWrap(int last, int top)
    {
        var config = new AutoPickConfig { MojangLearningLevel = 3 };
        var l = new MojangPickLearning();
        l.Begin(config, "测试", null, 0);
        l.Scrolled(0, 0, 0, null, false);
        l.Scrolled(200, 200, last, Blocked, true);
        l.Observe(400, top + 36, Second, true, false);
        Assert.Equal(0, l.Timing.TimelyRounds);
        l.Scrolled(400, 400, last, Blocked, false);
        l.Observe(600, top, Second, true, false);
        Assert.Equal(0, l.Timing.TimelyRounds);
        l.Scrolled(600, 600, last, Blocked, true);
        l.Observe(800, top, Second, true, false);
        Assert.Equal(0, l.Timing.TimelyRounds);
        l.EndPrompt(850);
        Assert.Equal(1, l.Timing.TimelyRounds);
    }

    [Theory]
    [InlineData(559, 487)]
    [InlineData(595, 451)]
    [InlineData(631, 415)]
    [InlineData(667, 379)]
    public void ColorChangeAloneDoesNotProveWrapOrPickup(int bottom, int top)
    {
        var config = new AutoPickConfig { MojangLearningLevel = 3 };
        var learner = new MojangPickLearning();
        learner.Begin(config, "本机", null, 0);
        var blue = Row("教官的茶杯", 2);
        var purple = Row("教官的茶杯", 3);
        learner.Completed(Plan(523, blue), 0, 0);
        learner.Observe(80, 523, purple, false, true);
        Assert.Equal(0, learner.Timing.Switches);
        Assert.Equal(0, learner.Timing.Repeats);

        learner.Scrolled(200, 200, 0, null, false);
        long t = 400;
        foreach (var item in new[] { blue, purple, blue, purple, blue, purple })
        {
            learner.Scrolled(t, t, bottom, blue, true);
            learner.Observe(t + 180, top, item, true, false);
            t += 200;
        }
        Assert.Equal(0, learner.Timing.TimelyRounds);
        Assert.Equal(0, learner.Timing.FailedRounds);
        Assert.Equal(160, learner.Timing.WheelMs);
        learner.Scrolled(t, t, bottom, blue, true);
        learner.Observe(t + 180, top, Second, true, false);
        learner.EndPrompt(t + 220);
        Assert.Equal(1, learner.Timing.TimelyRounds);
    }

    [Fact]
    public void UnchangedBottomNeedsAnotherFrameAndDelayedWrapDoesNotSpeedUp()
    {
        var config = new AutoPickConfig { MojangLearningLevel = 3 };
        var l = new MojangPickLearning();
        l.Begin(config, "测试", null, 0);
        Bottom(l, 190, 415, Second);
        Bottom(l, 190, 415, Second);
        l.Scrolled(390, 390, 631, Blocked, true);
        Assert.True(l.Observe(571, 631, Blocked, true, false));
        Assert.Equal(0, l.Timing.FailedRounds);
        Assert.False(l.Observe(621, 415, First, true, false));
        Assert.Equal(0, l.Timing.TimelyRounds);
        l.EndPrompt(623);
        Assert.Equal(1, l.Timing.TimelyRounds);
        Assert.Equal(160, l.Timing.WheelMs);
        l.Scrolled(670, 670, 0, null, false);
        l.Scrolled(830, 830, 631, Blocked, true);
        Assert.True(l.Observe(1020, 631, Blocked, true, false));
        l.Reset();
        l.Begin(config, "测试", null, 1070);
        Assert.False(l.Observe(1070, 631, Blocked, true, false));
        Assert.Equal(0, l.Timing.FailedRounds);
    }

    [Theory]
    [InlineData(1, 17)]
    [InlineData(2, 18)]
    [InlineData(3, 19)]
    [InlineData(4, 20)]
    [InlineData(5, 21)]
    public void OrderedRemainderUsesTheExistingNextPlanAndNeverEstimatesAKeyTime(int level, int expected)
    {
        var c = new AutoPickConfig { MojangLearningLevel = level };
        var learner = new MojangPickLearning();
        learner.Begin(c, "批次", null, 0);
        learner.Completed(Plan(451, First, Second, Third), 125, 41);
        var prior = learner.TakeBatch();
        Assert.NotNull(prior);
        Assert.Null(learner.TakeBatch());
        Assert.False(learner.Observe(242, 488, Second, true, true));
        Assert.Equal(0, learner.Timing.Repeats);
        var next = Plan(488, Second, Third);
        learner.ObserveBatch(prior!, 242, 488, next, null);
        Assert.Equal(1, learner.Timing.Repeats);
        Assert.Equal(expected, learner.Timing.RepeatMs);
        Assert.Equal(0, learner.Timing.Switches);
        Assert.Equal(96, learner.Timing.InteractionMs);
        Assert.Equal(16, c.RepeatFInterval);
        Assert.Equal(96, c.InteractionDelay);
        learner.ObserveBatch(prior!, 242, 488, next, null);
        Assert.Equal(1, learner.Timing.Repeats);
        var waits = new List<int>();
        Assert.True(next.Send((int)learner.Timing.RepeatMs, 96, _ => (0, 1),
            ms => { waits.Add(ms); return true; }, out _, out _));
        Assert.Equal(new[] { expected, 96 }, waits);
    }

    [Fact]
    public void TwoItemsNeedTheSameBlockedBoundaryToResolveOneRemainingRow()
    {
        var c = new AutoPickConfig { MojangLearningLevel = 3 };
        var l = new MojangPickLearning();
        l.Begin(c, "批次", null, 0);
        l.Completed(Plan(451, First, Second, Blocked), 50, 20);
        l.ObserveBatch(l.TakeBatch()!, 195, 487, Plan(487, Second, Blocked), null);
        Assert.Equal(19, l.Timing.RepeatMs);
        Assert.Equal(1, l.Timing.Repeats);
    }

    [Theory]
    [InlineData("首行未变")]
    [InlineData("单个残留无边界")]
    [InlineData("整批同名")]
    [InlineData("同名异色")]
    [InlineData("顺序不同")]
    [InlineData("颜色不符")]
    [InlineData("多出一行")]
    [InlineData("新出现禁止项")]
    [InlineData("原边界缺失")]
    [InlineData("目标换名")]
    [InlineData("同位置")]
    [InlineData("反向移动")]
    [InlineData("位置太远")]
    [InlineData("过早")]
    [InlineData("过迟")]
    [InlineData("无F")]
    [InlineData("确认失败")]
    [InlineData("清除数据")]
    [InlineData("设置变更")]
    [InlineData("名单外其他项")]
    [InlineData("禁止项颜色不同")]
    public void AmbiguousBatchHasNoTimingEffect(string scenario)
    {
        var c = new AutoPickConfig { MojangLearningLevel = 3 };
        var l = new MojangPickLearning();
        l.Begin(c, "批次", null, 0);
        var original = scenario switch
        {
            "整批同名" => Plan(451, Second, Second, Third),
            "同名异色" => Plan(451, Row(Second.Name, 2), Second, Third),
            "原边界缺失" => Plan(379, First, Second, Third, Blocked),
            "单个残留无边界" => Plan(451, First, Second),
            "名单外其他项" or "禁止项颜色不同" => Plan(451, First, Second, Blocked),
            _ => Plan(451, First, Second, Third)
        };
        l.Completed(original, 100, 25);
        var sent = l.TakeBatch();
        Assert.NotNull(sent);
        int y = scenario switch
        {
            "同位置" => 451, "反向移动" => 415, "位置太远" => 559,
            "名单外其他项" or "禁止项颜色不同" => 523, _ => 487
        };
        var next = scenario switch
        {
            "首行未变" => original,
            "单个残留无边界" => Plan(y, Second),
            "顺序不同" => Plan(y, Third, Second),
            "颜色不符" => Plan(y, Row(Second.Name, 3), Third),
            "多出一行" => Plan(y, Second, Third, First),
            "新出现禁止项" => Plan(y, Second, Third, Blocked),
            "目标换名" => Plan(y, Second, Row("混沌机关")),
            "无F" or "确认失败" or "名单外其他项" or "禁止项颜色不同" => null,
            _ => Plan(y, Second, Third)
        };
        MojangMatchResult? blocked = scenario switch
        {
            "名单外其他项" => Row("烹饪"), "禁止项颜色不同" => Row(Blocked.Name, 2), _ => null
        };
        if (scenario == "清除数据") c.ClearMojangLearning();
        if (scenario == "设置变更") c.RepeatFInterval = 128;
        long now = scenario switch { "过早" => 160, "过迟" => 317, _ => 240 };
        l.ObserveBatch(sent!, now, y, next, blocked);
        Assert.Equal(scenario == "清除数据" ? 0 : 1, c.MojangLearning.RepeatProgress.Operations);
        Assert.Equal(0, c.MojangLearning.RepeatProgress.EvidenceCount);
        Assert.Equal(0, l.Timing.Repeats);
        Assert.Equal(16, l.Timing.RepeatMs);
    }

    [Fact]
    public void SmallRepeatIntervalCannotBeAggressivelyReducedEvenWithClearEvidence()
    {
        var c = new AutoPickConfig { MojangLearningLevel = 3, RepeatFInterval = 5 };
        var l = new MojangPickLearning();
        l.Begin(c, "批次", null, 0);
        for (int i = 0; i < 17; i++)
        {
            var plan = Plan(451, First, Second, Blocked);
            Assert.Equal(5, l.SelectDelays(plan, true).Repeat);
            l.Completed(plan, 200 * i, 10);
            l.ObserveBatch(l.TakeBatch()!, 200 * i + 130, 523, null, Blocked);
            Assert.Equal(5, l.Timing.RepeatMs);
        }
        Assert.Equal(17, l.Timing.Repeats);
        Assert.Equal(5, c.RepeatFInterval);
    }

    [Theory]
    [InlineData("滚动")]
    [InlineData("项目切换")]
    [InlineData("停用")]
    [InlineData("间隔过大")]
    [InlineData("交互重发")]
    [InlineData("手动禁用")]
    [InlineData("超出学习范围")]
    public void InterruptedOrUnsupportedBatchDoesNotLeaveAnObservation(string scenario)
    {
        var c = new AutoPickConfig { MojangLearningLevel = 3 };
        if (scenario == "手动禁用") c.RepeatFInterval = 0;
        if (scenario == "超出学习范围") c.RepeatFInterval = 500;
        var l = new MojangPickLearning();
        l.Begin(c, "批次", null, 0);
        if (scenario == "交互重发") l.Completed(Plan(451, First), 10, 0);
        l.Completed(Plan(451, First, Second, Third), 100, scenario == "间隔过大" ? 77 : 25);
        if (scenario == "滚动") l.Scrolled(150, 151, 0, null, false);
        if (scenario == "停用") l.Reset();
        if (scenario == "项目切换") l.Begin(c, "批次", new object(), 185);
        Assert.Null(l.TakeBatch());
        Assert.Equal(new MojangTrialProgress(1), c.MojangLearning.RepeatProgress);
        Assert.Equal(0, c.MojangLearning.Repeats);
    }

    [Theory]
    [InlineData(120, true)]
    [InlineData(121, false)]
    [InlineData(125, false)]
    public void SinglePressNeverUpdatesRepeatAndKeepsItsShortWindow(int ready, bool accepted)
    {
        var c = new AutoPickConfig { MojangLearningLevel = 3 };
        var l = new MojangPickLearning();
        l.Begin(c, "批次", null, 0);
        l.Completed(Plan(487, First), 0, 0);
        Assert.Null(l.TakeBatch());
        l.Observe(ready, 523, Second, false, true);
        Assert.Equal(accepted ? 1 : 0, l.Timing.Switches);
        Assert.Equal(0, l.Timing.Repeats);
        Assert.Equal(16, l.Timing.RepeatMs);
    }

    [Fact]
    public void PreviousSingleFrameVersionCannotSupplyBatchIntervalsOrClickCounts()
    {
        var c = new AutoPickConfig { MojangLearningLevel = 3 };
        // 用旧版实际字段构造输入，避免新版嵌套统计字段混入迁移样本。
        var priorJson = JsonSerializer.Serialize(new
        {
            Source = "本机", InitialInteraction = 96, InitialRepeat = 16, InitialWheel = 160,
            InteractionMs = 96.86216067, RepeatMs = 40, WheelMs = 190,
            Switches = 4, Repeats = 3, Wraps = 13, Stalls = 1, WrapStreak = 2
        });
        Assert.True(c.PublishLearning(c.MojangLearning, JsonSerializer.Deserialize<MojangLearningState>(priorJson)!));
        Assert.Equal(0, c.MojangLearning.DisplayedSwitches);
        Assert.Equal(0, c.MojangLearning.DisplayedRepeats);
        Assert.Equal(0, c.MojangLearning.TimelyRounds + c.MojangLearning.FailedRounds);
        Assert.DoesNotContain("Displayed", JsonSerializer.Serialize(c.MojangLearning));
        var l = new MojangPickLearning();
        l.Begin(c, "本机", null, 0);
        Assert.Equal(2, l.Timing.BatchVersion);
        Assert.Equal(96, l.Timing.InteractionMs);
        Assert.Equal(16, l.Timing.RepeatMs);
        Assert.Equal(190, l.Timing.WheelMs);
        Assert.Equal(0, l.Timing.TimelyRounds);
        Assert.Equal(0, l.Timing.Switches);
        Assert.Equal(0, l.Timing.Repeats);
        l.Completed(Plan(451, First, Second, Third), 100, 28);
        l.ObserveBatch(l.TakeBatch()!, 250, 487, Plan(487, Second, Third), null);
        var copy = JsonSerializer.Deserialize<AutoPickConfig>(JsonSerializer.Serialize(c))!;
        l.Begin(copy, "本机", null, 300);
        Assert.Equal(19, l.Timing.RepeatMs);
        Assert.Equal(1, l.Timing.Repeats);
        Assert.Equal(16, copy.RepeatFInterval);
        Assert.Equal(0, l.Timing.TimelyRounds);
    }

    [Fact]
    public void ZeroInteractionStaysOffAndNeverSuppliesARepeatEstimate()
    {
        var c = new AutoPickConfig { MojangLearningLevel = 5, InteractionDelay = 0 };
        var l = new MojangPickLearning();
        l.Begin(c, "批次", null, 0);
        l.Completed(Plan(487, First), 0, 0);
        l.Observe(80, 523, Second, false, true);
        Assert.Equal(0, l.Timing.InteractionMs);
        Assert.Equal(0, l.Timing.Switches);
        Assert.Equal(0, l.Timing.Repeats);
    }

    [Fact]
    public void ChildLearningStaysInMemoryAndDoesNotOverwriteMainConfig()
    {
        var root = new AutoPickConfig { MojangLearningLevel = 3 };
        var child = JsonSerializer.Deserialize<AutoPickConfig>(JsonSerializer.Serialize(root))!;
        int saves = 0;
        child.PropertyChanged += (_, _) => saves++;
        var learner = new MojangPickLearning();
        learner.Begin(child, "分身", null, 0, persist: false);
        root.ClearMojangLearning();
        root.RepeatFInterval = 97;
        root.MojangLearningLevel = 0;
        Bottom(learner, 184, 631, Blocked);
        learner.EndPrompt(420);
        learner.Begin(child, "分身", null, 425, persist: false);
        Assert.Equal(1, learner.Timing.TimelyRounds);
        Assert.Equal(0, saves);
        Assert.Equal(new MojangLearningState(), child.MojangLearning);
        Assert.Equal(0, root.MojangLearningLevel);
        Assert.Equal(97, root.RepeatFInterval);
    }

    [Fact]
    public void ChangedLeaseListsKeyAndCancellationInvalidateOldFrames()
    {
        var c = new AutoPickConfig();
        using var cts = new CancellationTokenSource();
        var group = new AutoPickGroupConfig { WhiteList = ["烹饪"] };
        using var project = new MojangPickProject(new ScriptGroupProject());
        var old = new MojangPickScope(null, cts, new object(), project, group, group.WhiteList, group.BlackList,
            1, c, false, 2, "F", 60, 16, 120, .85);
        Assert.True(old.Accepts(old));
        Assert.False(old.Accepts(old with { Owner = null }));
        Assert.False(old.Accepts(old with { Owner = new object() }));
        Assert.False(old.Accepts(old with { Session = null }));
        Assert.False(old.Accepts(old with { ListVersion = 2 }));
        Assert.False(old.Accepts(old with { White = [] }));
        Assert.False(old.Accepts(old with { Black = ["烹饪"] }));
        Assert.False(old.Accepts(old with { Key = "G" }));
        Assert.False(old.Accepts(old with { Distance = 0 }));
        Assert.False(old.Accepts(old with { Distance = -120 }));
        Assert.False(old.Accepts(old with { Distance = 240 }));
        cts.Cancel();
        Assert.False(old.Accepts(old));
        var idle = old with { Owner = new object(), Session = null, Cancellation = null };
        Assert.True(idle.Accepts(idle));
        var filter = new MojangPickFilter();
        filter.SetCurrentGroup("甲", group);
        Assert.True(filter.ShouldPick("烹饪"));
        project.Dispose();
        Assert.Null(MojangPickProject.Current);
        filter.SetCurrentGroup(null, null);
        Assert.False(filter.ShouldPick("烹饪"));
        filter.SetCurrentGroup("乙", new AutoPickGroupConfig { BlackList = ["烹饪"] });
        Assert.False(filter.ShouldPick("烹饪"));
    }

    [Fact]
    public void NativeInputRequiresTheBoundForegroundWindow()
    {
        Assert.False(MojangPickScope.CanInput(InputBackendKind.Win32, false));
        Assert.True(MojangPickScope.CanInput(InputBackendKind.Win32, true));
        Assert.False(MojangPickScope.CanInput(InputBackendKind.Gamepad, true));
    }

    [Theory]
    [InlineData(559, 631)]
    [InlineData(595, 667)]
    public void IntermediateRowCannotTeachAStallEvenWhenLowerTemplateIsUnknown(int y, int below)
    {
        var config = new AutoPickConfig { MojangLearningLevel = 3 };
        var learner = new MojangPickLearning();
        learner.Begin(config, "本机", null, 0);
        Assert.True(MojangPickLearning.AmbiguousBottom(y));
        foreach (bool known in new[] { true, false })
        {
            int anchor = MojangPickLearning.BottomAnchor(y, known);
            Assert.Equal(known ? 0 : y, anchor);
            learner.Scrolled(0, 0, 0, null, false);
            learner.Scrolled(200, 200, anchor, Blocked, anchor > 0);
            Assert.False(learner.Observe(400, y, Blocked, true, false));
            Assert.False(learner.Observe(450, y, Blocked, true, false));
            learner.Scrolled(0, 0, 0, null, false);
            learner.Scrolled(200, 200, anchor, Blocked, anchor > 0);
            Assert.False(learner.Observe(400, below, Second, true, false));
        }
        Assert.Equal(0, learner.Timing.TimelyRounds);
        Assert.Equal(0, learner.Timing.FailedRounds);
        Assert.Equal(160, learner.Timing.WheelMs);
    }

    private static void ClearBatch(MojangPickLearning l, long time, long gap = 28)
    {
        l.Completed(Plan(451, First, Second, Blocked), time, gap);
        l.ObserveBatch(l.TakeBatch()!, time + 115, 523, null, Blocked);
        l.EndPrompt(time + 180);
    }

    private static long QualifyRepeat(MojangPickLearning l, long time, int count)
    {
        for (int i = 0; i < count; i++) ClearBatch(l, time + i * 200);
        return time + count * 200;
    }

    private static long QualifySingle(MojangPickLearning l, long time, int count)
    {
        for (int i = 0; i < count; ++i)
        {
            l.Completed(Plan(487, First), time, 0);
            l.Observe(time + 110, 523, Second, true, true);
            l.EndPrompt(time + 170);
            time += 200;
        }
        return time;
    }

    private static long QualifyWheel(MojangPickLearning l, long time, int count)
    {
        for (int i = 0; i < count; i++) WheelRound(l, time + i * 1000, true);
        return time + count * 1000;
    }

    [Theory]
    [InlineData(1, 32)]
    [InlineData(3, 16)]
    [InlineData(5, 8)]
    public void ShortRepeatNeedsTwoIsolatedFasterBatchesWithFreshEvidence(int level, int count)
    {
        var c = new AutoPickConfig { MojangLearningLevel = level };
        var l = new MojangPickLearning();
        var plan = Plan(451, First, Second, Blocked);
        l.Begin(c, "试用", null, 0);
        for (int i = 0; i < 2; i++)
        {
            long t = QualifyRepeat(l, i * 10_000, count - 1);
            Assert.Equal(16, l.SelectDelays(plan, true).Repeat);
            ClearBatch(l, t + 400);
            foreach (var skipped in new[] { Plan(451, First, Second), Plan(451, First, First, Blocked),
                Plan(379, First, Second, Third, Blocked) })
                Assert.Equal(16, l.SelectDelays(skipped, true).Repeat);
            var candidate = l.SelectDelays(plan, true);
            Assert.Equal(15, candidate.Repeat);
            Assert.Equal(96, candidate.After);
            Assert.Equal(16, c.MojangLearning.RepeatMs);
            var waits = new List<int>();
            int presses = 0;
            long clock = t + 700;
            Assert.True(plan.Send(candidate.Repeat, candidate.After, _ =>
            {
                presses++;
                clock += 10;
                return (clock - 10, clock);
            }, ms => { waits.Add(ms); clock += ms; return true; }, out var at, out var gap));
            Assert.Equal(2, presses);
            Assert.Equal(new[] { 15, 96 }, waits);
            l.Completed(plan, at, gap, candidate, 15);
            Assert.Equal(16, l.SelectDelays(plan, true).Repeat);
            l.ObserveBatch(l.TakeBatch()!, at + 115, 523, null, Blocked);
            l.EndPrompt(at + 180);
            Assert.Equal(i == 0 ? 16 : 15, c.MojangLearning.RepeatMs);
            Assert.Equal(16, c.RepeatFInterval);
        }
    }

    [Theory]
    [InlineData("没有下一帧")]
    [InlineData("实际间隔没缩短")]
    [InlineData("实际等待没缩短")]
    [InlineData("名单变化")]
    [InlineData("同名不确定")]
    [InlineData("重置")]
    [InlineData("清除数据")]
    public void InconclusiveRepeatNeverChangesTheStableValue(string scenario)
    {
        var c = new AutoPickConfig { MojangLearningLevel = 3 };
        var l = new MojangPickLearning();
        var plan = Plan(451, First, Second, Blocked);
        l.Begin(c, "试用", null, 0);
        for (int i = 0; i < 2; i++)
        {
            long t = QualifyRepeat(l, i * 5000, 16);
            var trial = l.SelectDelays(plan, true);
            Assert.Equal(15, trial.Repeat);
            l.Completed(plan, t + 700, scenario == "实际间隔没缩短" ? 28 : 26, trial,
                scenario == "实际等待没缩短" ? 17 : 15);
            var sent = l.TakeBatch()!;
            if (scenario == "重置") l.Reset();
            if (scenario == "清除数据") c.ClearMojangLearning();
            if (scenario != "没有下一帧")
                l.ObserveBatch(sent, t + 810, 523, null, scenario switch
                {
                    "名单变化" => Third, "同名不确定" => First, _ => Blocked
                });
            l.EndPrompt(t + 900);
            l.Begin(c, "试用", null, t + 950);
            Assert.Equal(16, l.Timing.RepeatMs);
            Assert.Equal(16, l.SelectDelays(plan, true).Repeat);
        }
    }

    [Theory]
    [InlineData(1, 64, 32, 15)]
    [InlineData(2, 48, 24, 12)]
    [InlineData(3, 32, 16, 9)]
    [InlineData(4, 24, 12, 6)]
    [InlineData(5, 16, 8, 3)]
    public void EachParameterRequiresItsOwnOperationsAndFourTimesAsManyAfterFailure(
        int level, int singles, int repeats, int rounds)
    {
        var c = new AutoPickConfig { MojangLearningLevel = level };
        var l = new MojangPickLearning();
        var one = Plan(487, First);
        var pair = Plan(451, First, Second, Blocked);
        l.Begin(c, "次数", null, 0);
        long t = 0;
        foreach (int factor in new[] { 1, 4 })
        {
            t = QualifySingle(l, t, singles * factor - 1);
            Assert.Equal(96, l.SelectDelays(one, true).After);
            t = QualifySingle(l, t, 1);
            var shortWait = l.SelectDelays(one, true);
            Assert.Equal(94, shortWait.After);
            Assert.Equal(0, l.Timing.SingleProgress.Operations);
            if (factor == 1)
            {
                l.Completed(one, t, 0, shortWait, 94);
                l.Observe(t + 110, 487, First, true, true);
                Assert.True(l.Timing.SingleProgress.Recovering);
            }
            l.EndPrompt(t += 200);
        }
        foreach (int factor in new[] { 1, 4 })
        {
            t = QualifyRepeat(l, t, repeats * factor - 1);
            Assert.Equal(16, l.SelectDelays(pair, true).Repeat);
            t = QualifyRepeat(l, t, 1);
            var shortWait = l.SelectDelays(pair, true);
            Assert.Equal(15, shortWait.Repeat);
            Assert.Equal(0, l.Timing.RepeatProgress.Operations);
            if (factor == 1)
            {
                l.Completed(pair, t, 24, shortWait, 15);
                l.ObserveBatch(l.TakeBatch()!, t + 110, 487, Plan(487, Second, Blocked), null);
                Assert.True(l.Timing.RepeatProgress.Recovering);
                Assert.Equal(16, l.Timing.RepeatMs);
            }
            l.EndPrompt(t += 200);
        }
        foreach (int factor in new[] { 1, 4 })
        {
            t = QualifyWheel(l, t, rounds * factor - 1);
            l.Scrolled(t, t, 0, null, false);
            l.ExpectBottom(631, Blocked, t);
            Assert.False(l.CanCheckBottom(t + 156, 631));
            l.EndPrompt(t += 400);
            t = QualifyWheel(l, t, 1);
            l.Scrolled(t, t, 0, null, false);
            l.ExpectBottom(631, Blocked, t);
            Assert.True(l.AcceptBottom(t + 156, 631, Blocked));
            Assert.Equal(0, l.Timing.WheelProgress.Operations);
            if (factor == 1)
            {
                l.Scrolled(t + 156, t + 156, 631, Blocked, true, true);
                Assert.True(l.Observe(t + 326, 631, Blocked, true, false));
                Assert.False(l.Observe(t + 376, 631, Blocked, true, false));
                Assert.True(l.Timing.WheelProgress.Recovering);
            }
            l.EndPrompt(t += 500);
            Assert.Equal(0, l.Timing.WheelProgress.Operations);
        }
    }

    [Fact]
    public void AFailedTrialRevokesOtherQualificationsAndIdleOrRestartCannotBypassRecovery()
    {
        var c = new AutoPickConfig { MojangLearningLevel = 5 };
        var l = new MojangPickLearning();
        var pair = Plan(451, First, Second, Blocked);
        var one = Plan(487, First);
        l.Begin(c, "试用", null, 0);
        long t = QualifySingle(l, 0, 16);
        var first = l.SelectDelays(one, true);
        l.Completed(one, t, 0, first, 94);
        l.Observe(t + 108, 523, Second, true, true);
        l.EndPrompt(t + 180);
        t = QualifySingle(l, t + 200, 16);
        t = QualifyWheel(l, t, 3);
        t = QualifyRepeat(l, t, 8);
        Assert.True(l.Timing.SingleProgress.ConfirmedOnce);
        var trial = l.SelectDelays(pair, true);
        l.Completed(pair, t, 24, trial, 15);
        l.ObserveBatch(l.TakeBatch()!, t + 110, 487, Plan(487, Second, Blocked), null);
        l.EndPrompt(t + 180);
        Assert.Equal(16, l.Timing.RepeatMs);
        Assert.Equal(new MojangTrialProgress(Recovering: true), l.Timing.RepeatProgress);
        Assert.Equal(default, l.Timing.SingleProgress);
        Assert.Equal(default, l.Timing.WheelProgress);
        t = QualifyRepeat(l, t + 200, 8);
        c = JsonSerializer.Deserialize<AutoPickConfig>(JsonSerializer.Serialize(c))!;
        l = new MojangPickLearning();
        t += 86_400_000;
        l.Begin(c, "试用", new object(), t);
        Assert.Equal(8, l.Timing.RepeatProgress.Operations);
        Assert.Equal(16, l.SelectDelays(pair, true).Repeat);
        t = QualifySingle(l, t, 15);
        t = QualifyWheel(l, t, 2);
        Assert.Equal(96, l.SelectDelays(one, true).After);
        l.Scrolled(t, t, 0, null, false);
        l.ExpectBottom(631, Blocked, t);
        Assert.False(l.CanCheckBottom(t + 156, 631));
        l.EndPrompt(t += 500);
        t = QualifyWheel(l, t, 1);
        l.Scrolled(t, t, 0, null, false);
        l.ExpectBottom(631, Blocked, t);
        Assert.True(l.CanCheckBottom(t + 156, 631));
        l.EndPrompt(t += 500);
        t = QualifySingle(l, t, 1);
        var retry = l.SelectDelays(one, true);
        Assert.Equal(94, retry.After);
        l.Completed(one, t, 0, retry, 94);
        l.Observe(t + 110, 487, First, true, true);
        l.EndPrompt(t + 180);
        Assert.True(l.Timing.SingleProgress.Recovering);
        Assert.True(l.Timing.RepeatProgress.Recovering);
        t = QualifyRepeat(l, t + 200, 31);
        Assert.Equal(16, l.SelectDelays(pair, true).Repeat);
        QualifyRepeat(l, t, 1);
        Assert.Equal(15, l.SelectDelays(pair, true).Repeat);
    }

    [Theory]
    [InlineData(94, 108, 94)]
    [InlineData(96, 108, 96)]
    [InlineData(94, 111, 96)]
    [InlineData(94, 200, 96)]
    public void ShortInteractionRequiresBothActualWaitAndFirstNaturalRowChange(int waited, int elapsed, int expected)
    {
        var c = new AutoPickConfig { MojangLearningLevel = 3 };
        var l = new MojangPickLearning();
        l.Begin(c, "试用", null, 0);
        var plan = Plan(487, First);
        for (int i = 0; i < 2; i++)
        {
            long t = QualifySingle(l, i * 8000, 32);
            Assert.Equal(96, l.SelectDelays(plan, false).After);
            var candidate = l.SelectDelays(plan, true);
            Assert.Equal(94, candidate.After);
            Assert.Equal(16, candidate.Repeat);
            Assert.Equal(96, c.MojangLearning.InteractionMs);
            l.Completed(plan, t + 700, 0, candidate, waited);
            l.Observe(t + 700 + elapsed, 523, Second, true, true);
            l.EndPrompt(t + 1000);
            Assert.Equal(i == 0 ? 96 : expected, c.MojangLearning.InteractionMs);
            Assert.Equal(96, c.InteractionDelay);
        }
    }

    [Fact]
    public void ATrialBlocksAnotherParameterOnlyInTheSamePrompt()
    {
        var c = new AutoPickConfig { MojangLearningLevel = 3 };
        var l = new MojangPickLearning();
        l.Begin(c, "试用", null, 0);
        long t = QualifySingle(l, 0, 32);
        t = QualifyRepeat(l, t, 16);
        var pair = Plan(451, First, Second, Blocked);
        var one = Plan(487, First);
        var first = l.SelectDelays(pair, true);
        Assert.Equal(15, first.Repeat);
        l.Completed(pair, t, 23, first, 15);
        Assert.Equal(96, l.SelectDelays(one, true).After);
        l.EndPrompt(t + 200);
        Assert.Equal(94, l.SelectDelays(one, true).After);
        Assert.Equal(0, l.Timing.RepeatProgress.Operations);
    }

    [Theory]
    [InlineData("连续", 600)]
    [InlineData("超窗", 601)]
    [InlineData("跳轮", 200)]
    [InlineData("切档", 200)]
    [InlineData("重建", 200)]
    public void MissingFramesDoNotReleaseTheTrialUntilThePromptDisappears(string scenario, int gap)
    {
        var c = new AutoPickConfig { MojangLearningLevel = 3 };
        var l = new MojangPickLearning();
        l.Begin(c, "试用", null, 0);
        long t = QualifySingle(l, 0, 32);
        t = QualifyWheel(l, t, 9);
        t = QualifyRepeat(l, t, 16);
        var pair = Plan(451, First, Second, Blocked);
        var one = Plan(487, First);
        var trial = l.SelectDelays(pair, true);
        Assert.Equal(15, trial.Repeat);
        l.Completed(pair, t, 24, trial, 15);
        if (scenario == "跳轮") l.Reset();
        if (scenario == "切档") c.MojangLearningLevel = 5;
        if (scenario == "重建") l = new MojangPickLearning();
        t += gap;
        l.Begin(c, "试用", null, t);
        if (scenario == "连续") Assert.NotNull(l.TakeBatch());
        else Assert.Null(l.TakeBatch());
        Assert.Equal(96, l.SelectDelays(one, true).After);
        l.Scrolled(t, t, 0, null, false);
        l.ExpectBottom(631, Blocked, t);
        Assert.False(l.CanCheckBottom(t + 156, 631));
        l.EndPrompt(t + 200);
        Assert.Equal(94, l.SelectDelays(one, true).After);
    }

    [Fact]
    public void CountsAloneCannotReplaceSuccessfulEvidenceAndThreeKeysAreOneBatch()
    {
        var c = new AutoPickConfig { MojangLearningLevel = 5 };
        var l = new MojangPickLearning();
        l.Begin(c, "试用", null, 0);
        var pair = Plan(451, First, Second, Blocked);
        var one = Plan(487, First);
        for (int i = 0; i < 20; i++)
        {
            l.Completed(Plan(451, First, Second, Third), 400 * i, 25);
            l.EndPrompt(400 * i + 180);
            l.Completed(one, 400 * i + 200, 0);
            l.EndPrompt(400 * i + 380);
        }
        Assert.Equal(new MojangTrialProgress(20), l.Timing.RepeatProgress);
        Assert.Equal(new MojangTrialProgress(20), l.Timing.SingleProgress);
        Assert.Equal(default, l.Timing.WheelProgress);
        long t = QualifyRepeat(l, 8000, 2);
        t = QualifySingle(l, t, 2);
        Assert.Equal(16, l.SelectDelays(pair, true).Repeat);
        Assert.Equal(96, l.SelectDelays(one, true).After);
        t = QualifySingle(l, t, 1);
        Assert.Equal(94, l.SelectDelays(one, true).After);
        l.EndPrompt(t);
        t = QualifyRepeat(l, t, 1);
        Assert.Equal(15, l.SelectDelays(pair, true).Repeat);
        l.EndPrompt(t);
        Assert.Equal(16, l.SelectDelays(pair, true).Repeat);
        Assert.Equal(96, l.SelectDelays(one, true).After);
    }

    [Fact]
    public void ChangingLevelRechecksCountsAndClearRemovesBothQualificationsAndEvidence()
    {
        var c = new AutoPickConfig { MojangLearningLevel = 5 };
        var l = new MojangPickLearning();
        var pair = Plan(451, First, Second, Blocked);
        l.Begin(c, "切档", null, 0);
        long t = QualifyRepeat(l, 0, 8);
        c.MojangLearningLevel = 1;
        l.Begin(c, "切档", new object(), t);
        Assert.Equal(16, l.SelectDelays(pair, true).Repeat);
        Assert.Equal(8, l.Timing.RepeatProgress.Operations);
        c.MojangLearningLevel = 5;
        l.Begin(c, "切档", null, t + 200);
        Assert.Equal(15, l.SelectDelays(pair, true).Repeat);
        l.EndPrompt(t + 400);
        t = QualifyRepeat(l, t + 500, 8);
        c.ClearMojangLearning();
        l.Begin(c, "切档", null, t);
        Assert.Equal(default, l.Timing.RepeatProgress);
        Assert.Equal(16, l.SelectDelays(pair, true).Repeat);
        Assert.Equal(16, c.RepeatFInterval);
    }

    [Fact]
    public void OrdinaryFeedbackClearsOnlyTheAffectedEvidenceAndDoesNotEraseOtherCounts()
    {
        var c = new AutoPickConfig { MojangLearningLevel = 5 };
        var l = new MojangPickLearning();
        l.Begin(c, "常规反馈", null, 0);
        long t = QualifySingle(l, 0, 12);
        t = QualifyRepeat(l, t, 7);
        t = QualifyWheel(l, t, 2);
        var single = l.Timing.SingleProgress;
        var wheel = l.Timing.WheelProgress;
        var pair = Plan(451, First, Second, Blocked);
        l.Completed(pair, t, 26);
        l.ObserveBatch(l.TakeBatch()!, t + 110, 487, Plan(487, Second, Blocked), null);
        l.EndPrompt(t + 180);
        Assert.Equal(21, l.Timing.RepeatMs);
        Assert.Equal(new MojangTrialProgress(8), l.Timing.RepeatProgress);
        Assert.Equal(single, l.Timing.SingleProgress);
        Assert.Equal(wheel, l.Timing.WheelProgress);
        Assert.Equal(21, l.SelectDelays(pair, true).Repeat);
        WheelRound(l, t + 200, false, false, false);
        Assert.Equal(new MojangTrialProgress(3), l.Timing.WheelProgress);
        t = QualifyWheel(l, t + 3200, 2);
        l.Scrolled(t, t, 0, null, false);
        l.ExpectBottom(631, Blocked, t);
        Assert.False(l.CanCheckBottom(t + 156, 631));
        l.EndPrompt(t + 400);
        WheelRound(l, t + 500, false, false);
        l.Scrolled(t + 2500, t + 2500, 0, null, false);
        l.ExpectBottom(631, Blocked, t + 2500);
        Assert.True(l.CanCheckBottom(t + 2656, 631));
    }

    [Fact]
    public void RestartPreservesConfirmationButDoesNotRepeatTheTrial()
    {
        var c = new AutoPickConfig { MojangLearningLevel = 5 };
        var l = new MojangPickLearning();
        var pair = Plan(451, First, Second, Blocked);
        l.Begin(c, "重启", null, 0);
        for (int round = 0; round < 2; round++)
        {
            long t = QualifyRepeat(l, 0, 8);
            var choice = l.SelectDelays(pair, true);
            Assert.Equal(15, choice.Repeat);
            l.Completed(pair, t, 25, choice, 15);
            l.ObserveBatch(l.TakeBatch()!, t + 110, 523, null, Blocked);
            c = JsonSerializer.Deserialize<AutoPickConfig>(JsonSerializer.Serialize(c))!;
            l = new MojangPickLearning();
            l.Begin(c, "重启", new object(), 0);
            Assert.Null(l.TakeBatch());
            Assert.Equal(round == 0, l.Timing.RepeatProgress.ConfirmedOnce);
            Assert.Equal(0, l.SelectDelays(pair, true).Reference);
            Assert.Equal(round == 0 ? 16 : 15, l.Timing.RepeatMs);
        }
    }

    [Theory]
    [InlineData(160, 156)]
    [InlineData(146, 144)]
    [InlineData(148, 144)]
    public void ThreeTimelyPromptsAllowOnlyOneKnownBottomAndTwoVerifiedTrialsCommit(int initial, int shorter)
    {
        var c = new AutoPickConfig { MojangLearningLevel = 5, ScrollAfterInterval = initial };
        var l = new MojangPickLearning();
        l.Begin(c, "试用", null, 0);
        for (int i = 0; i < 2; ++i)
        {
            long t = 10_000 * i;
            WheelRound(l, t, false, false, true);
            WheelRound(l, t + 3000, false);
            l.EndPrompt(t + 4000);
            l.Scrolled(t + 4100, t + 4100, 0, null, false);
            l.ExpectBottom(631, Blocked, t + 4100);
            Assert.False(l.CanCheckBottom(t + 4100 + shorter, 631));
            l.EndPrompt(t + 4400);
            WheelRound(l, t + 4500, false, true);
            Assert.Equal(initial, c.MojangLearning.WheelMs);
            long scroll = t + 6500;
            l.Scrolled(scroll, scroll, 0, null, false);
            l.ExpectBottom(631, Blocked, scroll);
            Assert.False(l.CanCheckBottom(scroll + shorter - 1, 631));
            Assert.False(l.CanCheckBottom(scroll + shorter, 667));
            Assert.True(l.CanCheckBottom(scroll + shorter, 631));
            Assert.True(l.AcceptBottom(scroll + shorter, 631, Blocked));
            Assert.False(l.AcceptBottom(scroll + shorter, 631, Blocked));
            long at = scroll + shorter;
            l.Scrolled(at, at, 631, Blocked, true, true);
            l.Observe(at + initial + 25, 415, Second, true, false);
            Assert.Equal(initial, c.MojangLearning.WheelMs);
            l.EndPrompt(at + initial + 100);
            Assert.Equal(i == 0 ? initial : shorter, c.MojangLearning.WheelMs);
        }
        Assert.Equal(initial, c.ScrollAfterInterval);
        Assert.Equal(8, c.MojangLearning.TimelyRounds);
    }

    [Theory]
    [InlineData("实际下滚晚了")]
    [InlineData("只见一帧停底")]
    [InlineData("丢失F")]
    [InlineData("未知物品")]
    [InlineData("不同底行")]
    [InlineData("同名异色")]
    public void UnconfirmedBottomTrialCannotLowerTheStableDelay(string reason)
    {
        var c = new AutoPickConfig { MojangLearningLevel = 4 };
        var l = new MojangPickLearning();
        l.Begin(c, "试用", null, 0);
        for (int i = 0; i < 2; i++)
        {
            long start = QualifyWheel(l, 7000 * i, 6);
            l.Scrolled(start, start, 0, null, false);
            l.ExpectBottom(631, Blocked, start);
            Assert.True(l.CanCheckBottom(start + 156, 631));
            bool expected = l.AcceptBottom(start + 156, 631,
                reason == "不同底行" ? Third : reason == "同名异色" ? Row(Blocked.Name, 2) : Blocked);
            Assert.Equal(reason is not ("不同底行" or "同名异色"), expected);
            if (expected)
            {
                long at = start + (reason == "实际下滚晚了" ? 166 : 156);
                l.Scrolled(at, at, 631, Blocked, true, true);
                if (reason == "只见一帧停底") Assert.True(l.Observe(at + 170, 631, Blocked, true, false));
                if (reason == "未知物品") l.Observe(at + 170, 415, null, true, false);
                if (reason == "实际下滚晚了") l.Observe(at + 170, 415, Second, true, false);
            }
            l.EndPrompt(start + 500);
            Assert.Equal(160, l.Timing.WheelMs);
        }
    }

    [Fact]
    public void OneStallOnShorterWheelIsTimelyForTheRoundButImmediatelyCoolsTrials()
    {
        var c = new AutoPickConfig { MojangLearningLevel = 5 };
        var l = new MojangPickLearning();
        l.Begin(c, "试用", null, 0);
        QualifyWheel(l, 0, 3);
        l.Scrolled(3000, 3000, 0, null, false);
        l.ExpectBottom(667, Blocked, 3000);
        Assert.True(l.AcceptBottom(3156, 667, Blocked));
        l.Scrolled(3156, 3156, 667, Blocked, true, true);
        Assert.True(l.Observe(3330, 667, Blocked, true, false));
        Assert.False(l.Observe(3380, 667, Blocked, true, false));
        l.EndPrompt(3450);
        Assert.Equal(4, c.MojangLearning.TimelyRounds);
        Assert.Equal(0, c.MojangLearning.FailedRounds);
        Assert.Equal(160, c.MojangLearning.WheelMs);
        QualifyWheel(l, 4000, 3);
        l.Scrolled(8000, 8000, 0, null, false);
        l.ExpectBottom(667, Blocked, 8000);
        Assert.False(l.CanCheckBottom(8156, 667));
    }

    [Theory]
    [InlineData(0, 0, 181, 181)]
    [InlineData(0, 3, 95, 95)]
    [InlineData(0, 3, 0, 0)]
    [InlineData(3, 0, 95, 144)]
    [InlineData(3, 3, 181, 181)]
    [InlineData(5, 0, 480, 480)]
    public void LastScrollDeadlineSurvivesLevelChange(int level, int next, int manual, int delay)
    {
        var c = new AutoPickConfig { MojangLearningLevel = level, ScrollAfterInterval = manual };
        var l = new MojangPickLearning();
        var wait = new MojangWheelWait();
        l.Begin(c, "测试", null, 0);
        wait.Start(100, c, l);
        c.MojangLearningLevel = next;
        l.Reset();
        l.Begin(c, "测试", null, 101);
        Assert.Equal(delay > 0, wait.Waiting(100));
        if (delay > 0) Assert.True(wait.Waiting(100 + delay - 1));
        Assert.False(wait.Waiting(100 + delay));
        Assert.False(l.CanCheckBottom(100 + delay - 1, 631));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(0, 2)]
    [InlineData(3, 1)]
    [InlineData(3, 2)]
    public void InterruptedScrollKeepsDeadlineFromLastDeliveredStep(int level, int delivered)
    {
        var c = new AutoPickConfig { MojangLearningLevel = level, ScrollAfterInterval = 95 };
        var l = new MojangPickLearning();
        l.Begin(c, "滚动中断", null, 0);
        var wait = new MojangWheelWait();
        for (int i = 0; i < delivered; i++) wait.Start(100 + i * 16, c, l);
        l.Reset();
        c.MojangLearningLevel = level == 0 ? 3 : 0;
        l.Begin(c, "滚动中断", null, 145);
        int until = 100 + (delivered - 1) * 16 + (level == 0 ? 95 : 144);
        Assert.True(wait.Waiting(until - 1));
        Assert.False(wait.Waiting(until));
        Assert.Equal(new MojangLearningState(), c.MojangLearning);
    }

    [Fact]
    public void TaskNetworkPauseAfterFirstKeyStopsBatchAndDoesNotAffectGlobalPickup()
    {
        var c = new AutoPickConfig { MojangLearningLevel = 3 };
        var l = new MojangPickLearning();
        l.Begin(c, "测试", null, 0);
        var scope = MojangPickScope.Create(null, c, new object());
        bool paused = false;
        int keys = 0;
        var plan = Plan(451, First, Second, Third);
        bool sent = plan.Send(16, 96, row =>
        {
            if (!scope.AllowsPickup(false, () => paused)) return null;
            keys++;
            paused = true;
            return (0, 1);
        }, _ => scope.AllowsPickup(false, () => paused), out var last, out var gap);
        if (sent) l.Completed(plan, last, gap);
        Assert.False(sent);
        Assert.Equal(1, keys);
        Assert.Null(l.TakeBatch());
        Assert.Equal(new MojangLearningState(), c.MojangLearning);
        var dispatcher = new TaskTriggerDispatcher(null!, null!, null!);
        var idle = MojangPickScope.Create(null, c, dispatcher);
        Assert.True(idle.AllowsPickup(false, () => throw new Exception("无任务不读网络门")));
        Assert.False(idle.AllowsPickup(true));
        dispatcher.StopTimer();
    }

    [Fact]
    public void PreviousUnconfirmedReductionsAreNotAdoptedAndNewConfirmedValuesSurviveReload()
    {
        var c = new AutoPickConfig { MojangLearningLevel = 3 };
        var prior = new MojangLearningState
        {
            Source = "旧版本", InitialInteraction = 96, InitialRepeat = 16, InitialWheel = 160,
            BatchVersion = 1, InteractionMs = 82, RepeatMs = 13, WheelMs = 148, Repeats = 5
        };
        Assert.True(c.PublishLearning(c.MojangLearning, prior));
        var l = new MojangPickLearning();
        l.Begin(c, "旧版本", null, 0);
        Assert.Equal(96, l.Timing.InteractionMs);
        Assert.Equal(16, l.Timing.RepeatMs);
        Assert.Equal(160, l.Timing.WheelMs);
        Assert.Equal(5, l.Timing.DisplayedRepeats);
        var accepted = l.Timing with { InteractionMs = 94, RepeatMs = 15, WheelMs = 156 };
        Assert.True(c.PublishLearning(prior, accepted));
        var copy = JsonSerializer.Deserialize<AutoPickConfig>(JsonSerializer.Serialize(c))!;
        l.Begin(copy, "旧版本", null, 100);
        Assert.Equal(accepted, l.Timing);
        Assert.Equal(16, copy.RepeatFInterval);
        Assert.Equal(96, copy.InteractionDelay);
        Assert.Equal(160, copy.ScrollAfterInterval);
    }

    [Fact]
    public void EarlierCaptureAndFasterRealWheelGapMustBothHoldWithRecognitionCost()
    {
        var c = new AutoPickConfig { MojangLearningLevel = 5 };
        var l = new MojangPickLearning();
        l.Begin(c, "成本", null, 0);
        for (int i = 0; i < 2; i++)
        {
            long t = i * 10_000;
            foreach (int gap in new[] { 194, 196, 210 })
            {
                Bottom(l, gap, 415, Second, start: t);
                l.EndPrompt(t + 500);
                t += 600;
            }
            l.Scrolled(t, t, 0, null, false);
            l.ExpectBottom(631, Blocked, t);
            Assert.False(l.CanCheckBottom(t + 160, 631));
            Assert.True(l.AcceptBottom(t + 157, 631, Blocked));
            // 截图和识别占用 19 ms，实际间隔 176 ms，短于先前三轮最快的 194 ms。
            l.Scrolled(t + 176, t + 176, 631, Blocked, true, true);
            l.Observe(t + 350, 415, Second, true, false);
            l.EndPrompt(t + 400);
            Assert.Equal(i == 0 ? 160 : 156, l.Timing.WheelMs);
        }
    }

    [Fact]
    public void IdleAfterStallCannotJoinRoundsOrResumeAShortWheelAcrossConfigurationChange()
    {
        var c = new AutoPickConfig { MojangLearningLevel = 5 };
        var l = new MojangPickLearning();
        l.Begin(c, "试用", null, 0);
        Bottom(l, 170, 631, Blocked);
        l.Begin(c, "试用", null, 3000);
        l.EndPrompt(3100);
        Assert.Equal(0, l.Timing.TimelyRounds + l.Timing.FailedRounds);
        QualifyWheel(l, 4000, 3);
        l.Scrolled(7000, 7000, 0, null, false);
        l.ExpectBottom(631, Blocked, 7000);
        Assert.True(l.CanCheckBottom(7156, 631));
        c.ClearMojangLearning();
        Assert.False(l.CanCheckBottom(7156, 631));
        l.Begin(c, "试用", null, 7156);
        Assert.False(l.AcceptBottom(7156, 631, Blocked));
        Assert.Equal(0, l.Timing.TimelyRounds);
    }

    // 只用真实调度器的租约和帧快照。不启动定时器，不创建应用窗口，不接入任何输入设备。
    public class UnusedDevice : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IDisposable.Dispose)) return null;
            throw new InvalidOperationException("离线测试不得访问设备：" + targetMethod?.Name);
        }
    }

    private static T Device<T>() where T : class => DispatchProxy.Create<T, UnusedDevice>();

    private static GameRuntime OfflineRuntime() => new(GameRuntimeKind.Win32Window,
        Device<IGameWindow>(), Device<IGameCapture>(), Device<IInputBackend>(),
        Device<IMaskWindowDrawingBoard>(), Device<IMaskWindowMapState>());

    [Theory]
    [InlineData(0, true, false)]
    [InlineData(1, false, false)]
    [InlineData(2, true, true)]
    [InlineData(3, false, true)]
    [InlineData(4, true, false)]
    [InlineData(5, false, false)]
    public void CompletedProjectCannotLeaveAnUnscopedLease(int level, bool enabled, bool interrupted)
    {
        using var runtime = OfflineRuntime();
        var cfg = new AutoPickConfig { Enabled = enabled, MojangLearningLevel = level };
        var dispatcher = new TaskTriggerDispatcher(null!, null!, null!);
        var group = new ScriptGroup { Name = "甲" };
        group.Config.AutoPickConfig.BlackList.Add(First.Name);
        group.Config.AutoPickConfig.WhiteList.Add("烹饪");
        var filter = new MojangPickFilter();
        dispatcher.BeginTask();
        MojangPickScope active = default;
        try
        {
            using var project = new MojangPickProject(new ScriptGroupProject { GroupInfo = group });
            var lease = dispatcher.AddTrigger("AutoPick");
            dispatcher.SyncTriggerStates(runtime, cfg);
            active = dispatcher.PickFrame;
            Assert.NotNull(lease);
            Assert.Same(lease, active.Owner);
            Assert.Same(project, active.Session);
            Assert.True(active.Accepts(dispatcher.ReadPickScope(runtime, cfg)));
            filter.SetCurrentGroup("甲", active.Group);
            Assert.False(filter.ShouldPick(First.Name));
            Assert.True(filter.ShouldPick("烹饪"));
            if (interrupted) throw new OperationCanceledException();
        }
        catch (OperationCanceledException) when (interrupted)
        {
        }

        // 外层还在等待下个项目，尚未 ClearTriggers，任务租约不能退化成全局模式。
        dispatcher.SyncTriggerStates(runtime, cfg);
        var between = dispatcher.PickFrame;
        Assert.Null(between.Owner);
        Assert.False(between.Accepts(dispatcher.ReadPickScope(runtime, cfg)));
        Assert.False(active.Accepts(between));
        dispatcher.EndTask();
        dispatcher.SyncTriggerStates(runtime, cfg);
        var idle = dispatcher.PickFrame;
        Assert.Equal(enabled, idle.Owner != null);
        Assert.Null(idle.Session);
        Assert.Null(idle.Group);
        Assert.False(active.Accepts(idle));
        filter.SetCurrentGroup(null, idle.Group);
        Assert.True(filter.ShouldPick(First.Name));
        Assert.False(filter.ShouldPick("烹饪"));
        dispatcher.StopTimer();
    }

    [Fact]
    public void ChangeAfterCaptureInvalidatesOnlyTheOldFrame()
    {
        using var runtime = OfflineRuntime();
        using var otherRuntime = OfflineRuntime();
        var dispatcher = new TaskTriggerDispatcher(null!, null!, null!);
        var config = new AutoPickConfig { MojangLearningLevel = 3 };

        MojangPickScope Capture()
        {
            dispatcher.SyncTriggerStates(runtime, config);
            return dispatcher.PickFrame;
        }

        bool CanUseFrame() => dispatcher.PickFrame.Accepts(dispatcher.ReadPickScope(runtime, config));

        dispatcher.BeginTask();
        using (var project = new MojangPickProject(new ScriptGroupProject()))
        {
            var first = dispatcher.AddTrigger("AutoPick");
            var frame = Capture();
            Assert.Same(first, frame.Owner);
            Assert.True(CanUseFrame());
            Assert.False(frame.Accepts(dispatcher.ReadPickScope(otherRuntime, config)));
            using (dispatcher.AddTrigger("AutoPick"))
            {
                Assert.False(CanUseFrame());
                Capture();
                Assert.True(CanUseFrame());
            }
            Assert.False(CanUseFrame());
            Capture();
            Assert.True(CanUseFrame());
            first!.Dispose();
            Assert.False(CanUseFrame());
            dispatcher.AddTrigger("AutoPick");
            Capture();
            dispatcher.EndTask();
            Assert.False(CanUseFrame());
            Capture();
            Assert.True(CanUseFrame());
            Assert.Null(dispatcher.PickFrame.Session);
        }

        dispatcher.BeginTask();
        using (var a = new MojangPickProject(new ScriptGroupProject()))
        {
            dispatcher.AddTrigger("AutoPick");
            Capture();
        }
        using (var b = new MojangPickProject(new ScriptGroupProject()))
        {
            Assert.False(CanUseFrame());
            dispatcher.ClearTriggers();
            dispatcher.AddTrigger("AutoPick");
            Assert.False(CanUseFrame());
            Assert.Same(b, Capture().Session);
            Assert.True(CanUseFrame());
        }
        dispatcher.ClearTriggers();
        using (dispatcher.AddTrigger("AutoPick"))
        {
            // 无脚本项目的独立任务仍可使用合法租约。
            Assert.NotNull(Capture().Owner);
            Assert.True(CanUseFrame());
        }
        dispatcher.EndTask();
        dispatcher.StopTimer();
    }
}
