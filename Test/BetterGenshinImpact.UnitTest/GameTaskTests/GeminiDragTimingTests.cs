using System;
using System.Globalization;
using System.Text.Json;
using System.Threading;
using BetterGI.Plugin.GeminiTeleport;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.Service;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class GeminiDragTimingTests
{
    private static TpConfig Config(int level = 5, double multiplier = 1) => new()
    {
        UseGeminiTeleport = true,
        Gemini = new() { LearningLevel = level, InputIntervalMultiplier = multiplier }
    };

    private static GeminiDragTiming Start(TpConfig tp)
    {
        var s = new GeminiTeleportSettings(tp);
        return new(tp, s, s.CreateDelayProfile().DragStepIntervalMs);
    }

    private static DragLocateResult Location(double zoom = 8d / 3) =>
        new(true, default, false, UsedLandmarks: true, MeasuredZoom: zoom);

    private static DragGeometrySample Segment(int steps = 34, double zoom = 8d / 3) =>
        new("Teyvat", zoom, true, Location(zoom), false, steps * 40 + 31, (steps * 40 + 31) * .82, 27, .86, (steps * 40 + 31) * .83);

    private static int Send(GeminiDragTiming timing, int steps = 34, int? count = null, bool clear = true)
    {
        int interval = timing.Begin(steps, clear);
        for (int i = 0; i < (count ?? steps); i++) timing.StepCompleted();
        return interval;
    }

    private static void Confirm(GeminiDragTiming timing, bool success = true, bool active = true, int rereads = 0)
    {
        timing.BeforePoint();
        timing.PointResult(true);
        timing.Complete(success, active, rereads);
    }

    private static int Drag(TpConfig tp, int steps = 34, bool zero = false, double zoom = 8d / 3)
    {
        var timing = Start(tp);
        int gap = Send(timing, steps);
        if (zero) timing.NoMotion();
        else
        {
            timing.VerifyDrag(true);
            timing.Observe(Segment(steps, zoom), 1, zoom, true, 0);
        }
        Confirm(timing);
        return gap;
    }

    private static void Warm(TpConfig tp, int count, int ms)
    {
        for (int i = 0; i < count; i++) Assert.Equal(ms, Drag(tp, 23 + i % 18, zoom: 2.25 + i % 3));
    }

    private static GeminiDragTimingState State(TpConfig tp) => tp.Gemini.Learning.DragStepInterval!;

    private static TpConfig Reload(TpConfig tp) =>
        JsonSerializer.Deserialize<TpConfig>(JsonSerializer.Serialize(tp, ConfigService.JsonOptions), ConfigService.JsonOptions)!;

    [Theory]
    [InlineData("0", 0, 0, 16)]
    [InlineData("0.05", .05, 0, 16)]
    [InlineData("0.099", .099, 0, 16)]
    [InlineData("0.1", .1, 0, 16)]
    [InlineData("0.24999", .24999, 0, 17)]
    [InlineData("0.25", .25, 1, 17)]
    [InlineData("0.5", .5, 1, 17)]
    [InlineData("1", 1, 2, 18)]
    [InlineData("1.2345", 1.2345, 2, 18)]
    [InlineData("3", 3, 6, 22)]
    [InlineData("5", 5, 10, 25)]
    [InlineData("15", 15, 30, 51)]
    [InlineData("1e2", 100, 200, 272)]
    public void TypedMultiplierKeepsOriginalHajimiRounding(string text, double scale, int gap, int slider)
    {
        var tp = Config();
        tp.TeleportOperationDelayMilliseconds = 47;
        tp.Gemini.InputIntervalText = text;
        tp = Reload(tp);
        Assert.Equal(scale, tp.Gemini.InputIntervalMultiplier);
        Assert.Equal(47, tp.TeleportOperationDelayMilliseconds);
        var d = new GeminiTeleportSettings(tp).CreateDelayProfile();
        Assert.Equal(scale / 5d, d.OperationDelayScale);
        Assert.Equal(gap, d.DragStepIntervalMs);
        Assert.Equal(slider, d.OperationStepDelayMs);
        Assert.Equal(slider, d.DragPreHoldMs);
        Assert.Equal(1, d.RecognitionDelayScale);
        Assert.Equal(GeminiDelayProfile.Default.AreaDrawerOpenInitialDelayMs, d.AreaDrawerOpenInitialDelayMs);
        tp.Gemini.ResetLearning();
        tp.UseGeminiTeleport = false;
        tp.TeleportOperationDelayMilliseconds = 10;
        tp.UseGeminiTeleport = true;
        Assert.Equal(scale, tp.Gemini.InputIntervalMultiplier);
        tp.Gemini.Reset();
        Assert.Equal(1, tp.Gemini.InputIntervalMultiplier);
        Assert.Equal(10, tp.TeleportOperationDelayMilliseconds);
    }

    [Fact]
    public void LinearStepAndElevenPiecewiseInputsUseTheSameRawMultiplier()
    {
        for (int i = 0; i <= 600; i++)
        {
            double multiplier = i / 20d;
            double s = multiplier / 5d;
            int Delay(int low, int normal, int high) => (int)Math.Round(s <= 1
                ? low + (normal - low) * ((s - .2d) / .8d)
                : normal + (high - normal) * (s - 1d), MidpointRounding.AwayFromZero);
            var d = new GeminiTeleportSettings(Config(multiplier: multiplier)).CreateDelayProfile();
            Assert.Equal((int)Math.Round(2 * multiplier, MidpointRounding.AwayFromZero), d.DragStepIntervalMs);
            Assert.Equal(Delay(18, 25, 38), d.OperationStepDelayMs);
            Assert.Equal(Delay(18, 25, 38), d.DragPreHoldMs);
            Assert.Equal(Delay(25, 35, 48), d.DragStep0HoldMs);
            Assert.Equal(Delay(75, 100, 135), d.DragMinBrakeHoldMs);
            Assert.Equal(Delay(15, 20, 28), d.ClickHoldMs);
            Assert.Equal(Delay(5, 6, 10), d.ClickPreDownMs);
            Assert.Equal(Delay(5, 10, 18), d.WheelPreScrollDelayMs);
            Assert.Equal(Delay(2, 10, 20), d.WheelNotchIntervalMs);
            Assert.Equal(Delay(10, 15, 25), d.SliderPostMoveSettleMs);
            Assert.Equal(Delay(25, 35, 50), d.OptionListClickPreDownMs);
            Assert.Equal(Delay(12, 15, 22), d.OptionListReclickPreDownMs);
        }
        Assert.Equal(0, GeminiDelayProfile.Create(.09, 1).DragStepIntervalMs);
        Assert.Equal(0, GeminiDelayProfile.Create(.09999, 1).DragStepIntervalMs);
        Assert.Equal(0, GeminiDelayProfile.Create(.1, 1).DragStepIntervalMs);
        Assert.Equal(1, GeminiDelayProfile.Create(.25, 1).DragStepIntervalMs);
        Assert.Equal(0, GeminiDelayProfile.Create(double.Epsilon, 1).DragStepIntervalMs);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("-0.05")]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("1e999")]
    public void InvalidInputDoesNotOverwriteValidMultiplier(string text)
    {
        var tp = Config(multiplier: .05);
        Assert.Throws<FormatException>(() => tp.Gemini.InputIntervalText = text);
        Assert.Equal(.05, tp.Gemini.InputIntervalMultiplier);
        tp.Gemini.InputIntervalMultiplier = double.NaN;
        Assert.Equal(.05, tp.Gemini.InputIntervalMultiplier);
    }

    [Theory]
    [InlineData("ru-RU", "0,05")]
    [InlineData("ru-RU", "0.05")]
    [InlineData("zh-CN", "0.05")]
    public void DecimalSeparatorDoesNotBecomeAThousandsSeparator(string culture, string value)
    {
        var prev = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo(culture);
            var tp = Config();
            tp.Gemini.InputIntervalText = value;
            Assert.Equal(.05, tp.Gemini.InputIntervalMultiplier);
            Assert.Equal("0.05", tp.Gemini.InputIntervalText);
        }
        finally
        {
            CultureInfo.CurrentCulture = prev;
        }
    }

    [Fact]
    public void LargeFiniteValueCannotWrapIntoNegativeDelay()
    {
        var tp = Config(multiplier: double.MaxValue);
        var d = new GeminiTeleportSettings(tp).CreateDelayProfile();
        Assert.Equal(20, tp.TeleportOperationDelayMilliseconds);
        Assert.Equal(int.MaxValue, d.DragStepIntervalMs);
        Assert.Equal(int.MaxValue, d.OperationStepDelayMs);
        Assert.Equal(double.MaxValue / 5, d.OperationDelayScale);
        Assert.Equal(2, Drag(tp, zero: true));
        Assert.Equal(3, Drag(tp));
        tp.Gemini.LearningLevel = GeminiLearning.OffLevel;
        Assert.Equal(int.MaxValue, Drag(tp));
    }

    [Theory]
    [InlineData("{}", 20, 1)]
    [InlineData("""{"stepIntervalMilliseconds":60}""", 60, 1)]
    [InlineData("""{"teleportOperationDelayMultiplier":0.25}""", 20, 1)]
    [InlineData("""{"teleportOperationDelayMilliseconds":31}""", 31, 1)]
    [InlineData("""{"teleportOperationDelayMilliseconds":2}""", 2, 1)]
    [InlineData("""{"teleportOperationDelayMilliseconds":100}""", 100, 1)]
    [InlineData("""{"gemini":{"operationDelayMultiplier":0.099},"teleportOperationDelayMilliseconds":60}""", 60, 1)]
    [InlineData("""{"teleportOperationDelayMilliseconds":31,"gemini":{"operationDelayMultiplier":0.1}}""", 31, 1)]
    [InlineData("""{"gemini":{"operationDelayMultiplier":0},"stepIntervalMilliseconds":20}""", 20, 1)]
    [InlineData("""{"gemini":{"operationDelayMultiplier":1,"inputIntervalMultiplier":0}}""", 20, 0)]
    [InlineData("""{"gemini":{"inputIntervalMultiplier":7.4321,"operationDelayMultiplier":0.099}}""", 20, 7.4321)]
    public void OnlyNewInputKeyCanSetHajimiMultiplier(string json, int regular, double expected)
    {
        var options = ConfigService.JsonOptions;
        var tp = JsonSerializer.Deserialize<TpConfig>(json, options)!;
        Assert.Equal(expected, tp.Gemini.InputIntervalMultiplier);
        Assert.Equal(regular, tp.TeleportOperationDelayMilliseconds);
        var saved = JsonSerializer.SerializeToElement(tp, options);
        Assert.False(saved.TryGetProperty("stepIntervalMilliseconds", out _));
        Assert.Equal(regular, saved.GetProperty("teleportOperationDelayMilliseconds").GetInt32());
        var gemini = saved.GetProperty("gemini");
        Assert.False(gemini.TryGetProperty("inputIntervalText", out _));
        Assert.False(gemini.TryGetProperty("operationDelayMultiplier", out _));
        Assert.Equal(expected, gemini.GetProperty("inputIntervalMultiplier").GetDouble());
        tp.TeleportOperationDelayMilliseconds = 45;
        Assert.Equal(expected, Reload(tp).Gemini.InputIntervalMultiplier);
    }

    [Fact]
    public void OldTimingsCannotReviveWhenTheNewMultiplierHasTheSameNumber()
    {
        const string json = """
            {"useGeminiTeleport":true,"gemini":{"operationDelayMultiplier":1,"learningLevel":5,"costLocalLocateMs":66,
              "learning":{"dragTiming":{"multiplier":1,"level":5,"intervalMs":4,"clean":3},
                "sliderTiming":{"multiplier":1,"level":5,"intervalMs":24},
                "clickHoldTiming":{"multiplier":1,"level":5,"intervalMs":19},
                "clickSilencePending":true,
                "dragBeforeTiming":{"multiplier":1,"level":5,"intervalMs":24,"recheck":true},
                "dragAfterTiming":{"multiplier":1,"level":5,"intervalMs":24},
                "completionCount":6,"completionMs":2500,"dragCount":5,"dragErrorPx":50}}}
            """;
        var tp = Reload(JsonSerializer.Deserialize<TpConfig>(json, ConfigService.JsonOptions)!);
        Assert.Equal(1, tp.Gemini.InputIntervalMultiplier);
        Assert.Equal(5, tp.Gemini.LearningLevel);
        Assert.Equal(66, tp.Gemini.CostLocalLocateMs);
        Assert.Equal(new GeminiLearningState { CompletionCount = 6, CompletionMs = 2500, DragCount = 5, DragErrorPx = 50 },
            tp.Gemini.Learning);
        Assert.Equal(2, Drag(tp));
        Assert.Equal(1, State(tp).Clean);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void NewZeroStateWinsRegardlessOfLegacyOrder(bool legacyFirst)
    {
        const string old = """" "dragTiming":{"multiplier":1,"level":5,"intervalMs":5},"clickSilencePending":true """";
        const string fresh = """" "dragStepInterval":{"multiplier":1,"level":5,"intervalMs":0},"clickHoldSilencePending":false """";
        var fields = legacyFirst ? old + "," + fresh : fresh + "," + old;
        var json = """{"useGeminiTeleport":true,"gemini":{"inputIntervalMultiplier":1,"learningLevel":5,"learning":{""" + fields + "}}}";
        var tp = Reload(JsonSerializer.Deserialize<TpConfig>(json, ConfigService.JsonOptions)!);
        Assert.False(tp.Gemini.Learning.ClickHoldSilencePending);
        Assert.Equal(0, Drag(tp));
        Assert.Equal(0, State(tp).IntervalMs);
        Assert.Equal(0, Drag(tp, zero: true));
        Assert.Equal(1, Drag(Reload(tp)));
    }

    [Theory]
    [InlineData(0, 28, 4)]
    [InlineData(1, 14, 3)]
    [InlineData(2, 10, 3)]
    [InlineData(3, 8, 2)]
    [InlineData(4, 6, 2)]
    [InlineData(5, 4, 1)]
    public void DifferentLengthsAndZoomLevelsCountOncePerDrag(int level, int count, int confirmations)
    {
        var tp = Config(level);
        Warm(tp, count, 2);
        Assert.Equal(count, State(tp).Clean);
        Assert.Equal(2, State(tp).IntervalMs);
        for (int i = 0; i < confirmations; i++)
        {
            tp = Reload(tp);
            Assert.Equal(2, State(tp).IntervalMs);
            Assert.Equal(i, State(tp).Passed);
            Assert.Equal(1, Drag(tp, steps: 40 - i));
        }
        Assert.Equal(1, State(tp).IntervalMs);
        Assert.Equal(0, State(tp).Clean);
        Warm(tp, count, 1);
        for (int i = 0; i < confirmations; i++) Assert.Equal(0, Drag(tp));
        Warm(tp, count + 4, 0);
        Assert.Equal(0, State(tp).IntervalMs);
        Assert.Equal(1, tp.Gemini.InputIntervalMultiplier);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(.099, 0)]
    [InlineData(.1, 0)]
    [InlineData(.25, 1)]
    [InlineData(1, 2)]
    [InlineData(3.25, 7)]
    [InlineData(5, 10)]
    [InlineData(15, 30)]
    public void AllMultipliersStartAtTwoAndOnlyEligibleDragsUseLearning(double multiplier, int manual)
    {
        var tp = Config(multiplier: multiplier);
        Assert.Equal(manual, Send(Start(tp), clear: false));
        Assert.Equal(2, Drag(tp, zero: true));
        Assert.Equal(1, State(tp).Setbacks);
        tp = Reload(tp);
        Warm(tp, 8, 3);
        var saved = State(tp);
        tp.Gemini.LearningLevel = GeminiLearning.OffLevel;
        Assert.Equal(manual, Drag(tp));
        Assert.Same(saved, State(tp));
        tp.Gemini.LearningLevel = 5;
        Assert.Equal(2, Drag(tp));
        Assert.Equal(multiplier, tp.Gemini.InputIntervalMultiplier);
        Assert.Equal(manual, new GeminiTeleportSettings(tp).CreateDelayProfile().DragStepIntervalMs);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void TrialRiskReturnsToReliableValueWithoutPenalizingOtherInputs(int level)
    {
        var tp = Config(level);
        var (count, _) = GeminiDragTiming.Policy(level);
        var baseline = JsonSerializer.Serialize(new GeminiTeleportSettings(tp).CreateDelayProfile());
        Warm(tp, count, 2);
        Assert.Equal(1, Drag(tp, zero: true));
        Assert.Equal(2, State(tp).IntervalMs);
        Assert.Equal(1, State(tp).Setbacks);
        Warm(tp, count * 2, 2);
        Assert.Equal(1, Drag(tp, zero: true));
        Assert.Equal(2, State(tp).IntervalMs);
        Warm(tp, count * 4, 2);
        Assert.Equal(1, Drag(tp));
        Assert.Equal(baseline, JsonSerializer.Serialize(new GeminiTeleportSettings(tp).CreateDelayProfile()));
    }

    [Fact]
    public void FailureAfterAcceptanceRestoresOneStepAndLeavesTheCommonConfigAlone()
    {
        var tp = Config();
        Warm(tp, 4, 2);
        Assert.Equal(1, Drag(tp));
        Assert.Equal(1, State(tp).IntervalMs);
        Assert.Equal(1, Drag(tp, zero: true));
        Assert.Equal(2, State(tp).IntervalMs);
        Assert.Equal(2, Drag(tp));
        Assert.Equal(20, tp.TeleportOperationDelayMilliseconds);
        Assert.Equal(18, new GeminiTeleportSettings(tp).CreateDelayProfile().DragPreHoldMs);
    }

    [Fact]
    public void FailedSecondTrialKeepsEarlierReliableChange()
    {
        var tp = Config();
        Warm(tp, 4, 2);
        Assert.Equal(1, Drag(tp));
        Warm(tp, 4, 1);
        Assert.Equal(0, Drag(tp, zero: true));
        tp = Reload(tp);
        Assert.Equal(1, State(tp).Setbacks);
        Assert.Equal(1, State(tp).IntervalMs);
        Assert.Equal(1, Drag(tp));
    }

    [Fact]
    public void RepeatedRiskCanCrossBothWaitBranchesAndLearnBack()
    {
        var tp = Config(multiplier: 15);
        for (int gap = 2; gap <= 15; gap++)
        {
            Assert.Equal(gap, Drag(tp, zero: true));
            tp = Reload(tp);
            Assert.Equal(gap + 1, State(tp).IntervalMs);
        }
        Assert.Equal(3, State(tp).Setbacks);
        for (int gap = 16; gap >= 7; gap--)
        {
            Warm(tp, 4 << State(tp).Setbacks, gap);
            Assert.Equal(gap - 1, Drag(tp));
            tp = Reload(tp);
            Assert.Equal(gap - 1, State(tp).IntervalMs);
        }
        var d = new GeminiTeleportSettings(tp).CreateDelayProfile();
        Assert.Equal(30, d.DragStepIntervalMs);
        Assert.Equal(51, d.OperationStepDelayMs);
        Assert.Equal(61, d.DragStep0HoldMs);
        Assert.Equal(30, d.WheelNotchIntervalMs);
    }

    [Theory]
    [InlineData("正常")]
    [InlineData("未停稳")]
    [InlineData("未复检")]
    [InlineData("重读定位")]
    [InlineData("重读档位")]
    [InlineData("缩放改变")]
    [InlineData("末档不同")]
    [InlineData("末档缺失")]
    [InlineData("低反差")]
    [InlineData("推算位置")]
    [InlineData("未找到")]
    [InlineData("无网络定位")]
    [InlineData("复检异常")]
    public void NoMotionFromUnreliableLocationIsNotAnInputFailure(string condition)
    {
        var tp = Config();
        Warm(tp, 2, 2);
        var prior = State(tp);
        var r = Start(tp);
        Send(r);
        if (condition == "复检异常") r.Invalidate();
        var location = Location() with
        {
            Found = condition != "未找到", Retried = condition == "重读定位",
            ZoomChanged = condition == "缩放改变", UsedDeadReckon = condition == "推算位置",
            UsedLandmarks = condition != "无网络定位",
            MeasuredZoom = condition switch { "末档不同" => 3.5, "末档缺失" => null, _ => 8d / 3 }
        };
        r.NoMotionAfterLocate(location, 8d / 3, condition != "未停稳", condition != "未复检",
            condition == "低反差", condition == "重读档位" ? 1 : 0);
        r.Invalidate(); // 后续原有换起点补拖
        Confirm(r);
        if (condition == "正常")
        {
            Assert.Equal(3, State(tp).IntervalMs);
            Assert.Equal(1, State(tp).Setbacks);
        }
        else Assert.Same(prior, State(tp));
    }

    [Theory]
    [InlineData("低反差")]
    [InlineData("局部丢帧")]
    [InlineData("未触发")]
    [InlineData("未发完")]
    [InlineData("已取消")]
    [InlineData("尝试后失焦")]
    [InlineData("补点")]
    [InlineData("补读")]
    [InlineData("补拖")]
    [InlineData("过期")]
    [InlineData("终检纠偏")]
    [InlineData("复检未停稳")]
    [InlineData("站失败")]
    [InlineData("点位未确认")]
    public void UnrelatedFailureDoesNotRaiseTimingOrAdvanceLearning(string reason)
    {
        var tp = Config();
        Warm(tp, 3, 2);
        var old = State(tp);
        var r = Start(tp);
        if (reason != "未触发") Send(r, count: reason == "未发完" ? 33 : 34, clear: reason != "低反差");
        if (reason is "局部丢帧" or "补拖" or "终检纠偏") r.Invalidate();
        r.VerifyDrag(reason != "复检未停稳");
        r.Observe(Segment(), 1, 8d / 3, true, 0);
        if (reason == "补点") r.BeforePoint();
        if (reason == "过期") tp.Gemini.LearningLevel = 1;
        if (reason == "点位未确认") r.Complete(true, true, 0);
        else Confirm(r, reason != "站失败", reason is not ("尝试后失焦" or "已取消"), reason == "补读" ? 1 : 0);
        Assert.Same(old, State(tp));
        Assert.Equal(2, Drag(tp));
    }

    [Theory]
    [InlineData("正常")]
    [InlineData("其他地图")]
    [InlineData("非标准窗口")]
    [InlineData("重复尝试")]
    [InlineData("强制")]
    [InlineData("中断")]
    [InlineData("关闭网络定位")]
    [InlineData("识别倍率变更")]
    [InlineData("关闭学习")]
    public void OnlyVerifiedRuntimeEnablesLearning(string condition)
    {
        var tp = Config();
        tp.Gemini.UseLandmarkPositioning = condition != "关闭网络定位";
        if (condition == "识别倍率变更") tp.Gemini.RecognitionDelayScale = 1.6;
        if (condition == "关闭学习") tp.Gemini.LearningLevel = GeminiLearning.OffLevel;
        Assert.Equal(condition == "正常", GeminiDragTiming.Enabled(new(tp),
            condition == "其他地图" ? "MoonCanon" : "Teyvat", condition == "非标准窗口" ? 1600 : 1920, 1080,
            condition == "重复尝试" ? 1 : 0, condition == "强制", condition == "中断" ? 1 : 0));
    }

    [Theory]
    [InlineData("正常")]
    [InlineData("高缩放")]
    [InlineData("未验证起点")]
    [InlineData("尝试换点")]
    [InlineData("第二段")]
    [InlineData("暗图")]
    [InlineData("不复核")]
    [InlineData("短拖")]
    [InlineData("档位补读")]
    public void OnlyClearPrimaryDragCanUseLearnedValue(string kind)
    {
        bool ok = GeminiDragTiming.CanStart(kind == "第二段" ? 1 : 0, kind != "未验证起点", kind != "尝试换点",
            kind == "暗图", kind == "高缩放" ? 5.2 : 8d / 3, kind != "不复核",
            kind != "短拖", kind == "档位补读" ? 1 : 0);
        Assert.Equal(kind == "正常", ok);
    }

    [Fact]
    public void TrialWithMissingEvidenceUsesReliableValueOnceWithoutChargingFailure()
    {
        var tp = Config();
        Warm(tp, 4, 2);
        var r = Start(tp);
        Assert.Equal(1, Send(r));
        r.Invalidate();
        r.NoMotion();
        Confirm(r);
        Assert.Equal(0, State(tp).Setbacks);
        Assert.Equal(2, Drag(tp));
        Assert.Equal(1, Drag(tp));
    }

    [Fact]
    public void StableGeometryCannotBeReplacedByAStationSuccess()
    {
        var tp = Config();
        Warm(tp, 4, 2);
        var r = Start(tp);
        Assert.Equal(1, Send(r));
        r.VerifyDrag(true);
        r.Observe(Segment() with { Error = 70 }, .988, 8d / 3, true, 0);
        Confirm(r);
        Assert.Equal(1, State(tp).Setbacks);
        Assert.Equal(2, Drag(tp));
    }

    [Theory]
    [InlineData(1100, .985, 59, 0)]
    [InlineData(850, 1, 280, 1)]
    [InlineData(1100, 1, 65, 0)]
    [InlineData(1100, double.NaN, 20, 0)]
    public void OnlyClearShortTravelRaisesOrdinaryTiming(double actual, double cosine, double error, int charges)
    {
        var tp = Config();
        Warm(tp, 1, 2);
        var r = Start(tp);
        Send(r);
        r.VerifyDrag(true);
        r.Observe(Segment() with { Actual = actual, Error = error }, cosine, 8d / 3, true, 0);
        Confirm(r);
        Assert.Equal(charges, State(tp).Setbacks);
        Assert.Equal(2 + charges, Drag(tp));
    }

    [Fact]
    public void RawMultiplierChangeAndResetPreventStalePublication()
    {
        var tp = Config();
        Warm(tp, 4, 2);
        var s = Start(tp);
        Assert.Equal(1, Send(s));
        tp.Gemini.InputIntervalMultiplier = 3;
        s.NoMotion();
        Confirm(s);
        Assert.Equal(2, Drag(tp));
        Assert.Equal(1, State(tp).Clean);
        var stale = Start(tp);
        Send(stale);
        tp.Gemini.ResetLearning();
        stale.NoMotion();
        Confirm(stale);
        Assert.Null(tp.Gemini.Learning.DragStepInterval);
        Assert.Equal(2, Drag(tp));
    }

    [Fact]
    public void ChangingStrengthKeepsReliableValueButRequiresFreshOpportunities()
    {
        var tp = Config();
        Warm(tp, 4, 2);
        Assert.Equal(1, Drag(tp));
        tp.Gemini.LearningLevel = 1;
        Warm(tp, 14, 1);
        Assert.Equal(0, Drag(tp));
        Assert.Equal(1, State(tp).IntervalMs);
        tp.Gemini.LearningLevel = 5;
        Assert.Equal(1, Drag(tp));
        Assert.Equal(0, State(tp).Passed);
    }

    [Fact]
    public void OffUsesMultiplierAndKeepsLearnedIntervalWithoutAttempts()
    {
        var tp = Config();
        Warm(tp, 4, 2);
        Assert.Equal(1, Drag(tp));
        var saved = State(tp);
        tp.Gemini.LearningLevel = GeminiLearning.OffLevel;
        Assert.Equal(2, Drag(tp));
        Assert.Same(saved, State(tp));
        var settings = new GeminiTeleportSettings(tp);
        Assert.False(settings.LearningEnabled);
        Assert.False(GeminiDragTiming.Enabled(settings, "Teyvat", 1920, 1080, 0, false, 0));
        tp.Gemini.LearningLevel = 5;
        Assert.Equal(1, Drag(tp));
    }

    [Fact]
    public void OnlyOneAttemptCanPublishFromTheSameSnapshot()
    {
        var tp = Config();
        var first = Start(tp);
        var stale = Start(tp);
        foreach (var r in new[] { first, stale })
        {
            Send(r);
            r.VerifyDrag(true);
            r.Observe(Segment(), 1, 8d / 3, true, 0);
            Confirm(r);
            Confirm(r);
        }
        Assert.Equal(1, State(tp).Clean);
    }

    [Fact]
    public void MissingOrCorruptStateUsesUserValue()
    {
        var tp = Config();
        Warm(tp, 4, 2);
        var p = State(tp);
        foreach (var value in new[]
        {
            p with { IntervalMs = -1 }, p with { IntervalMs = 0, Passed = 1 }, p with { Multiplier = 3 },
            p with { Passed = 8 }, p with { Setbacks = -1 }, p with { Setbacks = 4 },
            p with { Level = 90 }, p with { Clean = int.MaxValue }, p with { Clean = -2 }
        })
        {
            tp.Gemini.Learning = new() { DragStepInterval = value };
            Assert.Equal(2, Drag(tp));
            Assert.Equal(1, State(tp).Clean);
        }
    }

    [Theory]
    [InlineData(0, true, 0)]
    [InlineData(34, false, 0)]
    [InlineData(34, true, 1)]
    public void ZeroWaitNeedsActualStepsAndAnUninterruptedObservation(int sent, bool active, int expectedSetbacks)
    {
        var tp = Config();
        Warm(tp, 4, 2);
        Assert.Equal(1, Drag(tp));
        Warm(tp, 4, 1);
        tp = Reload(tp);
        var ready = State(tp);
        var r = Start(tp);
        Assert.Equal(0, Send(r, count: sent));
        r.NoMotion();
        Confirm(r, active: active);
        Assert.Equal(expectedSetbacks, State(tp).Setbacks);
        if (expectedSetbacks == 0) Assert.Same(ready, State(tp));
        Assert.Equal(expectedSetbacks == 0 ? 0 : 1, Drag(Reload(tp)));
    }

    [Fact]
    public void MissingMillisecondsOrMultiplierIsNotAnExplicitZero()
    {
        foreach (var json in new[] { """{"level":5,"multiplier":0}""", """{"level":5,"intervalMs":0}""" })
        {
            var tp = Config(multiplier: 0);
            tp.Gemini.Learning = new()
            {
                DragStepInterval = JsonSerializer.Deserialize<GeminiDragTimingState>(json, ConfigService.JsonOptions)
            };
            Assert.Equal(2, Drag(tp));
        }
    }

    [Fact]
    public void CaptureRetryPreventsChargingAnApparentNoMotion()
    {
        var tp = Config();
        Warm(tp, 2, 2);
        var prior = State(tp);
        var r = Start(tp);
        Send(r);
        using var cancel = new CancellationTokenSource();
        Assert.Throws<OperationCanceledException>(() =>
        {
            using var frame = GeminiRuntime.CaptureWithRetry(() =>
            {
                cancel.Cancel();
                return null;
            }, () => { }, cancel.Token, r);
        });
        r.NoMotion();
        Confirm(r);
        Assert.Same(prior, State(tp));
    }
}
