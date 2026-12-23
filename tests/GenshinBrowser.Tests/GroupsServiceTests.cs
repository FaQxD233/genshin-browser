using GenshinBrowser.Constants;
using GenshinBrowser.Models;
using GenshinBrowser.Services;
using GenshinBrowser.Utils;

namespace GenshinBrowser.Tests;

/// <summary>分组：条目先后、关联文件夹、移除后不再自动加回、连续播放的下一个、读写与合并导入。</summary>
public sealed class GroupsServiceTests
{
    private const string Web = "https://www.bilibili.com/video/BV1keqing01";

    private static string[] Titles(VideoGroup group) => group.Entries.Select(entry => entry.Title).ToArray();

    [Fact]
    public void LocalVideosSortByName_LinksKeepTheirPlace()
    {
        using var directory = new TestDirectory();
        using var service = new GroupsService(directory.GetPath("groups.json"));
        var group = service.Create("攻略")!;

        service.AddEntries(group, [(@"E:\v\第10集.mp4", ""), (Web, "网页"), (@"E:\v\第2集.mp4", ""), (@"E:\v\第11集.mkv", ""), (@"E:\v\第1集.mp4", "")]);

        Assert.Equal(["第1集.mp4", "第2集.mp4", "第10集.mp4", "第11集.mkv", "网页"], Titles(group));
        Assert.Equal(1, service.AddEntries(group, [(@"E:\v\第3集.mp4", ""), (Web, "重复"), (@"E:\v\x.avi", "不支持")]));
        Assert.Equal(["第1集.mp4", "第2集.mp4", "第3集.mp4", "第10集.mp4", "第11集.mkv", "网页"], Titles(group));
    }

