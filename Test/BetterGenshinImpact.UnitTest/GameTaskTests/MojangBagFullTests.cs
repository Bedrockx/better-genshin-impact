using BetterGenshinImpact.GameTask.AutoPick;
using Microsoft.Extensions.Logging.Abstractions;
using Record = BetterGenshinImpact.GameTask.AutoPick.AutoPickRecordStore.PickRecord;

namespace BetterGenshinImpact.UnitTest.GameTaskTests;

public class MojangBagFullTests
{
    private readonly MojangMatch _matcher = new(NullLogger<MojangMatch>.Instance);

    private static Record Item(string name, string? interaction = null) => new(DateTime.Now, name, interaction ?? name);

    [Fact]
    public void OneSharedCharacterCannotBlockAnotherItem()
    {
        var recent = new[] { Item("兽肉") };
        Assert.Empty(_matcher.FindInteractNamesForBagFull("禽肉已达上限", recent));
        Assert.Empty(_matcher.FindInteractNamesForBagFull("肉", recent));
        Assert.Equal("兽肉", Assert.Single(_matcher.FindInteractNamesForBagFull("兽 肉 × 9，已达上限", recent)));
    }

    [Fact]
    public void ExactNameBeatsNoiseButTiesAcrossNamesAreRejected()
    {
        var recent = new[] { Item("混沌回路"), Item("混沌装置") };
        Assert.Empty(_matcher.FindInteractNamesForBagFull("混沌口口已达上限", recent));
        Assert.Empty(_matcher.FindInteractNamesForBagFull("混沌回路 混沌装置 已达上限", recent));
        Assert.Equal("混沌装置", Assert.Single(_matcher.FindInteractNamesForBagFull("混沌装置已达上限", recent)));
        Assert.Equal("混沌回路", Assert.Single(_matcher.FindInteractNamesForBagFull("混沌回口已达上限", [recent[0]])));
    }

    [Fact]
    public void RepeatedSameBagNameIsNotAConflict()
    {
        var item = Item("螃蟹", "黄金蟹");
        Assert.Equal("黄金蟹", Assert.Single(_matcher.FindInteractNamesForBagFull("螃蟹已达上限", [item, item])));
    }

    [Theory]
    [InlineData("史莱姆凝液", "物品史莱姆液已达上限", true)]
    [InlineData("史莱姆清", "史莱姆液已达上限", true)]
    [InlineData("冒险家头带", "冒险家花已达上限", false)]
    [InlineData("混沌回路", "混沌回口已达上限", true)]
    [InlineData("混沌回路", "混沌口口已达上限", false)]
    [InlineData("混沌回路", "回路", false)]
    [InlineData("混沌回路", "混沌回", true)]
    [InlineData("混沌回路", "沌回路", true)]
    [InlineData("混沌回路", "混沌回路", true)]
    [InlineData("铁块", "铁", false)]
    public void PartialNameAllowsAtMostOneMissingOrWrongCharacter(string name, string text, bool expected)
        => Assert.Equal(expected, MojangMatch.MatchesWithOneOcrError(name, text));

    [Fact]
    public void AConsumedNameCanOnlyReturnWithCompleteText()
    {
        var first = Item("史莱姆清");
        var second = Item("史莱姆凝液");
        Assert.Empty(_matcher.FindInteractNamesForBagFull("史莱姆液已达上限", [first], 1));
        Assert.Equal(first.Name, Assert.Single(_matcher.FindInteractNamesForBagFull("史莱姆清已达上限", [first], 1)));
        Assert.DoesNotContain(first.Name, _matcher.FindInteractNamesForBagFull("史莱姆液已达上限", [first, second], 1));
        Assert.DoesNotContain(second.Name, _matcher.FindInteractNamesForBagFull("史莱姆液已达上限", [second, first], 1));
        Assert.Empty(_matcher.FindInteractNamesForBagFull("铁块已达上限", [Item("铁块"), Item("白铁块")], 1));
        Assert.Empty(_matcher.FindInteractNamesForBagFull("冒险家花已达上限", [Item("冒险家头带")]));
    }

