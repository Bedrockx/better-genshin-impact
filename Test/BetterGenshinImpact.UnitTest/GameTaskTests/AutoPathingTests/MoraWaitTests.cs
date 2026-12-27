using System.Text.Json;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask;
using BetterGenshinImpact.GameTask.AutoFight;
using BetterGenshinImpact.GameTask.AutoPathing;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoPathingTests;

public class MoraWaitTests
{
    [Theory]
    [InlineData("fight", true, true)]
    [InlineData("fight", false, false)]
    [InlineData("pick_up_collect", true, false)]
    [InlineData("combat_script", true, false)]
    [InlineData(null, true, false)]
    public void OnlyFinalFightInTeleportSegmentQualifies(string? action, bool segmentEnd, bool expected)
    {
        var party = new PathingPartyConfig { AutoPickEnabled = false };
        party.AutoFightConfig.KazuhaPickupEnabled = false;
        party.AutoFightConfig.PickDropsAfterFightEnabled = false;
        party.AutoFightConfig.ExpBasedPickupEnabled = false;
        Assert.Equal(expected, MoraWaitMonitor.ShouldObserve(action, segmentEnd, party, new AutoFightConfig()));
    }

    [Fact]
    public void LegacySettingsDefaultOnAndGroupOverrideUsesCombatSource()
    {
        var global = JsonSerializer.Deserialize<AutoFightConfig>("{}")!;
        Assert.True(global.WaitForMoraEnabled);
        var party = new PathingPartyConfig { Enabled = true, AutoFightEnabled = true };
        party.AutoFightConfig.WaitForMoraEnabled = false;
        Assert.False(MoraWaitMonitor.ShouldObserve("fight", true, party, global));
        party.Enabled = false;
        Assert.True(MoraWaitMonitor.ShouldObserve("fight", true, party, global));
        party.Enabled = true;
        party.AutoFightEnabled = false;
        Assert.True(MoraWaitMonitor.ShouldObserve("fight", true, party, global));
        global.WaitForMoraEnabled = false;
        Assert.False(MoraWaitMonitor.ShouldObserve("fight", true, party, global));
        Assert.False(JsonSerializer.Deserialize<AutoFightConfig>(JsonSerializer.Serialize(global))!.WaitForMoraEnabled);
    }

    private static void Confirm(MoraWaitState state, string icons, long at)
    {
        state.Observe(icons, at);
        state.Observe(icons, at + 120);
    }

    [Theory]
    [InlineData("")]
    [InlineData("E")]
    [InlineData("ME")]
    [InlineData("EM")]
    public void InitialRowsAndTheirMovementDoNotTriggerWait(string initial)
    {
        var state = new MoraWaitState();
        state.Observe(initial, 0);
        Confirm(state, initial, 200);
        if (initial.Length > 0) Confirm(state, initial[1..], 400);
        Assert.Equal(0, state.RemainingMs(600, 600));
    }

    [Fact]
    public void RequiresTwoDifferentFramesAndRestartsConfirmationAfterGap()
    {
        var state = new MoraWaitState();
        state.Observe("", 0);
        state.Observe("E", 100);
        state.Observe("E", 200, duplicate: true);
        state.Observe("E", 450);
        Assert.Equal(0, state.RemainingMs(450, 450));
        state.Observe("E", 580);
        Assert.Equal(2000, state.RemainingMs(580, 580));
        state.Observe("EM", 680);
        state.Observe("EM", 800, duplicate: true);
        Assert.Equal(2000, state.RemainingMs(800, 800));
        state.Observe("EM", 920);
        Assert.Equal(0, state.RemainingMs(920, 800));
    }

    [Theory]
    [InlineData("EM", 0)]
    [InlineData("EEMM", 0)]
    [InlineData("MEM", 0)]
    [InlineData("ME", 2000)]
    [InlineData("EME", 2000)]
    [InlineData("M", 0)]
    public void LastExperienceNeedsMoraBelowIt(string icons, int expected)
    {
        var state = new MoraWaitState();
        state.Observe("", 0);
        Confirm(state, icons, 100);
        Assert.Equal(expected, state.RemainingMs(300, 300));
    }

    [Fact]
    public void HiddenTailAndOldMoraCannotReleaseOrRestartWindow()
    {
        var state = new MoraWaitState();
        state.Observe("M", 0);
        Confirm(state, "ME", 100);
        Confirm(state, "M", 500);
        Assert.Equal(2000, state.RemainingMs(750, 750));
        Confirm(state, "ME", 900);
        Confirm(state, "", 1200);
        Confirm(state, "ME", 1450);
        Assert.Equal(600, state.RemainingMs(4500, 4500));
        Confirm(state, "EM", 4700);
        Assert.Equal(0, state.RemainingMs(5000, 4500));
    }

