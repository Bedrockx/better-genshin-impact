using System.Text.Json;
using BetterGI.Plugin.GeminiTeleport;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.Service;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class GeminiTeleportCostCalibrationTests
{
    [Fact]
    public void SuccessfulAttemptPublishesSevenWeightsOnceForNextTeleport()
    {
        var tp = new TpConfig();
        var config = tp.Gemini;
        // 旧版已经持久化的权重仍应按同一尺度收敛。
        config.CostSwitchAreaMs = 595;
        config.CostDragFixedMs = 215;
        config.CostDragMsPer100Px = 10;
        var current = new GeminiTeleportSettings(tp);
        var calibration = new TeleportCostCalibration();
        int changes = 0;
        config.PropertyChanged += (_, _) => changes++;
        calibration.BeginAttempt(GeminiDelayProfile.Default); // 历史样本按记录时的输入档位还原。
        calibration.RecordSwitch(AreaSwitchKind.TeyvatSameMap, 165, 190);
        calibration.RecordSlider(320, movedCursorBack: true, zoomDelta: 3);
        calibration.RecordWheel(144, 4);
        calibration.RecordDrag(beforeBrakeMs: 214, movingMs: 84, settleMs: 75, steps: 10);
        calibration.RecordLocalLocate(35);
        calibration.RecordSecondary(500);
        Assert.Equal(0, changes);

        calibration.Publish(config, current.ResetVersion);
        calibration.Publish(config, current.ResetVersion);
        Assert.Equal(7, changes);
        Assert.Equal(595, current.CostSwitchAreaMs);
        Assert.Equal(55, current.CostLocalLocateMs);
        var options = ConfigService.JsonOptions;
        var saved = JsonSerializer.SerializeToElement(tp, options);
        var next = new GeminiTeleportSettings(saved.Deserialize<TpConfig>(options)!);
        Assert.Equal(600.25, next.CostSwitchAreaMs);
        Assert.Equal(282, next.CostZoomSliderBaseMs);
        Assert.Equal(81, next.CostZoomWheelBaseMs);
        Assert.Equal(215.75, next.CostDragFixedMs);
        Assert.Equal(10.1, next.CostDragMsPer100Px, 8);
        Assert.Equal(54, next.CostLocalLocateMs);
        Assert.Equal(590.25, next.CostSecondarySelectMs);
    }

    [Theory]
    [InlineData(0.2, 0.2, true)]
    [InlineData(0.2, 3.0, false)]
    [InlineData(1.0, 1.0, true)]
    [InlineData(2.0, 0.4, true)]
    [InlineData(3.0, 3.0, false)]
    public void EstimatedDurationDoesNotFeedDelayScaleBackIntoWeights(double operation, double recognition, bool returnCursor)
    {
        var d = GeminiDelayProfile.Create(operation, recognition);
        var config = new GeminiTeleportConfig { CostSwitchAreaMs = 900, CostDragFixedMs = 215, CostDragMsPer100Px = 10 };
        var cp = new CostModelParams(900, 280, 80, 215, 10, 55, true, 1.1, 0.1, d, 1);
        var calibration = new TeleportCostCalibration();
        calibration.BeginAttempt(d);
        calibration.RecordSwitch(AreaSwitchKind.TeyvatSameMap, 900 + CostModelParams.SwitchDelta(d) - d.TeyvatDragReadyAfterClickMs,
            d.TeyvatDirectClickOrZoomReadyAfterClickMs);
        double sliderMs = TeleportPathPlanner.EstimateZoomCostMs(2.0, 5.0, cp);
        double skippedMs = returnCursor ? 0 : d.OperationStepDelayMs + d.SliderPostMoveSettleMs;
        calibration.RecordSlider(sliderMs - skippedMs, returnCursor, 3);
        calibration.RecordWheel(TeleportPathPlanner.EstimateZoomCostMs(2.0, 2.5, cp), 5);
        double movingMs = 15 * (d.DragStepIntervalMs + 2);
        calibration.RecordDrag(215 + CostModelParams.DragFixedDelta(d) + movingMs - d.DragMinBrakeHoldMs,
            movingMs, d.DragMinBrakeHoldMs, 15);
        calibration.RecordSecondary(595 + CostModelParams.SecondaryDelta(d));
        calibration.Publish(config, config.ResetVersion);

        Assert.Equal(900, config.CostSwitchAreaMs, 8);
        Assert.Equal(280, config.CostZoomSliderBaseMs, 8);
        Assert.Equal(80, config.CostZoomWheelBaseMs, 8);
        Assert.Equal(215, config.CostDragFixedMs, 8);
        Assert.Equal(10, config.CostDragMsPer100Px, 8);
        Assert.Equal(595, config.CostSecondarySelectMs, 8);
    }

    [Theory]
    [InlineData(.2, .2, 0)]
    [InlineData(.2, 3, 0)]
    [InlineData(1, 1, 0)]
    [InlineData(2, 1, 0)]
    [InlineData(1, 2, 0)]
    [InlineData(3, 3, 0)]
    [InlineData(3, 3, 120)]
    public void SwitchOnlyCountsThePartBeyondTheReadyWindow(double operation, double recognition, int overrun)
    {
        var d = GeminiDelayProfile.Create(operation, recognition);
        var config = new GeminiTeleportConfig { CostSwitchAreaMs = 780 };
        var c = new TeleportCostCalibration();
        c.BeginAttempt(d);

        // 用实际按下时序构造观测，不用被测的 SwitchDelta 反推输入。
        double drawer = d.ClickPreDownMs + d.ClickHoldMs + d.AreaDrawerOpenInitialDelayMs;
        double beforeClick = drawer + 103 + d.ClickPreDownMs;
        double closed = d.ClickHoldMs + d.AreaDrawerCloseInitialDelayMs + 30 + d.TeyvatPostDrawerCloseSettleMs;
        double afterClick = overrun > 0 ? d.TeyvatDragReadyAfterClickMs + overrun
            : Math.Max(closed, d.TeyvatDirectClickOrZoomReadyAfterClickMs);
        c.RecordSwitch(AreaSwitchKind.TeyvatSameMap, beforeClick, afterClick);
        c.Publish(config, 0);
        Assert.Equal(780 + .05 * overrun, config.CostSwitchAreaMs, 8);
        Assert.Equal(beforeClick + d.TeyvatDragReadyAfterClickMs, 780 + CostModelParams.SwitchDelta(d), 8);
    }

    [Theory]
    [InlineData(.5, 3)]
    [InlineData(2.5, 7)]
    [InlineData(8, 18)]
    [InlineData(13.5, 29)]
    public void DistancePricePreservesTheOldMeasurementScale(double operation, double factor)
    {
        var legacy = JsonSerializer.Deserialize<GeminiTeleportConfig>(
            """{"costSwitchAreaMs":595,"costDragFixedMs":215,"costDragMsPer100Px":10}""", ConfigService.JsonOptions)!;
        var delays = GeminiDelayProfile.Create(operation, 1);
        double oldDistance = CostModelParams.DragDistanceMs(delays, 10, legacy.CostDragMsPer100Px);
        Assert.Equal(595, legacy.CostSwitchAreaMs);
        Assert.Equal(215, legacy.CostDragFixedMs);
        Assert.Equal(factor * 10, oldDistance, 8);
        legacy.ResetLearning();
        Assert.Equal(780, legacy.CostSwitchAreaMs);
        Assert.Equal(290, legacy.CostDragFixedMs);
        // 每步的已知等待保持不变，10 步的额外用时从 20 ms 调至 9.5 ms。
        Assert.Equal(factor * 10 - 10.5, CostModelParams.DragDistanceMs(delays, 10, legacy.CostDragMsPer100Px), 8);
    }

    [Theory]
    [InlineData(3)]
    [InlineData(8)]
    [InlineData(10)]
    [InlineData(40)]
    public void MovementWaitIsNotScaledByTheLearner(int steps)
    {
        for (int ms = 2; ms <= 100; ms++)
        {
            var d = GeminiDelayProfile.Create(ms / 20d, 1);
            double scheduled = steps * d.DragStepIntervalMs;
            Assert.Equal(scheduled, CostModelParams.DragDistanceMs(d, steps, 1), 8);
            Assert.Equal(scheduled + .95 * steps, CostModelParams.DragDistanceMs(d, steps, 8.5), 8);
            Assert.Equal(scheduled + 2 * steps, CostModelParams.DragDistanceMs(d, steps, 10), 8);

            // 直接构造每步除等待外还有 0.46 ms 的观测。不同输入档应学得同一条 7.8 的距离样本。
            var config = new GeminiTeleportConfig();
            var c = new TeleportCostCalibration();
            c.BeginAttempt(d);
            double moving = scheduled + .46 * steps;
            c.RecordDrag(150 + moving, moving, 140, steps);
            c.Publish(config, 0);
            Assert.Equal(8.465, config.CostDragMsPer100Px, 8);
        }
    }

    [Theory]
    [InlineData(.2, .2)]
    [InlineData(.2, 3)]
    [InlineData(1, 1)]
    [InlineData(2, .4)]
    [InlineData(3, 3)]
    public void SliderWaitOnlyCountsTheChosenSettleAndCursorPath(double operation, double recognition)
    {
        var d = GeminiDelayProfile.Create(operation, recognition);
        var config = new GeminiTeleportConfig();
        var costs = new GeminiTeleportSettings(new TpConfig()).Costs(d, 1) with { EnableWheelZoom = false };
        foreach (bool back in new[] { false, true })
        foreach (double delta in new[] { .6, 1.1999, 1.2, 1.2001, 3d })
        {
            // 默认大幅且回中时，280 = 4 × 25 + 15 + 85 + 80。
            double elapsed = 80 + (back ? 4 : 3) * d.OperationStepDelayMs
                + (back ? d.SliderPostMoveSettleMs : 0)
                + (delta < 1.2 ? d.SliderZoomMinSettleShortMs : d.SliderZoomMinSettleLongMs);
            var choice = TeleportPathPlanner.ChooseZoom(delta, costs, back);
            Assert.False(choice.Wheel);
            Assert.Equal(elapsed, choice.Cost, 8);
            var c = new TeleportCostCalibration();
            c.BeginAttempt(d);
            c.RecordSlider(elapsed, back, delta);
            c.Publish(config, 0);
            Assert.Equal(280, config.CostZoomSliderBaseMs, 8);
        }
    }

    [Fact]
    public void NewInitialPricesLearnFromTheFirstNormalAttempt()
    {
        var tp = new TpConfig();
        var current = new GeminiTeleportSettings(tp);
        var calibration = new TeleportCostCalibration();
        calibration.BeginAttempt(GeminiDelayProfile.Default, current);
        calibration.RecordSwitch(AreaSwitchKind.TeyvatSameMap, 165, 190);
        calibration.RecordDrag(214, 84, 75, 10);
        calibration.Publish(tp.Gemini, current.ResetVersion);
        Assert.Equal(776, tp.Gemini.CostSwitchAreaMs, 8);
        Assert.Equal(287, tp.Gemini.CostDragFixedMs, 8);
        Assert.Equal(8.675, tp.Gemini.CostDragMsPer100Px, 8);
        Assert.Equal(8.5, current.CostDragMsPer100Px);
    }

    [Fact]
    public void RetryDiscardsFailedAttemptAndPauseDiscardsWholeAttempt()
    {
        var config = new GeminiTeleportConfig();
        var calibration = new TeleportCostCalibration();
        calibration.BeginAttempt(GeminiDelayProfile.Default);
        calibration.RecordLocalLocate(100);
        calibration.BeginAttempt(GeminiDelayProfile.Default);
        calibration.RecordLocalLocate(80);
        calibration.Interrupt();
        calibration.RecordLocalLocate(90);
        calibration.Publish(config, config.ResetVersion);
        Assert.Equal(55, config.CostLocalLocateMs);

        calibration.BeginAttempt(GeminiDelayProfile.Default);
        calibration.RecordLocalLocate(100);
        calibration.BeginAttempt(GeminiDelayProfile.Default);
        calibration.RecordLocalLocate(35);
        calibration.Publish(config, config.ResetVersion);
        Assert.Equal(54, config.CostLocalLocateMs);
    }

    [Fact]
    public void ResetInvalidatesRunningAttemptButNewAttemptCanLearn()
    {
        var tp = new TpConfig();
        var config = tp.Gemini;
        var old = new GeminiTeleportSettings(tp);
        var calibration = new TeleportCostCalibration();
        calibration.BeginAttempt(old.CreateDelayProfile());
        calibration.RecordLocalLocate(90);
        config.Reset();
        calibration.Publish(config, old.ResetVersion);
        Assert.Equal(55, config.CostLocalLocateMs);

        var current = new GeminiTeleportSettings(tp);
        calibration.BeginAttempt(current.CreateDelayProfile());
        calibration.RecordLocalLocate(35);
        calibration.Publish(config, current.ResetVersion);
        Assert.Equal(54, config.CostLocalLocateMs);
    }

    [Fact]
    public void InvalidSamplesAndOtherMapTypesCannotChangeWeights()
    {
        var config = new GeminiTeleportConfig();
        int changes = 0;
        config.PropertyChanged += (_, _) => changes++;
        var calibration = new TeleportCostCalibration();
        calibration.BeginAttempt(GeminiDelayProfile.Default);
        calibration.RecordSwitch(AreaSwitchKind.CrossToIndependentMap, 100, 900);
        calibration.RecordSwitch(AreaSwitchKind.IndependentToTeyvat, 100, 900);
        calibration.RecordSwitch(AreaSwitchKind.StandaloneOrRecovery, 100, 900);
        calibration.RecordSlider(double.NaN, false, 1);
        calibration.RecordSlider(0, false, 1);
        calibration.RecordSlider(290, true, double.NaN);
        calibration.RecordSlider(290, true, 0);
        calibration.RecordSlider(290, true, 5.01);
        calibration.RecordWheel(140, 0);
        calibration.RecordWheel(140, 11);
        calibration.RecordDrag(100, 110, 10, 10);
        calibration.RecordDrag(150, 50, 10, 2);
        calibration.RecordDrag(150, 50, 10, 41);
        calibration.RecordLocalLocate(double.PositiveInfinity);
        calibration.RecordLocalLocate(-1);
        calibration.RecordLocalLocate(1000);
        calibration.RecordSecondary(5000);
        calibration.Publish(config, config.ResetVersion);
        Assert.Equal(0, changes);
    }

    [Fact]
    public void MultipleSamplesUseOrderedBoundedEmaAndNotifyOnce()
    {
        var config = new GeminiTeleportConfig();
        int changes = 0;
        config.PropertyChanged += (_, _) => changes++;
        var calibration = new TeleportCostCalibration();
        calibration.BeginAttempt(GeminiDelayProfile.Default);
        calibration.RecordLocalLocate(180);
        calibration.RecordLocalLocate(35);
        calibration.Publish(config, config.ResetVersion);
        // 180 ms 先按当前值的两倍限幅，55 → 57.75 → 56.6125。
        Assert.Equal(56.6125, config.CostLocalLocateMs, 8);
        Assert.Equal(1, changes);
    }

    [Fact]
    public void ConcurrentAttemptsMergeWithLatestWeights()
    {
        var config = new GeminiTeleportConfig();
        Parallel.For(0, 16, _ =>
        {
            var calibration = new TeleportCostCalibration();
            calibration.BeginAttempt(GeminiDelayProfile.Default);
            calibration.RecordLocalLocate(35);
            calibration.Publish(config, config.ResetVersion);
        });
        Assert.Equal(35 + 20 * Math.Pow(0.95, 16), config.CostLocalLocateMs, 8);
    }
}
