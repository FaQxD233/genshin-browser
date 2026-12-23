using System.IO;
using GenshinBrowser.Models;
using GenshinBrowser.Services;
using GenshinBrowser.Utils;
using GenshinBrowser.Windows;

namespace GenshinBrowser.ViewModels;

/// <summary>下载页上面那块面板走到哪一步。</summary>
public enum VideoPanelStep
{
    Closed,

    /// <summary>还没有 yt-dlp 和 ffmpeg：说明从哪下、多大，等用户点。</summary>
    NeedTools,

    /// <summary>下 YouTube：问要不要装 deno。</summary>
    AskDeno,

    /// <summary>正在下载组件。</summary>
    Installing,

    /// <summary>正在解析网页。</summary>
    Parsing,

    /// <summary>选清晰度、编码、存到哪。</summary>
    Choosing,

    /// <summary>出错了，可以重试。</summary>
    Failed,
}

/// <summary>分 P 视频下载哪些。</summary>
public enum VideoPartMode
{
    /// <summary>只下打开的这一 P。</summary>
    Current,

    /// <summary>全部，文件夹里已有的跳过。</summary>
    All,

    /// <summary>自己挑。</summary>
    Pick,
}

/// <summary>面板里能点的一项：清晰度、编码、下载哪些分 P。</summary>
public sealed record VideoOption(string Text, bool IsSelected, RelayCommand SelectCommand);

/// <summary>
/// 「下载视频」：点了以后在下载页上面出现的面板（装组件 → 解析 → 选清晰度和位置 → 开始），以及设置里的「下载组件」一行。
/// </summary>
public sealed class VideoDownloadViewModel : ViewModelBase, IDisposable
{
    private readonly IControlBrowser _browser;
    private readonly VideoToolService _tools;
    private readonly GroupsService _groups;
    private readonly Action<string, StatusLevel> _notify;
    private VideoPanelStep _step;
    // 要下载的视频；多于一个就是批量，不先解析，选好要求后一起排队
    private IReadOnlyList<(string Url, string Title)> _targets = [];
    private string _error = string.Empty;
    private CancellationTokenSource? _work;
    private VideoInfo? _info;
    private VideoChoice? _choice;
    private bool _audioOnly;
    // 这个视频的全部分 P；不分 P、读不到时为空。换登录状态会重新解析，同一个视频的选择要留着
    private IReadOnlyList<VideoPartViewModel> _parts = [];
    private string _partsVideoId = string.Empty;
    private VideoPartMode _partMode;
    private VideoLog _log = new();
    private bool _isLogOpen;
    private bool _isToolLogOpen;

    // 批量时各视频有哪些档位还不知道，列常见的
    private static readonly int[] BatchQualities = [2160, 1440, 1080, 720, 480, 360];
    private static readonly string[] BatchCodecs = [VideoInfo.H264, "HEVC", "AV1"];

    internal VideoDownloadViewModel(IControlBrowser browser, Action<string, StatusLevel> notify)
    {
        _browser = browser;
        _tools = browser.VideoTools;
        _groups = browser.Groups;
        _notify = notify;
        CloseCommand = new RelayCommand(Close);
        InstallCommand = new RelayCommand(() => _ = InstallAsync());
        SkipDenoCommand = new RelayCommand(SkipDeno);
        RetryCommand = new RelayCommand(() => Open(_targets));
        StartCommand = new RelayCommand(Start);
        ToggleLogCommand = new RelayCommand(() => IsLogOpen = !IsLogOpen);
        ToggleToolLogCommand = new RelayCommand(() => IsToolLogOpen = !IsToolLogOpen);
        UpdateToolsCommand = new RelayCommand(() => _ = UpdateToolsAsync());
        SelectAllPartsCommand = new RelayCommand(() => SelectParts(true));
        SelectNoPartsCommand = new RelayCommand(() => SelectParts(false));
        _tools.Changed += Tools_OnChanged;
        _groups.Changed += Groups_OnChanged;
    }

    public RelayCommand CloseCommand { get; }

    /// <summary>「下载组件」/「安装 deno」。</summary>
    public RelayCommand InstallCommand { get; }

    public RelayCommand SkipDenoCommand { get; }

    public RelayCommand RetryCommand { get; }

    public RelayCommand StartCommand { get; }

