using BetterGenshinImpact.GameTask.AutoFight;

namespace BetterGenshinImpact.UnitTest.GameTaskTests.AutoFightTests;

public class RedArrowPauseTests
{
    [Theory]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(false, false, false)]
    public void ResetOnlyOnceOutsidePause(bool lowered, bool paused, bool expected)
    {
        Assert.Equal(expected, AutoFightJsonTask.ConsumeRedArrowReset(ref lowered, paused));
        Assert.False(lowered);
        Assert.False(AutoFightJsonTask.ConsumeRedArrowReset(ref lowered, false));
    }
}
