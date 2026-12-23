using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using GenshinBrowser.Models;
using GenshinBrowser.Services;
using GenshinBrowser.Utils;

namespace GenshinBrowser.Tests;

/// <summary>视频下载：读解析结果、挑清晰度、yt-dlp 的配置和输出、文件名、Cookie 格式、组件的下载校验和替换。</summary>
public sealed class VideoDownloadTests
{
    private const string Page = "https://www.bilibili.com/video/BV1keqing01";

    // B 站的样子：视频和音频分开，同一清晰度有三种编码
    private const string Bilibili = """
        {"title":"【原神】宝箱","webpage_url":"https://www.bilibili.com/video/BV1keqing01","duration":100,"formats":[
        {"format_id":"30216","vcodec":"none","acodec":"mp4a.40.5","abr":67,"tbr":67,"filesize":800000},
        {"format_id":"30280","vcodec":"none","acodec":"mp4a.40.2","abr":200,"tbr":200,"filesize":2500000},
        {"format_id":"30251","vcodec":"none","acodec":"fLaC","abr":900,"tbr":900,"filesize":11000000},
        {"format_id":"30016","vcodec":"avc1.64001E","acodec":"none","width":640,"height":360,"tbr":300,"filesize":4000000},
        {"format_id":"30077","vcodec":"hev1.1.6.L120.90","acodec":"none","width":1920,"height":1080,"tbr":900,"filesize":12000000},
        {"format_id":"30080","vcodec":"avc1.640032","acodec":"none","width":1920,"height":1080,"tbr":2500,"filesize":30000000},
        {"format_id":"30112","vcodec":"avc1.640032","acodec":"none","width":1920,"height":1080,"tbr":5000,"filesize_approx":60000000},
        {"format_id":"100026","vcodec":"av01.0.08M.08","acodec":"none","width":1920,"height":1080,"tbr":700}]}
        """;

    [Fact]
    public void Parse_GroupsByQualityAndCodecAndAddsAudio()
    {
        var info = VideoInfo.Parse(Bilibili, Page)!;

        Assert.Equal("【原神】宝箱", info.Title);
        Assert.Equal(
            [(1080, "H.264"), (1080, "HEVC"), (1080, "AV1"), (360, "H.264")],
            info.Videos.Select(choice => (choice.Quality, choice.Codec)));
        // 同一档取码率高的；音频选 AAC 里最好的，不选 FLAC
        Assert.StartsWith("30112+30280/", info.Videos[0].Format);
        Assert.Equal(62_500_000, info.Videos[0].Size);
        // 没给大小的按码率和时长估：700 kbps × 100 秒
        Assert.Equal(8_750_000 + 2_500_000, info.Videos[2].Size);
        Assert.StartsWith("30280/", info.Audio!.Format);
    }

    [Theory]
    [InlineData(1080, "H.264", 1080, "H.264")]
    [InlineData(1080, "AV1", 1080, "AV1")]
    [InlineData(720, "HEVC", 360, "H.264")]
    [InlineData(2160, "VP9", 1080, "H.264")]
    [InlineData(240, "H.264", 360, "H.264")]
    public void Pick_TakesBestNotAboveAndFallsBackToCompatibleCodec(int quality, string codec, int expectedQuality, string expectedCodec)
    {
        var choice = VideoInfo.Parse(Bilibili, Page)!.Pick(quality, codec)!;

        Assert.Equal((expectedQuality, expectedCodec), (choice.Quality, choice.Codec));
    }

    [Fact]
    public void BilibiliParts_ReadsListAndNamesThemLikeDownloads()
    {
        var parts = BilibiliParts.Parse("""
            {"code":0,"message":"OK","data":[{"cid":1,"page":1,"part":"大枢纽 共4个","duration":3725},{"cid":2,"page":2,"part":" 2 ","duration":59},{"cid":3,"part":"没有序号"}]}
            """);

        Assert.Equal([new VideoPart(1, "大枢纽 共4个", 3725), new VideoPart(2, "2", 59)], parts);
        // 和单独下载这一 P 得到的名字一样，才认得出文件夹里已经有哪些
        Assert.Equal(
            ["P01 大枢纽 共4个", "刻晴攻略 p02 2", "刻晴攻略 p03"],
            [VideoInfo.FormatPartTitle("刻晴攻略", 1, "大枢纽 共4个"), VideoInfo.FormatPartTitle("刻晴攻略", 2, "2"), VideoInfo.FormatPartTitle("刻晴攻略", 3, "")]);
        Assert.Equal(["1:02:05", "0:59", ""], [TimeFormatter.FormatDuration(3725), TimeFormatter.FormatDuration(59), TimeFormatter.FormatDuration(0)]);
        Assert.Empty(BilibiliParts.Parse("""{"code":-404,"message":"啥都木有"}"""));
        Assert.Equal(new SeriesPart("BV1keqing01", "刻晴攻略", 4), VideoInfo.Parse(
            """{"id":"BV1keqing01_p4","title":"刻晴攻略 p04 圣遗物","formats":[{"format_id":"1","height":720}]}""", Page)!.Series);
    }