    public RelayCommand ToggleLogCommand { get; }

    public RelayCommand ToggleToolLogCommand { get; }

    /// <summary>设置里的「检查更新」；还没装时是「安装」。</summary>
    public RelayCommand UpdateToolsCommand { get; }

    public RelayCommand SelectAllPartsCommand { get; }

    public RelayCommand SelectNoPartsCommand { get; }

    public VideoPanelStep Step
    {
        get => _step;
        private set
        {
            _step = value;
            foreach (var name in new[]
                     {
                         nameof(Step), nameof(IsOpen), nameof(IsNeedTools), nameof(IsAskDeno), nameof(IsWorking), nameof(IsChoosing), nameof(IsFailed),
                         nameof(CanToggleLog), nameof(IsBatch), nameof(IsSingle), nameof(HeaderText), nameof(HeaderTooltip), nameof(WorkText), nameof(IsWorkProgressUnknown), nameof(WorkProgress),
                     })
            {
                OnPropertyChanged(name);
            }
        }
    }

    public bool IsOpen => _step != VideoPanelStep.Closed;

    public bool IsNeedTools => _step == VideoPanelStep.NeedTools;

    public bool IsAskDeno => _step == VideoPanelStep.AskDeno;

    public bool IsWorking => _step is VideoPanelStep.Installing or VideoPanelStep.Parsing;

    public bool IsChoosing => _step == VideoPanelStep.Choosing;

    public bool IsFailed => _step == VideoPanelStep.Failed;

    /// <summary>一次下好几个（从列表里多选来的）。</summary>
    public bool IsBatch => _targets.Count > 1;

    public bool IsSingle => !IsBatch;

    private string PageUrl => _targets.Count > 0 ? _targets[0].Url : string.Empty;

    /// <summary>面板标题：解析出来以后是视频标题，之前是网址；批量时是有几个。</summary>
    public string HeaderText => IsBatch ? LocalizationService.Format("VideoDownload.ManyVideos", _targets.Count)
        : IsChoosing && _info is not null ? _info.Title
        : EntryText.ToDisplayUrl(PageUrl);

    /// <summary>批量时列出是哪几个，太多就只列前面的。</summary>
    public string? HeaderTooltip => IsBatch
        ? string.Join(Environment.NewLine, _targets.Take(20).Select(video => video.Title)) + (_targets.Count > 20 ? Environment.NewLine + "..." : string.Empty)
        : null;

    public string NeedToolsText => LocalizationService.Format("VideoDownload.NeedTools", _tools.OwnFolder);

    public string WorkText => _step == VideoPanelStep.Installing
        ? DescribeToolDownload()
        : LocalizationService.Get("VideoDownload.Parsing");

    public bool IsWorkProgressUnknown => _step == VideoPanelStep.Parsing || _tools.TotalBytes <= 0;

    public double WorkProgress => _tools.TotalBytes > 0 ? (double)_tools.ReceivedBytes / _tools.TotalBytes : 0;

    public string ErrorText => _error;

    /// <summary>解析过程有日志可看（下载组件的日志在设置里）。</summary>
    public bool CanToggleLog => !IsBatch && _step is VideoPanelStep.Parsing or VideoPanelStep.Choosing or VideoPanelStep.Failed;

    public bool IsLogOpen
    {
        get => _isLogOpen;
        private set
        {
            if (SetProperty(ref _isLogOpen, value))
            {
                OnPropertyChanged(nameof(LogButtonText));
                _ = RefreshLogAsync();
            }
        }
    }

    public string LogText => _isLogOpen ? _log.ToString() : string.Empty;

    public string LogButtonText => LocalizationService.Get(IsLogOpen ? "Downloads.HideLog" : "Downloads.ShowLog");

    /// <summary>能选的清晰度，从高到低，最后是仅音频。有 360P 以上的就不列更低的。</summary>
    public IReadOnlyList<VideoOption> Qualities
    {
        get
        {
            if (_info is null && !IsBatch)
            {
                return [];
            }

            var qualities = _info is null ? BatchQualities
                : _info.Videos.Select(choice => choice.Quality).Distinct().Where((quality, index) => index == 0 || quality >= 360);
            var selected = _info is null ? BatchPreference.Quality : _choice?.Quality;
            var options = qualities.Select(quality => new VideoOption(
                VideoInfo.DescribeQuality(quality), !IsAudioOnly && quality == selected, new RelayCommand(() => SelectQuality(quality)))).ToList();
            if (_info is null || _info.Audio is not null)
            {
                options.Add(new VideoOption(LocalizationService.Get("VideoDownload.AudioOnly"), IsAudioOnly, new RelayCommand(SelectAudio)));
            }

            return options;
        }
    }

