using BetterGenshinImpact.GameTask.AutoPick;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class MojangThresholdTests
{
    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-.1)]
    [InlineData(0)]
    [InlineData(1.01)]
    public void InvalidThresholdCannotAcceptEvenAnExactMatch(double value)
    {
        var minimum = MojangMatch.EffectiveThreshold(value);
        Assert.True(minimum > 1);
    }

    [Theory]
    [InlineData(double.Epsilon)]
    [InlineData(.85)]
    [InlineData(1)]
    public void PositiveThresholdKeepsEqualityButRejectsZero(double value)
    {
        var minimum = MojangMatch.EffectiveThreshold(value);
        Assert.Equal(value, minimum);
        Assert.True(minimum > 0);
    }
}
