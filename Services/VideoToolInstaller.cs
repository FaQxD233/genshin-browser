using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace GenshinBrowser.Services;

/// <summary>yt-dlp、ffmpeg、deno 从哪下。都是官方的 GitHub 发布页；测试时换成本地的。</summary>
public sealed record VideoToolSources(string YtDlpReleases, string FfmpegFiles, string DenoFiles)
{
    /// <summary>yt-dlp 用每日构建版：网站一改就要跟着改，正式版常常慢几周。</summary>
    public static VideoToolSources Official { get; } = new(
        "https://github.com/yt-dlp/yt-dlp-nightly-builds/releases",
        "https://github.com/yt-dlp/FFmpeg-Builds/releases/download/latest",
        "https://github.com/denoland/deno/releases/latest/download");
}

/// <summary>
/// 下载组件：先拿官方给的校验值，再下压缩包（断了接着下），校验通过才解压到「名字.new」，
/// 由 <see cref="Activate"/> 换上去。不用 yt-dlp 自带的升级命令：它要访问 GitHub 接口，常被限流（HTTP 403）。
/// </summary>
internal sealed partial class VideoToolInstaller : IDisposable
{
    private const int MaxAttemptsWithoutProgress = 5;
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

    private readonly VideoToolSources _sources;
    private readonly HttpClient _http;

