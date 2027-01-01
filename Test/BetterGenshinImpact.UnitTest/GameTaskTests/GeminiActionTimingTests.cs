using System.Text.Json;
using BetterGI.Plugin.GeminiTeleport;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.Service;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

[CollectionDefinition(nameof(GeminiActionTimingTests), DisableParallelization = true)]
public class GeminiActionTimingCollection { }

[Collection(nameof(GeminiActionTimingTests))]
public class GeminiActionTimingTests
{
    private const double From = 2.493056, Target = 5.728258, Settled = 5.756944;

    private static TpConfig Config(int level = 5, double scale = 5) => new()
    {
        UseGeminiTeleport = true,
        Gemini = new() { LearningLevel = level, InputIntervalMultiplier = scale }
    };

    private static TpConfig Reload(TpConfig tp) =>
        JsonSerializer.Deserialize<TpConfig>(JsonSerializer.Serialize(tp, ConfigService.JsonOptions), ConfigService.JsonOptions)!;

    private static GeminiActionTiming Start(TpConfig tp, RouteStrategyKind kind, bool waypoint = true)
    {
        var a = new GeminiActionTiming(tp, new(tp));
        a.SetPlan(kind, waypoint);
        return a;
    }

    private static int Slider(TpConfig tp, string sample = "正常")
    {
        var d = new GeminiTeleportSettings(tp).CreateDelayProfile();
        var a = Start(tp, RouteStrategyKind.ZoomOnly);
        int delay = a.BeginSlider(d.OperationStepDelayMs, From, Target, sample != "补滚");
        if (sample != "输入中断") a.SliderReleased();
        if (sample is "补读" or "采样异常") a.Invalidate();
        if (sample == "首帧滞后") a.SliderFrame(From);
        if (sample is "原位救回" or "非原位" or "移动光标" or "缺前帧" or "二次未到")
        {
            if (sample != "缺前帧") a.SliderFrame(From);
            a.SliderFrame(From);
            a.SliderRetry(sample == "非原位" ? 3.5 : From, sample == "移动光标");
            if (sample != "二次未到") a.SliderSettled(1, Settled, Target, false);
        }
        else
        {
            a.SliderFrame(sample == "读空" ? null : Settled);
            if (sample != "读空")
                a.SliderSettled(0, sample == "未到目标" ? 4.4 : Settled, Target, sample == "遮挡");
        }
        Assert.Equal(d.ClickHoldMs, a.BeforePoint(d.ClickHoldMs, true, 0));
        a.ClickReleased();
        a.PointResult(sample != "列表", false);
        a.Complete(sample != "二次未到", sample != "失焦", sample == "重读" ? 1 : 0);
        return delay;
    }

    private static int Click(TpConfig tp, string sample = "正常", bool verified = true)
    {
        var d = new GeminiTeleportSettings(tp).CreateDelayProfile();
        var a = Start(tp, RouteStrategyKind.DirectClick, sample != "非锚点");
        if (sample is "补救" or "缩放" or "先拖图") a.Invalidate();
        int hold = a.BeforePoint(d.ClickHoldMs, verified, 0);
        if (sample != "输入中断") a.ClickReleased();
        if (sample == "截图异常") a.Invalidate();
        a.PointResult(sample == "正常", sample is "无响应" or "截图异常");
        if (sample is "无响应" or "改点" or "列表重开")
        {
            Assert.Equal(d.ClickHoldMs, a.BeforePoint(d.ClickHoldMs, true, 0));
            a.ClickReleased();
            a.PointResult(true, false);
        }
        a.Complete(true, sample != "失焦", sample == "重读" ? 1 : 0);
        return hold;
    }