    public IReadOnlyList<VideoOption> Codecs
    {
        get
        {
            if (IsAudioOnly || (_info is null && !IsBatch))
            {
                return [];
            }

            var codecs = _info is null ? BatchCodecs
                : _info.Videos.Where(choice => choice.Quality == _choice?.Quality && choice.Codec.Length > 0).Select(choice => choice.Codec);
            var selected = _info is null ? BatchPreference.Codec : _choice?.Codec;
            return codecs.Select(codec => new VideoOption(codec, codec == selected, new RelayCommand(() => SelectCodec(codec)))).ToList();
        }
    }

    private bool IsAudioOnly => IsBatch ? Settings.AudioOnly : _audioOnly;

    /// <summary>批量时要什么：上次的选择，换算到列出来的几档里。</summary>
    private VideoPreference BatchPreference => new(
        BatchQualities.FirstOrDefault(quality => quality <= Settings.Quality, BatchQualities[^1]),
        BatchCodecs.Contains(Settings.Codec) ? Settings.Codec : VideoInfo.H264,
        Settings.AudioOnly);

    public bool HasCodecs => Codecs.Count > 0;

    public string ChoiceSizeText
    {
        get
        {
            if ((_audioOnly ? _info?.Audio : _choice) is not { Size: > 0 } choice)
            {
                return LocalizationService.Get("VideoDownload.SizeUnknown");
            }

            if (!IsMultiPart)
            {
                return LocalizationService.Format("VideoDownload.About", DownloadItem.FormatBytes(choice.Size));
            }

            // 别的分 P 还没解析，按这一 P 的码率和各自的时长估
            var seconds = ChosenParts.Sum(part => part.Part.Duration);
            return _info!.Duration > 0 && seconds > 0
                ? LocalizationService.Format("VideoDownload.PartsEstimate", DownloadItem.FormatBytes((long)(choice.Size / _info.Duration * seconds)))
                : LocalizationService.Get("VideoDownload.SizeUnknown");
        }
    }

    public IReadOnlyList<VideoPartViewModel> Parts => _parts;

    /// <summary>有好几个分 P 可选。</summary>
    public bool HasParts => IsSingle && _parts.Count > 1;

    public bool IsPickingParts => HasParts && _partMode == VideoPartMode.Pick;

    /// <summary>「只下 P04 | 全部 23 个 | 挑选」。</summary>
    public IReadOnlyList<VideoOption> PartOptions => !HasParts || _info?.Series is not { } series ? [] :
    [
        CreatePartOption(LocalizationService.Format("VideoDownload.PartCurrent", series.Number.ToString("00")), VideoPartMode.Current),
        CreatePartOption(LocalizationService.Format("VideoDownload.PartAll", _parts.Count), VideoPartMode.All),
        CreatePartOption(LocalizationService.Get("VideoDownload.PartPick"), VideoPartMode.Pick),
    ];

    public string PartsSelectedText => LocalizationService.Format("VideoDownload.PartsSelected", _parts.Count(part => part.IsSelected));

    /// <summary>要下的分 P；只下当前这一个时为空，走已经解析好的那条路。</summary>
    private IReadOnlyList<VideoPartViewModel> ChosenParts => !HasParts ? [] : _partMode switch
    {
        VideoPartMode.All => _parts.Where(part => !part.IsExisting).ToList(),
        VideoPartMode.Pick => _parts.Where(part => part.IsSelected).ToList(),
        _ => [],
    };

    /// <summary>不只是下当前这一 P：要排队逐个解析。</summary>
    private bool IsMultiPart => HasParts && _partMode != VideoPartMode.Current;

    /// <summary>「开始下载」，好几个时带上个数。</summary>
    public string StartText
    {
        get
        {
            var text = LocalizationService.Get("VideoDownload.Start");
            var count = IsBatch ? _targets.Count : ChosenParts.Count;
            return count > 1 ? LocalizationService.Format("Context.WithCount", text, count) : text;
        }
    }