    public VideoToolInstaller(VideoToolSources sources)
    {
        _sources = sources;
        _http = new HttpClient(new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(20), AutomaticDecompression = DecompressionMethods.None })
        {
            // 大文件要下好几分钟；断网、卡住由 StallTimeout 管
            Timeout = Timeout.InfiniteTimeSpan,
        };
    }

    /// <summary>yt-dlp 最新的每日构建版本号：发布页的 latest 会跳到带版本号的地址。</summary>
    public async Task<string> GetLatestYtDlpVersionAsync(CancellationToken cancellationToken)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(StallTimeout);
        using var response = await _http.GetAsync(_sources.YtDlpReleases + "/latest", HttpCompletionOption.ResponseHeadersRead, stall.Token)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        // 自动跟随跳转后，请求地址就是带版本号的那个
        var path = response.RequestMessage?.RequestUri?.AbsolutePath ?? string.Empty;
        return TagPattern().Match(path) is { Success: true } match
            ? match.Groups[1].Value
            : throw new HttpRequestException($"No version in {path}");
    }

    public Task StageYtDlpAsync(string version, string toolsFolder, IProgress<(long Received, long Total)> progress, Action<string> log, CancellationToken cancellationToken) =>
        StageAsync(
            VideoToolPaths.YtDlpName, $"{_sources.YtDlpReleases}/download/{version}/", "yt-dlp_win.zip", "SHA2-256SUMS",
            toolsFolder, archive => archive.FullName, progress, log, cancellationToken);

    public Task StageFfmpegAsync(string toolsFolder, IProgress<(long Received, long Total)> progress, Action<string> log, CancellationToken cancellationToken) =>
        StageAsync(
            VideoToolPaths.FfmpegName, _sources.FfmpegFiles + "/", "ffmpeg-master-latest-win64-gpl-shared.zip", "checksums.sha256",
            toolsFolder, KeepFfmpegFile, progress, log, cancellationToken);

    public Task StageDenoAsync(string toolsFolder, IProgress<(long Received, long Total)> progress, Action<string> log, CancellationToken cancellationToken) =>
        StageAsync(
            VideoToolPaths.DenoName, _sources.DenoFiles + "/", "deno-x86_64-pc-windows-msvc.zip", "deno-x86_64-pc-windows-msvc.zip.sha256sum",
            toolsFolder, entry => entry.FullName, progress, log, cancellationToken);

    /// <summary>把解压好的「名字.new」换成正在用的。文件被占用（还在运行、杀毒在扫）时抛 IO 异常，原来的保持能用。</summary>
    public static void Activate(string toolsFolder, string name)
    {
        var current = Path.Combine(toolsFolder, name);
        var staged = current + ".new";
        var old = current + ".old";
        if (Directory.Exists(old))
        {
            Directory.Delete(old, recursive: true);
        }

        var hadCurrent = Directory.Exists(current);
        if (hadCurrent)
        {
            Directory.Move(current, old);
        }

        try
        {
            Directory.Move(staged, current);
        }
        catch when (hadCurrent)
        {
            Directory.Move(old, current);
            throw;
        }

        if (hadCurrent)
        {
            _ = Task.Run(() => TryDeleteFolder(old));
        }
    }

    public static bool HasStaged(string toolsFolder, string name) => Directory.Exists(Path.Combine(toolsFolder, name + ".new"));

    public void Dispose() => _http.Dispose();

    /// <summary>ffmpeg 压缩包里只要程序、它的库和许可证，不要头文件、文档；去掉外面那层带版本号的文件夹。</summary>
    internal static string? KeepFfmpegFile(ZipArchiveEntry entry) => Path.GetExtension(entry.Name).ToLowerInvariant() switch
    {
        ".dll" => entry.Name,
        ".exe" when !entry.Name.Equals("ffplay.exe", StringComparison.OrdinalIgnoreCase) => entry.Name,
        ".txt" when entry.Name.StartsWith("LICENSE", StringComparison.OrdinalIgnoreCase) => entry.Name,
        _ => null,
    };

    /// <summary>从校验值文件里找某个文件的 SHA-256：通常一行一个「校验值  文件名」，deno 的只有一个值。</summary>
    internal static string? FindChecksum(string text, string fileName)
    {
        var lines = text.Split('\n').Select(line => (Line: line, Match: Sha256Pattern().Match(line))).Where(item => item.Match.Success).ToList();
        var match = lines.FirstOrDefault(item => item.Line.TrimEnd().EndsWith(" " + fileName, StringComparison.OrdinalIgnoreCase) ||
                                                 item.Line.TrimEnd().EndsWith("*" + fileName, StringComparison.OrdinalIgnoreCase)).Match;
        return (match ?? (lines.Count == 1 ? lines[0].Match : null))?.Value.ToLowerInvariant();
    }

    private async Task StageAsync(
        string name,
        string baseUrl,
        string fileName,
        string checksumFile,
        string toolsFolder,
        Func<ZipArchiveEntry, string?> selectPath,
        IProgress<(long Received, long Total)> progress,
        Action<string> log,
        CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(toolsFolder);
        for (var round = 1; ; round++)
        {
            log($"GET {baseUrl}{checksumFile}");
            var checksum = FindChecksum(await GetTextAsync(baseUrl + checksumFile, cancellationToken).ConfigureAwait(false), fileName)
                           ?? throw new InvalidDataException($"No checksum for {fileName}");
            // 没下完的按校验值起名：取消后下次接着下，发布了新的一版就重新下
            var part = Path.Combine(toolsFolder, $"{name}-{checksum[..16]}.part");
            DeleteOldParts(toolsFolder, name, part);
            log($"GET {baseUrl}{fileName}");
            await DownloadAsync(baseUrl + fileName, part, progress, log, cancellationToken).ConfigureAwait(false);

            string actual;
            await using (var stream = File.OpenRead(part))
            {
                actual = Convert.ToHexString(await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false)).ToLowerInvariant();
            }

            if (actual == checksum)
            {
                log($"SHA-256 OK {checksum}");
                var staged = Path.Combine(toolsFolder, name + ".new");
                Extract(part, staged, selectPath);
                File.Delete(part);
                log($"Extracted to {staged}");
                return;
            }

            log($"SHA-256 mismatch: expected {checksum}, got {actual}");
            File.Delete(part);
            // ffmpeg 的 latest 每天换文件：校验值和文件可能正好是前后两版，再来一次
            if (round == 2)
            {
                throw new InvalidDataException($"SHA-256 mismatch for {fileName}");
            }
        }
    }

    private async Task<string> GetTextAsync(string url, CancellationToken cancellationToken)
    {
        for (var attempt = 1; ; attempt++)
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            stall.CancelAfter(StallTimeout);
            try
            {
                return await _http.GetStringAsync(url, stall.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (IsNetworkFailure(ex, cancellationToken) && attempt < 3)
            {
                await Task.Delay(TimeSpan.FromSeconds(attempt), cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>下载到文件，已有的部分接着下。断开、卡住就重试；连续几次一点都没下到才算失败。</summary>
    private async Task DownloadAsync(
        string url, string path, IProgress<(long Received, long Total)> progress, Action<string> log, CancellationToken cancellationToken)
    {
        await using var file = new FileStream(path, FileMode.OpenOrCreate, FileAccess.Write, FileShare.Read, 1 << 16, useAsync: true);
        file.Seek(0, SeekOrigin.End);
        var failures = 0;
        while (true)
        {
            var before = file.Length;
            try
            {
                if (await DownloadOnceAsync(url, file, progress, cancellationToken).ConfigureAwait(false))
                {
                    return;
                }

                log($"Connection closed at {file.Length} bytes");
            }
            catch (Exception ex) when (IsNetworkFailure(ex, cancellationToken))
            {
                log($"{ex.GetType().Name} at {file.Length} bytes: {ex.Message}");
                failures = file.Length > before ? 0 : failures + 1;
                if (failures >= MaxAttemptsWithoutProgress)
                {
                    throw;
                }
            }

            await Task.Delay(TimeSpan.FromSeconds(1 + failures), cancellationToken).ConfigureAwait(false);
        }
    }

    /// <returns>是否下完了。</returns>
    private async Task<bool> DownloadOnceAsync(
        string url, FileStream file, IProgress<(long Received, long Total)> progress, CancellationToken cancellationToken)
    {
        using var stall = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        stall.CancelAfter(StallTimeout);
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        if (file.Length > 0)
        {
            request.Headers.Range = new RangeHeaderValue(file.Length, null);
        }

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.RequestedRangeNotSatisfiable)
        {
            // 已经下完了（上次在校验前中断）
            return true;
        }

        response.EnsureSuccessStatusCode();
        if (response.StatusCode != HttpStatusCode.PartialContent && file.Length > 0)
        {
            file.SetLength(0);
        }

        var total = response.Content.Headers.ContentLength is { } length ? file.Length + length : 0;
        await using var body = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
        var buffer = new byte[1 << 16];
        while (true)
        {
            stall.CancelAfter(StallTimeout);
            var read = await body.ReadAsync(buffer, stall.Token).ConfigureAwait(false);
            if (read == 0)
            {
                await file.FlushAsync(cancellationToken).ConfigureAwait(false);
                return total == 0 || file.Length >= total;
            }

            await file.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            progress.Report((file.Length, total));
        }
    }

    /// <summary>断网、超时、服务器出错，值得再试；用户自己取消的、服务器明确拒绝的（404 等）不算。</summary>
    private static bool IsNetworkFailure(Exception ex, CancellationToken cancellationToken) =>
        !cancellationToken.IsCancellationRequested &&
        ex is HttpRequestException or IOException or OperationCanceledException &&
        ex is not HttpRequestException { StatusCode: HttpStatusCode.NotFound or HttpStatusCode.Forbidden or HttpStatusCode.Gone };

    private static void Extract(string archivePath, string folder, Func<ZipArchiveEntry, string?> selectPath)
    {
        TryDeleteFolder(folder);
        Directory.CreateDirectory(folder);
        var root = Path.GetFullPath(folder) + Path.DirectorySeparatorChar;
        using var archive = ZipFile.OpenRead(archivePath);
        foreach (var entry in archive.Entries.Where(entry => entry.Name.Length > 0))
        {
            if (selectPath(entry) is not { } relativePath)
            {
                continue;
            }

            var target = Path.GetFullPath(Path.Combine(folder, relativePath));
            if (!target.StartsWith(root, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Unexpected path in archive: {entry.FullName}");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, overwrite: true);
        }
    }

    private static void DeleteOldParts(string toolsFolder, string name, string keep)
    {
        foreach (var part in Directory.EnumerateFiles(toolsFolder, name + "-*.part").Where(part => !part.Equals(keep, StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                File.Delete(part);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // 被占用：留着，下次再删
            }
        }
    }

    private static void TryDeleteFolder(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FileLogger.LogException(ex, "Delete old video tool folder");
        }
    }

    [GeneratedRegex(@"/releases/tag/([\w.\-]+)$")]
    private static partial Regex TagPattern();

    [GeneratedRegex(@"\b[0-9a-fA-F]{64}\b")]
    private static partial Regex Sha256Pattern();
}
