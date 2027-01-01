using System.Text.Json;
using BetterGI.Plugin.GeminiTeleport;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.Service;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class GeminiLearningTests
{
    [Fact]
    public void DefaultAndLegacyProfilesUseMedium()
    {
        var config = JsonSerializer.Deserialize<GeminiTeleportConfig>("{}", ConfigService.JsonOptions)!;
        Assert.Equal(1, config.LearningLevel);
        config.LearningLevel = 4;
        config.Learning = new() { CompletionCount = 10, CompletionMs = 2200 };
        var json = JsonSerializer.Serialize(config, ConfigService.JsonOptions);
        var restored = JsonSerializer.Deserialize<GeminiTeleportConfig>(json, ConfigService.JsonOptions)!;
        Assert.Equal(4, restored.LearningLevel);
        Assert.Equal(config.Learning, restored.Learning);
        restored.Reset();
        Assert.Equal(1, restored.LearningLevel);
        Assert.Equal(new GeminiLearningState(), restored.Learning);
        restored.LearningLevel = 99;
        Assert.Equal(1, restored.LearningLevel);
    }

    [Theory]
    [InlineData(0, .025, 110)]
    [InlineData(1, .05, 90)]
    [InlineData(2, .07, 80)]
    [InlineData(3, .09, 70)]
    [InlineData(4, .12, 60)]
    [InlineData(5, .18, 50)]
    public void LevelChangesConvergenceAndPolling(int level, double alpha, int interval)
    {
        var policy = GeminiLearning.ForLevel(level);
        Assert.Equal(alpha, policy.Alpha);
        var state = policy.Normalize(new());
        Assert.Equal(200, policy.CompletionPoll(state, 2400));
        for (int i = 0; i < 8; i++) state = policy.ObserveCompletion(state, 2400);
        Assert.Equal(2400, state.CompletionMs);
        Assert.Equal(interval, policy.CompletionPoll(state, 2400));
        Assert.Equal(150, policy.CompletionPoll(state, 2400, checkMs: 50));
        Assert.Equal(200, policy.CompletionPoll(state, 2400, checkMs: 80));
        Assert.Equal(200, policy.CompletionPoll(state, 5500));
        Assert.Equal(state, policy.ObserveCompletion(state, 20000));
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(2, 2)]
    [InlineData(3, 3)]
    [InlineData(4, 4)]
    [InlineData(5, 5)]
    [InlineData(6, 6)]
    [InlineData(7, 1)]
    public void LearningLevelsKeepSavedIndicesAfterAddingLevels(int stored, int expected)
    {
        var options = ConfigService.JsonOptions;
        var saved = JsonSerializer.Serialize(new { learningLevel = stored }, options);
        var config = JsonSerializer.Deserialize<GeminiTeleportConfig>(saved, options)!;
        Assert.Equal(expected, config.LearningLevel);
        config.ResetLearning();
        var restored = JsonSerializer.Deserialize<GeminiTeleportConfig>(JsonSerializer.Serialize(config, options), options)!;
        Assert.Equal(expected, restored.LearningLevel);
        Assert.Equal(GeminiLearning.ForLevel(expected), GeminiLearning.ForLevel(stored));
        restored.Reset();
        Assert.Equal(1, restored.LearningLevel);
    }

    [Fact]
    public void OffKeepsExistingLearningWithoutPublishingOrAcceleratingPolling()
    {
        var tp = new TpConfig();
        var cfg = tp.Gemini;
        cfg.LearningLevel = GeminiLearning.OffLevel;
        var saved = new GeminiLearningState
        {
            CompletionCount = 12,
            CompletionMs = 2400,
            CompletionDeviationMs = 200,
            CrossCompletionCount = 8,
            CrossCompletionMs = 3600,
            CrossCompletionDeviationMs = 250,
            DragCount = 20,
            DragErrorPx = 60,
            ShortWheelRecoveryMs = 80,
            ShortWheelDeviationMs = 30,
            ShortWheelSkipped = 2,
            LongWheelRecoveryMs = 240,
            LongWheelDeviationMs = 90,
            LongWheelSkipped = 1,
            DragStepInterval = new() { Multiplier = 1, Level = 5, IntervalMs = 4, Clean = 3, Passed = 1, Setbacks = 1 }
        };
        cfg.Learning = saved;
        cfg.Geometry = new GeminiGeometry { WheelStep = .12 };
        cfg.CostLocalLocateMs = 69;
        var settings = new GeminiTeleportSettings(tp);
        Assert.False(settings.LearningEnabled);
        Assert.Equal(0, settings.Policy.Alpha);
        Assert.Equal(200, settings.Policy.PollMs);
        var delays = settings.CreateDelayProfile();
        var calibration = new TeleportCostCalibration();
        calibration.BeginAttempt(delays, settings);
        calibration.CrossMap = false;
        calibration.RecordCompletion(2800);
        calibration.RecordSwitch(AreaSwitchKind.TeyvatSameMap, 265, 200);
        calibration.RecordSlider(300, true, 2);
        calibration.RecordWheel(134, 4);
        calibration.RecordDrag(270, 70, 80, 10);
        calibration.RecordSecondary(615);
        calibration.RecordLocalLocate(65);
        calibration.RecordPredictionError(30);
        calibration.RecordGeometry(g => g.WithWheelStep(.2));
        calibration.BeginWheelRecovery(5, 400);
        calibration.Publish(cfg, settings.ResetVersion);

        Assert.Equal(saved, cfg.Learning);
        Assert.Equal(69, cfg.CostLocalLocateMs);
        Assert.Equal(GeminiTeleportConfig.DefaultCostZoomWheelBaseMs, cfg.CostZoomWheelBaseMs);
        Assert.Equal(.12, cfg.Geometry.WheelStep, 8);
        Assert.Equal(200, calibration.PollCompletion(2400, 20));

        var abort = new TeleportCostCalibration();
        abort.BeginAttempt(delays, settings);
        abort.BeginWheelRecovery(5, 400);
        abort.AbortAttempt(cfg, settings.ResetVersion);
        Assert.Equal(saved, cfg.Learning);

        cfg.LearningLevel = 1;
        Assert.True(new GeminiTeleportSettings(tp).LearningEnabled);
        Assert.Equal(saved, cfg.Learning);
    }

    [Theory]
    [InlineData(0, .025, .025, .025)]
    [InlineData(1, .05, .05, .05)]
    [InlineData(2, .07, .07, .05)]
    [InlineData(3, .09, .07, .05)]
    [InlineData(4, .12, .07, .05)]
    [InlineData(5, .18, .07, .05)]
    public void RiskLimitsApplyToPublishedCostsWithoutChangingInputs(int level, double locate, double wheel, double route)
    {
        var tp = new TpConfig();
        var cfg = tp.Gemini;
        cfg.LearningLevel = level;
        cfg.Learning = new() { DragCount = 100, DragErrorPx = 60 };
        var s = new GeminiTeleportSettings(tp);
        // 这组历史样本是在原 1 倍、步间 5 ms 的基准下记录的。
        var d = GeminiDelayProfile.Default;
        var c = new TeleportCostCalibration();
        c.BeginAttempt(d, s);
        c.RecordSwitch(AreaSwitchKind.TeyvatSameMap, 265, 200); // 265 + 535
        c.RecordSlider(300, true, 2);
        c.RecordWheel(134, 4); // 134 - 44
        c.RecordDrag(270, 70, 80, 10); // 固定 300，距离单价 10
        c.RecordSecondary(615);
        c.RecordLocalLocate(65);
        c.RecordPredictionError(30);
        c.BeginWheelRecovery(5, 400);
        c.Publish(cfg, s.ResetVersion);

        Assert.Equal(780 + 20 * route, cfg.CostSwitchAreaMs, 8);
        Assert.Equal(280 + 20 * route, cfg.CostZoomSliderBaseMs, 8);
        Assert.Equal(80 + 10 * wheel, cfg.CostZoomWheelBaseMs, 8);
        Assert.Equal(290 + 10 * route, cfg.CostDragFixedMs, 8);
        Assert.Equal(8.5 + 1.5 * route, cfg.CostDragMsPer100Px, 8);
        Assert.Equal(595 + 20 * route, cfg.CostSecondarySelectMs, 8);
        Assert.Equal(55 + 10 * locate, cfg.CostLocalLocateMs, 8);
        Assert.Equal(60 - 30 * route, cfg.Learning.DragErrorPx, 8);
        Assert.Equal(20, cfg.Learning.LongWheelRecoveryMs);
        Assert.Equal(5, d.DragStepIntervalMs);
        Assert.Equal(10, d.WheelNotchIntervalMs);
        Assert.Equal(20, d.ClickHoldMs);
        Assert.Equal(1.1, s.WheelZoomMaxDelta);
    }

    [Fact]
    public void PersistentTracksRepeatedObservationsFasterWithoutIncreasingSingleSampleLimit()
    {
        static double Estimate(int level)
        {
            var tp = new TpConfig();
            tp.Gemini.LearningLevel = level;
            var c = new TeleportCostCalibration();
            void Observe(double ms)
            {
                var s = new GeminiTeleportSettings(tp);
                c.BeginAttempt(s.CreateDelayProfile(), s);
                c.RecordLocalLocate(ms);
                c.Publish(tp.Gemini, s.ResetVersion);
            }

            // 连续 12 个比初值慢 20% 的样本。Persistent 已消化超过九成变化，Max 仍保留约两成。
            for (int i = 0; i < 12; i++) Observe(66);
            double result = tp.Gemini.CostLocalLocateMs;
            Observe(999);
            Assert.Equal(result, tp.Gemini.CostLocalLocateMs);
            Observe(140);
            Assert.Equal(result * 1.05, tp.Gemini.CostLocalLocateMs, 8);
            Observe(10);
            Assert.Equal(result * 1.05 * .95, tp.Gemini.CostLocalLocateMs, 8);
            return result;
        }
        Assert.Equal(66 - 11 * Math.Pow(.88, 12), Estimate(4), 8);
        Assert.Equal(66 - 11 * Math.Pow(.82, 12), Estimate(5), 8);
    }

    [Fact]
    public void SwitchingFromPersistentTakesEffectNextAttemptAndKeepsLearning()
    {
        var tp = new TpConfig();
        tp.Gemini.LearningLevel = 5;
        tp.Gemini.Learning = new()
        {
            CompletionCount = 20, CompletionMs = 2200, CompletionDeviationMs = 220,
            DragCount = 12, DragErrorPx = 52
        };
        var active = new GeminiTeleportSettings(tp);
        var c = new TeleportCostCalibration();
        c.BeginAttempt(active.CreateDelayProfile(), active);
        c.CrossMap = false;
        tp.Gemini.LearningLevel = 1;
        Assert.Equal(50, c.PollCompletion(2200, 8));
        c.RecordLocalLocate(65);
        c.RecordPredictionError(20);
        c.RecordCompletion(2750);
        c.BeginWheelRecovery(7, 400);
        c.Publish(tp.Gemini, active.ResetVersion);

        var options = ConfigService.JsonOptions;
        var saved = JsonSerializer.Deserialize<TpConfig>(JsonSerializer.Serialize(tp, options), options)!;
        var next = new GeminiTeleportSettings(saved);
        Assert.Equal(1, saved.Gemini.LearningLevel);
        Assert.Equal(56.8, next.CostLocalLocateMs, 8);
        Assert.Equal(2299, next.Learning.CompletionMs, 8);
        Assert.Equal(21, next.Learning.CompletionCount);
        Assert.Equal(52 - 32d / 13, next.Learning.DragErrorPx, 8);
        Assert.Equal(7 - 32d / 13, next.DragMargin, 8);
        Assert.Equal(20, next.Learning.LongWheelRecoveryMs, 8);
        c.BeginAttempt(next.CreateDelayProfile(), next);
        c.CrossMap = false;
        Assert.Equal(90, c.PollCompletion(2299, 8));
        c.RecordLocalLocate(65);
        c.Publish(saved.Gemini, next.ResetVersion);
        Assert.Equal(57.21, saved.Gemini.CostLocalLocateMs, 8);
    }

    [Theory]
    [InlineData(3, 375)]
    [InlineData(4, 300)]
    [InlineData(5, 250)]
    [InlineData(7, 187.5)]
    [InlineData(8, 180)]
    [InlineData(1000, 180)]
    public void PersistentRejectsLoadSpikesAsFirmlyAsMax(int count, double bound)
    {
        var policy = GeminiLearning.ForLevel(5);
        var s = new GeminiLearningState { CompletionCount = count, CompletionMs = 4500, CompletionDeviationMs = 200 };
        Assert.Equal(4500 + bound, policy.ObserveCompletion(s, 15000).CompletionMs, 8);
        Assert.Equal(4500 - bound, policy.ObserveCompletion(s, 1200).CompletionMs, 8);
        if (count >= 8)
        {
            Assert.Equal(4599, policy.ObserveCompletion(s, 5050).CompletionMs, 8);
            Assert.Equal(344, policy.ObserveCompletion(s, 15000).CompletionDeviationMs, 8);
            Assert.Equal(50, policy.CompletionPoll(s, 4500, checkMs: 12));
            Assert.Equal(60, policy.CompletionPoll(s, 4500, checkMs: 20));
            Assert.Equal(200, policy.CompletionPoll(s, 4500, cross: true));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void WheelMissSurvivesFailedAttemptAndRetryExactlyOnce(bool recovered)
    {
        var tp = new TpConfig();
        var settings = new GeminiTeleportSettings(tp);
        var c = new TeleportCostCalibration();
        c.BeginAttempt(settings.CreateDelayProfile(), settings);
        int entry = c.BeginWheelRecovery(6);
        if (recovered) c.FinishWheelRecovery(entry, 600);
        c.CrossMap = false;
        c.RecordCompletion(2500);
        c.AbortAttempt(tp.Gemini, settings.ResetVersion);
        c.AbortAttempt(tp.Gemini, settings.ResetVersion);
        c.BeginAttempt(settings.CreateDelayProfile(), settings, retry: true);
        c.CrossMap = false;
        c.RecordCompletion(2300);
        c.Publish(tp.Gemini, settings.ResetVersion);
        var next = new GeminiTeleportSettings(tp);
        Assert.Equal(recovered ? 30 : 20, next.Learning.LongWheelRecoveryMs);
        double loss = recovered ? 600 : 400;
        Assert.Equal(loss * (.05 + .6 * Math.Sqrt(.05 * .95)), GeminiLearning.WheelPrice(next.Learning, false), 8);
        Assert.Equal(0, next.Learning.CompletionCount);
        c.BeginAttempt(next.CreateDelayProfile(), next);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LocalRecoveryFollowedByAnotherZoomPreservesEarlierMiss(bool success)
    {
        var tp = new TpConfig();
        var s = new GeminiTeleportSettings(tp);
        var c = new TeleportCostCalibration();
        c.BeginAttempt(s.CreateDelayProfile(), s);
        c.BeginWheelRecovery(8, 400);
        // 模拟滑块超时后被局部捕获，切区恢复，后续一次小幅滚轮到位。
        c.RecordWheelSuccess(3);
        if (success) c.Publish(tp.Gemini, 0);
        else c.AbortAttempt(tp.Gemini, 0);
        Assert.Equal(400 * (.05 + .6 * Math.Sqrt(.05 * .95)), GeminiLearning.WheelPrice(tp.Gemini.Learning, false), 8);
    }

    [Fact]
    public void DebugSummarySeparatesNormalizedCostAndRecovery()
    {
        var c = new TeleportCostCalibration();
        c.BeginAttempt(GeminiDelayProfile.Default);
        c.RecordWheel(113, 3);
        c.RecordWheelSuccess(3);
        c.RecordSkippedWheel(6);
        c.FinishWheelRecovery(c.BeginWheelRecovery(8), 460.25);
        Assert.Equal("Wheel=80.00", c.SampleSummary());
        Assert.Equal("3=0.00,6=skip,8=460.25", c.WheelSummary());
        c.Interrupt();
        Assert.Null(c.SampleSummary());
        Assert.Null(c.WheelSummary());
    }

    [Fact]
    public void FailedRecoveryHonorsResetAndInterrupt()
    {
        var tp = new TpConfig();
        var c = new TeleportCostCalibration();
        var settings = new GeminiTeleportSettings(tp);
        c.BeginAttempt(settings.CreateDelayProfile(), settings);
        c.BeginWheelRecovery(6);
        c.Interrupt();
        c.AbortAttempt(tp.Gemini, settings.ResetVersion);
        Assert.Equal(new GeminiLearningState(), tp.Gemini.Learning);
        c.BeginAttempt(settings.CreateDelayProfile(), settings);
        c.BeginWheelRecovery(6);
        tp.Gemini.Reset();
        c.AbortAttempt(tp.Gemini, settings.ResetVersion);
        Assert.Equal(new GeminiLearningState(), tp.Gemini.Learning);
    }

    [Theory]
    [InlineData(6, 600, false, 280)]
    [InlineData(9, 400, false, 280)]
    [InlineData(10, 400, false, 320)]
    [InlineData(10, 600, true, 280)]
    public void RepeatedSliderOpportunitiesEventuallyAllowBaselineWheelAfterReload(int notches, double loss, bool returnCursor,
        double sliderBaseMs)
    {
        var tp = new TpConfig();
        tp.Gemini.InputIntervalMultiplier = 5;
        tp.Gemini.CostZoomSliderBaseMs = sliderBaseMs;
        var options = ConfigService.JsonOptions;
        var c = new TeleportCostCalibration();
        c.BeginAttempt(GeminiDelayProfile.Default);
        c.BeginWheelRecovery(notches, loss);
        c.Publish(tp.Gemini, 0);
        for (int i = 0; i < 250; i++)
        {
            tp = JsonSerializer.Deserialize<TpConfig>(JsonSerializer.Serialize(tp, options), options)!;
            var s = new GeminiTeleportSettings(tp);
            var costs = s.Costs(s.CreateDelayProfile(), 1) with { WheelZoomPerNotch = .1 };
            c.BeginAttempt(costs.DelayProfile, s);
            var choice = TeleportPathPlanner.ChooseZoom(notches * .1, costs, returnCursor);
            Assert.Equal(notches, choice.Notches);
            if (choice.Wheel)
            {
                Assert.True(i > 0);
                c.RecordWheelSuccess(notches);
                c.Publish(tp.Gemini, s.ResetVersion);
                Assert.Equal(i, tp.Gemini.Learning.LongWheelSkipped);
                Assert.True(GeminiLearning.WheelPrice(tp.Gemini.Learning, false) < costs.LongWheelRecoveryMs);
                var failure = GeminiLearning.ObserveWheel(tp.Gemini.Learning, false, loss);
                Assert.Equal(0, failure.LongWheelSkipped);
                Assert.True(GeminiLearning.WheelPrice(failure, false) > costs.LongWheelRecoveryMs);
                return;
            }
            c.RecordSkippedWheel(choice.Notches);
            c.Publish(tp.Gemini, s.ResetVersion);
        }
        Assert.Fail("同档滚轮未能恢复基准间隔验证");
    }

    [Theory]
    [InlineData(150, false, 150)]
    [InlineData(150, true, 400)]
    [InlineData(900, true, 900)]
    [InlineData(4000, true, 3000)]
    [InlineData(double.NaN, true, 400)]
    public void FailedCorrectionUsesReserveOrLongerActualTime(double elapsed, bool failed, double loss)
    {
        var c = new TeleportCostCalibration();
        var config = new GeminiTeleportConfig();
        c.BeginAttempt(GeminiDelayProfile.Default);
        c.FinishWheelRecovery(c.BeginWheelRecovery(5, 400), elapsed, failed);
        c.AbortAttempt(config, 0);
        Assert.Equal(.05 * loss, config.Learning.LongWheelRecoveryMs, 8);
        Assert.Equal(0, config.Learning.ShortWheelRecoveryMs);
    }

    [Fact]
    public async Task SliderWithNoUnpenalizedCompetitorDoesNotAgeWheelHistory()
    {
        var config = new GeminiTeleportConfig { Learning = new() { LongWheelRecoveryMs = 200 } };
        var costs = new GeminiTeleportSettings(new TpConfig()).Costs(GeminiDelayProfile.Default, 1) with
        {
            WheelZoomPerNotch = .1, CostZoomSliderBaseMs = 280, LongWheelRecoveryMs = 200
        };
        var choice = TeleportPathPlanner.ChooseZoom(1, costs, returnCursor: false);
        Assert.False(choice.Wheel);
        Assert.Equal(0, choice.Notches);
        var c = new TeleportCostCalibration();
        c.BeginAttempt(costs.DelayProfile);
        await MapZoomExecutor.ExecuteZoomAsync(3, 4, .05, null, costs, false, c,
            (_, _) => throw new InvalidOperationException(), (_, _) => Task.FromResult(4d));
        c.Publish(config, 0);
        Assert.Equal(0, config.Learning.LongWheelSkipped);
    }

    [Fact]
    public void PredictionMarginsNeverLeakAcrossMapsOrUseUnverifiedExtremes()
    {
        var tp = new TpConfig();
        var c = new TeleportCostCalibration();
        for (int i = 0; i < 5; i++)
        {
            c.BeginAttempt(GeminiDelayProfile.Default);
            c.RecordPredictionError(92);
            c.RecordPredictionError(double.NaN);
            c.RecordPredictionError(500);
            c.Publish(tp.Gemini, 0);
        }
        var s = new GeminiTeleportSettings(tp);
        Assert.Equal(92, s.Learning.DragErrorPx);
        Assert.Equal(35, s.Costs(GeminiDelayProfile.Default, 1, true).DragMargin);
        Assert.Equal(0, s.Costs(GeminiDelayProfile.Default, 1, false).DragMargin);
    }

    [Theory]
    [InlineData(70, 20, 215)]
    [InlineData(70, 40, 225)]
    [InlineData(110, 20, 245)]
    [InlineData(110, 40, 265)]
    public void DragOnlyIncludesPartOfVerificationBeyondBrake(double settle, double locate, double expected)
    {
        var config = new GeminiTeleportConfig();
        var c = new TeleportCostCalibration();
        c.BeginAttempt(GeminiDelayProfile.Default);
        c.RecordDrag(199, 84, settle, 10, settle + locate);
        c.Publish(config, 0);
        double initial = GeminiTeleportConfig.DefaultCostDragFixedMs;
        Assert.Equal(initial + .05 * (expected - initial), config.CostDragFixedMs, 7);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void OperationScaleControlsHajimiInputsWithoutChangingTheReferencePrices(int level)
    {
        var tp = new TpConfig { UseGeminiTeleport = true };
        tp.Gemini.LearningLevel = level;
        tp.Gemini.RecognitionDelayScale = 1.6;
        var previous = new GeminiTeleportSettings(tp);
        for (int ms = TpConfig.MinTeleportOperationDelayMilliseconds; ms <= TpConfig.MaxTeleportOperationDelayMilliseconds; ms++)
        {
            tp.Gemini.InputIntervalMultiplier = ms / 4d;
            var s = new GeminiTeleportSettings(tp);
            var d = s.CreateDelayProfile();
            var expected = GeminiDelayProfile.Create(ms / 4d, 1.6);
            Assert.Equal(ms / 20d, d.OperationDelayScale);
            Assert.Equal(JsonSerializer.Serialize(expected), JsonSerializer.Serialize(d));
            Assert.Same(d, s.Costs(d, 1, true).DelayProfile);

            // 改倍率只改变实际输入与相应的报价，扣除本次实际执行的等待后仍应得到相同的基准成本。
            var c = new TeleportCostCalibration();
            c.BeginAttempt(d, s);
            c.RecordWheel(80 + CostModelParams.WheelDelta(d) + CostModelParams.WheelStepsMs(d, 5), 5);
            double movingMs = 10 * (d.DragStepIntervalMs + .95);
            double beforeBrake = movingMs + 190 + 2 * (d.DragPreHoldMs - 25) + d.DragStep0HoldMs - 35;
            c.RecordDrag(beforeBrake, movingMs, 60, 10);
            c.Publish(tp.Gemini, s.ResetVersion);
            Assert.Equal(80, tp.Gemini.CostZoomWheelBaseMs, 8);
            Assert.Equal(290, tp.Gemini.CostDragFixedMs, 8);
            Assert.Equal(8.5, tp.Gemini.CostDragMsPer100Px, 8);
            Assert.Equal(20, tp.TeleportOperationDelayMilliseconds);
        }
        Assert.Equal(.2, previous.CreateDelayProfile().OperationDelayScale);
    }

    [Theory]
    [InlineData(14)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(18)]
    public void CompletionLearningDoesNotChangeManualWheelTiming(int interval)
    {
        var tp = new TpConfig { Gemini = new() { InputIntervalMultiplier = interval / 2d } };
        for (int level = 0; level <= 5; level++)
        {
            tp.Gemini.LearningLevel = level;
            var s = new GeminiTeleportSettings(tp);
            var state = s.Learning;
            for (int i = 0; i < 1500; i++) state = s.Policy.ObserveCompletion(state, 2300);
            tp.Gemini.Learning = state;
            Assert.Equal(interval, new GeminiTeleportSettings(tp).CreateDelayProfile().WheelNotchIntervalMs);
            Assert.Equal(20, tp.TeleportOperationDelayMilliseconds);
            Assert.InRange(s.Policy.ObserveCompletion(state, 15000).CompletionMs, 2300, 2480);
        }
    }

    [Theory]
    [InlineData(1, .2, 585)]
    [InlineData(1, 1, 595)]
    [InlineData(1, 2, 625)]
    [InlineData(.2, 1, 580)]
    [InlineData(2, 1, 618)]
    public void FirstOptionVerificationUsesActualDelayForLearningAndRanking(double operation, double recognition, double ms)
    {
        var tp = new TpConfig();
        var delays = GeminiDelayProfile.Create(operation * 5, recognition);
        var c = new TeleportCostCalibration();
        c.BeginAttempt(delays);
        c.RecordSecondary(ms);
        c.Publish(tp.Gemini, 0);
        Assert.Equal(595, tp.Gemini.CostSecondarySelectMs);
        var costs = new GeminiTeleportSettings(tp).Costs(delays, 1);
        var plan = new PlanInput("Teyvat", "Teyvat", new OpenCvSharp.Point2f(0, 0), 4, 5, 1, "纳塔",
            4.4, 6, TeleportClickSafeZone.CalibratedMapScaleFactor, .05, true,
            new Dictionary<string, double[]>(), costs, SecondarySelectMaxZoom: 5.4, CanUseSecondarySelect: true);
        var direct = TeleportPathPlanner.PlanBestRoute(plan).Candidates
            .Where(x => x.Strategy == RouteStrategyKind.DirectClick).ToList();
        Assert.Equal(ms, direct.Single(x => x.UseSecondarySelect).EstimatedMs
            - direct.Single(x => !x.UseSecondarySelect).EstimatedMs, 8);
    }

    [Fact]
    public void AllSwitchCandidatesReachFinalRanking()
    {
        var costs = new GeminiTeleportSettings(new TpConfig()).Costs(GeminiDelayProfile.Default, 1);
        var input = new PlanInput("Teyvat", "Teyvat", new OpenCvSharp.Point2f(0, 0), 4, 9500, -1850, "纳塔", 4.4, 6,
            TeleportClickSafeZone.CalibratedMapScaleFactor, .05, true,
            new Dictionary<string, double[]> { ["纳塔"] = [8973.89, -1879.04], ["蒙德"] = [9530, -1870] }, costs);
        var candidates = TeleportPathPlanner.PlanBestRoute(input).Candidates;
        Assert.Contains(candidates, c => c.SwitchAreaName == "纳塔");
        Assert.Contains(candidates, c => c.SwitchAreaName == "蒙德");
    }

    [Theory]
    [InlineData(false, false, 55, 55)]
    [InlineData(true, false, 0, 55)]
    [InlineData(false, true, 55, 0)]
    [InlineData(true, true, 0, 0)]
    public void OnlyReusableViewsAvoidExtraLocalization(bool direct, bool projected, double clickFee, double zoomFee)
    {
        var costs = new GeminiTeleportSettings(new TpConfig()).Costs(GeminiDelayProfile.Default, 1);
        var input = new PlanInput("Teyvat", "Teyvat", new OpenCvSharp.Point2f(0, 0), 4, 350, 55, "纳塔",
            4.4, 6, TeleportClickSafeZone.CalibratedMapScaleFactor, .05, true,
            new Dictionary<string, double[]>(), costs,
            SecondarySelectMaxZoom: 5.4, CanUseSecondarySelect: true,
            ClickLocate: new ClickLocateEstimate(direct, projected, null));
        var plans = TeleportPathPlanner.PlanBestRoute(input).Candidates;
        double Price(RouteStrategyKind kind, bool secondary) =>
            plans.Single(c => c.Strategy == kind && c.UseSecondarySelect == secondary).EstimatedMs;
        Assert.Equal(clickFee, Price(RouteStrategyKind.DirectClick, false), 8);
        Assert.Equal(clickFee + costs.CostSecondarySelectMs, Price(RouteStrategyKind.DirectClick, true), 8);
        double zoom = TeleportPathPlanner.EstimateZoomCostMs(4, 4.4, costs, false);
        Assert.Equal(zoom + zoomFee, Price(RouteStrategyKind.ZoomOnly, false), 8);
        var baseline = TeleportPathPlanner.PlanBestRoute(input with { ClickLocate = default }).Candidates;
        foreach (var drag in plans.Where(p => p.DragSegments > 0))
            Assert.Contains(drag, baseline);
    }

    [Fact]
    public void OnlyCalibratedSwitchCentersAvoidExtraLocalization()
    {
        var costs = new GeminiTeleportSettings(new TpConfig()).Costs(GeminiDelayProfile.Default, 1)
            with { CostSwitchAreaMs = 780, CostLocalLocateMs = 63 };
        var centers = new Dictionary<string, double[]> { ["纳塔"] = [8973.89, -1879.04], ["未知"] = [8973.89, -1879.04] };
        var calibrated = new Dictionary<string, double[]> { ["纳塔"] = centers["纳塔"] };
        var input = new PlanInput("Teyvat", "Teyvat", new OpenCvSharp.Point2f(0, 0), 4, 9500, -1850, "纳塔", 4.4, 6,
            TeleportClickSafeZone.CalibratedMapScaleFactor, .05, true, centers, costs,
            ClickLocate: new ClickLocateEstimate(true, true, calibrated));
        var plans = TeleportPathPlanner.PlanBestRoute(input).Candidates;
        double Direct(string area) => plans.Single(c => c.SwitchAreaName == area
            && c.ZoomCount == 0 && c.DragSegments == 0 && c.Description.Contains("原地直点")).EstimatedMs;
        Assert.Equal(435, Direct("纳塔"), 8);
        Assert.Equal(498, Direct("未知"), 8);
        Assert.Equal(63, new ClickLocateEstimate(true, true, null).ExtraCost("纳塔", false, 63));
    }

    [Fact]
    public void ForcedArrivalCannotQuoteAnotherSwitch()
    {
        var costs = new GeminiTeleportSettings(new TpConfig()).Costs(GeminiDelayProfile.Default, 1);
        var input = new PlanInput("Teyvat", "Teyvat", new OpenCvSharp.Point2f(0, 0), 3, 9500, -1850, "纳塔", 4.4, 6,
            TeleportClickSafeZone.CalibratedMapScaleFactor, .05, true,
            GeminiTpTask.GetCalibratedCountryPositions(alreadySwitchedMap: true), costs);
        var plans = TeleportPathPlanner.PlanBestRoute(input).Candidates;
        Assert.NotEmpty(plans);
        Assert.All(plans, plan => Assert.Null(plan.SwitchAreaName));
    }

    [Fact]
    public void RecoveryCostsAndCloseCallsPreferFewerActions()
    {
        var cp = new GeminiTeleportSettings(new TpConfig()).Costs(GeminiDelayProfile.Default, 1)
            with { WheelZoomPerNotch = .1 };
        Assert.True(TeleportPathPlanner.ChooseZoom(.6, cp).Wheel);
        Assert.False(TeleportPathPlanner.ChooseZoom(.6, cp with { LongWheelRecoveryMs = 140 }).Wheel);
        Assert.False(TeleportPathPlanner.ChooseZoom(1.1, cp).Wheel);
        Assert.False(TeleportPathPlanner.ChooseZoom(.3, cp with { EnableWheelZoom = false }).Wheel);
        var fast = new PlanCandidate(RouteStrategyKind.ZoomAndDrag, 1000, 2, 1, null, 5, 4, "多步");
        var simpler = fast with { EstimatedMs = 1030, DragSegments = 1 };
        var slow = simpler with { EstimatedMs = 1060, ZoomCount = 0 };
        Assert.Equal(simpler, TeleportPathPlanner.ChooseStable([fast, simpler, slow], .04));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void RepeatedLossAndIdleHaveSameMeaningAtAllLevels(int level)
    {
        var tp = new TpConfig();
        tp.Gemini.LearningLevel = level;
        var settings = new GeminiTeleportSettings(tp);
        var c = new TeleportCostCalibration();
        c.BeginAttempt(GeminiDelayProfile.Default, settings);
        c.BeginWheelRecovery(3, 400);
        c.RecordWheelSuccess(3);
        c.RecordSkippedWheel(3);
        c.Publish(tp.Gemini, 0);
        var s = tp.Gemini.Learning;
        Assert.Equal(19, s.ShortWheelRecoveryMs, 8);
        double deviation = Math.Sqrt(.95 * (.95 * .05 * 400 * 400 + .05 * 20 * 20));
        Assert.Equal(deviation, s.ShortWheelDeviationMs, 8);
        Assert.Equal(1, s.ShortWheelSkipped);
        Assert.Equal((19 + .6 * deviation) * Math.Pow(.98, 1 / (1 + 19d / 25)), GeminiLearning.WheelPrice(s, true), 8);
        Assert.Equal(0, GeminiLearning.WheelPrice(s, false));
        Assert.Equal(.04, new GeminiTeleportSettings(tp).Costs(GeminiDelayProfile.Default, 1).TieRatio);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void ColdStartRejectsOneLongLoadInAnyPosition(int index)
    {
        var policy = GeminiLearning.ForLevel(1);
        var s = new GeminiLearningState();
        for (int i = 0; i < 5; i++)
        {
            s = policy.ObserveCompletion(s, i == index ? 15000 : 2300);
            s = policy.Normalize(JsonSerializer.Deserialize<GeminiLearningState>(JsonSerializer.Serialize(s))!);
        }
        Assert.Equal(5, s.CompletionCount);
        Assert.InRange(s.CompletionMs, 2300, 2600);
        Assert.Equal(90, policy.CompletionPoll(s, 2300));
    }

    [Fact]
    public void PollingUsesIndependentLoadHistoriesAndLimitsCaptureCost()
    {
        var tp = new TpConfig();
        for (int i = 0; i < 10; i++)
        {
            var c = new TeleportCostCalibration();
            c.BeginAttempt(GeminiDelayProfile.Default, new GeminiTeleportSettings(tp));
            c.CrossMap = i % 2 != 0;
            c.RecordCompletion(c.CrossMap == true ? 4300 : 2400);
            c.Publish(tp.Gemini, 0);
        }

        var options = ConfigService.JsonOptions;
        var saved = JsonSerializer.Serialize(tp, options);
        var settings = new GeminiTeleportSettings(JsonSerializer.Deserialize<TpConfig>(saved, options)!);
        var s = settings.Learning;
        Assert.Equal(5, s.CompletionCount);
        Assert.Equal(5, s.CrossCompletionCount);
        Assert.Equal(2400, s.CompletionMs);
        Assert.Equal(4300, s.CrossCompletionMs);
        Assert.Equal(200, settings.Policy.CompletionPoll(s, 4300, false));
        Assert.Equal(200, settings.Policy.CompletionPoll(s, 2400, true));
        Assert.Equal(90, settings.Policy.CompletionPoll(s, 4300, true, 20));
        Assert.Equal(150, settings.Policy.CompletionPoll(s, 4300, true, 50));
        Assert.Equal(200, settings.Policy.CompletionPoll(s, 2400, false, 80));
        Assert.Equal(200, settings.Policy.CompletionPoll(s, 2400, false, double.NaN));
    }

    [Theory]
    [InlineData(0, 1200, false, false)]
    [InlineData(1200, 1400, true, false)]
    [InlineData(2100, 2700, false, false)]
    [InlineData(2600, 2700, false, true)]
    public void CompletionRequiresCleanNegativeAndPositive(double first, double last, bool intervention, bool eligible)
    {
        Assert.Equal(eligible, TeleportConfirmExecutor.TryEstimateCompletion(first, last, intervention, out double estimate));
        if (eligible) Assert.Equal(2650, estimate);
    }

    [Fact]
    public void PersistentSlownessNeedsThreeSeparateSuccessfulAttempts()
    {
        var config = new GeminiTeleportConfig();
        var c = new TeleportCostCalibration();
        void Observe(double ms)
        {
            c.BeginAttempt(GeminiDelayProfile.Default);
            for (int i = 0; i < 4; i++) c.RecordLocalLocate(ms);
            c.Publish(config, config.ResetVersion);
        }
        Observe(230);
        Observe(230);
        Assert.Equal(55, config.CostLocalLocateMs);
        Observe(850);
        Observe(230);
        Observe(230);
        Assert.Equal(55, config.CostLocalLocateMs);
        Observe(230);
        Assert.Equal(57.75, config.CostLocalLocateMs);
        for (int i = 0; i < 30; i++) Observe(230);
        Assert.InRange(config.CostLocalLocateMs, 220, 230);
    }

    [Theory]
    [InlineData(1, .885)]
    [InlineData(3.2, .885)]
    [InlineData(3.8, .9125)]
    [InlineData(4.4, .94)]
    [InlineData(5.19, .94)]
    [InlineData(5.2, 1)]
    [InlineData(double.NaN, .94)]
    public void ColdDragEstimateMatchesPlannerAndExecution(double zoom, double slope)
    {
        var cold = MapDragExecutor.GetDragPhysics("Teyvat", zoom);
        Assert.Equal(slope, cold.Slope, 10);
        Assert.Equal(63, cold.DeadzonePx);
        Assert.Equal(cold, MapDragExecutor.GetDragPhysics("Teyvat", zoom, new GeminiGeometry()));
    }

    [Theory]
    [InlineData(3.2, 351, .5)]
    [InlineData(3.5, 351, .5)]
    [InlineData(3.8, 350, .25)]
    [InlineData(4.4, 350, .25)]
    public void InterpolatedDragGainsFollowObservedZoom(double zoom, double travel, double gain)
    {
        var original = new GeminiGeometry();
        double cold = MapDragExecutor.GetDragPhysics("Teyvat", zoom, original).Slope;
        var first = original.WithSlope("Teyvat", .94, cold + .04, travel, zoom);
        double trained = MapDragExecutor.GetDragPhysics("Teyvat", zoom, first).Slope;
        Assert.Equal(cold + gain * .04, trained, 10);
        var second = first.WithSlope("Teyvat", .94, trained - .04, 1063, zoom);
        Assert.Equal(trained - .01, MapDragExecutor.GetDragPhysics("Teyvat", zoom, second).Slope, 10);
        Assert.Equal(cold, MapDragExecutor.GetDragPhysics("Teyvat", zoom, original).Slope);
    }

    [Theory]
    [InlineData(double.NaN, 1, 1063, 900)]
    [InlineData(6.1, 1, 1063, 900)]
    [InlineData(.9, 1, 1063, 900)]
    [InlineData(3, double.PositiveInfinity, 1063, 900)]
    [InlineData(3, .87, 1063, 900)]
    [InlineData(3, 1, double.NaN, 900)]
    [InlineData(3, 1, 1063, double.PositiveInfinity)]
    public void InvalidDragObservationCannotTrainEitherEstimate(double zoom, double cosine, double travel, double actual)
    {
        var config = new GeminiTeleportConfig();
        var c = new TeleportCostCalibration();
        c.BeginAttempt(GeminiDelayProfile.Default);
        Assert.False(MapDragExecutor.RecordDragGeometry(c, "Teyvat", zoom, true, new(true, default, false),
            false, cosine, travel, actual, 100));
        c.Publish(config, 0);
        Assert.Empty(config.Geometry.Slopes);
        Assert.Equal(0, config.Learning.DragCount);
    }

    [Fact]
    public void DragEndpointsBoundOutliersAndStayIndependent()
    {
        var config = new GeminiTeleportConfig();
        var c = new TeleportCostCalibration();
        void Segment(string map, double zoom, double px)
        {
            c.BeginAttempt(GeminiDelayProfile.Default);
            MapDragExecutor.RecordDragGeometry(c, map, zoom, true, new(true, default, false),
                false, 1, 1063, px, 60);
            c.Publish(config, 0);
        }
        double Estimate(double zoom) => MapDragExecutor.GetDragPhysics("Teyvat", zoom, config.Geometry).Slope;

        Segment("Teyvat", double.NaN, 940);
        Assert.Empty(config.Geometry.Slopes);
        Assert.Equal(0, config.Learning.DragCount);
        Segment("Teyvat", 2.46, 1081);
        Assert.Empty(config.Geometry.Slopes);
        Segment("Teyvat", 2.46, 1080);
        Assert.Equal(.92, Estimate(3.2), 10);
        Assert.Equal(.94, Estimate(4.4), 10);
        Segment("Teyvat", 4.9, 780);
        Assert.Equal(.905, Estimate(4.4), 10);
        Assert.Equal(.92, Estimate(1), 10);
        Segment("Teyvat", 5.2, 900);
        Segment("Enkanomiya", 3.8, 800);
        Assert.Equal(.95, Estimate(5.2), 10);
        Assert.Equal(.88, MapDragExecutor.GetDragPhysics("Enkanomiya", 3.8, config.Geometry).Slope, 10);
        Assert.Equal(.9125, Estimate(3.8), 10);

        foreach (double limit in new[] { .78, 1.08 })
        {
            for (int i = 0; i < 80; i++) Segment("Teyvat", 3.5, 1000 * limit);
            Assert.InRange(Estimate(4.4), .78, 1.08);
            Assert.InRange(Estimate(3.2), .78, 1.08);
        }
    }

    [Theory]
    [InlineData(.94, .94)]
    [InlineData(1.01, .88)]
    public void DragLearnerCanAdaptToFlatOrReversedDevices(double near, double far)
    {
        var g = new GeminiGeometry();
        for (int i = 0; i < 40; i++)
        {
            g = g.WithSlope("Teyvat", .94, near, 500, 2.8);
            g = g.WithSlope("Teyvat", .94, far, 500, 4.5);
        }
        Assert.Equal(near, MapDragExecutor.GetDragPhysics("Teyvat", 3.2, g).Slope, 5);
        Assert.Equal(far, MapDragExecutor.GetDragPhysics("Teyvat", 4.4, g).Slope, 5);
    }

    [Fact]
    public void CompletedRetryOnlyPublishesConfirmedWheelFailures()
    {
        var tp = new TpConfig();
        var config = tp.Gemini;
        var settings = new GeminiTeleportSettings(tp);
        var c = new TeleportCostCalibration();
        c.BeginAttempt(GeminiDelayProfile.Default, settings, retry: true);
        c.CrossMap = false;
        c.RecordCompletion(2800);
        c.RecordLocalLocate(80);
        c.RecordDrag(200, 80, 120, 10);
        MapDragExecutor.RecordDragGeometry(c, "Teyvat", 2.46, true, new(true, default, false),
            false, 1, 1063, 1050, 165);
        c.BeginWheelRecovery(8, 400);
        c.RecordWheelSuccess(6);
        c.RecordSkippedWheel(7);
        c.Publish(config, settings.ResetVersion);
        c.Publish(config, settings.ResetVersion);
        Assert.Equal(GeminiLearning.ObserveWheel(new(), false, 400), config.Learning);
        Assert.Equal(GeminiTeleportConfig.DefaultCostLocalLocateMs, config.CostLocalLocateMs);
        Assert.Equal(GeminiTeleportConfig.DefaultCostDragFixedMs, config.CostDragFixedMs);
        Assert.Equal(GeminiTeleportConfig.DefaultCostDragMsPer100Px, config.CostDragMsPer100Px);
        Assert.Empty(config.Geometry.Slopes);
    }

    [Fact]
    public void LearningResetProtectsPreferencesAndAllSessionGeometry()
    {
        var tp = new TpConfig();
        var config = tp.Gemini;
        config.LearningLevel = 4;
        config.UseLandmarkPositioning = false;
        config.AllowDragOutsideWindow = false;
        config.MaxZoomLevel = 4.6;
        var old = new GeminiTeleportSettings(tp);
        var c = new TeleportCostCalibration();
        c.BeginAttempt(GeminiDelayProfile.Default, old);
        c.RecordGeometry(s => s.WithWheelStep(.2).WithSlope("Teyvat", .94, 1, 400, 3.2));
        c.RecordLocalLocate(80);
        c.CrossMap = false;
        c.RecordCompletion(2100);
        c.Publish(config, 0);
        Assert.True(config.Geometry.WheelStep > .085);
        Assert.NotEmpty(config.Geometry.Slopes);
        Assert.Equal(.92, MapDragExecutor.GetDragPhysics("Teyvat", 3.2, config.Geometry).Slope, 10);
        Assert.Equal(.885, MapDragExecutor.GetDragPhysics("Teyvat", 3.2, old.Geometry).Slope, 10);
        Assert.Empty(old.Geometry.Slopes);
        Assert.Empty(new TpConfig().Gemini.Geometry.Slopes);
        c.BeginAttempt(GeminiDelayProfile.Default, old);
        c.RecordGeometry(s => s.WithWheelStep(.12));
        c.RecordLocalLocate(160);
        config.ResetLearning();
        c.Publish(config, old.ResetVersion);
        Assert.Equal(new GeminiLearningState(), config.Learning);
        Assert.Equal(55, config.CostLocalLocateMs);
        Assert.Equal(.085, config.Geometry.WheelStep);
        Assert.Empty(config.Geometry.Slopes);
        Assert.Equal(.885, MapDragExecutor.GetDragPhysics("Teyvat", 3.2, config.Geometry).Slope, 10);
        Assert.Equal(4, config.LearningLevel);
        Assert.False(config.AllowDragOutsideWindow);
        Assert.False(config.UseLandmarkPositioning);
        Assert.Equal(4.6, config.MaxZoomLevel);
        Assert.True(config.HasLegacyOverrides);
        var json = JsonSerializer.SerializeToElement(config, ConfigService.JsonOptions);
        Assert.False(json.TryGetProperty("geometry", out _));
        Assert.False(json.TryGetProperty("hasLegacyOverrides", out _));
        config.Reset();
        Assert.False(config.HasLegacyOverrides);
    }
}