    /// <summary>下载时带上程序里登录的账号；改了要重新解析，才看得到会员才有的清晰度。</summary>
    public bool UseLogin
    {
        get => Settings.UseLogin;
        set
        {
            if (Settings.UseLogin != value)
            {
                _browser.VideoDownloadSettings = Settings with { UseLogin = value };
                OnPropertyChanged();
                if (IsChoosing && !IsBatch)
                {
                    Open(_targets);
                }
            }
        }
    }

    /// <summary>能不能用大标题当分组名：分 P 视频，或批量（里面有没有分 P 的要解析了才知道）。</summary>
    public bool CanGroupByTitle => IsBatch || _info?.SeriesTitle is not null;

    public bool IsGroupingByTitle => CanGroupByTitle && Settings.GroupByTitle;

    /// <summary>用大标题当分组名的那个选项叫什么。</summary>
    public string GroupByTitleText => _info?.SeriesTitle is { } series
        ? LocalizationService.Format(
            "VideoDownload.ToGroup", SeriesGroup?.Name ?? VideoDownloadService.GetSeriesGroupName(series))
        : LocalizationService.Get("VideoDownload.GroupByTitle");

    /// <summary>已经有的、以这个大标题命名的分组；还没有时为 null，开始下载时再建。</summary>
    public VideoGroup? SeriesGroup => _info?.SeriesTitle is { } series ? _browser.VideoDownloads.FindSeriesGroup(series, SaveFolder) : null;

    /// <summary>选中的分组；null = 只存到文件夹，或分组还没建。</summary>
    public VideoGroup? TargetGroup => IsGroupingByTitle ? SeriesGroup : _groups.Find(Settings.GroupId);

    /// <summary>「下载到」按钮上的字。</summary>
    public string TargetText => IsGroupingByTitle ? GroupByTitleText
        : TargetGroup is { } group ? LocalizationService.Format("VideoDownload.ToGroup", group.Name)
        : LocalizationService.Get("VideoDownload.ToFolder");

    /// <summary>一次下好几个时的说明：没有选中的那一档怎么办；按大标题分组时不分 P 的去哪；全部分 P 时跳过几个。</summary>
    public string BatchNote => LocalizationService.Get("VideoDownload.ManyNote") +
        (IsBatch && IsGroupingByTitle ? LocalizationService.Get("VideoDownload.GroupByTitleNote") : string.Empty) +
        (IsMultiPart && _partMode == VideoPartMode.All && _parts.Count(part => part.IsExisting) is > 0 and var existing
            ? LocalizationService.Format("VideoDownload.PartsSkipped", existing)
            : string.Empty);

    public bool HasBatchNote => IsBatch || IsMultiPart;

    /// <summary>会存进哪个文件夹：分组关联的；分组还没关联时是保存位置下的同名文件夹；只存到文件夹时就是保存位置。</summary>
    public string TargetFolder => TargetGroup switch
    {
        null when IsGroupingByTitle && _info?.SeriesTitle is { } series => VideoDownloadService.GetSeriesFolder(series, SaveFolder),
        null => SaveFolder,
        { Folder.Length: > 0 } group => group.Folder,
        var group => Path.Combine(SaveFolder, YtDlp.ToFileName(group.Name)),
    };

    /// <summary>设置里「下载组件」那行的说明。</summary>
    public string ToolsText
    {
        get
        {
            if (_tools.IsBusy)
            {
                return DescribeToolDownload();
            }

            var version = _tools.YtDlpVersion;
            // 2026.12.22.232701 只显示到日期
            var shown = string.Join('.', version.Split('.').Take(3));
            return _tools.Paths is null ? LocalizationService.Get("VideoTools.NotInstalled")
                : LocalizationService.Format(_tools.IsExternal ? "VideoTools.External" : "VideoTools.Installed", shown);
        }
    }

    public string ToolsTooltip => _tools.Paths is { } paths
        ? string.Join(Environment.NewLine, new[]
        {
            $"yt-dlp {_tools.YtDlpVersion}  {paths.YtDlp}",
            $"ffmpeg {_tools.FfmpegDate:yyyy-MM-dd}  {paths.FfmpegFolder}",
            paths.Deno is null ? string.Empty : $"deno  {paths.Deno}",
        }.Where(line => line.Length > 0))
        : LocalizationService.Get("VideoTools.Tooltip");

