using BetterGenshinImpact.GameTask.AutoPick;
using Microsoft.Extensions.Logging.Abstractions;
using OpenCvSharp;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class MojangMatchTests
{
    private readonly MojangMatch _matcher = new(NullLogger<MojangMatch>.Instance);

    [Theory]
    [InlineData(204, 204, 204, 0)]
    [InlineData(172, 255, 69, 1)]
    [InlineData(79, 244, 255, 2)]
    [InlineData(249, 152, 255, 3)]
    [InlineData(255, 255, 255, 4)]
    public void FirstColumnAloneCanDetermineColor(int red, int green, int blue, int expected)
    {
        using var image = new Mat(28, 140, MatType.CV_8UC3, Scalar.All(165));
        image.Set(9, 0, new Vec3b((byte)blue, (byte)green, (byte)red));
        Assert.Equal(expected, _matcher.GetColorIndex(image));
        image.Set(9, 0, new Vec3b(165, 165, 165));
        Assert.Equal(0, _matcher.GetColorIndex(image));
    }

    [Fact]
    public void QuantileIncludesAllTiesAndKeepsFractionalThreshold()
    {
        using var image = new Mat(1, 11, MatType.CV_8UC3, Scalar.All(204));
        // 11 个像素时，下标 7 正好在灰色桶内，应计入全部 9 个灰点。
        image.Set(0, 9, new Vec3b(255, 255, 255));
        image.Set(0, 10, new Vec3b(255, 255, 255));
        Assert.Equal(0, _matcher.GetColorIndex(image));
        // 剩 4 个亮点时，下标 2.1 在灰白之间，只应保留最亮的白点。
        using var four = new Mat(image, new Rect(6, 0, 4, 1));
        Assert.Equal(4, _matcher.GetColorIndex(four));
    }

    [Theory]
    [InlineData(140, 28)]
    [InlineData(140, 26)]
    [InlineData(73, 17)]
    [InlineData(213, 42)]
    public void NonContiguousAndBgraInputsKeepTwoGrayImagesIndependent(int width, int height)
    {
        using var parent = new Mat(height + 2, width + 57, MatType.CV_8UC3, Scalar.All(255));
        using var first = new Mat(parent, new Rect(17, 1, width, height));
        first.SetTo(Scalar.All(0));
        using var second = new Mat(height, width, MatType.CV_8UC3, Scalar.All(0));
        for (var y = 0; y < height; y++)
        {
            first.Set(y, y + 1, new Vec3b(69, 255, 172));
            second.Set(y, width - y - 1, new Vec3b(69, 255, 172));
        }

        using var alpha = first.CvtColor(ColorConversionCodes.BGR2BGRA);
        Assert.Equal(1, _matcher.GetColorIndex(first));
        Assert.Equal(1, _matcher.GetColorIndex(alpha));
        Assert.Equal(1, _matcher.GetSimilarity(first, alpha), 12);
        Assert.True(_matcher.GetSimilarity(first, second) < .5);
        Assert.Equal(1, _matcher.GetSimilarity(alpha, first), 12);
    }

    [Fact]
    public void JudgingColorDoesNotAllocatePerPixel()
    {
        using var image = new Mat(28, 140, MatType.CV_8UC3, Scalar.All(255));
        _matcher.GetColorIndex(image);
        var before = GC.GetAllocatedBytesForCurrentThread();
        var color = _matcher.GetColorIndex(image);
        var bytes = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(4, color);
        // 允许视图和索引器本身的开销，逐像素分配一个对象会远远超过整行的像素数。
        Assert.True(bytes < 140 * 28);
    }

    [Fact]
    public void ParallelColorChecksAndDuplicateComparisonsStayIndependent()
    {
        Parallel.For(0, 32, i =>
        {
            using var image = new Mat(28, 140, MatType.CV_8UC3, Scalar.All(0));
            var green = i % 2 == 0;
            var color = green ? new Vec3b(69, 255, 172) : new Vec3b(255, 152, 249);
            for (var y = 0; y < image.Height; y++)
            {
                image.Set(y, i + y + 4, color);
            }

            Assert.Equal(green ? 1 : 3, _matcher.GetColorIndex(image));
            Assert.Equal(1, _matcher.GetSimilarity(image, image), 12);
        });
    }
}
