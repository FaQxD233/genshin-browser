using System.ComponentModel;
using System.IO;
using System.Text;
using GenshinBrowser.Constants;
using GenshinBrowser.Models;
using GenshinBrowser.Utils;

namespace GenshinBrowser.Services;

/// <summary>解析失败；<see cref="Exception.Message"/> 是给用户看的原因，多半是 yt-dlp 报的错误。</summary>
public sealed class VideoParseException(string message) : Exception(message);

/// <summary>
/// 用 yt-dlp 解析和下载网页里的视频。任务放进普通的下载列表（<see cref="DownloadsService"/>），进度、日志、错误写在 <see cref="DownloadItem"/> 上；
/// 下完按要求加进分组。只在 UI 线程上用（yt-dlp 的输出在后台线程来，转回 UI 线程再改列表）。
/// </summary>
public sealed class VideoDownloadService : IDisposable
{
    private readonly VideoToolService _tools;
    private readonly DownloadsService _downloads;
    private readonly GroupsService _groups;
    private readonly Func<string, Task<string?>> _exportCookies;
    private readonly string _runFolder;
    private readonly SynchronizationContext _uiContext;
    private readonly SemaphoreSlim _slots = new(AppConfig.Video.MaxParallelDownloads);
    private readonly Dictionary<DownloadItem, CancellationTokenSource> _running = new();
    private bool _isStopped;

    /// <param name="exportCookies">把某个网址的登录信息写成 Netscape 格式的文字；没有登录信息时返回 null。</param>
    public VideoDownloadService(
        string dataRoot, VideoToolService tools, DownloadsService downloads, GroupsService groups, Func<string, Task<string?>> exportCookies)
    {
        _tools = tools;
        _downloads = downloads;
        _groups = groups;
        _exportCookies = exportCookies;
        _uiContext = SynchronizationContext.Current ?? new SynchronizationContext();
        _runFolder = Path.Combine(dataRoot, "tools", "run");
        // 上次没来得及删的（程序被强行结束）：里面可能有登录信息
        TryDeleteFolder(_runFolder);
    }

    /// <summary>任务状态、进度有变化（列表角标据此刷新）。</summary>
    public event EventHandler? Changed;

    /// <summary>一个任务结束了：下完或失败。</summary>
    public event EventHandler<DownloadItem>? Finished;

    /// <summary>
    /// 解析一个网页。输出写进 <paramref name="log"/>。解析不出视频抛 <see cref="VideoParseException"/>，
    /// 取消抛 <see cref="OperationCanceledException"/>，工具启动不了抛 <see cref="Win32Exception"/> 等。
    /// </summary>
    public async Task<VideoInfo> ParseAsync(string pageUrl, bool useLogin, VideoLog log, CancellationToken cancellationToken)
    {
        string? json = null;
        string? error = null;
        var exitCode = await RunAsync(
            async (tools, folder) => YtDlp.BuildInfoConfig(pageUrl, tools, await WriteCookiesAsync(pageUrl, useLogin, folder).ConfigureAwait(true)),
            line =>
            {
                if (line.StartsWith('{'))
                {
                    json = line;
                    return;
                }

                error = YtDlp.ParseError(line) ?? error;
                log.Append(line);
            },
            log,
            cancellationToken).ConfigureAwait(true);
        cancellationToken.ThrowIfCancellationRequested();
        if (exitCode != 0 || json is null)
        {
            var isNoVideo = error is null ? exitCode == 0 : error.StartsWith("Unsupported URL", StringComparison.Ordinal);
            throw new VideoParseException(isNoVideo
                ? LocalizationService.Get("VideoDownload.NoVideo")
                : error ?? LocalizationService.Format("VideoDownload.ExitCode", exitCode));
        }

        var result = json;
        return await Task.Run(() => VideoInfo.Parse(result, pageUrl), cancellationToken).ConfigureAwait(true)
               ?? throw new VideoParseException(error ?? LocalizationService.Get("VideoDownload.NoVideo"));
    }

    /// <summary>开始下载，加到下载列表最前。<paramref name="info"/> 是刚解析的结果。目标文件夹建不了时抛 IO 异常。</summary>
    public DownloadItem Start(VideoInfo info, VideoChoice choice, string folder, string groupId, bool useLogin)
    {
        Directory.CreateDirectory(folder);
        var item = AddItem(new VideoDownloadRequest
        {
            PageUrl = info.PageUrl,
            Folder = folder,
            GroupId = groupId,
            UseLogin = useLogin,
            TempName = CreateTempName(),
        });
        Resolve(item, info, choice);
        _ = DownloadAsync(item, info.Json);
        return item;
    }