    public string UpdateToolsText => LocalizationService.Get(_tools.Paths is null ? "VideoTools.Install" : "VideoTools.CheckUpdate");

    /// <summary>用户指定的文件夹里的程序不升级；正在下时也不能再点。</summary>
    public bool CanUpdateTools => !_tools.IsBusy && !(_tools.Paths is not null && _tools.IsExternal);

    public bool HasExternalFolder => Settings.ToolsFolder.Length > 0;

    public bool CanUpdateFfmpeg => !_tools.IsBusy && _tools.Paths is not null;

    public bool IsToolLogOpen
    {
        get => _isToolLogOpen;
        private set
        {
            if (SetProperty(ref _isToolLogOpen, value))
            {
                OnPropertyChanged(nameof(ToolLogText));
            }
        }
    }

    public string ToolLogText => !_isToolLogOpen ? string.Empty
        : _tools.Log.ToString() is { Length: > 0 } text ? text
        : LocalizationService.Get("VideoTools.EmptyLog");

    private VideoDownloadSettings Settings => _browser.VideoDownloadSettings;

    private string SaveFolder => Settings.SaveFolder is { Length: > 0 } folder ? folder : KnownFolders.Downloads;

    /// <summary>「下载视频」：下载一个网页里的。</summary>
    public void Open(string address) => Open([(address, string.Empty)]);

    /// <summary>「下载视频」：先看组件齐不齐；只有一个就解析它，好几个就直接选要求。本地视频等不是网页的跳过。</summary>
    public void Open(IReadOnlyList<(string Url, string Title)> videos)
    {
        var targets = videos
            .Select(video => (Url: EntryText.TryNormalizeHttpUrl(video.Url, out var url) ? url : string.Empty, video.Title))
            .Where(video => video.Url.Length > 0)
            .ToList();
        if (targets.Count == 0)
        {
            _notify(LocalizationService.Get("Status.VideoNeedsWebPage"), StatusLevel.Warning);
            return;
        }

        CancelWork();
        _targets = targets;
        _info = null;
        if (_tools.Paths is null)
        {
            Step = VideoPanelStep.NeedTools;
            OnPropertyChanged(nameof(NeedToolsText));
        }
        else if (targets.Exists(video => IsYoutube(video.Url)) && _tools.Paths.Deno is null && !Settings.DenoDeclined)
        {
            Step = VideoPanelStep.AskDeno;
        }
        else if (IsBatch)
        {
            IsLogOpen = false;
            Step = VideoPanelStep.Choosing;
            NotifyChoiceChanged();
            NotifyTargetChanged();
        }
        else
        {
            _ = ParseAsync();
        }
    }

    public void Close()
    {
        CancelWork();
        Step = VideoPanelStep.Closed;
        _info = null;
        SetParts(series: null, parts: []);
        IsLogOpen = false;
    }

    public void Dispose()
    {
        CancelWork();
        _tools.Changed -= Tools_OnChanged;
        _groups.Changed -= Groups_OnChanged;
    }

    /// <summary>切到下载页时调用：每天最多查一次 yt-dlp 更新。</summary>
    internal void CheckForUpdateDaily() => _ = _tools.CheckForUpdateDailyAsync();

    /// <summary>选下载到哪个分组；null = 只存到文件夹。</summary>
    internal void SelectTarget(VideoGroup? group)
    {
        _browser.VideoDownloadSettings = Settings with
        {
            GroupId = group?.Id ?? string.Empty,
            // 有「用大标题」这个选项时却选了别的：以后的分 P 视频也不用它
            GroupByTitle = Settings.GroupByTitle && !CanGroupByTitle,
        };
        NotifyTargetChanged();
    }

    /// <summary>选用大标题当分组名。</summary>
    internal void SelectGroupByTitle()
    {
        _browser.VideoDownloadSettings = Settings with { GroupByTitle = true };
        NotifyTargetChanged();
    }