    [Fact]
    public void Choose_AppliesOnePreferenceToDifferentVideos()
    {
        var info = VideoInfo.Parse(Bilibili, Page)!;
        Assert.StartsWith("30077+30280/", info.Choose(new VideoPreference(1440, "HEVC", false)).Format);
        Assert.StartsWith("30016+30280/", info.Choose(new VideoPreference(720, "HEVC", false)).Format);
        Assert.StartsWith("30280/", info.Choose(new VideoPreference(1080, "H.264", true)).Format);
        // 只要音频，网站却没把音频分开：退回带画面的
        var combined = VideoInfo.Parse("""{"title":"x","formats":[{"format_id":"18","vcodec":"avc1","acodec":"mp4a","height":360}]}""", Page)!;
        Assert.StartsWith("18/", combined.Choose(new VideoPreference(1080, "H.264", true)).Format);
    }

    [Fact]
    public void SeriesGroup_IsCreatedOnceAndFoundAfterRename()
    {
        using var directory = new TestDirectory();
        var root = Path.GetDirectoryName(directory.GetPath("x"))!;
        using var groups = new GroupsService(directory.GetPath("groups.json"));
        using var tools = new VideoToolService(root, () => new VideoDownloadSettings(), _ => { });
        using var service = new VideoDownloadService(root, tools, new DownloadsService(), groups, _ => Task.FromResult<string?>(null));
        const string Series = "【原神一条龙全收集】至冬7.2(成就数232/冰神瞳90/摩拉69/影生翼滴15)新基捷城+如翼之峰/宝箱/摩拉堆/玉帛/冰之印";

        Assert.Null(service.FindSeriesGroup(Series, root));
        var (folder, group) = service.PrepareSeriesGroup(Series, root);

        // 分组名、文件夹名截短，斜杠换成能用的字符
        Assert.Equal(Series[..60], group!.Name);
        Assert.Equal(Series[..60].Replace('/', '⧸'), Path.GetFileName(folder));
        Assert.True(Directory.Exists(folder));
        Assert.Equal(folder, group.Folder);
        // 改了名、换一个分 P 再下：还是同一个分组
        groups.Rename(group, "至冬");
        Assert.Equal((folder, group), service.PrepareSeriesGroup(Series, root));
        Assert.Single(groups.Groups);
        // 用户自己建的同名分组、还没有文件夹：用它，补上文件夹
        var own = groups.Create("刻晴攻略")!;
        Assert.Same(own, service.PrepareSeriesGroup("刻晴攻略", root).Group);
        Assert.Equal(Path.Combine(root, "刻晴攻略"), own.Folder);
    }

    [Theory]
    // 网站写了就用网站的；宽银幕、竖屏、2.35:1 都按「1080P」说
    [InlineData("""{"format_id":"1","vcodec":"vp9","acodec":"none","width":2560,"height":1080,"format_note":"1080p60"}""", 1080)]
    [InlineData("""{"format_id":"1","vcodec":"vp9","acodec":"none","width":1920,"height":800}""", 1080)]
    [InlineData("""{"format_id":"1","vcodec":"vp9","acodec":"none","width":1080,"height":1920}""", 1080)]
    [InlineData("""{"format_id":"1","vcodec":"vp9","acodec":"none","width":852,"height":480,"format_note":"DASH video"}""", 480)]
    [InlineData("""{"format_id":"1","vcodec":"vp9","acodec":"none","height":720}""", 720)]
    [InlineData("""{"format_id":"0","ext":"mp4"}""", 0)]
    public void Parse_ReadsQuality(string format, int expected)
    {
        var info = VideoInfo.Parse($$"""{"title":"x","formats":[{{format}}]}""", Page)!;

        Assert.Equal(expected, Assert.Single(info.Videos).Quality);
        Assert.Null(info.Audio);
        Assert.Equal(Page, info.PageUrl);
    }