    [Theory]
    [InlineData(0, 28, 4, 42, 5)]
    [InlineData(1, 14, 3, 21, 4)]
    [InlineData(2, 10, 3, 15, 4)]
    [InlineData(3, 8, 2, 12, 3)]
    [InlineData(4, 6, 2, 9, 3)]
    [InlineData(5, 4, 1, 6, 2)]
    public void EachLevelRequiresActualOpportunitiesAndLaterConfirmations(int level, int sliders, int checks,
        int clicks, int clickChecks)
    {
        var tp = Config(level);
        for (int i = 0; i < sliders; i++) Assert.Equal(25, Slider(tp, "首帧滞后"));
        for (int i = 0; i < clicks; i++) Assert.Equal(20, Click(tp));
        for (int i = 0; i < checks; i++)
        {
            tp = Reload(tp);
            Assert.Equal(25, tp.Gemini.Learning.SliderInterval!.IntervalMs);
            Assert.Equal(i, tp.Gemini.Learning.SliderInterval!.Passed);
            Assert.Equal(24, Slider(tp));
        }
        Assert.Equal(24, Slider(Reload(tp)));
        for (int i = 0; i < clickChecks; i++)
        {
            tp = Reload(tp);
            Assert.Equal(20, tp.Gemini.Learning.ClickHoldInterval!.IntervalMs);
            Assert.Equal(i, tp.Gemini.Learning.ClickHoldInterval!.Passed);
            Assert.Equal(19, Click(tp));
        }
        Assert.Equal(19, Click(Reload(tp)));
        Assert.Equal(24, tp.Gemini.Learning.SliderInterval!.IntervalMs);
        Assert.Equal(19, tp.Gemini.Learning.ClickHoldInterval!.IntervalMs);
        Assert.Null(tp.Gemini.Learning.DragStepInterval);
        Assert.Equal(5, tp.Gemini.InputIntervalMultiplier);
    }

    [Theory]
    [InlineData("补滚")]
    [InlineData("补读")]
    [InlineData("遮挡")]
    [InlineData("缺前帧")]
    [InlineData("二次未到")]
    [InlineData("非原位")]
    [InlineData("输入中断")]
    [InlineData("读空")]
    [InlineData("列表")]
    [InlineData("采样异常")]
    [InlineData("失焦")]
    [InlineData("重读")]
    [InlineData("未到目标")]
    [InlineData("移动光标")]
    public void SliderRejectsAmbiguousEvidence(string sample)
    {
        var tp = Config();
        Slider(tp);
        var saved = tp.Gemini.Learning;
        Slider(tp, sample);
        Assert.Same(saved, tp.Gemini.Learning);
    }

    [Fact]
    public void SameOriginRecoveryIncreasesOrdinaryDelayButOnlyRevertsAChallenge()
    {
        var tp = Config();
        Assert.Equal(25, Slider(tp, "原位救回"));
        tp = Reload(tp);
        for (int i = 0; i < 8; i++) Assert.Equal(26, Slider(tp));
        Assert.Equal(25, Slider(tp, "原位救回"));
        Assert.Equal(26, Slider(Reload(tp)));
        Assert.Equal(2, tp.Gemini.Learning.SliderInterval!.Setbacks);
        Assert.Equal(20, Click(tp));
    }

    [Theory]
    [InlineData("补救")]
    [InlineData("非锚点")]
    [InlineData("失焦")]
    [InlineData("输入中断")]
    [InlineData("重读")]
    [InlineData("截图异常")]
    [InlineData("列表重开")]
    [InlineData("改点")]
    [InlineData("先拖图")]
    [InlineData("缩放")]
    public void ClickDoesNotCountUnrelatedRecoveryOrMissingEvidence(string sample)
    {
        var tp = Config();
        Click(tp);
        var saved = tp.Gemini.Learning;
        Click(tp, sample);
        Assert.Same(saved, tp.Gemini.Learning);
        Assert.Equal(20, Click(tp, "无响应", verified: false));
        Assert.Same(saved, tp.Gemini.Learning);
    }