    [Theory]
    [InlineData("史莱姆清", "史莱姆凝液", "史莱姆清液")]
    [InlineData("史莱姆清", "史莱姆原浆", "史莱姆清浆")]
    [InlineData("兽肉", "冷鲜肉", "冷兽肉")]
    [InlineData("小麦", "小灯草", "小麦草")]
    public void AShortNameInsideACorruptedLongNameCannotDecideTheBlacklist(string shorter, string longer, string corrupted)
    {
        var a = Item(shorter);
        var b = Item(longer);
        var text = corrupted + "已达上限";
        Assert.Empty(_matcher.FindInteractNamesForBagFull(text, [a, b], 1));
        Assert.Empty(_matcher.FindInteractNamesForBagFull(text, [b, a], 1));
        Assert.Empty(_matcher.FindInteractNamesForBagFull(text, [a, b]));
        Assert.Equal(shorter, Assert.Single(_matcher.FindInteractNamesForBagFull(shorter + "已达上限", [a, b], 1)));
        Assert.Equal(longer, Assert.Single(_matcher.FindInteractNamesForBagFull(longer + "已达上限", [a, b], 1)));
    }

    [Fact]
    public void ScriptReadDoesNotPromoteTheWrongEarlierName()
    {
        AutoPickRecordStore.Drain();
        AutoPickRecordStore.ClearRecent();
        try
        {
            var window = TimeSpan.FromSeconds(5);
            AutoPickRecordStore.Record("史莱姆清", "史莱姆清");
            Assert.Single(AutoPickRecordStore.Drain());
            AutoPickRecordStore.Record("史莱姆凝液", "史莱姆凝液");
            var recent = AutoPickRecordStore.PeekRecent(window, out int consumed);
            Assert.Equal(2, recent.Length);
            Assert.Equal(1, consumed);
            Assert.Empty(_matcher.FindInteractNamesForBagFull("史莱姆清液已达上限", recent, consumed));
            Assert.DoesNotContain("史莱姆清", _matcher.FindInteractNamesForBagFull("史莱姆液已达上限", recent, consumed));
            Assert.Equal("史莱姆凝液", Assert.Single(_matcher.FindInteractNamesForBagFull("史莱姆凝液已达上限", recent, consumed)));
            Assert.Equal("史莱姆清", Assert.Single(_matcher.FindInteractNamesForBagFull("史莱姆清已达上限", recent, consumed)));
            AutoPickRecordStore.ClearRecent();
            Assert.False(AutoPickRecordStore.HasRecent(window));
            AutoPickRecordStore.Record("兽肉", "兽肉");
            var current = AutoPickRecordStore.PeekRecent(window, out int afterSwitch);
            Assert.Equal(0, afterSwitch);
            Assert.Equal("兽肉", Assert.Single(current).Name);
            Assert.Empty(AutoPickRecordStore.PeekRecent(TimeSpan.FromSeconds(-1), out int expired));
            Assert.Equal(0, expired);
            Assert.Equal(new[] { "史莱姆凝液", "兽肉" }, AutoPickRecordStore.Drain().Select(r => r.Name));
        }
        finally
        {
            AutoPickRecordStore.Drain();
            AutoPickRecordStore.ClearRecent();
        }
    }

    [Fact]
    public void ScriptDrainAndRecentBagHistoryAreIndependentAndBounded()
    {
        AutoPickRecordStore.Drain();
        AutoPickRecordStore.ClearRecent();
        try
        {
            var window = TimeSpan.FromSeconds(5);
            Assert.False(AutoPickRecordStore.HasRecent(window));
            for (var i = 0; i <= 100; i++) AutoPickRecordStore.Record("兽肉", i.ToString());
            var script = AutoPickRecordStore.Drain();
            Assert.Equal(100, script.Length);
            Assert.Equal("1", script[0].InteractName);
            Assert.Empty(AutoPickRecordStore.Drain());
            Assert.True(AutoPickRecordStore.HasRecent(window));
            Assert.Equal(script, AutoPickRecordStore.PeekRecent(window, out int consumed));
            Assert.Equal(100, consumed);
            Assert.Empty(AutoPickRecordStore.PeekRecent(TimeSpan.FromSeconds(-1)));
            AutoPickRecordStore.Record("螃蟹", "黄金蟹");
            Assert.Equal(100, AutoPickRecordStore.PeekRecent(window, out int left).Length);
            Assert.Equal(99, left);
            AutoPickRecordStore.ClearRecent();
            Assert.Empty(AutoPickRecordStore.PeekRecent(window));
            Assert.Equal("黄金蟹", Assert.Single(AutoPickRecordStore.Drain()).InteractName);
        }
        finally
        {
            AutoPickRecordStore.Drain();
            AutoPickRecordStore.ClearRecent();
        }
    }
}