    [Theory]
    // 分 P：用这一 P 的名字，不用整个视频的大标题
    [InlineData("BV1PyxQ6sEbH_p4", "【原神一条龙全收集】至冬7.2 p04 晶树溶洞(2) 共14个(26-39)", "P04 晶树溶洞(2) 共14个(26-39)", "【原神一条龙全收集】至冬7.2")]
    [InlineData("BV1PyxQ6sEbH_p12", "合集 p12 第一次说的 p12 星贯长峡", "P12 星贯长峡", "合集 p12 第一次说的")]
    // 分 P 名只有序号、没有分 P 名：留着大标题
    [InlineData("BV1PyxQ6sEbH_p4", "刻晴攻略 p04 4", "刻晴攻略 p04 4", "刻晴攻略")]
    [InlineData("BV1PyxQ6sEbH_p4", "刻晴攻略 p04 第4集", "刻晴攻略 p04 第4集", "刻晴攻略")]
    [InlineData("BV1PyxQ6sEbH_p4", "刻晴攻略 p04 ", "刻晴攻略 p04", "刻晴攻略")]
    // 不分 P 的、别的网站的照旧
    [InlineData("BV1PyxQ6sEbH", "刻晴 p04 攻略", "刻晴 p04 攻略", null)]
    [InlineData("dQw4_p4", "Guide p04 Intro", "Guide p04 Intro", null)]
    public void Parse_NamesBilibiliPartsAfterThePart(string id, string title, string expected, string? expectedSeries)
    {
        var json = $$"""{"id":"{{id}}","title":"{{title}}","formats":[{"format_id":"1","vcodec":"avc1","acodec":"none","height":1080}]}""";

        var info = VideoInfo.Parse(json, Page)!;
        Assert.Equal((expected, expectedSeries), (info.Title, info.SeriesTitle));
    }

    [Fact]
    public void Parse_TakesFirstOfPlaylistAndIgnoresPreviewsAndProtected()
    {
        var info = VideoInfo.Parse("""
            {"_type":"playlist","title":"合集","entries":[null,{"title":"第一个","webpage_url":"https://example.com/1","formats":[
            {"format_id":"sb0","vcodec":"none","acodec":"none","ext":"mhtml"},
            {"format_id":"drm","vcodec":"avc1.1","acodec":"none","height":2160,"has_drm":true},
            {"format_id":"140-1","vcodec":"none","acodec":"mp4a.40.2","tbr":130,"language_preference":-1},
            {"format_id":"140-0","vcodec":"none","acodec":"mp4a.40.2","tbr":128,"language_preference":10},
            {"format_id":"18","vcodec":"avc1.42001E","acodec":"mp4a.40.2","height":360,"tbr":500},
            {"format_id":"134","vcodec":"avc1.4d401e","acodec":"none","height":360,"tbr":300}]}]}
            """, Page)!;

        Assert.Equal(("第一个", "https://example.com/1"), (info.Title, info.PageUrl));
        // 原声优先；有分开的视频就不用合在一起的低码率版本
        Assert.StartsWith("134+140-0/", Assert.Single(info.Videos).Format);
        Assert.DoesNotContain("entries", info.Json);
        Assert.Null(VideoInfo.Parse("""{"_type":"playlist","entries":[]}""", Page));
        Assert.Null(VideoInfo.Parse("""{"title":"没有格式"}""", Page));
    }

    [Fact]
    public void DownloadConfig_QuotesEverything()
    {
        var request = new VideoDownloadRequest
        {
            PageUrl = Page,
            Format = "1+2/b",
            Folder = @"E:\it's 攻略",
            FileName = "100% \"第1期\"",
            TempName = ".gb-12345678",
        };
        var tools = new VideoToolPaths(@"D:\t\yt-dlp.exe", @"D:\t\ffmpeg", @"D:\t\deno.exe");

        var config = YtDlp.BuildDownloadConfig(request, tools, infoFile: null, cookieFile: @"D:\run\cookies.txt");
        var lines = config.TrimStart('\uFEFF').Split('\n');

        Assert.StartsWith("\uFEFF", config);
        Assert.Contains("'--paths' 'home:E:\\it'\"'\"'s 攻略'", lines);
        Assert.Contains("'--paths' 'temp:E:\\it'\"'\"'s 攻略\\.gb-12345678'", lines);
        Assert.Contains("'--output' '100%% \"第1期\".%(ext)s'", lines);
        Assert.Contains("'--cookies' 'D:\\run\\cookies.txt'", lines);
        Assert.Contains("'--js-runtimes' 'deno:D:\\t\\deno.exe'", lines);
        Assert.Contains($"'{Page}'", lines);
        // 有解析结果就不再给网址
        Assert.DoesNotContain(Page, YtDlp.BuildDownloadConfig(request, tools, @"D:\run\info.json", null));
    }