    [Fact]
    public void OnlyRepeatedVerifiedSilenceIncreasesAnOrdinaryHold()
    {
        var tp = Config();
        Assert.Equal(20, Click(tp, "无响应"));
        Assert.True(tp.Gemini.Learning.ClickHoldSilencePending);
        Assert.Equal(20, Click(tp));
        Assert.False(tp.Gemini.Learning.ClickHoldSilencePending);
        Assert.Equal(20, Click(tp, "无响应"));
        tp = Reload(tp);
        Assert.Equal(20, Click(tp, "无响应"));
        Assert.False(tp.Gemini.Learning.ClickHoldSilencePending);
        Assert.Equal(21, Click(Reload(tp)));
        Assert.Equal(25, Slider(tp));
    }

    [Fact]
    public void TrialSilenceRevertsImmediatelyButWrongPanelDoesNotCharge()
    {
        var tp = Config();
        for (int i = 0; i < 6; i++) Click(tp);
        Assert.Equal(19, Click(tp, "改点"));
        Assert.Equal(0, tp.Gemini.Learning.ClickHoldInterval!.Setbacks);
        Assert.Equal(20, Click(tp));
        Assert.Equal(19, Click(tp, "无响应"));
        Assert.Equal(1, tp.Gemini.Learning.ClickHoldInterval!.Setbacks);
        Assert.Equal(20, Click(Reload(tp)));
    }

    [Theory]
    [InlineData(0, 16, 14)]
    [InlineData(.099, 16, 14)]
    [InlineData(.100, 16, 14)]
    [InlineData(.495, 17, 14)]
    [InlineData(.5, 17, 14)]
    [InlineData(1, 18, 15)]
    [InlineData(5, 25, 20)]
    [InlineData(15, 51, 36)]
    [InlineData(25, 77, 52)]
    public void MultiplierIsTheSeedAndOffKeepsHistory(double scale, int rawSlider, int rawHold)
    {
        var tp = Config(scale: scale);
        for (int i = 0; i < 8; i++)
        {
            if (i < 4) Assert.Equal(rawSlider, Slider(tp));
            if (i < 6) Assert.Equal(rawHold, Click(tp));
        }
        int slider = rawSlider - 1;
        int hold = rawHold - 1;
        Assert.Equal(slider, Slider(tp));
        Assert.Equal(hold, Click(tp));
        Assert.Equal(hold, Click(tp));
        var saved = tp.Gemini.Learning;
        tp.Gemini.LearningLevel = GeminiLearning.OffLevel;
        Assert.Equal(rawSlider, Slider(tp));
        Assert.Equal(rawHold, Click(tp));
        Assert.Same(saved, tp.Gemini.Learning);
        tp = Reload(tp);
        tp.Gemini.LearningLevel = 5;
        Assert.Equal(slider, Slider(tp));
        Assert.Equal(hold, Click(tp));
        tp.Gemini.ResetLearning();
        Assert.Equal(rawSlider, Slider(tp));
        Assert.Equal(rawHold, Click(tp));
    }

    [Fact]
    public void StaleOrSupersededSamplesCannotOverwriteLaterLearning()
    {
        var tp = Config();
        var a = Start(tp, RouteStrategyKind.ZoomOnly);
        a.BeginSlider(25, From, Target, true);
        a.SliderReleased();
        a.SliderSettled(0, Settled, Target, false);
        a.BeforePoint(20, true, 0);
        a.PointResult(true, false);
        Slider(tp, "原位救回");
        var saved = tp.Gemini.Learning;
        a.Complete(true, true, 0);
        Assert.Same(saved, tp.Gemini.Learning);
        foreach (var change in new Action<GeminiTeleportConfig>[]
        {
            c => c.LearningLevel = 6, c => c.InputIntervalMultiplier = 3, c => c.ResetLearning(),
            c => c.RecognitionDelayScale = 2, c => c.LearningLevel = 1
        })
        {
            tp = Config();
            a = Start(tp, RouteStrategyKind.DirectClick);
            a.BeforePoint(20, true, 0);
            a.ClickReleased();
            a.PointResult(true, false);
            change(tp.Gemini);
            var before = tp.Gemini.Learning;
            a.Complete(true, true, 0);
            Assert.Same(before, tp.Gemini.Learning);
        }
    }