    /// <summary>换存放位置：选了分组时换它关联的文件夹，否则换保存位置。</summary>
    internal void ChangeTargetFolder(string folder)
    {
        if (TargetGroup is { } group)
        {
            _groups.SetFolder(group, folder);
        }
        else
        {
            _browser.VideoDownloadSettings = Settings with { SaveFolder = folder };
        }

        NotifyTargetChanged();
    }

    /// <summary>用已有的文件夹里的 yt-dlp 和 ffmpeg；里面没有时提示。空 = 用回程序自己的。</summary>
    internal void UseToolsFolder(string folder)
    {
        if (folder.Length > 0 && VideoToolPaths.Find(folder) is null)
        {
            _notify(LocalizationService.Get("Status.VideoToolsNotFound"), StatusLevel.Warning);
            return;
        }

        _tools.SetExternalFolder(folder);
        _notify(LocalizationService.Get(folder.Length > 0 ? "Toast.VideoToolsExternal" : "Toast.VideoToolsOwn"), StatusLevel.Success);
        if (IsNeedTools && _tools.Paths is not null)
        {
            Open(_targets);
        }
    }

    internal async Task UpdateFfmpegAsync()
    {
        if (await RunToolWorkAsync(_tools.UpdateFfmpegAsync(CancellationToken.None)).ConfigureAwait(true))
        {
            _notify(LocalizationService.Get("Toast.FfmpegUpdated"), StatusLevel.Success);
        }
    }

    internal void RefreshTexts()
    {
        // 面板里的文字都是现算的，全部重新取一遍
        OnPropertyChanged(string.Empty);
    }

    private static bool IsYoutube(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
        (uri.Host.EndsWith("youtube.com", StringComparison.OrdinalIgnoreCase) || uri.Host.Equals("youtu.be", StringComparison.OrdinalIgnoreCase));

    private async Task InstallAsync()
    {
        var isDeno = _step == VideoPanelStep.AskDeno;
        var cancellation = BeginWork();
        Step = VideoPanelStep.Installing;
        try
        {
            await (isDeno ? _tools.InstallDenoAsync(cancellation.Token) : _tools.InstallMissingAsync(cancellation.Token)).ConfigureAwait(true);
            if (!cancellation.IsCancellationRequested)
            {
                Open(_targets);
            }
        }
        catch (Exception ex)
        {
            if (!cancellation.IsCancellationRequested)
            {
                FileLogger.LogException(ex, "Install video tools");
                Fail(LocalizationService.Format("VideoDownload.InstallFailed", ex.Message));
            }
        }
    }

    private void SkipDeno()
    {
        _browser.VideoDownloadSettings = Settings with { DenoDeclined = true };
        Open(_targets);
    }

    private async Task ParseAsync()
    {
        var cancellation = BeginWork();
        _log = new VideoLog();
        Step = VideoPanelStep.Parsing;
        _ = RefreshLogAsync();
        try
        {
            var info = await _browser.VideoDownloads.ParseAsync(PageUrl, Settings.UseLogin, _log, cancellation.Token).ConfigureAwait(true);
            if (cancellation.IsCancellationRequested)
            {
                return;
            }

            var parts = await ReadPartsAsync(info, cancellation.Token).ConfigureAwait(true);
            if (cancellation.IsCancellationRequested)
            {
                return;
            }

            _info = info;
            SetParts(info.Series, parts);
            _choice = info.Pick(Settings.Quality, Settings.Codec);
            _audioOnly = _choice is null || (Settings.AudioOnly && info.Audio is not null);
            Step = VideoPanelStep.Choosing;
            NotifyChoiceChanged();
            NotifyTargetChanged();
        }
        catch (VideoParseException ex)
        {
            if (!cancellation.IsCancellationRequested)
            {
                Fail(ex.Message);
            }
        }
        catch (Exception ex)
        {
            if (!cancellation.IsCancellationRequested)
            {
                FileLogger.LogException(ex, "Parse video page");
                Fail(LocalizationService.Format("VideoDownload.StartFailed", ex.Message));
            }
        }

        OnPropertyChanged(nameof(LogText));
    }

    /// <summary>分 P 视频顺便读一下全部分 P 的名字；读不到就只能下当前这一 P，写进日志。</summary>
    private async Task<IReadOnlyList<VideoPart>> ReadPartsAsync(VideoInfo info, CancellationToken cancellationToken)
    {
        if (info.Series is not { } series)
        {
            return [];
        }

        try
        {
            return await BilibiliParts.ReadAsync(series.VideoId, cancellationToken).ConfigureAwait(true);
        }
        catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or OperationCanceledException or System.Text.Json.JsonException)
        {
            _log.Append($"Part list: {ex.GetType().Name}: {ex.Message}");
            return [];
        }
    }