    [Fact]
    public void Output_IsRecognized()
    {
        Assert.Equal(new VideoProgress(VideoDownloadStage.Video, 1000, 4000, 250.5, 12), YtDlp.ParseProgress("@P|1000|4000|250.5|12|avc1.640032"));
        Assert.Equal(new VideoProgress(VideoDownloadStage.Audio, 1000, 0, 0, 0), YtDlp.ParseProgress("@P|1000|NA|NA|NA|none"));
        Assert.Equal(VideoDownloadStage.Merging, YtDlp.ParseProgress("@M|started|Merger")?.Stage);
        Assert.Null(YtDlp.ParseProgress("@M|started|MoveFiles"));
        Assert.Null(YtDlp.ParseProgress("[download] 100%"));
        Assert.Equal(@"E:\攻略\a.mp4", YtDlp.ParseFinishedFile(@"@F|E:\攻略\a.mp4"));
        Assert.Equal("[BiliBili] x: 啥也没有", YtDlp.ParseError("ERROR: [BiliBili] x: 啥也没有"));
    }

    [Theory]
    [InlineData("【原神】a/b\\c:d*e?f\"g<h>i|j", "【原神】a⧸b⧹c：d＊e？f＂g＜h＞i｜j")]
    [InlineData("  结尾有点... ", "结尾有点")]
    [InlineData("a\tb\nc", "a b c")]
    [InlineData("nul", "_nul")]
    [InlineData("COM1.x", "_COM1.x")]
    [InlineData("...", "video")]
    public void FileName_IsAlwaysUsable(string title, string expected) => Assert.Equal(expected, YtDlp.ToFileName(title));

    [Fact]
    public void FileName_DoesNotCollideWithExistingVideos()
    {
        using var directory = new TestDirectory();
        File.WriteAllText(directory.GetPath("宝箱.mkv"), string.Empty);
        File.WriteAllText(directory.GetPath("宝箱 (2).mp4"), string.Empty);
        var folder = Path.GetDirectoryName(directory.GetPath("x"))!;

        Assert.Equal("宝箱 (3)", YtDlp.MakeUniqueFileName(folder, "宝箱"));
        Assert.Equal("别的", YtDlp.MakeUniqueFileName(folder, "别的"));
        Assert.True(YtDlp.ToFileName(new string('长', 500)).Length <= 120);
    }

    [Fact]
    public void Cookies_UseNetscapeFormat()
    {
        var text = NetscapeCookies.Format(
        [
            new BrowserCookie(".bilibili.com", "/", "SESSDATA", "a%2Cb", true, true, DateTimeOffset.FromUnixTimeSeconds(1_800_000_000)),
            new BrowserCookie("www.bilibili.com", "", "s", "", false, false, null),
            new BrowserCookie("www.bilibili.com", "/", "bad\tname", "x", false, false, null),
        ]);

        Assert.Equal(
            "# Netscape HTTP Cookie File\n#HttpOnly_.bilibili.com\tTRUE\t/\tTRUE\t1800000000\tSESSDATA\ta%2Cb\nwww.bilibili.com\tFALSE\t/\tFALSE\t0\ts\t\n",
            text);
        Assert.Null(NetscapeCookies.Format([]));
    }

    [Fact]
    public void ToolPaths_AcceptBothLayoutsAndPreferEarlierFolder()
    {
        using var directory = new TestDirectory();
        string Create(string path)
        {
            var full = directory.GetPath(path);
            Directory.CreateDirectory(Path.GetDirectoryName(full)!);
            File.WriteAllText(full, string.Empty);
            return full;
        }

        var root = Path.GetDirectoryName(directory.GetPath("x"))!;
        var flat = Path.Combine(root, "flat");
        var own = Path.Combine(root, "own");
        Create(@"own\yt-dlp\yt-dlp.exe");
        Assert.Null(VideoToolPaths.Find(own));
        var ffmpeg = Create(@"own\ffmpeg\ffmpeg.exe");
        var external = Create(@"flat\yt-dlp.exe");

        var paths = VideoToolPaths.Find(flat, own)!;

        Assert.Equal((external, Path.GetDirectoryName(ffmpeg), null), (paths.YtDlp, paths.FfmpegFolder, paths.Deno));
        Assert.Equal(Path.Combine(own, "yt-dlp", "yt-dlp.exe"), VideoToolPaths.Find(string.Empty, own)!.YtDlp);
    }

