using BetterGenshinImpact.GameTask.AutoPick;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class MojangConfirmationTests
{
    private static MojangMatchResult Row(string name, int color)
        => new(name, name, .99, default, default, 0, 0, 0, 1, color);

    [Fact]
    public void ConfirmationRequiresBothTheWinningNameAndColor()
    {
        var first = Row("流放者之杯", 3);
        Assert.True(MojangMatch.SameTarget(first, first.Name, 3, .85));
        Assert.False(MojangMatch.SameTarget(Row("流放者之花", 3), first.Name, 3, .85));
        Assert.False(MojangMatch.SameTarget(Row(first.Name, 2), first.Name, 3, .85));
        Assert.False(MojangMatch.SameTarget(null, first.Name, 3, .85));
    }

    [Theory]
    [InlineData(double.NaN, false)]
    [InlineData(double.NegativeInfinity, false)]
    [InlineData(double.PositiveInfinity, false)]
    [InlineData(0, false)]
    [InlineData(-.1, false)]
    [InlineData(1.01, false)]
    [InlineData(1, false)]
    [InlineData(.99, true)]
    [InlineData(.85, true)]
    public void SameConfirmedRowMustReachAValidThreshold(double threshold, bool expected)
    {
        var row = Row("猎弓", 0);
        Assert.Equal(expected, MojangMatch.SameTarget(row, row.Name, 0, threshold));
        Assert.False(MojangMatch.SameTarget(row with { Score = 0 }, row.Name, 0, threshold));
    }

    [Fact]
    public void ConfirmedListStopsAtTheFirstNewBoundaryBeforeSending()
    {
        var current = Row("冷鲜肉", 4);
        var blocked = Row("禽肉", 4);
        int reads = 0;
        var batch = MojangPickBatch.Plan(current, 523, 3, k =>
        {
            Assert.Equal(1, k);
            reads++;
            return blocked;
        }, name => name != blocked.Name);

        Assert.Equal(523, batch.Y);
        Assert.Equal(blocked, batch.Boundary);
        Assert.Equal(current, Assert.Single(batch.Rows));
        var sent = new List<string>();
        Assert.True(batch.Send(16, 96, r =>
        {
            sent.Add(r.Name);
            return (1, 2);
        }, ms => ms == 96, out _, out _));
        Assert.Equal(1, reads);
        Assert.Equal(new[] { current.Name }, sent);
    }
}