    private void SetParts(SeriesPart? series, IReadOnlyList<VideoPart> parts)
    {
        // 换登录状态后重新解析的还是同一个视频：选好的留着
        if (series is not null && series.VideoId == _partsVideoId && parts.Count == _parts.Count)
        {
            return;
        }

        _partMode = VideoPartMode.Current;
        _partsVideoId = series?.VideoId ?? string.Empty;
        _parts = series is null
            ? []
            : parts.Select(part => new VideoPartViewModel(
                part, VideoInfo.FormatPartTitle(series.SeriesTitle, part.Number, part.Name), NotifyPartsChanged)).ToList();
    }

    private VideoOption CreatePartOption(string text, VideoPartMode mode) => new(text, _partMode == mode, new RelayCommand(() =>
    {
        if (mode == VideoPartMode.Pick && _parts.All(part => !part.IsSelected))
        {
            // 从当前这一 P 开始挑
            _parts.First(part => part.Part.Number == _info?.Series?.Number || part == _parts[^1]).IsSelected = true;
        }

        _partMode = mode;
        NotifyPartsChanged();
    }));

    private void SelectParts(bool selected)
    {
        foreach (var part in _parts)
        {
            part.IsSelected = selected;
        }
    }

    /// <summary>看目标文件夹里已经有哪些分 P。</summary>
    private void RefreshExistingParts()
    {
        if (!IsChoosing || !HasParts)
        {
            return;
        }

        var existing = _browser.VideoDownloads.GetExistingNames(TargetFolder);
        foreach (var part in _parts)
        {
            part.IsExisting = existing.Contains(YtDlp.ToFileName(part.Title));
        }
    }

    private void NotifyPartsChanged()
    {
        foreach (var name in new[]
                 {
                     nameof(Parts), nameof(HasParts), nameof(IsPickingParts), nameof(PartOptions), nameof(PartsSelectedText),
                     nameof(StartText), nameof(HasBatchNote), nameof(BatchNote), nameof(ChoiceSizeText),
                 })
        {
            OnPropertyChanged(name);
        }
    }

    /// <summary>展开着日志时，解析过程中隔一会儿刷新一次。</summary>
    private async Task RefreshLogAsync()
    {
        var log = _log;
        do
        {
            OnPropertyChanged(nameof(LogText));
            await Task.Delay(300).ConfigureAwait(true);
        }
        while (_isLogOpen && _step == VideoPanelStep.Parsing && ReferenceEquals(log, _log));
    }

    private void Fail(string message)
    {
        _error = message;
        OnPropertyChanged(nameof(ErrorText));
        Step = VideoPanelStep.Failed;
    }

    private void SelectQuality(int quality)
    {
        _audioOnly = false;
        _choice = _info?.Pick(quality, Settings.Codec);
        _browser.VideoDownloadSettings = Settings with { Quality = quality, AudioOnly = false };
        NotifyChoiceChanged();
    }

    private void SelectCodec(string codec)
    {
        _choice = _choice is null ? null : _info?.Pick(_choice.Quality, codec);
        _browser.VideoDownloadSettings = Settings with { Codec = codec };
        NotifyChoiceChanged();
    }

    private void SelectAudio()
    {
        _audioOnly = true;
        _browser.VideoDownloadSettings = Settings with { AudioOnly = true };
        NotifyChoiceChanged();
    }