    [Fact]
    public void Checksums_AreFoundInAllThreeFormats()
    {
        var a = new string('a', 64);
        var b = new string('B', 64);

        Assert.Equal(a, VideoToolInstaller.FindChecksum($"{b}  yt-dlp.exe\n{a}  yt-dlp_win.zip\n", "yt-dlp_win.zip"));
        Assert.Equal(b.ToLowerInvariant(), VideoToolInstaller.FindChecksum($"\r\nAlgorithm : SHA256\r\nHash      : {b}\r\nPath      : C:\\a\\deno.zip\r\n", "deno-x86_64.zip"));
        Assert.Null(VideoToolInstaller.FindChecksum($"{b}  other.zip\n{a}  my-yt-dlp_win.zip.sig\n", "yt-dlp_win.zip"));
    }

    [Fact]
    public async Task Installer_ResumesVerifiesAndSwaps()
    {
        using var directory = new TestDirectory();
        using var site = new FakeReleases();
        var tools = directory.GetPath("tools");
        site.AddYtDlp("2026.01.02.030405", "新版");
        site.DropConnectionOnce = true;
        using var installer = new VideoToolInstaller(site.Sources);

        Assert.Equal("2026.01.02.030405", await installer.GetLatestYtDlpVersionAsync(default));
        var log = new List<string>();
        await installer.StageYtDlpAsync("2026.01.02.030405", tools, new Progress<(long, long)>(), log.Add, default);

        // 第一次连接中途断开：接着下，不从头来
        Assert.Contains(site.Ranges, range => range > 0);
        Assert.True(VideoToolInstaller.HasStaged(tools, "yt-dlp"));
        Assert.Empty(Directory.GetFiles(tools, "*.part"));
        VideoToolInstaller.Activate(tools, "yt-dlp");
        Assert.Equal("新版", File.ReadAllText(Path.Combine(tools, "yt-dlp", "yt-dlp.exe")));
        Assert.True(File.Exists(Path.Combine(tools, "yt-dlp", "_internal", "base.txt")));

        // 正在用的文件换不掉时，原来的还在
        site.AddYtDlp("2026.02.02.030405", "更新的");
        await installer.StageYtDlpAsync("2026.02.02.030405", tools, new Progress<(long, long)>(), log.Add, default);
        using (File.Open(Path.Combine(tools, "yt-dlp", "yt-dlp.exe"), FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            Assert.ThrowsAny<IOException>(() => VideoToolInstaller.Activate(tools, "yt-dlp"));
        }

        Assert.Equal("新版", File.ReadAllText(Path.Combine(tools, "yt-dlp", "yt-dlp.exe")));
        VideoToolInstaller.Activate(tools, "yt-dlp");
        Assert.Equal("更新的", File.ReadAllText(Path.Combine(tools, "yt-dlp", "yt-dlp.exe")));
    }

    [Fact]
    public async Task Installer_RejectsWrongChecksum()
    {
        using var directory = new TestDirectory();
        using var site = new FakeReleases();
        var tools = directory.GetPath("tools");
        site.AddYtDlp("2026.01.02.030405", "被换过的", checksum: new string('0', 64));
        using var installer = new VideoToolInstaller(site.Sources);

        await Assert.ThrowsAsync<InvalidDataException>(
            () => installer.StageYtDlpAsync("2026.01.02.030405", tools, new Progress<(long, long)>(), _ => { }, default));

        Assert.False(VideoToolInstaller.HasStaged(tools, "yt-dlp"));
        Assert.Empty(Directory.GetFiles(tools, "*.part"));
    }

    [Fact]
    public async Task DownloadRecord_KeepsVideoRequestButNotForgedOnes()
    {
        using var directory = new TestDirectory();
        var path = directory.GetPath("downloads.json");
        var request = new VideoDownloadRequest
        {
            PageUrl = Page,
            Format = "1+2/b",
            QualityText = "1080P H.264",
            Folder = @"E:\攻略",
            FileName = "宝箱",
            TempName = ".gb-0123abcd",
            GroupId = "g",
        };
        var pending = request with { Format = string.Empty, Preference = new VideoPreference(1080, "H.264", false), GroupByTitle = true };
        using (var service = new DownloadsService(path))
        {
            service.Add(new DownloadItem { FileName = "宝箱", SourceUri = Page, FilePath = @"E:\攻略\宝箱.mp4", Video = request });
            service.Add(new DownloadItem { FileName = "改过的", SourceUri = Page, Video = request with { TempName = @"..\重要文件" } });
            service.Add(new DownloadItem { FileName = "还没轮到解析的", SourceUri = Page, Video = pending });
            service.Add(new DownloadItem { FileName = "不知道要什么的", SourceUri = Page, Video = pending with { Preference = null } });
            await service.FlushAsync();
        }

        using var reloaded = new DownloadsService(path);
        await reloaded.InitializeAsync();

        Assert.Equal([null, pending, null, request], reloaded.Downloads.Select(item => item.Video));
        // 退出时还在下的记成中断，可以重试
        Assert.All(reloaded.Downloads, item => Assert.Equal((DownloadState.Interrupted, true), (item.State, item.CanRetry)));
    }

    /// <summary>本机上的假 GitHub 发布页：latest 跳到带版本号的地址，文件支持断点续传，能故意断一次。</summary>
    private sealed class FakeReleases : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Dictionary<string, byte[]> _files = new();
        private readonly string _root;
        private string _latest = string.Empty;

        public FakeReleases()
        {
            for (var port = 18900; ; port++)
            {
                _root = $"http://127.0.0.1:{port}/releases";
                try
                {
                    _listener.Prefixes.Clear();
                    _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
                    _listener.Start();
                    break;
                }
                catch (HttpListenerException) when (port < 18950)
                {
                    // 端口被占：换一个
                }
            }

            _ = Task.Run(ServeAsync);
        }

        public bool DropConnectionOnce { get; set; }

        public List<long> Ranges { get; } = new();

        public VideoToolSources Sources => new(_root, _root, _root);

        public void AddYtDlp(string version, string content, string? checksum = null)
        {
            using var stream = new MemoryStream();
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var (name, text) in new[] { ("yt-dlp.exe", content), ("_internal/base.txt", string.Concat(Enumerable.Range(0, 60_000).Select(i => i * 7919 % 10007))) })
                {
                    using var writer = new StreamWriter(archive.CreateEntry(name).Open());
                    writer.Write(text);
                }
            }