    [Fact]
    public void TimingCannotOverrideConditionsAndShouldNotTouchOtherFields()
    {
        var tp = Config();
        var settings = new GeminiTeleportSettings(tp);
        Assert.True(GeminiActionTiming.Enabled(settings, 1920, 1080, 0, false, 0));
        Assert.False(GeminiActionTiming.Enabled(settings, 1920, 1080, 0, false, 1));
        Assert.False(GeminiActionTiming.Enabled(settings, 1920, 1080, 1, false, 0));
        Assert.False(GeminiActionTiming.Enabled(settings, 1920, 1080, 0, true, 0));
        Assert.False(GeminiActionTiming.Enabled(settings, 1600, 900, 0, false, 0));
        foreach (var route in new[] { RouteStrategyKind.SwitchAreaThenPlan, RouteStrategyKind.ZoomAndDrag,
                     RouteStrategyKind.RecenterAndClick, RouteStrategyKind.DirectDrag })
        {
            var a = Start(tp, route);
            Assert.Equal(25, a.BeginSlider(25, From, Target, true));
            Assert.Equal(20, a.BeforePoint(20, true, 0));
            a.ClickReleased();
            a.PointResult(true, false);
            a.Complete(true, true, 0);
        }
        Assert.Equal(new GeminiLearningState(), tp.Gemini.Learning);
        tp.Gemini.Learning = new() { CompletionCount = 3, CompletionMs = 2450 };
        Slider(tp);
        Click(tp);
        Assert.Equal(3, tp.Gemini.Learning.CompletionCount);
        Assert.Equal(2450, tp.Gemini.Learning.CompletionMs);
    }

    private static (int Before, int After, int Step) Drag(TpConfig tp, string outcome = "正常", int steps = 34)
    {
        var settings = new GeminiTeleportSettings(tp);
        var d = settings.CreateDelayProfile();
        var drag = new GeminiDragTiming(tp, settings, d.DragStepIntervalMs);
        var holds = drag.BeginHolds(d.DragPreHoldMs, steps);
        if (outcome == "未按下")
        {
            drag.Complete(false, true, 0);
            return (holds.Before, holds.After, d.DragStepIntervalMs);
        }
        drag.HoldsCompleted();
        int step = drag.Begin(steps, outcome != "低反差");
        for (int i = 0; i < steps; i++) drag.StepCompleted();
        const double zoom = 8d / 3;
        var end = new DragLocateResult(true, default, false, UsedLandmarks: true, MeasuredZoom: zoom);
        switch (outcome)
        {
            case "零位移": drag.NoMotion(); break;
            case "补读": drag.NoMotionAfterLocate(end with { Retried = true }, zoom, true, true, false, 0); break;
            case "变档": drag.NoMotionAfterLocate(end with { ZoomChanged = true }, zoom, true, true, false, 0); break;
            case "低反差": drag.NoMotion(); break;
            default:
                drag.VerifyDrag(true);
                drag.Observe(new("Teyvat", zoom, true, end, false, 1384.8, 1139.99, 27, .86, 1167),
                    1, zoom, true, 0);
                break;
        }
        drag.BeforePoint();
        if (outcome == "补点") drag.BeforePoint();
        drag.PointResult(true);
        drag.Complete(true, outcome != "失焦", 0);
        return (holds.Before, holds.After, step);
    }