    private void Start()
    {
        var folder = TargetFolder;
        var group = TargetGroup;
        var parts = ChosenParts;
        if (IsMultiPart && parts.Count == 0)
        {
            _notify(
                LocalizationService.Get(_partMode == VideoPartMode.All ? "Status.AllPartsExist" : "Status.NoPartsSelected"),
                StatusLevel.Warning);
            return;
        }

        try
        {
            if (IsBatch)
            {
                _browser.VideoDownloads.StartMany(
                    _targets, BatchPreference, folder, group?.Id ?? string.Empty, IsGroupingByTitle, Settings.UseLogin);
            }
            else if (_info is { } info && (_audioOnly ? info.Audio : _choice) is { } choice)
            {
                if (IsGroupingByTitle)
                {
                    (folder, group) = _browser.VideoDownloads.PrepareSeriesGroup(info.SeriesTitle!, SaveFolder);
                }

                if (IsMultiPart)
                {
                    _browser.VideoDownloads.StartMany(
                        parts.Select(part => (BilibiliParts.GetPageUrl(info.Series!.VideoId, part.Part.Number), part.Title)).ToList(),
                        new VideoPreference(choice.Quality > 0 ? choice.Quality : Settings.Quality, _audioOnly ? Settings.Codec : choice.Codec, _audioOnly),
                        folder, group?.Id ?? string.Empty, groupByTitle: false, Settings.UseLogin);
                }
                else
                {
                    _browser.VideoDownloads.Start(info, choice, folder, group?.Id ?? string.Empty, Settings.UseLogin);
                }
            }
            else
            {
                return;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FileLogger.LogException(ex, "Create video folder");
            _notify(LocalizationService.Format("Status.VideoFolderFailed", folder), StatusLevel.Warning);
            return;
        }

        // 第一次下载到这个分组：记下它的文件夹
        if (group is { Folder.Length: 0 })
        {
            _groups.SetFolder(group, folder);
        }

        Close();
    }

    private async Task UpdateToolsAsync()
    {
        if (_tools.Paths is null)
        {
            await RunToolWorkAsync(_tools.InstallMissingAsync(CancellationToken.None)).ConfigureAwait(true);
            return;
        }

        string? updated = null;
        if (await RunToolWorkAsync(UpdateAsync()).ConfigureAwait(true))
        {
            _notify(
                updated is null
                    ? LocalizationService.Get("Toast.YtDlpUpToDate")
                    : LocalizationService.Format("Toast.YtDlpUpdated", updated),
                StatusLevel.Success);
        }

        async Task UpdateAsync() => updated = await _tools.UpdateYtDlpAsync(CancellationToken.None).ConfigureAwait(true);
    }

    /// <summary>设置里点的下载、升级：失败时提示。</summary>
    private async Task<bool> RunToolWorkAsync(Task work)
    {
        try
        {
            await work.ConfigureAwait(true);
            return true;
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Update video tools");
            _notify(LocalizationService.Format("VideoDownload.InstallFailed", ex.Message), StatusLevel.Error);
            return false;
        }
    }

    private string DescribeToolDownload() => _tools.TotalBytes > 0
        ? LocalizationService.Format(
            "VideoTools.Downloading", _tools.BusyTool, DownloadItem.FormatBytes(_tools.ReceivedBytes), DownloadItem.FormatBytes(_tools.TotalBytes))
        : LocalizationService.Format("VideoTools.Checking", _tools.BusyTool);

    private CancellationTokenSource BeginWork()
    {
        CancelWork();
        return _work = new CancellationTokenSource();
    }

    private void CancelWork()
    {
        // 不释放：正在跑的那次还拿着它的 Token
        _work?.Cancel();
        _work = null;
    }

    private void Tools_OnChanged(object? sender, EventArgs e)
    {
        foreach (var name in new[]
                 {
                     nameof(ToolsText), nameof(ToolsTooltip), nameof(UpdateToolsText), nameof(CanUpdateTools), nameof(CanUpdateFfmpeg),
                     nameof(HasExternalFolder), nameof(ToolLogText), nameof(WorkText), nameof(WorkProgress), nameof(IsWorkProgressUnknown),
                 })
        {
            OnPropertyChanged(name);
        }
    }

    private void Groups_OnChanged(object? sender, EventArgs e) => NotifyTargetChanged();

    private void NotifyTargetChanged()
    {
        OnPropertyChanged(nameof(TargetGroup));
        OnPropertyChanged(nameof(TargetText));
        OnPropertyChanged(nameof(TargetFolder));
        RefreshExistingParts();
        NotifyPartsChanged();
    }

    private void NotifyChoiceChanged()
    {
        OnPropertyChanged(nameof(Qualities));
        OnPropertyChanged(nameof(Codecs));
        OnPropertyChanged(nameof(HasCodecs));
        OnPropertyChanged(nameof(ChoiceSizeText));
    }
}