            var bytes = stream.ToArray();
            checksum ??= Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
            _files[$"/releases/download/{version}/yt-dlp_win.zip"] = bytes;
            _files[$"/releases/download/{version}/SHA2-256SUMS"] = Encoding.UTF8.GetBytes($"{checksum}  yt-dlp_win.zip\n");
            _files[$"/releases/tag/{version}"] = [];
            _latest = version;
        }

        public void Dispose() => _listener.Close();

        private async Task ServeAsync()
        {
            while (_listener.IsListening)
            {
                HttpListenerContext context;
                try
                {
                    context = await _listener.GetContextAsync();
                }
                catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException)
                {
                    return;
                }

                var response = context.Response;
                var path = context.Request.Url!.AbsolutePath;
                if (path == "/releases/latest")
                {
                    response.Redirect($"{_root}/tag/{_latest}");
                }
                else if (!_files.TryGetValue(path, out var bytes))
                {
                    response.StatusCode = 404;
                }
                else
                {
                    var start = 0;
                    if (context.Request.Headers["Range"] is { } range)
                    {
                        start = int.Parse(range["bytes=".Length..].TrimEnd('-'));
                        response.StatusCode = 206;
                    }

                    if (path.EndsWith(".zip", StringComparison.Ordinal))
                    {
                        lock (Ranges)
                        {
                            Ranges.Add(start);
                        }
                    }

                    response.ContentLength64 = bytes.Length - start;
                    if (DropConnectionOnce && path.EndsWith(".zip", StringComparison.Ordinal))
                    {
                        DropConnectionOnce = false;
                        await response.OutputStream.WriteAsync(bytes.AsMemory(0, bytes.Length / 2));
                        await response.OutputStream.FlushAsync();
                        await Task.Delay(200);
                        response.Abort();
                        continue;
                    }

                    await response.OutputStream.WriteAsync(bytes.AsMemory(start));
                }

                response.Close();
            }
        }
    }
}