    [Fact]
    public void ALongDragChangesOnlyOneInputAndRechecksEachAcceptedHold()
    {
        var tp = Config();
        for (int i = 0; i < 4; i++) Assert.Equal((25, 25, 2), Drag(tp, steps: 23 + i));
        Assert.Equal((25, 25, 1), Drag(tp));
        Assert.Equal(4, tp.Gemini.Learning.DragBeforeInterval!.Clean);
        Assert.Equal((25, 25, 1), Drag(tp));
        Assert.Equal((25, 25, 1), Drag(tp));
        for (int i = 0; i < 2; i++) Assert.Equal((24, 25, 1), Drag(tp));
        Assert.True(tp.Gemini.Learning.DragBeforeInterval!.Recheck);
        tp = Reload(tp);
        Assert.Equal((24, 25, 1), Drag(tp));
        Assert.False(tp.Gemini.Learning.DragBeforeInterval!.Recheck);
        Assert.Equal((24, 24, 1), Drag(tp));
        Assert.Equal((24, 24, 1), Drag(tp));
        Assert.True(tp.Gemini.Learning.DragAfterInterval!.Recheck);
        Assert.Equal((24, 24, 1), Drag(tp));
        Assert.Equal(1, tp.Gemini.Learning.DragStepInterval!.IntervalMs);
        Assert.Equal(25, Slider(tp));
        Assert.Equal(20, Click(tp));
        var saved = tp.Gemini.Learning;
        tp.Gemini.LearningLevel = 6;
        Assert.Equal((25, 25, 10), Drag(tp));
        Assert.Same(saved, tp.Gemini.Learning);
        tp.Gemini.LearningLevel = 5;
        Assert.Equal((24, 24, 1), Drag(tp));
    }

    [Theory]
    [InlineData(7, true)]
    [InlineData(9, true)]
    [InlineData(10, false)]
    [InlineData(12, false)]
    public void FailedPressTrialOrRecheckOnlyRevertsThatPhase(int prior, bool before)
    {
        var tp = Config();
        for (int i = 0; i < prior; i++) Drag(tp);
        var saved = tp.Gemini.Learning;
        Assert.Equal(before ? (24, 25, 1) : (24, 24, 1), Drag(tp, "零位移"));
        var result = tp.Gemini.Learning;
        Assert.Same(saved.DragStepInterval, result.DragStepInterval);
        Assert.Same(before ? saved.DragAfterInterval : saved.DragBeforeInterval,
            before ? result.DragAfterInterval : result.DragBeforeInterval);
        var reverted = before ? result.DragBeforeInterval! : result.DragAfterInterval!;
        Assert.Equal(25, reverted.IntervalMs);
        Assert.False(reverted.Recheck);
        Assert.Equal(1, reverted.Setbacks);
        var next = Drag(Reload(tp));
        Assert.Equal(25, before ? next.Before : next.After);
        Assert.Equal(1, next.Step);
    }

    [Theory]
    [InlineData("低反差")]
    [InlineData("补读")]
    [InlineData("变档")]
    [InlineData("补点")]
    [InlineData("失焦")]
    [InlineData("未按下")]
    public void InconclusiveDragDoesNotChargeAPressOrStep(string reason)
    {
        var tp = Config();
        for (int i = 0; i < 7; i++) Drag(tp);
        var saved = tp.Gemini.Learning;
        Drag(tp, reason);
        Assert.Same(saved.DragStepInterval, tp.Gemini.Learning.DragStepInterval);
        Assert.Equal(25, tp.Gemini.Learning.DragBeforeInterval!.IntervalMs);
        Assert.Equal(0, tp.Gemini.Learning.DragBeforeInterval!.Setbacks);
        Assert.Same(saved.DragAfterInterval, tp.Gemini.Learning.DragAfterInterval);
    }

    [Theory]
    [InlineData(0, 16)]
    [InlineData(.099, 16)]
    [InlineData(.100, 16)]
    [InlineData(1, 18)]
    [InlineData(5, 25)]
    [InlineData(15, 51)]
    public void StepRiskDoesNotPenalizePressesAndNewMultiplierRestartsAtTwo(double multiplier, int hold)
    {
        var tp = Config(scale: multiplier);
        Assert.Equal((hold, hold, 2), Drag(tp, "零位移"));
        Assert.Null(tp.Gemini.Learning.DragAfterInterval);
        Assert.Null(tp.Gemini.Learning.DragBeforeInterval);
        Assert.Equal((hold, hold, 3), Drag(Reload(tp)));
        tp.Gemini.InputIntervalMultiplier = 25;
        Assert.Equal((77, 77, 2), Drag(tp));
    }