    [Fact]
    public void SyncFolder_AddsNewVideosButNotRemovedOnes()
    {
        using var directory = new TestDirectory();
        using var service = new GroupsService(directory.GetPath("groups.json"));
        var group = service.Create("宝箱", @"E:\宝箱\")!;
        string[] videos = [@"E:\宝箱\1.mp4", @"E:\宝箱\2.mp4", @"E:\宝箱\3.mp4"];

        Assert.Equal(3, service.SyncFolder(group, videos));
        service.RemoveEntry(group, LocalVideo.ToEntryUrl(videos[1]));
        Assert.Equal(0, service.SyncFolder(group, videos));
        Assert.Equal(["1.mp4", "3.mp4"], Titles(group));

        // 自己再加一次就照加，之后也不再当成移除过的
        Assert.Equal(1, service.AddEntries(group, [(videos[1], "")]));
        Assert.Equal(["1.mp4", "2.mp4", "3.mp4"], Titles(group));
        Assert.Empty(group.Removed);
        Assert.Same(group, service.FindByFolder(@"e:\宝箱"));
    }

    [Fact]
    public void RemovedVideoOutsideTheFolder_IsNotRemembered()
    {
        using var directory = new TestDirectory();
        using var service = new GroupsService(directory.GetPath("groups.json"));
        var group = service.Create("宝箱", @"E:\宝箱")!;
        service.AddEntries(group, [(@"D:\别处\a.mp4", ""), (Web, "网页")]);

        service.RemoveEntry(group, LocalVideo.ToEntryUrl(@"D:\别处\a.mp4"));
        service.RemoveEntry(group, Web);

        Assert.Empty(group.Entries);
        Assert.Empty(group.Removed);
    }

    [Fact]
    public void GetNext_SkipsLinksAndMissingFilesAndStopsAtTheEnd()
    {
        GroupEntry Entry(string url) => new() { Url = url };
        string Local(int number) => LocalVideo.ToEntryUrl($@"E:\v\{number}.mp4");
        List<GroupEntry> entries = [Entry(Local(1)), Entry(Web), Entry(Local(2)), Entry(Local(3)), Entry("https://example.com/")];
        bool Exists(string path) => !path.EndsWith("2.mp4", StringComparison.Ordinal);

        Assert.Equal(Local(1), GroupOrder.GetNext(entries, null, descending: false, Exists)?.Url);
        Assert.Equal(Local(3), GroupOrder.GetNext(entries, Local(1), descending: false, Exists)?.Url);
        Assert.Null(GroupOrder.GetNext(entries, Local(3), descending: false, Exists));
        Assert.Equal(Local(3), GroupOrder.GetNext(entries, null, descending: true, Exists)?.Url);
        Assert.Equal(Local(1), GroupOrder.GetNext(entries, Local(3), descending: true, Exists)?.Url);
        Assert.Null(GroupOrder.GetNext(entries, Local(1), descending: true, Exists));
        // 正在放的已经从分组里移除：不接着放
        Assert.Null(GroupOrder.GetNext(entries, Local(9), descending: false, Exists));
        Assert.Null(GroupOrder.GetNext([Entry(Web)], null, descending: false, Exists));
    }

    [Fact]
    public async Task SaveAndLoad_KeepsEverything()
    {
        using var directory = new TestDirectory();
        var path = directory.GetPath("groups.json");
        using (var service = new GroupsService(path))
        {
            await service.InitializeAsync();
            var group = service.Create("宝箱", @"E:\宝箱")!;
            service.SyncFolder(group, [@"E:\宝箱\1.mp4", @"E:\宝箱\2.mp4"]);
            service.AddEntries(group, [(Web, "网页")]);
            service.RemoveEntry(group, LocalVideo.ToEntryUrl(@"E:\宝箱\1.mp4"));
            service.SetDescending(group, true);
            Assert.Equal("宝箱 (2)", service.Create("宝箱")!.Name);
            await service.FlushAsync();
        }

        using var reloaded = new GroupsService(path);
        await reloaded.InitializeAsync();
        Assert.Equal(["宝箱 (2)", "宝箱"], reloaded.Groups.Select(group => group.Name));
        var loaded = reloaded.Groups[1];
        Assert.Equal((@"E:\宝箱", true), (loaded.Folder, loaded.Descending));
        Assert.Equal(["2.mp4", "网页"], Titles(loaded));
        Assert.Equal([LocalVideo.ToEntryUrl(@"E:\宝箱\1.mp4")], loaded.Removed);
    }

    [Fact]
    public async Task Import_MergesSameGroupOrReplaces()
    {
        using var directory = new TestDirectory();
        using var service = new GroupsService(directory.GetPath("groups.json"));
        var group = service.Create("宝箱")!;
        service.AddEntries(group, [(@"E:\宝箱\1.mp4", "")]);
        service.Create("只在本机");
        VideoGroup[] incoming =
        [
            new() { Id = Guid.NewGuid().ToString("N"), Name = "宝箱", Entries = [new GroupEntry { Url = @"E:\宝箱\2.mp4" }] },
            new() { Name = "新来的", Entries = [new GroupEntry { Url = Web, Title = "网页" }] },
        ];

        await service.ImportAsync(GroupsService.Sanitize(incoming), merge: true);
        Assert.Equal(["只在本机", "宝箱", "新来的"], service.Groups.Select(item => item.Name));
        Assert.Equal(["1.mp4", "2.mp4"], Titles(service.Find(group.Id)!));

        await service.ImportAsync(GroupsService.Sanitize(incoming), merge: false);
        Assert.Equal(["宝箱", "新来的"], service.Groups.Select(item => item.Name));
    }

    [Fact]
    public void Sanitize_DropsBadDataAndKeepsLimits()
    {
        var id = Guid.NewGuid().ToString("N");
        var groups = GroupsService.Sanitize(
        [
            null,
            new VideoGroup { Id = id, Name = "  ", Folder = "相对\\路径", Entries = null!, Removed = null! },
            new VideoGroup
            {
                Id = id,
                Name = "甲",
                Entries = [null!, new GroupEntry { Url = "javascript:alert(1)" }, new GroupEntry { Url = Web }, new GroupEntry { Url = Web + "?spm_id_from=1" }],
                Removed = ["https://example.com/", @"E:\1.mp4"],
            },
            .. Enumerable.Range(0, AppConfig.Data.MaxGroups).Select(number => new VideoGroup { Name = $"组{number}" }),
        ]);

        Assert.Equal(AppConfig.Data.MaxGroups, groups.Count);
        Assert.Equal((id, "分组", ""), (groups[0].Id, groups[0].Name, groups[0].Folder));
        Assert.NotEqual(id, groups[1].Id);
        Assert.Equal(Web, Assert.Single(groups[1].Entries).Url);
        Assert.Equal([LocalVideo.ToEntryUrl(@"E:\1.mp4")], groups[1].Removed);
    }

    [Fact]
    public void VideoFolder_ReadsThisLevelOnlyInNaturalOrder()
    {
        using var directory = new TestDirectory();
        foreach (var name in new[] { "10.mp4", "2.MKV", "1.webm", "说明.txt", "老片.avi", "x.rmvb" })
        {
            File.WriteAllText(directory.GetPath(name), string.Empty);
        }

        Directory.CreateDirectory(directory.GetPath("里面"));
        File.WriteAllText(Path.Combine(directory.GetPath("里面"), "3.mp4"), string.Empty);

        var folder = VideoFolder.Read(Path.GetDirectoryName(directory.GetPath("x"))!)!;

        Assert.Equal(["1.webm", "2.MKV", "10.mp4"], folder.Videos.Select(Path.GetFileName));
        Assert.Equal(2, folder.UnsupportedCount);
        Assert.Null(VideoFolder.Read(directory.GetPath("没有这个文件夹")));
    }
}