    /// <summary>
    /// 批量下载：都加进列表排队，轮到哪个再解析哪个，按 <paramref name="preference"/> 挑一档。
    /// <paramref name="videos"/> 里的标题只在解析完之前显示。<paramref name="groupByTitle"/> 为 true 时分 P 视频各自进以大标题命名的分组
    /// （文件夹建在 <paramref name="folder"/> 下面），其他的只存到 <paramref name="folder"/>。目标文件夹建不了时抛 IO 异常。
    /// </summary>
    public void StartMany(
        IReadOnlyList<(string Url, string Title)> videos, VideoPreference preference, string folder, string groupId, bool groupByTitle, bool useLogin)
    {
        Directory.CreateDirectory(folder);
        // 新任务加在列表最前，倒着加，列表里的先后就和选的一样；开始的顺序也一样
        var items = videos.Reverse().Select(video => AddItem(new VideoDownloadRequest
        {
            PageUrl = video.Url,
            Preference = preference,
            Folder = folder,
            FileName = YtDlp.ToFileName(video.Title.Length > 0 ? video.Title : EntryText.ToDisplayUrl(video.Url)),
            GroupId = groupByTitle ? string.Empty : groupId,
            GroupByTitle = groupByTitle,
            UseLogin = useLogin,
            TempName = CreateTempName(),
        })).ToList();
        items.Reverse();
        foreach (var item in items)
        {
            _ = DownloadAsync(item, infoJson: null);
        }
    }

