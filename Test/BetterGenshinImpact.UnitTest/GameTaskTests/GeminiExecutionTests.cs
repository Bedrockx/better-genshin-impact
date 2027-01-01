using BetterGI.Plugin.GeminiTeleport;
using BetterGenshinImpact.GameTask.AutoGeniusInvokation.Exception;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.GameTask.Common.Job;
using BetterGenshinImpact.GameTask.Model.Area;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class GeminiExecutionTests
{
    private static double Zoom(int sliderY) => 1 + 5d * (sliderY - 468) / 144;
    private static CostModelParams Costs => new GeminiTeleportSettings(new TpConfig()).Costs(GeminiDelayProfile.Default, 1)
        with { WheelZoomPerNotch = .085 };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingSliderCannotBecomeClickOrLearning(bool visible)
    {
        var c = new TeleportCostCalibration();
        var config = new GeminiTeleportConfig();
        c.BeginAttempt(GeminiDelayProfile.Default);
        int reads = 0, waits = 0, clicks = 0, presses = 0;
        const double factor = TeleportClickSafeZone.CalibratedMapScaleFactor;
        bool CanClick(double zoom) => TeleportClickSafeZone.TryComputeGeometricClick(
            15204.18, 1634.135, 14227.67, 1419.7568, factor, zoom, "Teyvat", 1920, 1080, 1, "纳塔", out _, out _);
        Assert.False(CanClick(Zoom(546)));
        Assert.True(CanClick(4.4));
        double step = .085;
        async Task Execute()
        {
            double zoom = await MapZoomExecutor.ExecuteZoomAsync(Zoom(546), 4.4, .05, 4.45, Costs, false, c,
                (_, count) =>
                {
                    Assert.Equal(8, count);
                    return Task.FromResult(MapZoomExecutor.ReadRequiredZoom(
                        () => ++reads == 3 && visible ? 4.4 : null, () => waits++));
                }, (_, _) => throw new InvalidOperationException("未确认当前位置时不能拖动滑块"));
            if (CanClick(zoom))
            {
                clicks++;
                presses++;
            }
        }

        if (visible) await Execute();
        else await Assert.ThrowsAsync<RetryException>(Execute);
        Assert.Equal(3, reads);
        Assert.Equal(2, waits);
        Assert.Equal(visible ? 1 : 0, clicks);
        Assert.Equal(clicks, presses);
        if (!visible)
        {
            c.AbortAttempt(config, 0);
            Assert.Equal(step, config.Geometry.WheelStep);
            Assert.Equal(new GeminiLearningState(), config.Learning);
        }
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(0)]
    [InlineData(6.01)]
    public async Task InvalidZoomCannotCreateWheelPenalty(double observed)
    {
        var c = new TeleportCostCalibration();
        var config = new GeminiTeleportConfig();
        c.BeginAttempt(GeminiDelayProfile.Default);
        await Assert.ThrowsAsync<RetryException>(() => MapZoomExecutor.ExecuteZoomAsync(4.5, 4.4, .05, 4.45,
            Costs, false, c, (_, _) => Task.FromResult(observed), (_, _) => throw new InvalidOperationException()));
        c.AbortAttempt(config, 0);
        Assert.Equal(new GeminiLearningState(), config.Learning);
    }

    [Theory]
    [InlineData(568, 568, true, 1)]
    [InlineData(568, 568, false, 0)]
    [InlineData(568, 569, false, 0)]
    [InlineData(568, 566, true, 0)]
    [InlineData(568, 567, true, 0)]
    public async Task WheelRequiresUsefulMotionAndRespectsClickLimit(int before, int after, bool final, int fallback)
    {
        var c = new TeleportCostCalibration();
        var config = new GeminiTeleportConfig { Learning = new() { ShortWheelRecoveryMs = 100 } };
        int wheels = 0, sliders = 0;
        c.BeginAttempt(GeminiDelayProfile.Default);
        double zoom = await MapZoomExecutor.ExecuteZoomAsync(Zoom(before), 4.4, .05, final ? 4.45 : null,
            Costs with { ShortWheelRecoveryMs = 100, CostZoomSliderBaseMs = 320 }, false, c, (_, count) =>
            {
                wheels++;
                Assert.Equal(1, count);
                return Task.FromResult(Zoom(after));
            }, (from, purpose) =>
            {
                Assert.Equal(ZoomPurpose.Recovery, purpose);
                sliders++;
                Assert.Equal(Zoom(after), from);
                return Task.FromResult(Zoom(566));
            });
        Assert.Equal(1, wheels);
        Assert.Equal(fallback, sliders);
        Assert.Equal(Zoom(fallback == 1 ? 566 : after), zoom);
        c.Publish(config, 0);
        if (fallback == 1) Assert.True(config.Learning.ShortWheelRecoveryMs > 95);
        else Assert.Equal(after < before ? 95 : 100, config.Learning.ShortWheelRecoveryMs);
    }

    [Fact]
    public async Task CorrectionUsesPricedNotchesAndRejectsOverLimitStep()
    {
        var c = new TeleportCostCalibration();
        var steps = new List<int>();
        double step = .085;
        c.BeginAttempt(GeminiDelayProfile.Default);
        double zoom = await MapZoomExecutor.ExecuteZoomAsync(Zoom(577), 4.4, .05, 4.45,
            Costs with { ShortWheelRecoveryMs = 169, CostZoomSliderBaseMs = 320 }, true, c, (_, count) =>
            {
                steps.Add(count);
                return Task.FromResult(Zoom(steps.Count == 1 ? 569 : 566));
            }, (_, _) => throw new InvalidOperationException());
        Assert.Equal(new[] { 5, 1 }, steps);
        var config = new GeminiTeleportConfig();
        c.Publish(config, 0);
        Assert.Equal(Zoom(566), zoom);
        Assert.Equal(step, config.Geometry.WheelStep);
    }

    [Theory]
    [InlineData(540, 3.925, 550, .375)]
    [InlineData(540, 3.925, 552, .382)]
    [InlineData(566, 3.969052, 554, .382)]
    public async Task AmbiguousFiveNotchArrivalCannotMoveNextChoiceAcrossRiskGroups(
        int before, double target, int after, double nextDelta)
    {
        var tp = new TpConfig();
        var c = new TeleportCostCalibration();
        c.BeginAttempt(GeminiDelayProfile.Default);
        double zoom = await MapZoomExecutor.ExecuteZoomAsync(Zoom(before), target, .05, target + .05,
            Costs, false, c, (_, count) =>
            {
                Assert.Equal(5, count);
                return Task.FromResult(Zoom(after));
            }, (_, _) => throw new InvalidOperationException(), 5d / 144);
        Assert.Equal(Zoom(after), zoom);
        Assert.Equal("5=0.00", c.WheelSummary());
        c.Publish(tp.Gemini, 0);
        Assert.Equal(.085, tp.Gemini.Geometry.WheelStep);
        var next = new GeminiTeleportSettings(tp).Costs(GeminiDelayProfile.Default, 1)
            with { LongWheelRecoveryMs = 100 };
        var choice = TeleportPathPlanner.ChooseZoom(nextDelta, next, false);
        Assert.True(choice.Wheel);
        Assert.Equal(4, choice.Notches);
    }

    [Theory]
    [InlineData(540, 545, true)]
    [InlineData(540, 535, true)]
    [InlineData(540, 544, true)]
    [InlineData(540, 543, false)]
    [InlineData(470, 475, false)]
    [InlineData(609, 604, false)]
    public async Task OnlyIdentifiableFirstMotionAwayFromEdgesCalibratesWheelStep(int from, int to, bool trusted)
    {
        var config = new GeminiTeleportConfig();
        var c = new TeleportCostCalibration();
        double target = Zoom(from) + Math.Sign(to - from) * .17;
        for (int station = 0; station < 2; station++)
        {
            c.BeginAttempt(GeminiDelayProfile.Default);
            double result = await MapZoomExecutor.ExecuteZoomAsync(Zoom(from), target, .05, null, Costs, true, c,
                (_, n) => { Assert.Equal(2, n); return Task.FromResult(Zoom(to)); },
                (_, _) => throw new InvalidOperationException(), 5d / 144);
            Assert.Equal(Zoom(to), result);
            c.Publish(config, 0);
            if (station == 0) Assert.Equal(.085, config.Geometry.WheelStep);
        }
        double observed = Math.Abs(Zoom(to) - Zoom(from)) / 2;
        Assert.Equal(trusted ? .085 + .25 * (observed - .085) : .085, config.Geometry.WheelStep, 8);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(-1)]
    public async Task ThreeNotchRoundingCannotDisableFutureSamples(int direction)
    {
        var tp = new TpConfig();
        double expected = .085;
        int first = 0;
        foreach (int pixels in new[] { 8, 8, 7, 8, 8, 7, 7, 7 })
        {
            var c = new TeleportCostCalibration();
            var s = new GeminiTeleportSettings(tp);
            var d = s.CreateDelayProfile();
            c.BeginAttempt(d, s);
            double actual = Zoom(540 + direction * pixels);
            double result = await MapZoomExecutor.ExecuteZoomAsync(3.5, 3.5 + direction * .255, .05, null,
                s.Costs(d, 1), false, c, (_, n) =>
                {
                    Assert.Equal(3, n);
                    return Task.FromResult(actual);
                }, (_, _) => throw new InvalidOperationException(), 5d / 144);
            Assert.Equal(actual, result);
            c.Publish(tp.Gemini, s.ResetVersion);
            if (first == 0)
                first = pixels;
            else
            {
                expected += .25 * ((first + pixels) * 5d / 144 / 6 - expected);
                first = 0;
            }
            Assert.Equal(expected, tp.Gemini.Geometry.WheelStep, 10);
        }
    }

    [Theory]
    [InlineData(7, 8, 5)]
    [InlineData(8, 7, 5)]
    [InlineData(8, 8, 4)]
    public void WheelNeedsTwoIndependentStationsBeforeChangingGroup(int a, int b, int nextCount)
    {
        var tp = new TpConfig();
        var c = new TeleportCostCalibration();
        void Publish(int pixels)
        {
            var s = new GeminiTeleportSettings(tp);
            c.BeginAttempt(s.CreateDelayProfile(), s);
            c.RecordWheelStep(3, pixels * 5d / 144, 5d / 144);
            c.RecordWheelStep(3, pixels * 5d / 144, 5d / 144);
            c.Publish(tp.Gemini, s.ResetVersion);
        }
        int NextCount()
        {
            var s = new GeminiTeleportSettings(tp);
            return TeleportPathPlanner.ChooseZoom(.387, s.Costs(s.CreateDelayProfile(), 1), false).Notches;
        }
        Publish(a);
        Assert.Equal(5, NextCount());
        Publish(-b);
        Assert.Equal(5, NextCount());
        Publish(b);
        Assert.Equal(nextCount, NextCount());
        double expected = .085 + .25 * ((a + b) * 5d / 144 / 6 - .085);
        Assert.Equal(expected, tp.Gemini.Geometry.WheelStep, 10);
        tp.Gemini.ResetLearning();
        Publish(-a);
        Assert.Equal(.085, tp.Gemini.Geometry.WheelStep);
    }

    [Fact]
    public void InvalidatedWheelObservationsCannotCompleteAPair()
    {
        var tp = new TpConfig();
        var c = new TeleportCostCalibration();
        void Stage(int count, int pixels, double pixel, bool retry = false, bool interrupted = false)
        {
            var s = new GeminiTeleportSettings(tp);
            c.BeginAttempt(s.CreateDelayProfile(), s, retry);
            c.RecordWheelStep(count, pixels * pixel, pixel);
            if (interrupted) c.Interrupt();
            c.Publish(tp.Gemini, s.ResetVersion);
            Assert.Equal(.085, tp.Gemini.Geometry.WheelStep);
        }
        Stage(3, 8, 5d / 144);
        Stage(3, 8, 5d / 144, retry: true);
        Stage(3, 8, 5d / 144, interrupted: true);
        Stage(2, 5, 5d / 144);
        Stage(3, 11, 5d / 216);
        Stage(3, 7, 5d / 144);
    }

    [Theory]
    [InlineData(1)]
    [InlineData(.8)]
    [InlineData(.6666666666666666)]
    [InlineData(.5)]
    public void WheelLearningRejectsAmbiguousCountsAndUsesBothRoundingDirections(double scale)
    {
        double pixel = 5 * scale / 144;
        Assert.False(GeminiGeometry.CanLearnWheelStep(2, .17, double.NaN));
        Assert.False(GeminiGeometry.CanLearnWheelStep(3, .25, 0));
        Assert.False(GeminiGeometry.CanLearnWheelStep(3, double.NaN, pixel));
        Assert.False(GeminiGeometry.CanLearnWheelStep(3, double.PositiveInfinity, pixel));
        for (int n = 2; n <= MapZoomExecutor.MaxWheelNotchesSingleShot; n++)
        {
            double exact = n * .085 / pixel;
            bool floor = GeminiGeometry.CanLearnWheelStep(n, Math.Floor(exact) * pixel, pixel);
            bool ceiling = GeminiGeometry.CanLearnWheelStep(n, Math.Ceiling(exact) * pixel, pixel);
            Assert.Equal(floor, ceiling);
            if (n == 2) Assert.True(floor);
            if (n >= 5) Assert.False(floor);
            // 只检查标定范围内的少一格假设，读数可能向上或向下取整。
            for (int i = 68; i <= 102; i++)
            {
                double lost = (n - 1) * (i / 1000d) / pixel;
                Assert.False(GeminiGeometry.CanLearnWheelStep(n, Math.Floor(lost) * pixel, pixel));
                Assert.False(GeminiGeometry.CanLearnWheelStep(n, Math.Ceiling(lost) * pixel, pixel));
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoveryOrLateReadDoesNotRewardWheelOrPublishOrdinarySamples(bool lateRead)
    {
        var cfg = new GeminiTeleportConfig { Learning = new() { ShortWheelRecoveryMs = 35 } };
        var c = new TeleportCostCalibration();
        c.BeginAttempt(GeminiDelayProfile.Default);
        double result = await MapZoomExecutor.ExecuteZoomAsync(3.5, 3.67, .05, null, Costs, false, c,
            (_, n) =>
            {
                Assert.Equal(2, n);
                if (lateRead) c.NoteZoomReadRetry();
                return Task.FromResult(Zoom(545));
            }, (_, _) => throw new InvalidOperationException(), 5d / 144,
            lateRead ? ZoomPurpose.Planned : ZoomPurpose.Recovery);
        Assert.Equal(Zoom(545), result);
        Assert.Null(c.SampleSummary());
        Assert.Null(c.WheelSummary());
        c.Publish(cfg, 0);
        Assert.Equal(35, cfg.Learning.ShortWheelRecoveryMs);
        Assert.Equal(.085, cfg.Geometry.WheelStep);
        c.BeginAttempt(GeminiDelayProfile.Default);
        Assert.Equal(0, c.ZoomReadRetries);
    }

    [Fact]
    public async Task RecoveryZoomCannotContaminateOtherPlannedSamplesInSameStation()
    {
        var cfg = new GeminiTeleportConfig();
        var c = new TeleportCostCalibration();
        c.BeginAttempt(GeminiDelayProfile.Default);
        c.RecordLocalLocate(65);
        // 初始定位自救、拖动锚点拉远、终检复原，均在同一次外层传送内完成。
        foreach (var (from, target) in new[] { (Zoom(516), 4.4), (3.6, 4.4), (5.5, 4.4) })
        {
            await MapZoomExecutor.ExecuteZoomAsync(from, target, .05, 4.45,
                Costs with { EnableWheelZoom = false }, true, c,
                (_, _) => throw new InvalidOperationException(), (start, purpose) =>
                {
                    Assert.Equal(ZoomPurpose.Recovery, purpose);
                    MapZoomExecutor.RecordSettledSlider(c, purpose, start, target, target, Zoom(566), 300, true);
                    return Task.FromResult(Zoom(566));
                }, 5d / 144, ZoomPurpose.Recovery);
        }
        Assert.Equal("Locate=65.00", c.SampleSummary());
        MapZoomExecutor.RecordSettledSlider(c, ZoomPurpose.Planned, 3, 4.3, 4.25, 4.35, 300, true);
        c.Publish(cfg, 0);
        Assert.Equal(55.5, cfg.CostLocalLocateMs);
        Assert.Equal(281, cfg.CostZoomSliderBaseMs);
        Assert.Equal(.06, cfg.Geometry.SliderBias, 8);
    }

    [Fact]
    public async Task RecoveringSliderCannotAgeWheelHistoryButActualWheelFailureStillCounts()
    {
        var cfg = new GeminiTeleportConfig { Learning = new() { LongWheelRecoveryMs = 100 } };
        var c = new TeleportCostCalibration();
        c.BeginAttempt(GeminiDelayProfile.Default);
        Task<double> Recover(double _, ZoomPurpose purpose)
        {
            Assert.Equal(ZoomPurpose.Recovery, purpose);
            return Task.FromResult(3.925);
        }
        var costs = Costs with { LongWheelRecoveryMs = 100 };
        Assert.Equal(5, TeleportPathPlanner.ChooseZoom(.425, costs, false).Notches);
        await MapZoomExecutor.ExecuteZoomAsync(3.5, 3.925, .05, null, costs, false, c,
            (_, _) => throw new InvalidOperationException(), Recover, 5d / 144, ZoomPurpose.Recovery);
        Assert.Null(c.WheelSummary());
        await MapZoomExecutor.ExecuteZoomAsync(3.5, 3.925, .05, null, Costs, false, c,
            (_, _) => Task.FromResult(3.5), Recover, 5d / 144, ZoomPurpose.Recovery);
        Assert.Null(c.SampleSummary());
        Assert.StartsWith("5=", c.WheelSummary());
        c.Publish(cfg, 0);
        Assert.Equal(0, cfg.Learning.LongWheelSkipped);
        Assert.True(cfg.Learning.LongWheelRecoveryMs > 95);
    }

    [Fact]
    public async Task SuccessfulTwoNotchCorrectionOnlyChargesInitialLongWheelOnce()
    {
        var config = new GeminiTeleportConfig();
        var c = new TeleportCostCalibration();
        c.BeginAttempt(GeminiDelayProfile.Default);
        var sent = new List<int>();
        double zoom = await MapZoomExecutor.ExecuteZoomAsync(3.5, 3.925, .05, 3.975, Costs, false, c,
            (_, count) =>
            {
                sent.Add(count);
                return Task.FromResult(Zoom(sent.Count == 1 ? 547 : 552));
            }, (_, _) => throw new InvalidOperationException(), 5d / 144);
        Assert.Equal(new[] { 5, 2 }, sent);
        Assert.Equal(Zoom(552), zoom);
        Assert.Null(c.SampleSummary());
        Assert.StartsWith("5=", c.WheelSummary());
        Assert.DoesNotContain(",", c.WheelSummary());
        c.Publish(config, 0);
        Assert.Equal(.085, config.Geometry.WheelStep);
        Assert.Equal(80, config.CostZoomWheelBaseMs);
        Assert.Equal(0, config.Learning.ShortWheelRecoveryMs);
        Assert.True(config.Learning.LongWheelRecoveryMs > 0);
        var state = config.Learning;
        c.AbortAttempt(config, 0);
        Assert.Equal(state, config.Learning);
    }

    [Theory]
    [InlineData(568, .085, 1, 566)]
    [InlineData(569, .085, 1, 567)]
    [InlineData(569, .055, 2, 566)]
    [InlineData(570, .085, 2, 565)]
    [InlineData(576, .175, 2, 566)]
    public async Task SliderOvershootUsesActualZoomAndLearnsOnlyPreWheelError(int y, double step, int count, int finalY)
    {
        var tp = new TpConfig();
        tp.Gemini.Geometry = new() { WheelStep = step, SliderBias = .04 };
        var settings = new GeminiTeleportSettings(tp);
        var c = new TeleportCostCalibration();
        c.BeginAttempt(GeminiDelayProfile.Default, settings);
        var miss = new MapZoomExecutor.SliderOvershoot(2, 4.4, 4.36, Zoom(y), 4.45, Zoom(y));
        int calls = 0;
        Task<double> Scroll(double from, int notches)
        {
            calls++;
            Assert.Equal(miss.Observed, from);
            Assert.True(from > miss.Target);
            Assert.Equal(count, notches);
            return Task.FromResult(Zoom(finalY));
        }

        double result = await MapZoomExecutor.ExecuteZoomAsync(miss.From, miss.Target, .05, miss.Limit,
            settings.Costs(GeminiDelayProfile.Default, 1), false, c, Scroll, (from, purpose) =>
            {
                Assert.Equal(ZoomPurpose.Planned, purpose);
                return MapZoomExecutor.CorrectSliderOvershootAsync(miss, .15, settings, Scroll, c, default);
            });
        Assert.Equal(1, calls);
        Assert.Equal(Zoom(finalY), result);
        Assert.Null(c.SampleSummary());
        Assert.Null(c.WheelSummary());
        Assert.Equal(.04, tp.Gemini.Geometry.SliderBias);
        c.Publish(tp.Gemini, settings.ResetVersion);
        double expected = .4 * .04 + .6 * Math.Min(.18, Zoom(y) - 4.36);
        Assert.Equal(expected, new GeminiTeleportSettings(tp).Geometry.SliderBias, 8);
        Assert.Equal(step, tp.Gemini.Geometry.WheelStep);
        Assert.Equal(new GeminiLearningState(), tp.Gemini.Learning);
    }

    [Theory]
    [InlineData(2, 4.48, 4.45, false, 1.1)]
    [InlineData(2, 4.51, 4.45, true, .1)]
    [InlineData(2, 4.751, 4.45, true, 1.1)]
    [InlineData(2, 4.45, 4.45, true, 1.1)]
    [InlineData(2, 4.48, 4.39, true, 1.1)]
    [InlineData(4.55, 4.48, 4.45, true, 1.1)]
    [InlineData(4.41, 4.6, 4.45, true, 1.1)]
    [InlineData(2, double.NaN, 4.45, true, 1.1)]
    public async Task SliderWithoutCorrectableOvershootCannotScroll(double from, double observed,
        double limit, bool enabled, double maxDelta)
    {
        var tp = new TpConfig { Gemini = new() { EnableWheelZoom = enabled, WheelZoomMaxDelta = maxDelta } };
        var miss = new MapZoomExecutor.SliderOvershoot(from, 4.4, 4.4, observed, limit, observed);
        await Assert.ThrowsAsync<RetryException>(() => MapZoomExecutor.CorrectSliderOvershootAsync(
            miss, .15, new(tp), (_, _) => throw new InvalidOperationException("不应补滚"), null, default));
    }

    [Theory]
    [InlineData(4.451)]
    [InlineData(4.24)]
    [InlineData(double.NaN)]
    [InlineData(0)]
    public async Task SliderCorrectionRechecksLimitAndToleranceOnce(double after)
    {
        var tp = new TpConfig();
        var c = new TeleportCostCalibration();
        c.BeginAttempt(GeminiDelayProfile.Default);
        int calls = 0;
        await Assert.ThrowsAsync<RetryException>(() => MapZoomExecutor.CorrectSliderOvershootAsync(
            new(5.6, 4.4, 4.4, 4.47, 4.45, 4.47), .15, new(tp), (_, _) =>
            {
                calls++;
                return Task.FromResult(after);
            }, c, default));
        Assert.Equal(1, calls);
        c.Publish(tp.Gemini, 0);
        Assert.Equal(GeminiGeometry.Default, tp.Gemini.Geometry);
    }

    [Theory]
    [InlineData("失读")]
    [InlineData("读数不一致")]
    [InlineData("补读")]
    [InlineData("恢复")]
    [InlineData("整次重试")]
    [InlineData("中断")]
    [InlineData("重置")]
    [InlineData("关闭")]
    [InlineData("后续失败")]
    public async Task UntrustedOrAbortedSliderCorrectionDoesNotPublishBias(string reason)
    {
        var tp = new TpConfig();
        if (reason == "关闭") tp.Gemini.LearningLevel = GeminiLearning.OffLevel;
        var settings = new GeminiTeleportSettings(tp);
        var c = new TeleportCostCalibration();
        c.BeginAttempt(GeminiDelayProfile.Default, settings, retry: reason == "整次重试");
        double? stable = reason switch { "失读" => null, "读数不一致" => 4.51, _ => 4.48 };
        double result = await MapZoomExecutor.CorrectSliderOvershootAsync(
            new(5.7, 4.4, 4.4, 4.48, 4.45, stable), .15, settings, (_, _) =>
            {
                if (reason == "补读") c.NoteZoomReadRetry();
                return Task.FromResult(4.39);
            }, reason == "恢复" ? null : c, default);
        Assert.Equal(4.39, result);
        if (reason == "中断") c.Interrupt();
        if (reason == "重置") tp.Gemini.ResetLearning();
        if (reason == "后续失败") c.AbortAttempt(tp.Gemini, settings.ResetVersion);
        else c.Publish(tp.Gemini, settings.ResetVersion);
        Assert.Equal(0, tp.Gemini.Geometry.SliderBias);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CancellingSliderCorrectionCannotAuthorizeClickOrLearning(bool before)
    {
        using var cts = new CancellationTokenSource();
        if (before) cts.Cancel();
        var tp = new TpConfig();
        var c = new TeleportCostCalibration();
        c.BeginAttempt(GeminiDelayProfile.Default);
        int calls = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => MapZoomExecutor.CorrectSliderOvershootAsync(
            new(2, 4.4, 4.4, 4.48, 4.45, 4.48), .15, new(tp), (_, _) =>
            {
                calls++;
                cts.Cancel();
                return Task.FromResult(4.4);
            }, c, cts.Token));
        Assert.Equal(before ? 0 : 1, calls);
        c.Publish(tp.Gemini, 0);
        Assert.Equal(0, tp.Gemini.Geometry.SliderBias);
    }

    [Theory]
    [InlineData(3, 4.3, 4.25, 4.35, true, .06)]
    [InlineData(3, 4.3, 4.25, 3, false, 0)]
    [InlineData(3, 4.3, 4.25, 2.95, false, 0)]
    [InlineData(3, 5.8, 5.8, 5.9, true, 0)]
    [InlineData(3, 1.2, 1.1, 1.2, true, 0)]
    public void PlannedSettledSliderSeparatesPriceFromUsableBias(double from, double target, double aimed,
        double actual, bool priced, double bias)
    {
        var config = new GeminiTeleportConfig();
        var c = new TeleportCostCalibration();
        c.BeginAttempt(GeminiDelayProfile.Default);
        MapZoomExecutor.RecordSettledSlider(c, ZoomPurpose.Planned, from, target, aimed, actual, 300, returnCursor: true);
        c.Publish(config, 0);
        Assert.Equal(priced ? 281 : 280, config.CostZoomSliderBaseMs);
        Assert.Equal(bias, config.Geometry.SliderBias, 8);
    }

    [Theory]
    [InlineData(false, 200)]
    [InlineData(true, 206)]
    public async Task SliderReturnChangesBothPriceAndExecution(bool returnCursor, double price)
    {
        var cp = Costs with { LongWheelRecoveryMs = 60 };
        var choice = TeleportPathPlanner.ChooseZoom(.51, cp, returnCursor);
        Assert.Equal(returnCursor, choice.Wheel);
        Assert.Equal(price, choice.Cost);
        Assert.Equal(price, TeleportPathPlanner.EstimateZoomCostMs(3, 3.51, cp, returnCursor));
        int wheels = 0, sliders = 0;
        var c = new TeleportCostCalibration();
        c.BeginAttempt(cp.DelayProfile);
        await MapZoomExecutor.ExecuteZoomAsync(3, 3.51, .05, null, cp, returnCursor, c,
            (_, n) => { wheels += n; return Task.FromResult(3.51); },
            (_, purpose) => { Assert.Equal(ZoomPurpose.Planned, purpose); sliders++; return Task.FromResult(3.51); });
        Assert.Equal(returnCursor ? 6 : 0, wheels);
        Assert.Equal(returnCursor ? 0 : 1, sliders);
        if (!returnCursor)
        {
            var config = new GeminiTeleportConfig();
            c.RecordSlider(price, false, .51);
            c.Publish(config, 0);
            Assert.Equal(280, config.CostZoomSliderBaseMs);
        }
    }

    [Fact]
    public async Task RepeatedNineNotchRecoveryCanMakeTheShortSliderPreferable()
    {
        // 同一组成本下，首次有 21 ms 优势。一次约 109 ms 的补滚足以抵消扣掉保守余量后的收益。
        var tp = new TpConfig();
        tp.Gemini.Geometry = tp.Gemini.Geometry with { WheelStep = .089 };
        var profile = GeminiDelayProfile.Default;
        var c = new TeleportCostCalibration();
        var initial = new GeminiTeleportSettings(tp).Costs(profile, 1);
        var first = TeleportPathPlanner.ChooseZoom(.8, initial, returnCursor: false);
        Assert.True(first.Wheel);
        Assert.Equal(9, first.Notches);
        Assert.Equal(179, first.Cost, 8);

        c.BeginAttempt(profile);
        c.BeginWheelRecovery(9, 108.64);
        c.Publish(tp.Gemini, 0);
        var snapshot = new GeminiTeleportSettings(tp);
        var next = snapshot.Costs(profile, 1);
        Assert.InRange(next.LongWheelRecoveryMs, 19.63, 19.65);
        Assert.True(TeleportPathPlanner.ChooseZoom(.8, next, returnCursor: true).Wheel);
        Assert.Equal(200, TeleportPathPlanner.EstimateZoomCostMs(4.4, 3.6, next, false), 8);
        Assert.True(TeleportPathPlanner.ChooseZoom(.3, next, false).Wheel);
        c.BeginAttempt(profile, snapshot);
        Assert.Equal(3.6, await MapZoomExecutor.ExecuteZoomAsync(4.4, 3.6, .05, 3.65, next, false, c,
            (_, _) => throw new InvalidOperationException(), (_, _) => Task.FromResult(3.6)), 8);
        c.Publish(tp.Gemini, 0);
        Assert.Equal(1, tp.Gemini.Learning.LongWheelSkipped);
        Assert.Equal(0, tp.Gemini.Learning.ShortWheelSkipped);
    }

    [Fact]
    public void PausedConfirmationNeedsFreshButtonAndUsesActualPressTime()
    {
        var attempt = new TeleportConfirmExecutor.ConfirmAttempt();
        long now = 100;
        int version = 0, presses = 0;
        void Send() { presses++; now += 35; }
        Assert.False(attempt.TryPress(280, 0, () => { now += 500; return ++version; }, Send, () => now));
        Assert.Equal(0, presses);
        Assert.True(attempt.TryPress(280, version, () => version, Send, () => now));
        now += 279;
        Assert.False(attempt.TryPress(280, version, () => version, Send, () => now));
        now++;
        Assert.True(attempt.TryPress(280, version, () => version, Send, () => now));
        Assert.Equal(2, presses);
    }

    [Fact]
    public void RecoveryCaptureFailureCannotReuseOverLimitRect()
    {
        int frames = 0, actions = 0;
        var at55 = new Rect(40, 60, 200, 100);
        Assert.Throws<RetryException>(() => GeminiTpTask.RestoreAndVerifyClickRect(at55, 4.4, .05, 4.45, () =>
        {
            using var frame = GeminiRuntime.CaptureWithRetry(() => { frames++; return null; }, () => { }, CancellationToken.None);
            return 5.5;
        }, _ => actions++, _ => { actions++; return (4.4, at55); }));
        Assert.Equal(4, frames);
        Assert.Equal(0, actions);
    }

    [Fact]
    public void RecoveryFailureOrCancellationCannotReachVerification()
    {
        var temp = new Rect(40, 60, 200, 100);
        Rect Verify(double before, Action<double> restore) =>
            GeminiTpTask.RestoreAndVerifyClickRect(temp, 4.4, .05, 4.45, () => before, restore,
                _ => throw new InvalidOperationException("不得授权临时框"));
        Assert.Throws<RetryException>(() => Verify(double.NaN, _ => throw new InvalidOperationException()));
        Assert.Throws<RetryException>(() => Verify(5.5, _ => throw new RetryException()));
        Assert.Throws<OperationCanceledException>(() => Verify(5.5, _ => throw new OperationCanceledException()));
        Assert.Throws<NormalEndException>(() => Verify(5.5, _ => throw new NormalEndException("窗口已解绑")));
    }

    [Theory]
    [InlineData(5.5, 4.45, true, true)]
    [InlineData(5.5, 4.46, true, false)]
    [InlineData(5.5, 5.5, true, false)]
    [InlineData(5.5, double.NaN, true, false)]
    [InlineData(5.5, 4.4, false, false)]
    [InlineData(4.4, 4.4, true, true)]
    public void RecoveryNeedsFreshPositionAndFinalMeasurement(double before, double final, bool located, bool allowed)
    {
        int restores = 0;
        var at55 = new Rect(40, 60, 200, 100);
        var fresh = new Rect(55, 75, 170, 70);
        Rect Read() => GeminiTpTask.RestoreAndVerifyClickRect(at55, 4.4, .05, 4.45,
            () => before, _ => restores++, prior =>
            {
                Assert.Equal(new Point2f(140, 110), prior);
                return (final, located ? fresh : default);
            });
        if (allowed) Assert.Equal(fresh, Read());
        else Assert.Throws<RetryException>(() => Read());
        Assert.Equal(before > 4.45 ? 1 : 0, restores);
    }

    [Fact]
    public void CaptureRetriesEmptyFramesAndHonorsCancellation()
    {
        using var cts = new CancellationTokenSource();
        int reads = 0;
        Assert.Throws<OperationCanceledException>(() => GeminiRuntime.CaptureWithRetry(() =>
        {
            if (++reads == 2) cts.Cancel();
            return null;
        }, () => { }, cts.Token));
        Assert.Equal(2, reads);
        reads = 0;
        using var image = GeminiRuntime.CaptureWithRetry(() => ++reads == 4 ? new Mat(1, 1, MatType.CV_8UC1) : new Mat(),
            () => { }, CancellationToken.None);
        Assert.Equal(4, reads);
        Assert.False(image.Empty());
    }

    [Fact]
    public async Task TwoZoomRouteWithoutDragUsesClickLimitOnlyOnFinalZoom()
    {
        // 使用已学到的较慢滑块，让两次小滚轮仍有明确优势。
        var costs = Costs with { LongWheelRecoveryMs = 100, CostZoomSliderBaseMs = 320 };
        var plan = new PlanInput("Teyvat", "Teyvat", new Point2f(0, 0), Zoom(580), 5, 1, "纳塔",
            4.4, 4.7, TeleportClickSafeZone.CalibratedMapScaleFactor, .05, true,
            new Dictionary<string, double[]>(), costs);
        var chosen = TeleportPathPlanner.PlanBestRoute(plan).Chosen;
        Assert.Equal(0, chosen.DragSegments);
        Assert.Equal(2, chosen.ZoomCount);
        Assert.Equal(4.7, chosen.FirstTravelZoom);
        double? firstLimit = GeminiTpTask.FirstZoomLimit(chosen, 4.4, .05);
        Assert.Null(firstLimit);
        var single = chosen with { FirstTravelZoom = 4.4, ZoomCount = 1 };
        Assert.Equal(4.45, GeminiTpTask.FirstZoomLimit(single, 4.4, .05)!.Value, 8);

        var c = new TeleportCostCalibration();
        c.BeginAttempt(GeminiDelayProfile.Default);
        var notches = new List<int>();
        Task<double> ZoomOnce(double from, double target, double? limit) =>
            MapZoomExecutor.ExecuteZoomAsync(from, target, .05, limit, costs, false, c,
                (_, n) => { notches.Add(n); return Task.FromResult(Zoom(notches.Count == 1 ? 575 : 566)); },
                (_, _) => throw new InvalidOperationException());
        double intermediate = await ZoomOnce(plan.CurrentZoom, chosen.FirstTravelZoom!.Value, firstLimit);
        Assert.True(GeminiTpTask.NeedsPostZoom(true, intermediate, 4.4, .05));
        Assert.Equal(Zoom(575), intermediate);
        Assert.Equal(Zoom(566), await ZoomOnce(intermediate, 4.4, 4.45));
        Assert.Equal(new[] { 2, 4 }, notches);
    }

    [Fact]
    public void FreshCaptureAfterPauseCannotValidateOldCoordinates()
    {
        GeminiRuntime.VerifyInputVersion(0, 0, 0);
        Assert.Throws<RetryException>(() => GeminiRuntime.VerifyInputVersion(1, 0, null));
        Assert.Throws<RetryException>(() => GeminiRuntime.VerifyInputVersion(1, 0, 0));
        Assert.Throws<RetryException>(() => GeminiRuntime.VerifyInputVersion(1, 1, 0));
        GeminiRuntime.VerifyInputVersion(1, 1, 1);
        GeminiRuntime.VerifyInputVersion(1, 1, null);
    }

    private sealed class CanceledRecovery(CancellationToken token) : JobUiContext
    {
        internal override DateTimeOffset ServerTime => new(2026, 12, 27, 4, 0, 0, TimeSpan.Zero);
        internal int Attempts { get; private set; }
        internal override ImageRegion CaptureToRectArea()
        {
            Attempts++;
            token.ThrowIfCancellationRequested();
            throw new InvalidOperationException();
        }
    }

    [Fact]
    public async Task RecoveryUsesLocalCaptureAndPropagatesCancellation()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var ui = new CanceledRecovery(cts.Token);
        await Assert.ThrowsAsync<OperationCanceledException>(() => new ReturnMainUiTask().Start(cts.Token, ui));
        Assert.Equal(1, ui.Attempts);
        await Assert.ThrowsAsync<OperationCanceledException>(() => new BlessingOfTheWelkinMoonTask().Start(cts.Token, ui));
        Assert.Equal(2, ui.Attempts);
    }

    private static BottomRightAreaResult ReturnArea(string map = "Teyvat", string match = "Exact")
        => new(BottomRightAreaKind.MatchedKnownArea, MapName: map, MatchMode: match);

    [Theory]
    [InlineData(.2)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public async Task ReturnChecksUseExistingDirectClickWindow(double recognition)
    {
        var delays = GeminiDelayProfile.Create(1, recognition);
        int elapsed = AreaSwitchExecutor.FirstReturnCheckMs(delays);
        Assert.True(elapsed >= delays.CrossMapDragOrZoomReadyAfterClickMs);
        int polls = 0;
        var fix = await AreaSwitchExecutor.ConfirmReturnZoomAsync(3.6, () =>
        {
            polls++;
            return (polls == 1 ? 2.46 : 2.49, ReturnArea());
        }, ms =>
        {
            elapsed += ms;
            return Task.CompletedTask;
        }, default);
        Assert.Equal(2, polls);
        Assert.Equal(delays.CrossMapDirectClickOrLocateReadyAfterClickMs, elapsed);
        Assert.False(fix.NeedsPositionCheck);
        Assert.Equal(2.49, fix.Zoom);
    }

    [Theory]
    [InlineData("Exact", true, false)]
    [InlineData("Normalized", true, false)]
    [InlineData("Exact", false, true)]
    [InlineData("Fuzzy", true, true)]
    [InlineData("Unknown", true, true)]
    [InlineData("Skip", false, true)]
    public async Task ReturnRequiresBothMapAndChangedSliderForFixedCenter(string mode, bool changed, bool verify)
    {
        var area = mode is "Unknown" or "Skip" ? BottomRightAreaResult.Unknown : ReturnArea(match: mode);
        var fix = await AreaSwitchExecutor.ConfirmReturnZoomAsync(changed ? 3.6 : 2.46,
            () => (2.46, area), _ => Task.CompletedTask, default);
        Assert.Equal(verify, fix.NeedsPositionCheck);
        Assert.Equal(verify ? 3 : 2, fix.Frames);
        Assert.Equal(2.46, fix.Zoom);
    }

    [Theory]
    [InlineData(4.65, 2.46)]
    [InlineData(3.60, 2.46)]
    [InlineData(3.57, 3.01)]
    public async Task AreaLabelMayChangeBeforeTheSlider(double oldScale, double actual)
    {
        var readings = new Queue<double>([oldScale, oldScale, actual, actual]);
        var fix = await AreaSwitchExecutor.ConfirmReturnZoomAsync(oldScale,
            () => (readings.Dequeue(), ReturnArea()), _ => Task.CompletedTask, default);
        Assert.Empty(readings);
        Assert.Equal(4, fix.Frames);
        Assert.Equal(actual, fix.Zoom);
        Assert.False(fix.NeedsPositionCheck);
    }

    [Fact]
    public async Task ReturnMustLeavePreviousBandForBothReadings()
    {
        var readings = new Queue<double>([3.57, 3.54, 3.51]);
        var fix = await AreaSwitchExecutor.ConfirmReturnZoomAsync(3.60,
            () => (readings.Dequeue(), ReturnArea()), _ => Task.CompletedTask, default);
        Assert.Empty(readings);
        Assert.False(fix.NeedsPositionCheck);
        Assert.Equal(3.51, fix.Zoom);
    }

    [Fact]
    public async Task OldMapOrChangingZoomCannotAuthorizeReturnAction()
    {
        var frames = new Queue<(double?, BottomRightAreaResult?)>([
            (3.60, ReturnArea("MoonCanon")), (3.57, ReturnArea("MoonCanon")),
            (3.57, ReturnArea()), (2.46, ReturnArea()), (2.46, ReturnArea())]);
        var fix = await AreaSwitchExecutor.ConfirmReturnZoomAsync(3.6, frames.Dequeue, _ => Task.CompletedTask, default);
        Assert.Empty(frames);
        Assert.Equal(5, fix.Frames);
        Assert.Equal(2.46, fix.Zoom);
        Assert.False(fix.NeedsPositionCheck);
    }

    [Fact]
    public async Task MissingReturnFrameBreaksConsecutiveProof()
    {
        var frames = new Queue<(double?, BottomRightAreaResult?)>([
            (2.46, ReturnArea()), (null, null), (2.46, BottomRightAreaResult.Unknown), (2.46, ReturnArea())]);
        var fix = await AreaSwitchExecutor.ConfirmReturnZoomAsync(3.6, frames.Dequeue, _ => Task.CompletedTask, default);
        Assert.Empty(frames);
        Assert.True(fix.NeedsPositionCheck);
    }

    [Theory]
    [InlineData("MoonCanon", "Exact", 3.6)]
    [InlineData("TheChasm", "Normalized", 2.46)]
    [InlineData(null, "KnownRealm", 2.46)]
    [InlineData("Teyvat", "Exact", double.NaN)]
    [InlineData("Teyvat", "Exact", 6.01)]
    public async Task UnconfirmedMapOrSliderStopsBeforeZoom(string? map, string mode, double observed)
    {
        int polls = 0, waits = 0;
        var area = map is null ? new BottomRightAreaResult(BottomRightAreaKind.OtherNonStandardArea, MatchMode: mode)
            : ReturnArea(map, mode);
        await Assert.ThrowsAsync<RetryException>(() => AreaSwitchExecutor.ConfirmReturnZoomAsync(3.6, () =>
        {
            polls++;
            return (observed, area);
        }, _ =>
        {
            waits++;
            return Task.CompletedTask;
        }, default));
        Assert.Equal(5, polls);
        Assert.Equal(4, waits);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OldMapAndUnknownCannotSendInputUsingStaleSlider(bool unknownFirst)
    {
        int reads = 0, inputs = 0;
        async Task Execute()
        {
            var fix = await AreaSwitchExecutor.ConfirmReturnZoomAsync(3.6, () =>
            {
                bool unknown = (++reads == 1) == unknownFirst;
                return (3.60, unknown ? BottomRightAreaResult.Unknown : ReturnArea("MoonCanon"));
            }, _ => Task.CompletedTask, default);
            if (fix.NeedsPositionCheck)
                GeminiTpTask.RequireReturnAnchor(null, null, new Point2f(2876, -374), fix.Zoom, 3.60, 1920, 1);
            inputs++;
        }
        await Assert.ThrowsAsync<RetryException>(Execute);
        Assert.Equal(0, inputs);
        Assert.Equal(unknownFirst ? 5 : 3, reads);
    }

    [Theory]
    [InlineData("须弥", false)]
    [InlineData("璃月", true)]
    public async Task ConfirmedTargetKeepsNonDefaultScaleAndChecksCountry(string actual, bool verify)
    {
        var area = ReturnArea() with { Country = actual };
        var fix = await AreaSwitchExecutor.ConfirmReturnZoomAsync(3.6, () => (3.01, area),
            _ => Task.CompletedTask, default, "须弥");
        Assert.Equal(3.01, fix.Zoom);
        Assert.Equal(verify, fix.NeedsPositionCheck);
    }

    [Fact]
    public async Task ReturnCannotUseASequenceWithNoStableScale()
    {
        int reads = 0;
        await Assert.ThrowsAsync<RetryException>(() => AreaSwitchExecutor.ConfirmReturnZoomAsync(3.6,
            () => (3.5 - .1 * reads++, ReturnArea()), _ => Task.CompletedTask, default));
        Assert.Equal(5, reads);
    }

    [Fact]
    public async Task CancelReturnWhileWaitingDoesNotReadMoreFrames()
    {
        using var cts = new CancellationTokenSource();
        int reads = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => AreaSwitchExecutor.ConfirmReturnZoomAsync(3.6, () =>
        {
            reads++;
            return (2.46, ReturnArea());
        }, _ =>
        {
            cts.Cancel();
            return Task.CompletedTask;
        }, cts.Token));
        Assert.Equal(1, reads);
    }

    [Theory]
    [InlineData(1, true, 0)]
    [InlineData(2, true, 1)]
    [InlineData(0, true, 1)]
    [InlineData(1, false, 1)]
    [InlineData(2, false, 1)]
    public async Task EdgeRecoveryCannotKeepTheOldMapAfterReopen(int lostAt, bool cross, int expectedAdjustments)
    {
        string map = "须弥";
        int checks = 0, reads = 0, adjustments = 0, clicks = 0;
        async Task Execute()
        {
            await GeminiTpTask.AdjustEdgeZoomAsync(2.46, .05, cross,
                _ =>
                {
                    bool reopened = ++checks == lostAt;
                    if (cross && reopened) map = "月之高地";
                    return Task.FromResult(reopened);
                },
                () => lostAt != 2,
                () => { reads++; return 3.60; },
                (from, target) =>
                {
                    Assert.Equal("须弥", map);
                    Assert.Equal(5.5, target);
                    Assert.Equal(!cross && lostAt == 1 ? 3.60 : 2.46, from);
                    adjustments++;
                    return Task.FromResult(5.5);
                });
            Assert.Equal("须弥", map);
            clicks++;
        }
        bool stale = cross && lostAt > 0;
        if (stale) await Assert.ThrowsAsync<RetryException>(Execute);
        else await Execute();
        Assert.Equal(stale ? 0 : 1, clicks);
        Assert.Equal(expectedAdjustments, adjustments);
        Assert.Equal(!cross && lostAt > 0 ? 1 : 0, reads);
    }

    [Fact]
    public async Task ATransientMissWithNoReopenOnlyRefreshesTheReadout()
    {
        double zoom = await GeminiTpTask.AdjustEdgeZoomAsync(2.46, .05, true, _ => Task.FromResult(false),
            () => false, () => 5.49, (_, _) => Task.FromResult(5.5));
        Assert.Equal(5.49, zoom);
        Assert.Equal(5.49, await GeminiTpTask.AdjustEdgeZoomAsync(zoom, .05, true, _ => Task.FromResult(false),
            () => throw new InvalidOperationException(), () => throw new InvalidOperationException(),
            (_, _) => throw new InvalidOperationException()));
    }

    [Theory]
    [InlineData(4.64583, 1920, 1, false)]
    [InlineData(3.60, 1920, 1, false)]
    [InlineData(3.57, 1920, 1, false)]
    [InlineData(2.45833, 1920, 1, true)]
    [InlineData(2.45833, 1280, 0.6666666667, true)]
    [InlineData(2.45833, 1920, 0, false)]
    [InlineData(2.45833, 1920, double.NaN, false)]
    [InlineData(2.45833, 0, 1, false)]
    public void WeakReturnCannotUseOldZoomAgainstNewViewport(double z, int width, double ratio, bool valid)
    {
        var center = new Point2f(2876.45f, -374.13f);
        var frame = new Rect(1867, -942, 2018, 1135);
        Point2f Verify() => GeminiTpTask.RequireReturnAnchor(center, frame, center, z, z, width, ratio);
        if (valid) Assert.Equal(new Point2f(2876, -374.5f), Verify());
        else Assert.Throws<RetryException>(() => Verify());
    }

    [Theory]
    [InlineData("Teyvat", "L2_BigMapLocal_NavPrior", false, true, false)]
    [InlineData("SeaOfBygoneEras", "L2_Landmarks", false, true, false)]
    [InlineData("SeaOfBygoneEras", "L2_BigMapLocal_NavPrior", true, true, false)]
    [InlineData("SeaOfBygoneEras", "L2_BigMapLocal_NavPrior", false, false, false)]
    [InlineData("SeaOfBygoneEras", "L2_BigMapLocal_NavPrior", false, true, true)]
    [InlineData("Enkanomiya", "L2_BigMapLocal_NavPrior", false, true, true)]
    public void OnlyTheKnownIndependentLocalOpeningUsesProjectionCheck(string map, string source,
        bool open, bool matched, bool expected)
    {
        Assert.Equal(expected, GeminiTpTask.CheckLocalProjectionFor(map, source, open, matched));
    }

    [Theory]
    [InlineData(3797, 1135, 1471, 829, 2.45833, false)]
    [InlineData(3859, 1171, 1346, 757, 2.45833, true)]
    [InlineData(3826, 1154, 1412, 791, 2.45833, true)]
    [InlineData(3836, 1161, 1392, 778, 2.45833, true)]
    [InlineData(3829, 1154, 1405, 791, 2.49306, true)]
    public void IndependentViewportDisagreementIsMeasuredAtTheTarget(int left, int top,
        int width, int height, double zoom, bool disputed)
    {
        // 前两行为同站直点成功及失手记录，其余按历史点击位置和上站落点构造近似框。
        var rect = new Rect(left, top, width, height);
        var p = GeminiTpTask.CompareViewport(rect, 4849.252, 1417.813, zoom, "SeaOfBygoneEras");
        Assert.Equal(disputed, p.Disputed);
        if (width == 1346) Assert.InRange(p.Gap, 61.4, 61.7);
        else Assert.InRange(p.Gap, disputed ? 38d : 19d, disputed ? 48d : 21d);
        var center = GeminiTpTask.CompareViewport(rect, left + width / 2d, top + height / 2d, zoom, "SeaOfBygoneEras");
        Assert.False(center.Disputed);
        Assert.Equal(0, center.Gap, 6);
    }

    [Theory]
    [InlineData(3797, 1135, 1471, 829, false)]
    [InlineData(3859, 1171, 1346, 757, true)]
    [InlineData(3837, 1159, 1391, 782, true)]
    public void KnownProjectionDisputeQuotesTheCorrectionBeforeTheFirstClick(int left, int top,
        int width, int height, bool disputed)
    {
        const string map = "SeaOfBygoneEras";
        const double x = 4849.252, y = 1417.813, z = 2.45833;
        // 前两组复现约 19.8 与 61.6 px 的实测分歧。第三组为构造的约 46 px 分歧，不能当作原始帧。
        var view = new Rect(left, top, width, height);
        var center = new Point2f(left + width / 2f, top + height / 2f);
        var origin = GeminiTpTask.GetDisputedOrigin(true, view, x, y, z, map);
        Assert.Equal(disputed, origin.HasValue);
        Assert.Null(GeminiTpTask.GetDisputedOrigin(false, view, x, y, z, map));
        Assert.Null(GeminiTpTask.GetDisputedOrigin(true, null, x, y, z, map));
        Assert.Null(GeminiTpTask.GetDisputedOrigin(true, view, x + 3000, y, z, map));

        var costs = Costs with { CostDragFixedMs = 299.048, CostDragMsPer100Px = 8.2072, CostLocalLocateMs = 46 };
        var input = new PlanInput(map, map, center, z, x, y, null, 2.47, 6,
            TeleportClickSafeZone.CalibratedMapScaleFactor, .05, true, new Dictionary<string, double[]>(), costs,
            InitialOcclusions: DynamicBigMapOcclusions.Empty,
            ClickLocate: new ClickLocateEstimate(!disputed, !disputed, null) { RecenterFrom = origin });
        var route = TeleportPathPlanner.PlanBestRoute(input);
        if (!disputed)
        {
            Assert.Equal(RouteStrategyKind.DirectClick, route.Chosen.Strategy);
            Assert.Equal(0, route.Chosen.EstimatedMs);
            Assert.Equal(0, route.Chosen.DragSegments);
            return;
        }

        Assert.Equal(center, origin!.Value);
        Assert.Equal(RouteStrategyKind.RecenterAndClick, route.Chosen.Strategy);
        Assert.Equal(1, route.Chosen.DragSegments);
        Assert.Equal(0, route.Chosen.ZoomCount);
        Assert.Null(route.Chosen.FirstTravelZoom);
        // 约 509 px 的拖动。报价按连续步数计算，末段带定位，不能再加一次 46 ms。
        Assert.InRange(route.Chosen.EstimatedMs, 371, 373);
        Assert.DoesNotContain(route.Candidates, plan => plan.DragSegments == 0 && plan.ZoomCount == 0);
        var restored = GeminiTpTask.CompareViewport(new Rect(4077, 985, 1540, 866), x, y, z, map);
        Assert.False(restored.Disputed);
        Assert.True(GeminiTpTask.IsClickZoomValid(z, 2.52));

        // 原档无法显示目标时仍需遵守点击上限，不能强制在原档回中并点击。
        var closer = TeleportPathPlanner.PlanBestRoute(input with { ClickMaxZoom = 2.1 });
        Assert.NotEqual(RouteStrategyKind.RecenterAndClick, closer.Chosen.Strategy);
        Assert.True(closer.Chosen.ZoomCount > 0);
        Assert.Equal(2.1, closer.Chosen.FinalZoom);
    }

    [Fact]
    public void RecenterDoesNotTrainFromADisputedOrigin()
    {
        var metrics = new TeleportCostCalibration();
        var config = new GeminiTeleportConfig();
        metrics.BeginAttempt(GeminiDelayProfile.Default);
        const double z = 2.45833;
        const string map = "SeaOfBygoneEras";
        var initial = GeminiTpTask.CompareViewport(new Rect(3826, 1154, 1412, 791), 4849.252, 1417.813, z, map);
        var measured = new DragLocateResult(true, new Point2f(4849, 1418), false, MeasuredZoom: z);
        var step = new DragGeometrySample(map, z, !initial.Disputed, measured, false, 509, 426, 3, .96, 428);
        Assert.False(step.TryRecord(metrics, 1, z));
        metrics.Publish(config, 0);
        Assert.Empty(config.Geometry.Slopes);
        Assert.True((step with { StartVerified = true }).TryRecord(metrics, 1, z));
    }

    [Theory]
    [InlineData(31.99, false)]
    [InlineData(32, true)]
    [InlineData(double.NaN, true)]
    public void ProjectionCheckRejectsLargeAndInvalidDisagreement(double gap, bool expected)
    {
        var value = new GeminiTpTask.ViewportProjection(0, gap, 0, 0);
        Assert.Equal(expected, value.Disputed);
    }

    [Fact]
    public void EnkanomiyaKeepsTheVerifiedPointForModerateDisagreement()
    {
        var other = GeminiTpTask.CompareViewport(new Rect(-136, -1332, 3091, 1739), 1578.595, -113.7151, 6, "Enkanomiya");
        Assert.False(other.Disputed);
        Assert.InRange(other.Gap, 14, 15);
    }

    [Theory]
    [InlineData(1535, false)]
    [InlineData(1536, true)]
    [InlineData(2400, true)]
    [InlineData(2401, false)]
    public void WeakReturnComparesActualWidthWithBothInclusiveLimits(int width, bool accepted)
    {
        const double zoom = TeleportClickSafeZone.CalibratedMapScaleFactor;
        var view = new Rect(0, 0, width, (int)Math.Round(width * 9d / 16));
        var center = new Point2f(view.Width / 2f, view.Height / 2f);
        Point2f Check() => GeminiTpTask.RequireReturnAnchor(center, view, center, zoom, zoom, 1920, 1);
        if (accepted) Assert.Equal(center, Check());
        else Assert.Throws<RetryException>(() => Check());
    }

    [Fact]
    public void WeakReturnRequiresConsistentMeasuredViewport()
    {
        var center = new Point2f(300, 100);
        var prior = new Point2f(310, 120);
        var rect = new Rect(-700, -462, 2000, 1124);
        Point2f Verify(Point2f? position, Rect? frame, double z = 2.46)
            => GeminiTpTask.RequireReturnAnchor(position, frame, prior, 2.46, z, 1920, 1);
        Assert.Equal(center, Verify(center, rect));
        Assert.Throws<RetryException>(() => Verify(null, rect));
        Assert.Throws<RetryException>(() => Verify(prior, null));
        Assert.Throws<RetryException>(() => Verify(center, default(Rect)));
        Assert.Throws<RetryException>(() => Verify(center, rect, 3.60));
        Assert.Throws<RetryException>(() => Verify(center, rect, double.NaN));
        Assert.Throws<RetryException>(() => Verify(new Point2f(800, 120), rect));
        Assert.Throws<RetryException>(() => Verify(center, new Rect(1100, 0, 2000, 1124)));
    }

    [Theory]
    [InlineData(566, true, true)]
    [InlineData(567, true, true)]
    [InlineData(568, true, false)]
    [InlineData(568, false, true)]
    public async Task LocatedFrameOwnsClickLimit(int locatedY, bool zoomEnabled, bool reuse)
    {
        double zoom = Zoom(566);
        double? limit = zoomEnabled ? 4.45 : null;
        Assert.True(GeminiTpTask.IsClickZoomValid(zoom, limit));
        Assert.True(GeminiTpTask.TryApplyFrameZoom(ref zoom, Zoom(locatedY)));
        Assert.Equal(Zoom(locatedY), zoom);
        Assert.Equal(reuse, GeminiTpTask.IsClickZoomValid(zoom, limit));
        Assert.Equal(!reuse, GeminiTpTask.NeedsPostZoom(zoomEnabled, zoom, 4.4, .05));

        int corrections = 0;
        Rect? viewport = new Rect(0, 0, 2000, 1200);
        DynamicBigMapOcclusions? occlusions = DynamicBigMapOcclusions.Empty;
        if (!GeminiTpTask.KeepClickFrame(zoom, limit, ref viewport, ref occlusions))
        {
            Task<double> Restore(double from)
            {
                Assert.Null(viewport);
                Assert.Null(occlusions);
                Assert.Equal(Zoom(568), from);
                corrections++;
                return Task.FromResult(Zoom(566));
            }
            zoom = await MapZoomExecutor.ExecuteZoomAsync(zoom, 4.4, .05, limit,
                Costs, false, new TeleportCostCalibration(), (from, _) => Restore(from), (from, _) => Restore(from));
        }
        Assert.True(GeminiTpTask.IsClickZoomValid(zoom, limit));
        Assert.Equal(reuse ? 0 : 1, corrections);
        Assert.Equal(reuse, viewport.HasValue);
        Assert.Equal(reuse, occlusions is not null);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(.99)]
    [InlineData(6.01)]
    public void InvalidFrameCannotAuthorizeOldZoom(double? observed)
    {
        double zoom = Zoom(566);
        Assert.False(GeminiTpTask.TryApplyFrameZoom(ref zoom, observed));
        Assert.Equal(Zoom(566), zoom);
        Assert.False(GeminiTpTask.IsClickZoomValid(observed ?? double.NaN, null));
        Rect? viewport = new Rect(0, 0, 2000, 1200);
        DynamicBigMapOcclusions? occlusions = DynamicBigMapOcclusions.Empty;
        Assert.Throws<RetryException>(() => GeminiTpTask.KeepClickFrame(observed ?? double.NaN, null, ref viewport, ref occlusions));
        Assert.Null(viewport);
        Assert.Null(occlusions);
    }

    [Theory]
    [InlineData(553, 553, false)]
    [InlineData(546, 553, false)]
    [InlineData(553, 546, false)]
    [InlineData(547, 547, false)]
    [InlineData(0, 546, false)]
    [InlineData(546, 546, true)]
    public void OnlySameZoomSegmentsTrainEvenAfterLaterRead(int endY, int finalY, bool accepted)
    {
        var config = new GeminiTeleportConfig();
        var c = new TeleportCostCalibration();
        c.BeginAttempt(GeminiDelayProfile.Default);
        var end = new DragLocateResult(true, new Point2f(437.655f, 0), false,
            MeasuredZoom: endY == 0 ? null : Zoom(endY));
        var segment = new DragGeometrySample("Teyvat", Zoom(546), true, end, false, 363, 276, 6, .9, 270);
        Assert.Equal(accepted, segment.TryRecord(c, 1, Zoom(finalY)));
        c.RecordDrag(250, 80, 220, 10);
        c.Publish(config, 0);
        Assert.Equal(accepted, config.Geometry.Slopes.Count > 0);
        Assert.Equal(accepted ? 1 : 0, config.Learning.DragCount);
        Assert.Equal(accepted ? 6 : 0, config.Learning.DragErrorPx);
        Assert.True(config.CostDragFixedMs > GeminiTeleportConfig.DefaultCostDragFixedMs);
    }

    [Theory]
    [InlineData(553, 0, false, false, false)]
    [InlineData(546, 0, false, false, true)]
    [InlineData(0, 0, false, false, true)]
    [InlineData(553, 546, false, false, false)]
    [InlineData(546, 553, false, false, false)]
    [InlineData(546, 546, true, false, false)]
    [InlineData(553, 553, false, true, false)]
    public void SecondSettlePreservesZoomConflict(int firstY, int lastY, bool changedWithinFirst,
        bool located, bool expectBlind)
    {
        double zoom = Zoom(546);
        var first = new DragLocateResult(firstY != 0, default, false,
            MeasuredZoom: firstY == 0 ? null : Zoom(firstY), ZoomChanged: changedWithinFirst);
        var last = new DragLocateResult(located, default, false, MeasuredZoom: lastY == 0 ? null : Zoom(lastY));
        bool allow = MapDragExecutor.CanUseBlindDrag(true, false, true, true, 568, 900);
        allow &= first.AllowsPredictionAt(zoom);
        allow &= last.AllowsPredictionAt(zoom);
        Assert.Equal(expectBlind, allow);
        var status = MapDragExecutor.ClassifyDragLocation(last, allow, true, false, 800, 720, .9, 1, 10);
        Assert.Equal(located ? MapDragExecutor.DragLocationStatus.Located :
            expectBlind ? MapDragExecutor.DragLocationStatus.DeadReckon : MapDragExecutor.DragLocationStatus.Missing, status);
    }

    [Fact]
    public void RevertedZoomCannotTrainGeometry()
    {
        var c = new TeleportCostCalibration();
        var config = new GeminiTeleportConfig();
        c.BeginAttempt(GeminiDelayProfile.Default);
        var end = new DragLocateResult(true, default, false, MeasuredZoom: Zoom(546), ZoomChanged: true);
        var segment = new DragGeometrySample("Teyvat", Zoom(546), true, end, false, 363, 276, 6, .9, 270);
        Assert.False(segment.TryRecord(c, 1, Zoom(546)));
        c.Publish(config, 0);
        Assert.Empty(config.Geometry.Slopes);
        Assert.Equal(0, config.Learning.DragCount);
    }

    [Fact]
    public void DroppingOneBadSegmentPreservesOtherGeometryAndTiming()
    {
        var config = new GeminiTeleportConfig();
        var c = new TeleportCostCalibration();
        c.BeginAttempt(GeminiDelayProfile.Default);
        var hit = new DragLocateResult(true, default, false, MeasuredZoom: 4.4);
        var good = new DragGeometrySample("Teyvat", 4.4, true, hit, false, 1063, 940, 7, .94, 940);
        Assert.True(good.TryRecord(c, 1, 4.4));
        var bad = good with { Travel = 363, Actual = 240, Error = 100 };
        Assert.False(bad.TryRecord(c, 1, 4.47));
        Assert.True((good with { Error = 9 }).TryRecord(c, 1, 4.4));
        c.RecordDrag(250, 80, 220, 10);
        c.Publish(config, 0);
        Assert.Equal(.94, config.Geometry.Slopes["Teyvat"], 8);
        Assert.Equal(1, config.Learning.DragCount);
        Assert.Equal(8, config.Learning.DragErrorPx);
        Assert.True(config.CostDragFixedMs > GeminiTeleportConfig.DefaultCostDragFixedMs);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void RecoverySwitchNeedsRealOriginForFirstSegment(bool local, bool full)
    {
        var prior = new Point2f(100, 0);
        var measured = new Point2f(0, 0);
        Rect? viewport = local ? new Rect(-1000, -500, 2000, 1000)
            : full ? new Rect(-900, -450, 1800, 900) : null;
        var location = GeminiTpTask.ResolveSwitchLocation(local || full ? measured : null, viewport, prior, 4.4);
        Assert.True(location.HasValue);
        var start = location.Value;
        Assert.Equal(local || full, start.Measured);
        Assert.Equal(start.Measured ? measured : prior, start.Center);
        Assert.Equal(viewport, start.VerifiedRect);
        Assert.Null(GeminiTpTask.ResolveSwitchLocation(null, null, null, 4.4));
        Assert.False(GeminiTpTask.ResolveSwitchLocation(measured, default(Rect), prior, 4.4)!.Value.Measured);

        var config = new GeminiTeleportConfig();
        var c = new TeleportCostCalibration();
        c.BeginAttempt(GeminiDelayProfile.Default);
        var hit = new DragLocateResult(true, new Point2f(940, 0), false, MeasuredZoom: 4.4);
        var first = new DragGeometrySample("Teyvat", 4.4, start.Measured, hit, false,
            1063, 940 - start.Center.X, start.Center.X, .94, 940);
        Assert.Equal(local || full, first.TryRecord(c, 1, 4.4));
        var next = first with { StartVerified = true, Actual = 940, Error = 0 };
        Assert.True(next.TryRecord(c, 1, 4.4));
        c.Publish(config, 0);
        Assert.Equal(.94, config.Geometry.Slopes["Teyvat"], 8);
        Assert.Equal(0, config.Learning.DragErrorPx);
        Assert.Equal(1, config.Learning.DragCount);
    }

    [Fact]
    public void FirstRealFixAfterBlindDragCannotTrainSlopeOrPredictionError()
    {
        var config = new GeminiTeleportConfig();
        var c = new TeleportCostCalibration();
        var fix = new DragLocateResult(true, new Point2f(940, 0), false);
        void Segment(bool verified, DragLocateResult end, double actual, double error)
        {
            c.BeginAttempt(GeminiDelayProfile.Default);
            MapDragExecutor.RecordDragGeometry(c, "Teyvat", 4.4, verified, end, false, 1, 1063, actual, error);
            c.RecordDrag(200, 80, 120, 10);
            c.Publish(config, 0);
        }
        Segment(true, fix with { UsedDeadReckon = true }, 940, 0);
        Segment(false, fix, 840, 100);
        Segment(true, fix with { Retried = true }, 840, 100);
        Segment(true, fix, 0, 100);
        Assert.Empty(config.Geometry.Slopes);
        Assert.Equal(0, config.Learning.DragCount);
        // 四段都能计时，每段固定开销为 200 - 80 + 120 毫秒。
        double expectedMs = 240 + (GeminiTeleportConfig.DefaultCostDragFixedMs - 240) * Math.Pow(.95, 4);
        Assert.Equal(expectedMs, config.CostDragFixedMs, 8);
        Segment(true, fix, 940, 0);
        Assert.Equal(.94, config.Geometry.Slopes["Teyvat"], 8);
        Assert.Equal(1, config.Learning.DragCount);
        Assert.Equal(0, config.Learning.DragErrorPx);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public void InitialMapVisibilityRemainsAuthoritativeWithoutNavPrior(bool preOpened, bool eligible)
    {
        var open = new GeminiTpTask.BigMapOpenDiagnostics(false);
        Assert.False(open.OpenedForTask);
        open.InspectInitialFrame(preOpened);
        Assert.False(open.OpenedForTask);
        open.InspectInitialFrame(!preOpened);
        open.RecordPress(System.Diagnostics.Stopwatch.GetTimestamp());
        Assert.Equal(eligible, open.OpenedForTask);
    }

    [Fact]
    public void UnknownOrAlreadyOpenMapDoesNotPolluteNormalLoading()
    {
        var area = new BottomRightAreaResult(BottomRightAreaKind.MatchedKnownArea, MapName: "Teyvat");
        Assert.False(GeminiTpTask.ClassifyCompletionMap(area, "Teyvat", false));
        Assert.True(GeminiTpTask.ClassifyCompletionMap(area, "MoonCanon", false));
        Assert.Null(GeminiTpTask.ClassifyCompletionMap(area, "Teyvat", true));
        Assert.Null(GeminiTpTask.ClassifyCompletionMap(BottomRightAreaResult.Unknown, "Teyvat", false));
        Assert.Null(GeminiTpTask.ClassifyCompletionMap(new(BottomRightAreaKind.OtherNonStandardArea), "Teyvat", false));
        var tp = new TpConfig();
        tp.Gemini.Learning = new() { CompletionCount = 8, CompletionMs = 2400 };
        var c = new TeleportCostCalibration();
        c.BeginAttempt(GeminiDelayProfile.Default, new GeminiTeleportSettings(tp));
        c.RecordCompletion(4200);
        Assert.Equal(200, c.PollCompletion(2400, 15));
        c.Publish(tp.Gemini, 0);
        Assert.Equal(8, tp.Gemini.Learning.CompletionCount);
        Assert.Equal(0, tp.Gemini.Learning.CrossCompletionCount);
    }
}
