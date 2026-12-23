using GenshinBrowser.Models;
using GenshinBrowser.Services;
using GenshinBrowser.Utils;
using GenshinBrowser.ViewModels;

namespace GenshinBrowser.Tests;

/// <summary>地址栏输入筛选收藏 / 历史列表：什么算关键词、匹配规则、列表怎么跟着更新。</summary>
public sealed class ListSearchTests
{
    private const string Current = "https://www.bilibili.com/video/BV1";

    [Theory]
    [InlineData("宝箱", "宝箱")]
    [InlineData("  深渊 12 层 ", "深渊 12 层")]
    [InlineData("bilibili.com", "bilibili.com")]
    [InlineData("", "")]
    [InlineData("   ", "")]
    [InlineData(null, "")]
    [InlineData(Current, "")]
    [InlineData("https://www.youtube.com/watch?v=1", "")]
    [InlineData(@"D:\录屏\深渊.mp4", "")]
    [InlineData("\"D:\\录屏\\深渊 12 层.mp4\"", "")]
    public void GetListQuery_IgnoresAddressesAndPaths(string? input, string expected)
    {
        Assert.Equal(expected, NavigationTarget.GetListQuery(input, Current));
    }

    [Theory]
    [InlineData("宝箱", true)]
    [InlineData("深渊 12 层", true)]
    [InlineData("bilibili.com", false)]
    [InlineData("https://www.bilibili.com/", false)]
    public void IsSearch_OnlyForKeywords(string input, bool expected)
    {
        Assert.Equal(expected, NavigationTarget.IsSearch(input));
    }

    [Fact]
    public void MatchesQuery_MatchesTitleOrUrlIgnoringCase()
    {
        Assert.True(EntryText.MatchesQuery("刻晴 培养攻略", Current, "刻晴"));
        Assert.True(EntryText.MatchesQuery("Guide", "https://www.bilibili.com/video/BV1abc", "bv1ABC"));
        Assert.False(EntryText.MatchesQuery("刻晴 培养攻略", Current, "甘雨"));
    }

    [Theory]
    [InlineData("枫丹宝箱路线", "宝箱", "枫丹|[宝箱]|路线")]
    [InlineData("宝箱 宝箱", "宝箱", "[宝箱]| |[宝箱]")]
    [InlineData("Boss Guide", "boss", "[Boss]| Guide")]
    [InlineData("刻晴", "甘雨", "刻晴")]
    [InlineData("刻晴", "", "刻晴")]
    [InlineData("", "宝箱", "")]
    public void Highlight_SplitsMatchedParts(string text, string query, string expected)
    {
        var parts = HighlightText.Split(text, query).Select(part => part.IsMatch ? $"[{part.Text}]" : part.Text);

        Assert.Equal(expected, string.Join("|", parts));
    }

    [Fact]
    public void EntryList_FiltersAndRestores()
    {
        var entries = new List<FavoriteEntry> { Entry(1, "枫丹宝箱"), Entry(2, "深渊"), Entry(3, "沙漠宝箱") };
        var list = CreateList(() => entries);
        list.Refresh();

        list.SetQuery("宝箱", visible: true);

        Assert.Equal(["枫丹宝箱", "沙漠宝箱"], list.Items.Select(item => item.Title));
        Assert.Equal("2", list.MatchBadge);
        list.SetQuery("没有", visible: true);
        Assert.True(list.IsEmpty);
        Assert.Equal(string.Empty, list.MatchBadge);
        list.SetQuery(string.Empty, visible: true);
        Assert.Equal(3, list.Items.Count);
        Assert.Equal(string.Empty, list.MatchBadge);
    }

    [Fact]
    public void EntryList_HiddenPageOnlyCountsMatches()
    {
        var entries = new List<FavoriteEntry> { Entry(1, "枫丹宝箱"), Entry(2, "深渊") };
        var list = CreateList(() => entries);

        list.SetQuery("宝箱", visible: false);

        Assert.Equal("1", list.MatchBadge);
        Assert.Empty(list.Items);
        list.Refresh();
        Assert.Equal("枫丹宝箱", Assert.Single(list.Items).Title);
    }

    [Fact]
    public void EntryList_RefreshKeepsItemInstancesInSourceOrder()
    {
        var entries = new List<FavoriteEntry> { Entry(1, "一"), Entry(2, "二"), Entry(3, "三") };
        var list = CreateList(() => entries);
        list.Refresh();
        var second = list.Items[1];

        // 第二条重新收藏移到最前并改了标题，删掉第三条，另加一条新的
        entries = [Entry(2, "二（新标题）"), Entry(4, "四"), Entry(1, "一")];
        list.Refresh();

        Assert.Equal(["二（新标题）", "四", "一"], list.Items.Select(item => item.Title));
        Assert.Same(second, list.Items[0]);
    }

    private static FavoriteEntry Entry(int id, string title) =>
        new() { Url = $"https://www.bilibili.com/video/BV{id}", Title = title, SavedAt = DateTime.UtcNow };

    private static EntryListViewModel CreateList(Func<IReadOnlyList<IUrlEntry>> source) =>
        new(source, "Page.Favorites", "Empty.Favorites", "Context.RemoveFavorite",
            new RelayCommand(() => { }), new AsyncRelayCommand(() => Task.CompletedTask));
}