    /// <summary>一个文件夹里已经有的视频，加上正在往里下的（文件名，不含扩展名）。文件夹还不存在时只有后者。</summary>
    public HashSet<string> GetExistingNames(string folder)
    {
        var names = VideoFolder.Read(folder)?.Videos.Select(Path.GetFileNameWithoutExtension).OfType<string>() ?? [];
        return names
            .Concat(_running.Keys.Select(item => item.Video!).Where(video => AppPaths.SamePath(video.Folder, folder)).Select(video => video.FileName))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>以大标题命名的分组放在哪个文件夹：保存位置下的同名文件夹。</summary>
    public static string GetSeriesFolder(string seriesTitle, string saveFolder) =>
        Path.Combine(saveFolder, YtDlp.ToFileName(GetSeriesGroupName(seriesTitle)));

    /// <summary>大标题常常很长，分组名截短。</summary>
    public static string GetSeriesGroupName(string seriesTitle) => EntryText.TruncateTitle(seriesTitle, AppConfig.Data.MaxGroupNameLength);

    /// <summary>找以这个大标题命名的分组。先按文件夹找：分组改过名也认得。</summary>
    public VideoGroup? FindSeriesGroup(string seriesTitle, string saveFolder) =>
        _groups.FindByFolder(GetSeriesFolder(seriesTitle, saveFolder)) ??
        _groups.Groups.FirstOrDefault(group => string.Equals(group.Name, GetSeriesGroupName(seriesTitle), StringComparison.OrdinalIgnoreCase));

    /// <summary>找或新建以大标题命名的分组，并定下它的文件夹。分组满了时返回 null，只存到文件夹。</summary>
    public (string Folder, VideoGroup? Group) PrepareSeriesGroup(string seriesTitle, string saveFolder)
    {
        var group = FindSeriesGroup(seriesTitle, saveFolder);
        var folder = group is { Folder.Length: > 0 } ? group.Folder : GetSeriesFolder(seriesTitle, saveFolder);
        Directory.CreateDirectory(folder);
        if (group is null)
        {
            group = _groups.Create(GetSeriesGroupName(seriesTitle), folder);
        }
        else if (group.Folder.Length == 0)
        {
            _groups.SetFolder(group, folder);
        }

        return (folder, group);
    }

    /// <summary>重试一个失败或取消的任务，用原来的选择；没下完的部分接着下。</summary>
    public void Retry(DownloadItem item)
    {
        if (item.IsVideo && !_running.ContainsKey(item) && !_isStopped)
        {
            _downloads.Restart(item);
            _ = DownloadAsync(item, infoJson: null);
        }
    }

    public void Cancel(DownloadItem item)
    {
        if (_running.TryGetValue(item, out var cancellation))
        {
            cancellation.Cancel();
        }
    }

    /// <summary>从列表里清掉的任务：删掉没下完的部分。</summary>
    public static void DeleteLeftovers(DownloadItem item)
    {
        if (item.Video is { TempName.Length: > 0 } request)
        {
            TryDeleteFolder(Path.Combine(request.Folder, request.TempName));
        }
    }

    /// <summary>程序要退出：结束所有任务，记成中断，下次可以重试。</summary>
    public void Stop()
    {
        _isStopped = true;
        foreach (var (item, cancellation) in _running.ToArray())
        {
            cancellation.Cancel();
            _downloads.MarkInterrupted(item);
        }

        // 里面可能有登录信息，退出前删掉；刚结束的进程可能还占着一小会儿
        for (var attempt = 0; attempt < 10 && !DeleteOnce(_runFolder); attempt++)
        {
            Thread.Sleep(50);
        }
    }

    public void Dispose() => Stop();

    private static string CreateTempName() => ".gb-" + Guid.NewGuid().ToString("N")[..8];

    private DownloadItem AddItem(VideoDownloadRequest request)
    {
        var item = new DownloadItem { FileName = request.FileName, SourceUri = request.PageUrl, Video = request };
        _downloads.Add(item);
        return item;
    }

    /// <summary>解析完了：定下格式和文件名；按大标题分组的，也定下分组和文件夹。</summary>
    private void Resolve(DownloadItem item, VideoInfo info, VideoChoice choice)
    {
        if (item.Video is { GroupByTitle: true } pending)
        {
            var (seriesFolder, group) = info.SeriesTitle is { } series ? PrepareSeriesGroup(series, pending.Folder) : (pending.Folder, null);
            item.Video = pending with { Folder = seriesFolder, GroupId = group?.Id ?? string.Empty, GroupByTitle = false };
        }

        var folder = item.Video!.Folder;
        var name = YtDlp.MakeUniqueFileName(folder, YtDlp.ToFileName(info.Title));
        // 正在下的同名视频还没出现在文件夹里
        for (var number = 2; _running.Keys.Any(other => other != item && other.Video is { Preference: null } video && video.FileName == name && AppPaths.SamePath(video.Folder, folder)); number++)
        {
            name = YtDlp.MakeUniqueFileName(folder, $"{YtDlp.ToFileName(info.Title)} ({number})");
        }

        item.Video = item.Video with { Format = choice.Format, Preference = null, QualityText = info.Describe(choice), FileName = name };
        item.FileName = name;
        // 先指向文件夹里的目标文件，「打开所在文件夹」马上能用；下完换成真正的文件名
        item.FilePath = Path.Combine(folder, name + ".mp4");
        item.TotalBytes = choice.Size;
        _downloads.SaveChanges();
    }

    private async Task DownloadAsync(DownloadItem item, string? infoJson)
    {
        var cancellation = new CancellationTokenSource();
        _running[item] = cancellation;
        var log = new VideoLog();
        item.StartVideo(log);
        Changed?.Invoke(this, EventArgs.Empty);

        string? finishedFile = null;
        string? error = null;
        // 进度行每秒几十条：只记最新的，UI 线程处理完一条才再投一条
        VideoProgress? latest = null;
        var isPosted = 0;
        var hasSlot = false;
        try
        {
            await _slots.WaitAsync(cancellation.Token).ConfigureAwait(true);
            hasSlot = true;
            if (item.Video!.Preference is { } preference)
            {
                item.ReportVideoProgress(new VideoProgress(VideoDownloadStage.Parsing, 0, 0, 0, 0));
                var info = await ParseAsync(item.Video.PageUrl, item.Video.UseLogin, log, cancellation.Token).ConfigureAwait(true);
                Resolve(item, info, info.Choose(preference));
                infoJson = info.Json;
            }

            var request = item.Video;
            item.ReportVideoProgress(new VideoProgress(VideoDownloadStage.Preparing, 0, 0, 0, 0));
            CreateHiddenFolder(Path.Combine(request.Folder, request.TempName));
            var exitCode = await RunAsync(
                async (tools, folder) =>
                {
                    string? infoFile = null;
                    if (infoJson is not null)
                    {
                        infoFile = Path.Combine(folder, "info.json");
                        await File.WriteAllTextAsync(infoFile, infoJson, cancellation.Token).ConfigureAwait(true);
                    }

                    var cookies = await WriteCookiesAsync(request.PageUrl, request.UseLogin, folder).ConfigureAwait(true);
                    return YtDlp.BuildDownloadConfig(request, tools, infoFile, cookies);
                },
                line =>
                {
                    if (YtDlp.ParseProgress(line) is { } progress)
                    {
                        lock (log)
                        {
                            latest = progress;
                        }
                    }
                    else if (YtDlp.ParseFinishedFile(line) is { } file)
                    {
                        finishedFile = file;
                    }
                    else if (!YtDlp.IsMarkerLine(line))
                    {
                        error = YtDlp.ParseError(line) ?? error;
                        log.Append(line);
                    }

                    if (Interlocked.Exchange(ref isPosted, 1) == 0)
                    {
                        _uiContext.Post(
                            _ =>
                            {
                                Volatile.Write(ref isPosted, 0);
                                VideoProgress? shown;
                                lock (log)
                                {
                                    shown = latest;
                                }

                                if (item.State == DownloadState.InProgress && !_isStopped)
                                {
                                    item.ReportVideoProgress(shown);
                                }
                            },
                            null);
                    }
                },
                log,
                cancellation.Token).ConfigureAwait(true);
            if (_isStopped)
            {
                return;
            }

            if (cancellation.IsCancellationRequested)
            {
                Cancelled(item);
            }
            else if (exitCode == 0 && finishedFile is not null && File.Exists(finishedFile))
            {
                Completed(item, request, finishedFile);
            }
            else
            {
                Failed(item, error ?? LocalizationService.Format("VideoDownload.ExitCode", exitCode));
            }
        }
        catch (OperationCanceledException)
        {
            if (!_isStopped)
            {
                Cancelled(item);
            }
        }
        catch (VideoParseException ex)
        {
            if (!_isStopped)
            {
                Failed(item, ex.Message);
            }
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Video download");
            log.Append($"{ex.GetType().Name}: {ex.Message}");
            if (!_isStopped)
            {
                Failed(item, ex.Message);
            }
        }
        finally
        {
            if (hasSlot)
            {
                _slots.Release();
            }

            _running.Remove(item);
            cancellation.Dispose();
            if (!_isStopped)
            {
                Changed?.Invoke(this, EventArgs.Empty);
            }
        }
    }

    private void Completed(DownloadItem item, VideoDownloadRequest request, string file)
    {
        DeleteLeftovers(item);
        item.FileName = Path.GetFileName(file);
        item.FilePath = file;
        item.TotalBytes = item.ReceivedBytes = new FileInfo(file).Length;
        _downloads.MarkCompleted(item);
        if (_groups.Find(request.GroupId) is { } group)
        {
            _groups.AddEntries(group, [(file, string.Empty)]);
        }

        Finished?.Invoke(this, item);
    }

    private void Failed(DownloadItem item, string error)
    {
        item.ErrorText = error;
        _downloads.MarkInterrupted(item);
        Finished?.Invoke(this, item);
    }

    private void Cancelled(DownloadItem item)
    {
        DeleteLeftovers(item);
        _downloads.MarkCanceled(item);
    }

    /// <summary>
    /// 跑一次 yt-dlp：自己的临时文件夹里放配置、解析结果、登录信息，跑完整个删掉。返回退出码；取消时结束它和 ffmpeg 再返回。
    /// </summary>
    private async Task<int> RunAsync(
        Func<VideoToolPaths, string, Task<string>> createConfig, Action<string> onLine, VideoLog log, CancellationToken cancellationToken)
    {
        var tools = _tools.Acquire() ?? throw new FileNotFoundException("yt-dlp or ffmpeg is missing.");
        var folder = Path.Combine(_runFolder, Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(folder);
            var config = await createConfig(tools, folder).ConfigureAwait(true);
            var configFile = Path.Combine(folder, "yt-dlp.conf");
            await File.WriteAllTextAsync(configFile, config, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), cancellationToken).ConfigureAwait(true);
            log.Append($"> {tools.YtDlp}");
            log.Append(config.Trim('\uFEFF', '\n'));
            log.Append(string.Empty);
            cancellationToken.ThrowIfCancellationRequested();

            // 启动时要问系统拿令牌、建进程，放到后台免得卡界面
            using var process = await Task.Run(
                () => ToolProcess.Start(tools.YtDlp, ["--ignore-config", "--config-locations", configFile], folder, onLine), cancellationToken).ConfigureAwait(true);
            await using (cancellationToken.Register(process.Kill))
            {
                return await process.Completion.ConfigureAwait(true);
            }
        }
        finally
        {
            TryDeleteFolder(folder);
            _tools.Release();
        }
    }

    private async Task<string?> WriteCookiesAsync(string pageUrl, bool useLogin, string folder)
    {
        if (!useLogin || await _exportCookies(pageUrl).ConfigureAwait(true) is not { } cookies)
        {
            return null;
        }

        var file = Path.Combine(folder, "cookies.txt");
        await File.WriteAllTextAsync(file, cookies, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)).ConfigureAwait(true);
        return file;
    }

    private static void CreateHiddenFolder(string path)
    {
        var folder = Directory.CreateDirectory(path);
        folder.Attributes |= FileAttributes.Hidden;
    }

    /// <summary>删临时文件夹。刚结束的进程可能还占着文件一小会儿：删不掉就到后台再试几次。</summary>
    private static void TryDeleteFolder(string folder)
    {
        if (!DeleteOnce(folder))
        {
            _ = Task.Run(async () =>
            {
                for (var attempt = 0; attempt < 10 && !DeleteOnce(folder); attempt++)
                {
                    await Task.Delay(500).ConfigureAwait(false);
                }
            });
        }
    }

    private static bool DeleteOnce(string folder)
    {
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true);
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
