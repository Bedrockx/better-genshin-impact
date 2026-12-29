using BetterGenshinImpact.GameTask.AutoPick;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class MojangFirstObservationTests
{
    private static readonly MojangMatchResult First = new("松果", "松果", .97, default, default, 0, 0, 0, 1, 1);
    private static readonly MojangMatchResult Second = First with { Name = "苹果", ItemName = "苹果" };
    private static readonly MojangPickBatch Single = MojangPickBatch.Plan(First, 487, 0, _ => null, _ => true);

    private static MojangPickLearning Start(int after)
    {
        var learner = new MojangPickLearning();
        learner.Begin(new AutoPickConfig { MojangLearningLevel = 5, InteractionDelay = after }, "长等待", null, 0);
        return learner;
    }

    [Theory]
    [InlineData(96, 120, true)]
    [InlineData(96, 121, false)]
    [InlineData(123, 123, true)]
    [InlineData(160, 157, false)]
    [InlineData(160, 158, true)]
    [InlineData(160, 184, true)]
    [InlineData(160, 185, false)]
    [InlineData(400, 424, true)]
    [InlineData(400, 425, false)]
    [InlineData(401, 401, false)]
    public void OnlyAnOnTimeFirstSwitchAddsEvidence(int after, int elapsed, bool evidence)
    {
        var learner = Start(after);
        learner.Completed(Single, 0, 0);
        learner.Observe(elapsed, 523, Second, true, true);
        Assert.Equal(evidence ? 1 : 0, learner.Timing.SingleProgress.EvidenceCount);
        Assert.Equal(after, learner.Timing.InteractionMs);
        Assert.Equal(0, learner.Timing.Repeats);
    }

    [Theory]
    [InlineData(120, false, 1)]
    [InlineData(121, false, 0)]
    [InlineData(120, true, 0)]
    public void SeeingSameRowAgainDoesNotWidenLaterGaps(int gap, bool resend, int expected)
    {
        var learner = Start(160);
        learner.Completed(Single, 0, 0);
        learner.Observe(160, 487, First, true, true);
        if (resend) learner.Completed(Single, 165, 0);
        learner.Observe(160 + gap, 523, Second, true, true);
        Assert.Equal(expected, learner.Timing.Switches);
        Assert.Equal(0, learner.Timing.SingleProgress.EvidenceCount);
    }

    [Theory]
    [InlineData(158, 166, 158)]
    [InlineData(160, 166, 160)]
    [InlineData(158, 168, 160)]
    [InlineData(158, 185, 160)]
    public void LongSingleStillNeedsTwoIndependentGenuinelyEarlierTrials(int actual, int elapsed, int expected)
    {
        var learner = Start(160);
        long now = 0;
        for (var round = 0; round < 2; round++)
        {
            for (var i = 0; i < 16; i++)
            {
                learner.Completed(Single, now, 0);
                learner.Observe(now + 168, 523, Second, true, true);
                learner.EndPrompt(now + 200);
                now += 240;
            }
            var trial = learner.SelectDelays(Single, true);
            Assert.Equal(158, trial.After);
            learner.Completed(Single, now, 0, trial, actual);
            learner.Observe(now + elapsed, 523, Second, true, true);
            learner.EndPrompt(now + 200);
            Assert.Equal(round == 0 ? 160 : expected, learner.Timing.InteractionMs);
            now += 240;
        }
    }
}