    [Fact]
    public void AllFiveIntervalsCanReachZeroWithoutChangingTwoAtOnceOrWrapping()
    {
        var tp = Config(scale: 1);
        for (int n = 0; n < 250; n++)
        {
            tp = Reload(tp);
            var before = tp.Gemini.Learning;
            var z = Drag(tp);
            int changes = (z.Before != (before.DragBeforeInterval?.IntervalMs ?? 18) ? 1 : 0)
                + (z.After != (before.DragAfterInterval?.IntervalMs ?? 18) ? 1 : 0)
                + (z.Step != (before.DragStepInterval?.IntervalMs ?? 2) ? 1 : 0);
            Assert.InRange(changes, 0, 1);
            Assert.InRange(Slider(tp), 0, 18);
            Assert.InRange(Click(tp), 0, 15);
        }
        tp = Reload(tp);
        Assert.Equal((0, 0, 0), Drag(tp));
        Assert.Equal(0, Slider(tp));
        Assert.Equal(0, Click(tp));
        Assert.Equal(0, Slider(tp, "原位救回"));
        Assert.Equal(1, Slider(Reload(tp)));
        Assert.Equal(0, Click(tp, "无响应"));
        Assert.Equal(0, Click(tp, "无响应"));
        Assert.Equal(1, Click(Reload(tp)));
        Assert.Equal((0, 0, 0), Drag(tp, "零位移"));
        Assert.Equal((0, 0, 1), Drag(Reload(tp)));
        var large = Config(scale: double.MaxValue);
        Assert.Equal(int.MaxValue, Slider(large, "原位救回"));
        Assert.Equal(int.MaxValue, Slider(large));
        Assert.Equal(int.MaxValue, Click(large));
        Assert.Equal((int.MaxValue, int.MaxValue, 2), Drag(large, "零位移"));
    }

    [Fact]
    public void FirstShorterClickCrossesTheWaitBranchAndRiskReturnsToFifteen()
    {
        var tp = Config(scale: 1);
        for (int n = 0; n < 6; n++) Assert.Equal(15, Click(tp));
        Assert.Equal(14, Click(tp));
        tp = Reload(tp);
        Assert.Equal(14, Click(tp, "无响应"));
        Assert.Equal(15, Click(Reload(tp)));
        Assert.Equal(1, tp.Gemini.Learning.ClickHoldInterval!.Setbacks);
    }

    [Fact]
    public void UnverifiedEmptyMapAndRecomputedPointDeferWithoutPenalty()
    {
        var tp = Config();
        for (int i = 0; i < 6; i++) Click(tp);
        Assert.Equal(19, Click(tp, "无响应", verified: false));
        Assert.Equal(0, tp.Gemini.Learning.ClickHoldInterval!.Setbacks);
        Assert.False(tp.Gemini.Learning.ClickHoldSilencePending);
        Assert.Equal(20, Click(tp));
    }

    [Theory]
    [InlineData(9, true)]
    [InlineData(12, false)]
    public void MidDragStopRestoresUnverifiedHoldWithoutChargingPartialSteps(int warm, bool before)
    {
        var tp = Config(scale: 15);
        tp.Gemini.Learning = new() { DragStepInterval = new() { Multiplier = 15, Level = 5, IntervalMs = 8 } };
        for (int i = 0; i < warm; i++) Drag(tp);
        var saved = tp.Gemini.Learning;
        Assert.True((before ? saved.DragBeforeInterval : saved.DragAfterInterval)!.Recheck);
        var drag = new GeminiDragTiming(tp, new(tp), 30);
        var holds = drag.BeginHolds(51, 34);
        Assert.Equal(50, before ? holds.Before : holds.After);
        drag.HoldsCompleted();
        Assert.True(drag.Begin(34, true) > 6);
        for (int i = 0; i < 18; i++) drag.StepCompleted();
        drag.Invalidate(); // 中途检查停止，未跑完的步间不能计失败
        drag.Complete(false, true, 0);
        var current = tp.Gemini.Learning;
        Assert.Same(saved.DragStepInterval, current.DragStepInterval);
        var check = before ? current.DragBeforeInterval! : current.DragAfterInterval!;
        Assert.Equal(51, check.IntervalMs);
        Assert.False(check.Recheck);
        Assert.Equal(0, check.Setbacks);
        var next = Drag(Reload(tp));
        Assert.Equal(51, before ? next.Before : next.After);
    }

