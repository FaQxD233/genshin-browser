using System.Text.Json;
using GenshinBrowser.Constants;
using GenshinBrowser.Models;
using GenshinBrowser.Services;

namespace GenshinBrowser.Tests;

/// <summary>
/// 2026-12-07 审查修复：收藏满了拒收不挤掉旧的、文件大小上限够装满额的最坏文件、关机时在「卡住的 UI 线程」上同步等写盘不死锁、
/// 页面报来的播放状态消息只认两种。
/// </summary>
public sealed class FavoritesCapAndSessionEndTests
{
    [Fact]
    public async Task Favorites_WhenFull_RejectsNewUrlAndKeepsOldest()
    {
        using var directory = new TestDirectory();
        using var service = new FavoritesService(directory.GetPath("favorites.json"));
        await service.InitializeAsync();
        for (var i = 0; i < AppConfig.Data.MaxFavoriteEntries; i++)
        {
            Assert.Equal(EntryAddResult.Added, await service.AddOrUpdateAsync($"https://example.com/v{i}", $"v{i}"));
        }

        Assert.Equal(EntryAddResult.Full, await service.AddOrUpdateAsync("https://example.com/new", "new"));
        Assert.Equal(AppConfig.Data.MaxFavoriteEntries, service.GetEntries().Count);
        Assert.False(service.Contains("https://example.com/new"));
        Assert.True(service.Contains("https://example.com/v0"));

        // 已收藏的再收藏：照旧更新并移到最前，条数不变
        Assert.Equal(EntryAddResult.Added, await service.AddOrUpdateAsync("https://example.com/v0", "v0 again"));
        Assert.Equal("https://example.com/v0", service.GetEntries()[0].Url);
        Assert.Equal(AppConfig.Data.MaxFavoriteEntries, service.GetEntries().Count);

        // 删掉一条后又能收
        await service.RemoveAsync("https://example.com/v1");
        Assert.Equal(EntryAddResult.Added, await service.AddOrUpdateAsync("https://example.com/new", "new"));
    }

    [Fact]
    public async Task Favorites_InvalidUrlIsReported()
    {
        using var directory = new TestDirectory();
        using var service = new FavoritesService(directory.GetPath("favorites.json"));
        await service.InitializeAsync();

        Assert.Equal(EntryAddResult.InvalidUrl, await service.AddOrUpdateAsync("about:blank", "blank"));
        Assert.Empty(service.GetEntries());
    }

    [Fact]
    public async Task History_WhenFull_StillDropsOldest()
    {
        using var directory = new TestDirectory();
        using var service = new HistoryService(directory.GetPath("history.json"));
        await service.InitializeAsync();
        for (var i = 0; i <= AppConfig.Data.MaxHistoryEntries; i++)
        {
            await service.AddEntryAsync($"https://example.com/v{i}", $"v{i}");
        }

        Assert.Equal(AppConfig.Data.MaxHistoryEntries, service.GetEntries().Count);
        Assert.False(service.Contains("https://example.com/v0"));
        Assert.True(service.Contains($"https://example.com/v{AppConfig.Data.MaxHistoryEntries}"));
    }

    [Fact]
    public void FileSizeLimits_HoldFullListsOfWorstCaseEntries()
    {
        // 最坏的一条：网址最长、几乎全是会被 JSON 转义成 \u0026 的 &；标题最长、全是转义字符
        const string prefix = "https://example.com/?";
        var url = prefix + new string('&', AppConfig.Data.MaxEntryUrlLength - prefix.Length);
        var title = new string('<', AppConfig.Data.MaxEntryTitleLength);
        var favoriteBytes = JsonSerializer.SerializeToUtf8Bytes(
            new FavoriteEntry { Url = url, Title = title, SavedAt = DateTime.UtcNow }, JsonFileWriter.CompactOptions).Length;
        var historyBytes = JsonSerializer.SerializeToUtf8Bytes(
            new HistoryEntry { Url = url, Title = title, VisitedAt = DateTime.UtcNow }, JsonFileWriter.CompactOptions).Length;

        // 数组的方括号与逗号
        Assert.True((long)AppConfig.Data.MaxFavoriteEntries * (favoriteBytes + 1) + 2 <= AppConfig.Data.MaxFavoritesFileSizeBytes,
            $"favorites: {favoriteBytes} bytes per entry");
        Assert.True((long)AppConfig.Data.MaxHistoryEntries * (historyBytes + 1) + 2 <= AppConfig.Data.MaxHistoryFileSizeBytes,
            $"history: {historyBytes} bytes per entry");
        Assert.True(favoriteBytes <= AppConfig.Data.MaxEntryFileBytesPerEntry);
        Assert.True((long)AppConfig.Data.MaxSettingsFileSizeBytes + AppConfig.Data.MaxHistoryFileSizeBytes + AppConfig.Data.MaxFavoritesFileSizeBytes
                    <= AppConfig.Data.MaxConfigFileSizeBytes);
    }