    [Theory]
    [InlineData("E")]
    [InlineData("M")]
    [InlineData("EE")]
    public void RestoringOldMoraAfterPartialOcclusionDoesNotRelease(string visible)
    {
        var state = new MoraWaitState();
        state.Observe("EM", 0);
        Confirm(state, "EME", 100);
        Confirm(state, visible, 340);
        Confirm(state, "EM", 580);
        Assert.Equal(2000, state.RemainingMs(1700, 1700));
        Confirm(state, "EMEM", 1800);
        Assert.Equal(0, state.RemainingMs(2000, 1700));
    }

    [Fact]
    public void RestoringIdenticalRowsDoesNotRestartExperienceTime()
    {
        var state = new MoraWaitState();
        state.Observe("", 0);
        Confirm(state, "EE", 100);
        Confirm(state, "E", 340);
        Confirm(state, "EE", 580);
        Assert.Equal(100, state.RemainingMs(5000, 5000));
    }

    [Fact]
    public void ClearTopRemovalStillAllowsNewMora()
    {
        var state = new MoraWaitState();
        state.Observe("M", 0);
        Confirm(state, "ME", 100);
        Confirm(state, "E", 340);
        Confirm(state, "EM", 580);
        Assert.Equal(0, state.RemainingMs(700, 700));
    }

    [Fact]
    public void MoraCanArriveAfterExperienceScrollsOut()
    {
        var state = new MoraWaitState();
        state.Observe("", 0);
        Confirm(state, "ME", 100);
        state.Observe("", 400);
        state.Observe("", 690);
        Assert.Equal(2000, state.RemainingMs(700, 700));
        Confirm(state, "M", 1200);
        Assert.Equal(0, state.RemainingMs(1400, 700));
    }

    [Theory]
    [InlineData(500, 2000)]
    [InlineData(3100, 2000)]
    [InlineData(4600, 500)]
    [InlineData(5100, 0)]
    [InlineData(7000, 0)]
    public void TimeAlreadySpentCountsFromFirstExperienceFrame(long nodeReady, int expected)
    {
        var state = new MoraWaitState();
        state.Observe("", 0);
        Confirm(state, "E", 100);
        Confirm(state, "E", 360);
        Assert.Equal(expected, state.RemainingMs(nodeReady, nodeReady));
    }

    [Fact]
    public void NewKillResetsExperienceDeadlineButNotNodeBudget()
    {
        var state = new MoraWaitState();
        state.Observe("", 0);
        Confirm(state, "EM", 100);
        Confirm(state, "ME", 1000);
        Assert.Equal(1000, state.RemainingMs(5000, 5000));
        Confirm(state, "MEE", 5400);
        Assert.Equal(1400, state.RemainingMs(5600, 5000));
        Assert.Equal(0, state.RemainingMs(7000, 5000));
    }

    [Theory]
    [InlineData(1920, 1080, false)]
    [InlineData(1280, 720, true)]
    [InlineData(2560, 1080, true)]
    [InlineData(1920, 1200, false)]
    public void ReadsOnlyIconsAtMovingHeightsAndDetectsDuplicate(int width, int height, bool alpha)
    {
        using var reader = new MoraIconReader();
        using var frame = new Mat(height, width, MatType.CV_8UC3, Scalar.Black);
        using var band = new Mat(frame, MoraIconReader.IconColumn(width, height));
        using var small = new Mat(182, 22, MatType.CV_8UC3, Scalar.Black);
        using var exp = GameTaskManager.LoadAssetImage("AutoFight", "reward_exp_icon.png", 1920, 1080);
        using var mora = GameTaskManager.LoadAssetImage("AutoFight", "reward_mora_icon.png", 1920, 1080);
        using var first = new Mat(small, new Rect(4, 23, 14, 14));
        using var last = new Mat(small, new Rect(4, 95, 14, 14));
        mora.CopyTo(first);
        exp.CopyTo(last);
        Cv2.Resize(small, band, band.Size());
        using var input = alpha ? frame.CvtColor(ColorConversionCodes.BGR2BGRA) : frame.Clone();
        Assert.Equal(("ME", false), reader.Read(input));
        Cv2.Rectangle(input, new Rect(width / 8, height / 2, 150, 50), Scalar.White, -1);
        Assert.True(reader.Read(input).Duplicate);
    }
}