    [Theory]
    [InlineData(0, 7)]
    [InlineData(18, 8)]
    public void IncompleteStepTrialDefersOnlyWhenItReachedTheWait(int actual, int next)
    {
        var tp = Config(scale: 15);
        tp.Gemini.Learning = new() { DragStepInterval = new() { Multiplier = 15, Level = 5, IntervalMs = 8 } };
        for (int i = 0; i < 4; i++) Drag(tp);
        var r = new GeminiDragTiming(tp, new(tp), 30);
        r.BeginHolds(51, 34);
        r.HoldsCompleted();
        Assert.Equal(7, r.Begin(34, true));
        for (int i = 0; i < actual; i++) r.StepCompleted();
        r.Invalidate();
        r.Complete(false, true, 0);
        Assert.Equal(0, tp.Gemini.Learning.DragStepInterval!.Setbacks);
        Assert.Equal(next, Drag(tp).Step);
    }

    [Fact]
    public void ButtonSeenWithSecondPressBreaksSilenceWithoutCountingACleanClick()
    {
        var tp = Config();
        Click(tp, "无响应");
        Assert.True(tp.Gemini.Learning.ClickHoldSilencePending);
        Click(tp, "补F");
        Assert.False(tp.Gemini.Learning.ClickHoldSilencePending);
        Assert.Equal(0, tp.Gemini.Learning.ClickHoldInterval!.Clean);
        Click(tp, "无响应");
        Assert.True(tp.Gemini.Learning.ClickHoldSilencePending);
        Assert.Equal(20, tp.Gemini.Learning.ClickHoldInterval!.IntervalMs);
    }

    [Theory]
    [InlineData("改点")]
    [InlineData("列表重开")]
    [InlineData("定位重读")]
    public void SliderRecoveredBeforeUnrelatedLaterActionsKeepsLocalEvidence(string later)
    {
        var tp = Config();
        var a = Start(tp, RouteStrategyKind.ZoomOnly);
        a.BeginSlider(25, From, Target, true);
        a.SliderReleased();
        a.SliderFrame(From);
        a.SliderFrame(From);
        a.SliderRetry(From, false);
        a.SliderSettled(1, Settled, Target, false);
        a.BeforePoint(20, true, 0);
        if (later == "定位重读") a.Invalidate();
        else
        {
            a.PointResult(false, false);
            a.BeforePoint(20, true, 0);
            a.PointResult(true, false);
        }
        a.Complete(true, true, later == "定位重读" ? 1 : 0);
        Assert.Equal(26, Slider(tp));
        Assert.Null(tp.Gemini.Learning.ClickHoldInterval);
    }

    [Theory]
    [InlineData("改点")]
    [InlineData("列表重开")]
    public void RecognizedPanelDoesNotJoinTwoUnrelatedEmptyWindows(string response)
    {
        var tp = Config();
        Click(tp, "无响应");
        Click(tp, response);
        Assert.False(tp.Gemini.Learning.ClickHoldSilencePending);
        Click(tp, "无响应");
        Assert.Equal(20, tp.Gemini.Learning.ClickHoldInterval!.IntervalMs);
    }

