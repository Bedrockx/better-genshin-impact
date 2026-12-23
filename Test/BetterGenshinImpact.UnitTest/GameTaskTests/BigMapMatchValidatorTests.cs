using BetterGenshinImpact.Core.Recognition.OpenCv.FeatureMatch;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class BigMapMatchValidatorTests
{
    private static readonly Point2f[] Query = [new(0, 0), new(80, 0), new(80, 60), new(0, 60)];
    private static readonly Point2f QueryCenter = new(40, 30);
    private static readonly Point2f[] Train = [new(10, 20), new(130, 20), new(130, 110), new(10, 110)];
    private static readonly Point2f TrainCenter = new(70, 65);

    [Fact]
    public void IgnoresOutliersAndChecksOriginalCenterInTrainPixels()
    {
        using var mask = new Mat(5, 1, MatType.CV_8UC1, Scalar.All(1));
        mask.Set<byte>(4, 0, 0);
        Point2f[] src = [.. Query, new(20, 25)];
        Point2f[] dst = [.. Train, new(1200, -3000)];

        Assert.True(BigMapMatchValidator.IsValid(src, dst, mask, QueryCenter, TrainCenter, 5));
        Assert.True(BigMapMatchValidator.IsValid(src, dst, mask, QueryCenter, new Point2f(73, 69), 5));
        Assert.False(BigMapMatchValidator.IsValid(src, dst, mask, QueryCenter, new Point2f(74, 69), 5));
        Assert.False(BigMapMatchValidator.IsValid(src, dst, mask, QueryCenter, new Point2f(float.NaN, 65), 5));
    }

    [Fact]
    public void RejectsInvalidScaleOrDistortionEvenWithCorrectCenter()
    {
        using var mask = new Mat(4, 1, MatType.CV_8UC1, Scalar.All(1));
        Point2f[] reversed = [Train[2], Train[3], Train[0], Train[1]];
        Point2f[] stretched = [new(10, 40), new(130, 40), new(130, 90), new(10, 90)];

        Assert.False(BigMapMatchValidator.IsValid(Query, reversed, mask, QueryCenter, TrainCenter, 200));
        Assert.False(BigMapMatchValidator.IsValid(Query, stretched, mask, QueryCenter, TrainCenter, 5));
    }

    [Fact]
    public void RejectsInsufficientDistinctOrCollinearInliersOnEitherSide()
    {
        using var mask = new Mat(4, 1, MatType.CV_8UC1, Scalar.All(1));
        Point2f[] duplicated = [Query[0], Query[1], Query[2], Query[2]];
        Point2f[] collinear = [new(0, 0), new(10, 10), new(20, 20), new(30, 30)];

        foreach (var points in new[] { duplicated, collinear })
        {
            Assert.False(BigMapMatchValidator.IsValid(points, Train, mask, QueryCenter, TrainCenter, 200));
            Assert.False(BigMapMatchValidator.IsValid(Query, points, mask, QueryCenter, TrainCenter, 200));
        }
        mask.Set<byte>(3, 0, 0);
        Assert.False(BigMapMatchValidator.IsValid(Query, Train, mask, QueryCenter, TrainCenter, 5));
    }
}
