using System.Text.Json;
using BetterGenshinImpact.Core.Config;
using BetterGenshinImpact.GameTask.AutoTrackPath;
using BetterGenshinImpact.Service;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class TpConfigTests
{
    [Fact]
    public void LegacyMultiplierMigratesOnceWithProductionOptions()
    {
        const string json = """{"tpConfig":{"teleportOperationDelayMultiplier":0.25,"mapZoomEnabled":false}}""";
        var options = ConfigService.JsonOptions;
        var profile = JsonSerializer.Deserialize<AllConfig>(json, options)!;

        Assert.Equal(5, profile.TpConfig.TeleportOperationDelayMilliseconds);
        Assert.Equal(25, profile.TpConfig.TeleportOperationDelayPercentage);
        Assert.False(profile.TpConfig.MapZoomEnabled);

        var saved = JsonSerializer.Serialize(profile, options);
        using var document = JsonDocument.Parse(saved);
        var tp = document.RootElement.GetProperty("tpConfig");
        Assert.Equal(5, tp.GetProperty("teleportOperationDelayMilliseconds").GetInt32());
        Assert.False(tp.TryGetProperty("teleportOperationDelayMultiplier", out _));
        Assert.False(tp.TryGetProperty("stepIntervalMilliseconds", out _));
        Assert.Equal(5, JsonSerializer.Deserialize<AllConfig>(saved, options)!.TpConfig.TeleportOperationDelayMilliseconds);
    }

    [Theory]
    [InlineData("0.225", 4)]
    [InlineData("0.275", 6)]
    [InlineData("0.01", 2)]
    [InlineData("5", 100)]
    [InlineData("1e308", 100)]
    [InlineData("0", 20)]
    [InlineData("-1", 20)]
    [InlineData("null", 20)]
    [InlineData("\"NaN\"", 20)]
    [InlineData("\"Infinity\"", 20)]
    [InlineData("\"invalid\"", 20)]
    public void LegacyMultiplierUsesOriginalRoundingAndCurrentBounds(string raw, int expected)
    {
        var json = $$"""{"teleportOperationDelayMultiplier":{{raw}}}""";
        var config = JsonSerializer.Deserialize<TpConfig>(json, ConfigService.JsonOptions)!;
        Assert.Equal(expected, config.TeleportOperationDelayMilliseconds);
    }

    [Theory]
    [InlineData("""{"stepIntervalMilliseconds":7}""", 7)]
    [InlineData("""{"stepIntervalMilliseconds":101}""", 20)]
    [InlineData("""{"stepIntervalMilliseconds":7,"teleportOperationDelayMultiplier":0}""", 7)]
    [InlineData("""{"stepIntervalMilliseconds":7,"teleportOperationDelayMultiplier":0.25}""", 5)]
    [InlineData("""{"teleportOperationDelayMultiplier":0.25,"stepIntervalMilliseconds":7}""", 5)]
    [InlineData("""{"teleportOperationDelayMilliseconds":20,"teleportOperationDelayMultiplier":0.25,"stepIntervalMilliseconds":7}""", 20)]
    [InlineData("""{"stepIntervalMilliseconds":7,"teleportOperationDelayMultiplier":0.25,"teleportOperationDelayMilliseconds":20}""", 20)]
    [InlineData("""{"teleportOperationDelayMultiplier":0.25,"teleportOperationDelayMilliseconds":30,"stepIntervalMilliseconds":7}""", 30)]
    [InlineData("""{"teleportOperationDelayMilliseconds":101,"teleportOperationDelayMultiplier":0.25}""", 20)]
    public void ExplicitMillisecondsWinRegardlessOfFieldOrder(string json, int expected)
    {
        var config = JsonSerializer.Deserialize<TpConfig>(json, ConfigService.JsonOptions)!;
        Assert.Equal(expected, config.TeleportOperationDelayMilliseconds);
        var saved = JsonSerializer.Serialize(config, ConfigService.JsonOptions);
        Assert.DoesNotContain("teleportOperationDelayMultiplier", saved);
        Assert.DoesNotContain("stepIntervalMilliseconds", saved);
    }

    [Fact]
    public void EditingMigratedDelayStillNotifiesSettingsAndPercentage()
    {
        var config = JsonSerializer.Deserialize<TpConfig>(
            """{"teleportOperationDelayMultiplier":0.25}""", ConfigService.JsonOptions)!;
        var changed = new List<string?>();
        config.PropertyChanged += (_, e) => changed.Add(e.PropertyName);
        config.TeleportOperationDelayMilliseconds = 30;

        Assert.Equal(150, config.TeleportOperationDelayPercentage);
        Assert.Contains(nameof(TpConfig.TeleportOperationDelayMilliseconds), changed);
        Assert.Contains(nameof(TpConfig.TeleportOperationDelayPercentage), changed);
    }
}
