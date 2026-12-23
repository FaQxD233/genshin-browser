using GenshinBrowser.Models;
using GenshinBrowser.Services;
using GenshinBrowser.Utils;
using GenshinBrowser.ViewModels;

namespace GenshinBrowser.Tests;

/// <summary>本地视频的路径识别、与条目网址 / 播放页网址的互相转换，以及存进收藏、续播设置。</summary>
public sealed class LocalVideoTests
{
    private const string Sample = @"D:\录屏\深渊 12 层 #1 100%.mp4";

    [Theory]
    [InlineData(Sample, Sample)]
    [InlineData("  \"" + Sample + "\" ", Sample)]
    [InlineData("d:/录屏/a.mkv", @"d:\录屏\a.mkv")]
    [InlineData(@"D:\录屏\..\a.mp4", @"D:\a.mp4")]
    [InlineData(@"\\nas\video\a.mp4", @"\\nas\video\a.mp4")]
    [InlineData("file:///D:/a%20b.mp4", @"D:\a b.mp4")]
    public void TryGetPath_AcceptsPathsAndFileUrls(string input, string expected)
    {
        Assert.True(LocalVideo.TryGetPath(input, out var path));
        Assert.Equal(expected, path);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("宝箱")]
    [InlineData("a.mp4")]
    [InlineData(@"录屏\a.mp4")]
    [InlineData("D:")]
    [InlineData("//www.bilibili.com/video/BV1")]
    [InlineData("https://www.bilibili.com/video/a.mp4")]
    [InlineData("https://genshinbrowser-player.example/?path=a.mp4")]
    [InlineData("file:///invalid")]
    public void TryGetPath_RejectsOthers(string? input)
    {
        Assert.False(LocalVideo.TryGetPath(input, out _));
    }

    [Fact]
    public void EntryUrlAndPageUrl_RoundTripSpecialCharacters()
    {
        var entry = LocalVideo.ToEntryUrl(Sample);
        var page = LocalVideo.ToPageUrl(Sample, 83.6, "k&1");

        Assert.StartsWith("file:///D:/", entry);
        Assert.Equal(Sample, LocalVideo.ToAddress(entry));
        Assert.True(LocalVideo.IsPlayerPage(page));
        Assert.EndsWith("&t=83", page);
        Assert.Equal(Sample, LocalVideo.ToAddress(page));
        Assert.DoesNotContain("&t=", LocalVideo.ToPageUrl(Sample, 0, "k"));
        Assert.Equal("https://example.com/", LocalVideo.ToAddress("https://example.com/"));
    }

    [Theory]
    [InlineData(@"D:\a.MP4", true)]
    [InlineData(@"D:\a.mkv", true)]
    [InlineData(@"D:\a.avi", false)]
    [InlineData(@"D:\a.exe", false)]
    [InlineData(@"D:\mp4", false)]
    public void TryNormalizeEntryUrl_OnlyTakesSupportedVideos(string path, bool expected)
    {
        Assert.Equal(expected, EntryText.TryNormalizeEntryUrl(path, out var url));
        Assert.Equal(expected ? LocalVideo.ToEntryUrl(path) : string.Empty, url);
    }

    [Fact]
    public void TryNormalizeEntryUrl_SameFileGivesSameEntry()
    {
        Assert.True(EntryText.TryNormalizeEntryUrl(Sample, out var fromPath));
        Assert.True(EntryText.TryNormalizeEntryUrl(LocalVideo.ToPageUrl(Sample, 30, "k"), out var fromPage));
        Assert.True(EntryText.TryNormalizeEntryUrl(fromPath, out var fromEntry));

        Assert.Equal(fromPath, fromPage);
        Assert.Equal(fromPath, fromEntry);
        Assert.False(EntryText.TryNormalizeEntryUrl("https://genshinbrowser-player.example/", out _));
    }

    [Fact]
    public async Task Favorites_KeepLocalVideoAcrossReload()
    {
        using var directory = new TestDirectory();
        var file = directory.GetPath("favorites.json");
        using (var service = new FavoritesService(file))
        {
            Assert.Equal(EntryAddResult.Added, await service.AddOrUpdateAsync(Sample, "深渊"));
            await service.FlushAsync();
        }

        using var reloaded = new FavoritesService(file);
        await reloaded.InitializeAsync();

        Assert.True(reloaded.Contains(Sample));
        var item = new ControlItemViewModel(Assert.Single(reloaded.GetEntries()));
        Assert.Equal(Sample, item.Address);
        Assert.Equal(Sample, item.DisplayUrl);
        Assert.True(item.IsLocalVideo);
    }

    [Fact]
    public void Resume_CoversLocalVideoAndStartupFallsBackWhenFileIsGone()
    {
        using var directory = new TestDirectory();
        var path = directory.GetPath("a.mp4");
        File.WriteAllText(path, string.Empty);
        var entry = LocalVideo.ToEntryUrl(path);

        Assert.True(PlaybackResume.CanResume(entry));
        Assert.Equal(entry, NavigationTarget.GetStartupUrl(entry));
        File.Delete(path);
        Assert.StartsWith("https://", NavigationTarget.GetStartupUrl(entry));
    }
}