    [Theory]
    [InlineData("迟到按钮")]
    [InlineData("迟到白叉")]
    [InlineData("迟到列表")]
    [InlineData("按钮后返回未命中")]
    public void LateResponseClearsPendingBeforeRecoveryWithoutAdvancing(string kind)
    {
        var tp = Config();
        Click(tp, "无响应");
        tp = Reload(tp);
        Assert.True(tp.Gemini.Learning.ClickHoldSilencePending);
        var a = Start(tp, RouteStrategyKind.DirectClick);
        Assert.Equal(20, a.BeforePoint(20, true, 0));
        a.ClickReleased();
        a.OtherPanel();
        if (kind == "迟到列表") a.Invalidate();
        if (kind == "按钮后返回未命中") a.PointResult(false, true);
        a.Complete(kind != "迟到白叉", true, 0);
        tp = Reload(tp);
        Assert.False(tp.Gemini.Learning.ClickHoldSilencePending);
        Assert.Equal(0, tp.Gemini.Learning.ClickHoldInterval!.Clean);
        Assert.Equal(0, tp.Gemini.Learning.ClickHoldInterval.Setbacks);
        Click(tp, "无响应");
        Assert.True(tp.Gemini.Learning.ClickHoldSilencePending);
        Assert.Equal(20, tp.Gemini.Learning.ClickHoldInterval!.IntervalMs);
    }

    [Fact]
    public void UnreadableLatePanelIsNotAPositiveOrNegativeObservation()
    {
        var tp = Config();
        Click(tp, "无响应");
        var before = tp.Gemini.Learning;
        var a = Start(tp, RouteStrategyKind.DirectClick);
        a.BeforePoint(20, true, 0);
        a.ClickReleased();
        a.Invalidate();
        a.PointResult(false, true);
        a.Complete(false, true, 0);
        Assert.Same(before, tp.Gemini.Learning);
        Assert.Equal(20, tp.Gemini.Learning.ClickHoldInterval!.IntervalMs);
    }

    [Fact]
    public void SmallMultiplierCanRecoverBothSliderAndClick()
    {
        var tp = Config(scale: .099);
        Assert.Equal(16, Slider(tp, "原位救回"));
        Assert.Equal(17, Slider(tp));
        Assert.Equal(14, Click(tp, "无响应"));
        Assert.Equal(14, Click(tp, "无响应"));
        Assert.Equal(15, Click(Reload(tp)));
        Assert.Equal(.099, tp.Gemini.InputIntervalMultiplier);
    }

    [Fact]
    public void MismatchedRecheckAndMalformedIntervalsCannotBypassManualTiming()
    {
        var tp = Config();
        var malformed = new GeminiDragTimingState { Level = 5, Multiplier = 5, IntervalMs = 19, Recheck = true };
        tp.Gemini.Learning = new()
        {
            ClickHoldInterval = malformed, SliderInterval = malformed,
            DragBeforeInterval = malformed with { IntervalMs = int.MaxValue },
            DragAfterInterval = malformed with { Passed = 5 }
        };
        Assert.Equal(25, Slider(tp));
        Assert.Equal(20, Click(tp));
        Assert.Equal((25, 25, 2), Drag(tp));
    }

    [Fact]
    public void ValidRiskCannotSurviveCancellationOrReset()
    {
        foreach (bool reset in new[] { false, true })
        {
            var tp = Config();
            var a = Start(tp, RouteStrategyKind.ZoomOnly);
            a.BeginSlider(25, From, Target, true);
            a.SliderReleased();
            a.SliderFrame(From);
            a.SliderFrame(From);
            a.SliderRetry(From, false);
            a.SliderSettled(1, Settled, Target, false);
            if (reset) tp.Gemini.ResetLearning();
            a.Complete(false, reset, 0);
            Assert.Null(tp.Gemini.Learning.SliderInterval);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RereadOrDropBeforeSliderRecoveryPreventsCharging(bool reread)
    {
        var tp = Config();
        var a = Start(tp, RouteStrategyKind.ZoomOnly);
        a.BeginSlider(25, From, Target, true);
        a.SliderReleased();
        a.SliderFrame(From);
        a.SliderFrame(From);
        a.SliderRetry(From, false);
        if (!reread) a.Invalidate();
        a.SliderSettled(1, Settled, Target, false, reread ? 1 : 0);
        a.Complete(true, true, reread ? 1 : 0);
        Assert.Null(tp.Gemini.Learning.SliderInterval);
    }
}
