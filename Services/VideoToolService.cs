using System.IO;
using GenshinBrowser.Constants;
using GenshinBrowser.Models;

namespace GenshinBrowser.Services;

/// <summary>
/// 视频下载要用的程序：装在哪、装没装、升级。依次找用户指定的文件夹、数据目录的 tools、完整版发布包自带的 tools。
/// 只有 yt-dlp 会自动升级（每天最多查一次），新版本先放一边，等没有任务在用时换上；用户指定的文件夹里的程序不升级。
/// 只在 UI 线程上用；有变化时发 <see cref="Changed"/>。
/// </summary>
public sealed class VideoToolService : IDisposable
{
    private readonly Func<VideoDownloadSettings> _settings;
    private readonly Action<VideoDownloadSettings> _saveSettings;
    private readonly VideoToolInstaller _installer;
    private readonly CancellationTokenSource _shutdown = new();
    private readonly HashSet<string> _pending = new();
    private Task _versionTask = Task.CompletedTask;
    private int _usageCount;

    public VideoToolService(
        string dataRoot, Func<VideoDownloadSettings> settings, Action<VideoDownloadSettings> saveSettings, VideoToolSources? sources = null)
    {
        OwnFolder = Path.Combine(dataRoot, "tools");
        _settings = settings;
        _saveSettings = saveSettings;
        _installer = new VideoToolInstaller(sources ?? VideoToolSources.Official);
        // 上次下好还没来得及换上的
        foreach (var name in new[] { VideoToolPaths.YtDlpName, VideoToolPaths.FfmpegName, VideoToolPaths.DenoName })
        {
            if (VideoToolInstaller.HasStaged(OwnFolder, name))
            {
                _pending.Add(name);
            }
        }

        Refresh();
    }

    public event EventHandler? Changed;

    /// <summary>程序自己装的组件放在这里（数据目录下）。</summary>
    public string OwnFolder { get; }

    /// <summary>完整版发布包自带的组件，标准版没有这个文件夹。</summary>
    public static string BundledFolder { get; } = Path.Combine(AppContext.BaseDirectory, "tools");

    /// <summary>要用的程序；缺 yt-dlp 或 ffmpeg 时为 null。</summary>
    public VideoToolPaths? Paths { get; private set; }

    public string YtDlpVersion { get; private set; } = string.Empty;

    /// <summary>ffmpeg 是哪天的版本（它没有版本信息，用文件日期）；没有时为 null。</summary>
    public DateTime? FfmpegDate { get; private set; }

    /// <summary>yt-dlp 用的是用户指定的文件夹里的：不升级它。</summary>
    public bool IsExternal { get; private set; }

    /// <summary>正在下载哪个组件（yt-dlp / ffmpeg / deno）；没在下时为空。</summary>
    public string BusyTool { get; private set; } = string.Empty;

    public bool IsBusy => BusyTool.Length > 0;

    public long ReceivedBytes { get; private set; }

    public long TotalBytes { get; private set; }

    /// <summary>安装、升级的日志。</summary>
    public VideoLog Log { get; } = new();