    [Fact]
    public async Task SessionEndSaves_FinishWhileCallerThreadIsBlocked()
    {
        using var directory = new TestDirectory();
        var favoritesPath = directory.GetPath("favorites.json");
        var settingsPath = directory.GetPath("settings.json");
        var downloadsPath = directory.GetPath("downloads.json");
        // 上次退出时还在下载：加载后记为中断，要写回一次
        await File.WriteAllTextAsync(downloadsPath, """
            [{"FileName":"a.zip","SourceUri":"https://cdn.example.com/a.zip","FilePath":"C:\\Downloads\\a.zip","TotalBytes":100,"ReceivedBytes":40,"State":0,"StartedAtUtc":"2026-07-14T00:00:00Z"}]
            """);

        using var favorites = new FavoritesService(favoritesPath);
        await favorites.InitializeAsync();
        await favorites.AddOrUpdateAsync("https://example.com/session-end", "session end");
        using var settingsService = new SettingsService(settingsPath);
        var settings = settingsService.Load();
        settings.LastUrl = "https://example.com/last";
        using var downloads = new DownloadsService(downloadsPath);
        await downloads.InitializeAsync();

        var (completed, posts) = WaitOnBlockedCallerThread(() =>
        [
            favorites.FlushForSessionEndAsync(),
            settingsService.SaveDetachedAsync(settings),
            downloads.FlushForSessionEndAsync(),
        ]);

        Assert.True(completed);
        Assert.Equal(0, posts);
        Assert.Contains("example.com/session-end", await File.ReadAllTextAsync(favoritesPath));
        Assert.Contains("https://example.com/last", await File.ReadAllTextAsync(settingsPath));
        using var reloadedDownloads = new DownloadsService(downloadsPath);
        await reloadedDownloads.InitializeAsync();
        Assert.Equal(DownloadState.Interrupted, Assert.Single(reloadedDownloads.Downloads).State);
        Assert.DoesNotContain("\"State\":0", await File.ReadAllTextAsync(downloadsPath));
    }

    /// <summary>
    /// 模拟关机消息里被同步等待卡住的 UI 线程：当前线程换上一个「投递回来的回调永远不执行」的同步上下文，在它上面发起写盘并同步等；
    /// 写盘若要回到这个线程就会超时。返回是否都写完、有几次想投递回这个线程。
    /// </summary>
    private static (bool Completed, int Posts) WaitOnBlockedCallerThread(Func<Task[]> start)
    {
        var blocked = new BlockedSynchronizationContext();
        var previous = SynchronizationContext.Current;
        SynchronizationContext.SetSynchronizationContext(blocked);
        try
        {
            var completed = Task.WaitAll(start(), TimeSpan.FromSeconds(10));
            return (completed, blocked.PostCount);
        }
        finally
        {
            SynchronizationContext.SetSynchronizationContext(previous);
        }
    }

    [Fact]
    public async Task SessionEndFlush_NothingPendingCompletesImmediately()
    {
        using var directory = new TestDirectory();
        var path = directory.GetPath("favorites.json");
        using var service = new FavoritesService(path);
        await service.InitializeAsync();

        Assert.True(service.FlushForSessionEndAsync().IsCompleted);
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData("gb-playback:playing", true, true)]
    [InlineData("gb-playback:paused", true, false)]
    [InlineData("gb-playback:PLAYING", false, false)]
    [InlineData("gb-playback:", false, false)]
    [InlineData("playing", false, false)]
    [InlineData("", false, false)]
    [InlineData(null, false, false)]
    public void PlaybackStateMessage_OnlyTwoExactMessagesAreAccepted(string? message, bool accepted, bool playing)
    {
        Assert.Equal(accepted, MainWindow.TryParsePlaybackStateMessage(message, out var parsedPlaying));
        Assert.Equal(playing, parsedPlaying);
    }

    private sealed class BlockedSynchronizationContext : SynchronizationContext
    {
        private int _postCount;

        public int PostCount => Volatile.Read(ref _postCount);

        public override void Post(SendOrPostCallback d, object? state) => Interlocked.Increment(ref _postCount);

        public override void Send(SendOrPostCallback d, object? state) => throw new InvalidOperationException("Blocked UI thread.");
    }
}