    /// <summary>重新找一遍程序在哪（换了文件夹、装好之后）。版本号在后台读，读好再发一次 <see cref="Changed"/>。</summary>
    public void Refresh()
    {
        var external = _settings().ToolsFolder;
        string[] folders = [external, OwnFolder, BundledFolder];
        Paths = VideoToolPaths.Find(folders);
        var ytDlp = VideoToolPaths.FindTool(VideoToolPaths.YtDlpName, folders);
        IsExternal = ytDlp is not null && external.Length > 0 && ytDlp == VideoToolPaths.FindTool(VideoToolPaths.YtDlpName, external);
        FfmpegDate = VideoToolPaths.FindTool(VideoToolPaths.FfmpegName, folders) is { } ffmpeg ? File.GetLastWriteTime(ffmpeg) : null;
        _versionTask = ReadVersionAsync(ytDlp);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>第一次打开新下的 exe 时杀毒软件会先扫一遍，要好几秒，不能放在界面线程上。</summary>
    private async Task ReadVersionAsync(string? ytDlp)
    {
        if (ytDlp is null)
        {
            YtDlpVersion = string.Empty;
            return;
        }

        var version = await Task.Run(() => VideoToolPaths.ReadVersion(ytDlp)).ConfigureAwait(true);
        if (!string.Equals(version, YtDlpVersion, StringComparison.Ordinal))
        {
            YtDlpVersion = version;
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>用用户指定的文件夹（空 = 用回程序自己的）。</summary>
    public void SetExternalFolder(string folder)
    {
        _saveSettings(_settings() with { ToolsFolder = folder });
        Refresh();
    }

    /// <summary>有任务要用这些程序：在 <see cref="Release"/> 之前不会换版本。等着换上的新版本在这时换。</summary>
    public VideoToolPaths? Acquire()
    {
        ActivatePending();
        if (Paths is not null)
        {
            _usageCount++;
        }

        return Paths;
    }

    public void Release()
    {
        _usageCount--;
        ActivatePending();
    }

    /// <summary>缺哪个装哪个（yt-dlp、ffmpeg）。失败抛异常；取消抛 <see cref="OperationCanceledException"/>。</summary>
    public async Task InstallMissingAsync(CancellationToken cancellationToken)
    {
        string[] folders = [_settings().ToolsFolder, OwnFolder, BundledFolder];
        if (VideoToolPaths.FindTool(VideoToolPaths.YtDlpName, folders) is null)
        {
            await InstallAsync(VideoToolPaths.YtDlpName, cancellationToken).ConfigureAwait(true);
            _saveSettings(_settings() with { LastUpdateCheckUtc = DateTime.UtcNow });
        }

        if (VideoToolPaths.FindTool(VideoToolPaths.FfmpegName, folders) is null)
        {
            await InstallAsync(VideoToolPaths.FfmpegName, cancellationToken).ConfigureAwait(true);
        }
    }

    public Task InstallDenoAsync(CancellationToken cancellationToken) => InstallAsync(VideoToolPaths.DenoName, cancellationToken);

    /// <summary>重新下一份最新的 ffmpeg（只在设置里手动点）。</summary>
    public Task UpdateFfmpegAsync(CancellationToken cancellationToken) => InstallAsync(VideoToolPaths.FfmpegName, cancellationToken);

    /// <summary>打开下载页时调用：离上次检查超过一天就在后台查一次、有新版直接下。失败只写日志，继续用旧版。</summary>
    public async Task CheckForUpdateDailyAsync()
    {
        if (Paths is null || IsExternal || IsBusy ||
            DateTime.UtcNow - _settings().LastUpdateCheckUtc < AppConfig.Video.UpdateCheckInterval)
        {
            return;
        }

        try
        {
            await UpdateYtDlpAsync(CancellationToken.None).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // 已经写进升级日志
            FileLogger.LogDebug($"yt-dlp update failed: {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>查 yt-dlp 新版并升级。返回升到了哪个版本；已经是最新时返回 null。失败抛异常。</summary>
    public async Task<string?> UpdateYtDlpAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        BeginBusy(VideoToolPaths.YtDlpName);
        try
        {
            await _versionTask.ConfigureAwait(true);
            _saveSettings(_settings() with { LastUpdateCheckUtc = DateTime.UtcNow });
            var latest = await _installer.GetLatestYtDlpVersionAsync(linked.Token).ConfigureAwait(true);
            WriteLog($"yt-dlp: installed {(YtDlpVersion.Length == 0 ? "none" : YtDlpVersion)}, latest {latest}");
            if (string.Equals(latest, YtDlpVersion, StringComparison.Ordinal))
            {
                return null;
            }

            await _installer.StageYtDlpAsync(latest, OwnFolder, CreateProgress(), WriteLog, linked.Token).ConfigureAwait(true);
            await FinishStagedAsync(VideoToolPaths.YtDlpName, linked.Token).ConfigureAwait(true);
            return latest;
        }
        catch (Exception ex)
        {
            WriteLog($"yt-dlp: {ex.GetType().Name}: {ex.Message}");
            throw;
        }
        finally
        {
            EndBusy();
        }
    }

    public void Dispose()
    {
        _shutdown.Cancel();
        _installer.Dispose();
    }

    private async Task InstallAsync(string name, CancellationToken cancellationToken)
    {
        if (name == VideoToolPaths.YtDlpName)
        {
            await UpdateYtDlpAsync(cancellationToken).ConfigureAwait(true);
            return;
        }

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _shutdown.Token);
        BeginBusy(name);
        try
        {
            await (name == VideoToolPaths.FfmpegName
                ? _installer.StageFfmpegAsync(OwnFolder, CreateProgress(), WriteLog, linked.Token)
                : _installer.StageDenoAsync(OwnFolder, CreateProgress(), WriteLog, linked.Token)).ConfigureAwait(true);
            await FinishStagedAsync(name, linked.Token).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            WriteLog($"{name}: {ex.GetType().Name}: {ex.Message}");
            throw;
        }
        finally
        {
            EndBusy();
        }
    }

    /// <summary>
    /// 换上刚解压好的。有任务在用就留到用完；没在用却换不上（杀毒正在扫新文件）时等一会儿再试几次。
    /// </summary>
    private async Task FinishStagedAsync(string name, CancellationToken cancellationToken)
    {
        _pending.Add(name);
        for (var attempt = 1; attempt <= 10 && _usageCount == 0; attempt++)
        {
            ActivatePending();
            if (!_pending.Contains(name))
            {
                return;
            }

            await Task.Delay(500, cancellationToken).ConfigureAwait(true);
        }

        // 第一次装还是换不上：算失败，不能当成装好了
        if (_usageCount == 0 && VideoToolPaths.FindTool(name, OwnFolder) is null)
        {
            throw new IOException($"Could not move the new {name} into place.");
        }
    }

    private void ActivatePending()
    {
        if (_usageCount > 0 || _pending.Count == 0)
        {
            return;
        }

        foreach (var name in _pending.ToArray())
        {
            try
            {
                VideoToolInstaller.Activate(OwnFolder, name);
                _pending.Remove(name);
                WriteLog($"{name}: activated");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                WriteLog($"{name}: not activated yet: {ex.Message}");
            }
        }

        Refresh();
    }

    private Progress<(long Received, long Total)> CreateProgress()
    {
        var lastShown = DateTime.MinValue;
        return new Progress<(long Received, long Total)>(value =>
        {
            ReceivedBytes = value.Received;
            TotalBytes = value.Total;
            if (DateTime.UtcNow - lastShown > TimeSpan.FromMilliseconds(200))
            {
                lastShown = DateTime.UtcNow;
                Changed?.Invoke(this, EventArgs.Empty);
            }
        });
    }

    private void BeginBusy(string name)
    {
        if (IsBusy)
        {
            throw new InvalidOperationException($"Already downloading {BusyTool}.");
        }

        BusyTool = name;
        ReceivedBytes = 0;
        TotalBytes = 0;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void EndBusy()
    {
        BusyTool = string.Empty;
        Changed?.Invoke(this, EventArgs.Empty);
    }

    private void WriteLog(string line) => Log.Append($"{DateTime.Now:HH:mm:ss} {line}");
}
