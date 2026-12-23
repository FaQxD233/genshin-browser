using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using GenshinBrowser.Services;

namespace GenshinBrowser.Models;

/// <summary>
/// 单个下载任务的可观察视图模型，供下载面板绑定。
/// </summary>
public sealed class DownloadItem : INotifyPropertyChanged
{
    private long _receivedBytes;
    private long _totalBytes;
    private DownloadState _state = DownloadState.InProgress;
    private string _fileName = string.Empty;
    private string _sourceUri = string.Empty;
    private string _filePath = string.Empty;
    private bool _canCancel = true;
    private bool _canOpen;
    private bool _canOpenInFolder;
    private VideoProgress? _videoProgress;
    private string _errorText = string.Empty;
    private VideoLog? _log;
    private bool _isLogOpen;

    /// <summary>
    /// 显示用的文件名（来自下载路径或 URI）。
    /// </summary>
    public string FileName
    {
        get => _fileName;
        set => SetProperty(ref _fileName, value);
    }

    /// <summary>
    /// 原始下载地址，用于文件名兜底与展示。
    /// </summary>
    public string SourceUri
    {
        get => _sourceUri;
        set
        {
            if (SetProperty(ref _sourceUri, value ?? string.Empty))
            {
                OnPropertyChanged(nameof(CanRetry));
            }
        }
    }

    public DateTime StartedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>用 yt-dlp 下载的视频：要什么、存到哪；普通下载为 null。</summary>
    public VideoDownloadRequest? Video { get; set; }

    public bool IsVideo => Video is not null;

    /// <summary>失败的原因（视频下载），没有时为空。</summary>
    public string ErrorText
    {
        get => _errorText;
        set
        {
            if (SetProperty(ref _errorText, value))
            {
                OnPropertyChanged(nameof(HasError));
            }
        }
    }

    public bool HasError => ErrorText.Length > 0;

    /// <summary>这次运行里下载过，有日志可看。</summary>
    public bool HasLog => _log is not null;

    /// <summary>日志全文；没展开时不取，免得每条进度都拼一遍。</summary>
    public string LogText => _isLogOpen ? _log?.ToString() ?? string.Empty : string.Empty;

    public bool IsLogOpen
    {
        get => _isLogOpen;
        set
        {
            if (SetProperty(ref _isLogOpen, value))
            {
                OnPropertyChanged(nameof(LogText));
                OnPropertyChanged(nameof(LogButtonText));
            }
        }
    }

    /// <summary>「播放」（下好的视频在程序里放）或「打开」。</summary>
    public string OpenButtonText => LocalizationService.Get(IsVideo && Utils.LocalVideo.IsSupported(FilePath) ? "Downloads.Play" : "Downloads.Open");

    public string LogButtonText => LocalizationService.Get(IsLogOpen ? "Downloads.HideLog" : "Downloads.ShowLog");

    /// <summary>开始（或重新开始）下载视频：清掉上次的进度和错误，换新日志。</summary>
    internal void StartVideo(VideoLog log)
    {
        _log = log;
        _videoProgress = new VideoProgress(VideoDownloadStage.Queued, 0, 0, 0, 0);
        ErrorText = string.Empty;
        OnPropertyChanged(nameof(HasLog));
        OnPropertyChanged(nameof(LogText));
        NotifyProgress();
    }

    /// <summary>yt-dlp 报来的进度；null 表示只是日志有新内容。</summary>
    internal void ReportVideoProgress(VideoProgress? progress)
    {
        if (progress is { } value)
        {
            _videoProgress = value;
            NotifyProgress();
        }

        if (_isLogOpen)
        {
            OnPropertyChanged(nameof(LogText));
        }
    }

    public string FilePath
    {
        get => _filePath;
        set
        {
            if (SetProperty(ref _filePath, value ?? string.Empty))
            {
                RefreshAvailability();
                OnPropertyChanged(nameof(OpenButtonText));
            }
        }
    }

    public long TotalBytes
    {
        get => _totalBytes;
        set
        {
            if (SetProperty(ref _totalBytes, value))
            {
                NotifyProgress();
            }
        }
    }

    public long ReceivedBytes
    {
        get => _receivedBytes;
        set
        {
            if (SetProperty(ref _receivedBytes, value))
            {
                NotifyProgress();
            }
        }
    }

    public DownloadState State
    {
        get => _state;
        set
        {
            if (SetProperty(ref _state, value))
            {
                OnPropertyChanged(nameof(IsRunning));
                NotifyProgress();
                ReportVideoProgress(null);
                OnPropertyChanged(nameof(CanRetry));
                CanCancel = value == DownloadState.InProgress;
                RefreshAvailability();
            }
        }
    }

    /// <summary>进度条，0 到 1。视频和音频分开下，各走一遍。</summary>
    public double Progress => _videoProgress is { } video && IsRunning
        ? video.Total > 0 ? Math.Min(1, (double)video.Received / video.Total) : 0
        : TotalBytes > 0 ? (double)ReceivedBytes / TotalBytes : 0;

    /// <summary>不知道还要多久（排队、准备、合成）：进度条来回走。</summary>
    public bool IsProgressUnknown => IsRunning && (_videoProgress is { } video
        ? video.Stage is VideoDownloadStage.Parsing or VideoDownloadStage.Preparing or VideoDownloadStage.Merging
        : TotalBytes <= 0);

    public bool IsRunning => State == DownloadState.InProgress;

    /// <summary>名字下面那行：状态和大小，如「已完成，118 MB」「正在下载视频 28.6 / 66.6 MB」。</summary>
    public string StatusText
    {
        get
        {
            var size = SizeText;
            var text = size.Length == 0 ? StateText
                : IsRunning ? $"{StateText} {size}"
                : LocalizationService.Format("Downloads.StatusWithSize", StateText, size);
            return Video is { QualityText.Length: > 0 } video && !IsRunning
                ? LocalizationService.Format("Downloads.StatusWithSize", text, video.QualityText)
                : text;
        }
    }

    /// <summary>下载中的速度和剩余时间，如「3.2 MB/s，剩 12 秒」；不知道时为空。</summary>
    public string SpeedText
    {
        get
        {
            if (!IsRunning || _videoProgress is not { BytesPerSecond: > 0 } video)
            {
                return string.Empty;
            }

            var speed = FormatBytes((long)video.BytesPerSecond) + "/s";
            var left = TimeSpan.FromSeconds(Math.Min(video.SecondsLeft, 359_999));
            return left <= TimeSpan.Zero ? speed
                : left.TotalMinutes < 1 ? LocalizationService.Format("Downloads.SecondsLeft", speed, (int)left.TotalSeconds)
                : LocalizationService.Format("Downloads.MinutesLeft", speed, (int)Math.Ceiling(left.TotalMinutes));
        }
    }

    public string StateText => State switch
    {
        DownloadState.InProgress when _videoProgress is { } video => LocalizationService.Get("Downloads.Stage." + video.Stage),
        DownloadState.InProgress => LocalizationService.Get("Downloads.State.InProgress", "下载中"),
        DownloadState.Completed => LocalizationService.Get("Downloads.State.Completed", "已完成"),
        DownloadState.Canceled => LocalizationService.Get("Downloads.State.Canceled", "已取消"),
        DownloadState.Interrupted => LocalizationService.Get("Downloads.State.Interrupted", "已中断"),
        _ => string.Empty
    };

    /// <summary>
    /// 语言切换后刷新状态文案绑定。
    /// </summary>
    public void NotifyLanguageChanged()
    {
        OnPropertyChanged(nameof(LogButtonText));
        OnPropertyChanged(nameof(OpenButtonText));
        NotifyProgress();
    }

    private void NotifyProgress()
    {
        OnPropertyChanged(nameof(Progress));
        OnPropertyChanged(nameof(IsProgressUnknown));
        OnPropertyChanged(nameof(StateText));
        OnPropertyChanged(nameof(SizeText));
        OnPropertyChanged(nameof(StatusText));
        OnPropertyChanged(nameof(SpeedText));
    }

    /// <summary>已下 / 总共；下完了只有一个数，还没开始下时为空。</summary>
    public string SizeText
    {
        get
        {
            var (received, total) = _videoProgress is { } video && IsRunning ? (video.Received, video.Total) : (ReceivedBytes, TotalBytes);
            if (State == DownloadState.Completed)
            {
                return FormatBytes(Math.Max(received, total));
            }

            return received <= 0 && (total <= 0 || IsVideo) ? string.Empty
                : total <= 0 ? FormatBytes(received)
                : $"{FormatBytes(received)} / {FormatBytes(total)}";
        }
    }

    public bool CanCancel
    {
        get => _canCancel;
        private set => SetProperty(ref _canCancel, value);
    }

    public bool CanOpen
    {
        get => _canOpen;
        private set => SetProperty(ref _canOpen, value);
    }

    public bool CanOpenInFolder
    {
        get => _canOpenInFolder;
        private set => SetProperty(ref _canOpenInFolder, value);
    }

    public bool CanRetry =>
        State is DownloadState.Canceled or DownloadState.Interrupted &&
        Utils.EntryText.TryValidateHttpUrl(SourceUri, out _);

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? propertyName = null)
    {
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }

    private bool SetProperty<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return false;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
        return true;
    }

    private void RefreshAvailability()
    {
        CanOpen = State == DownloadState.Completed && File.Exists(FilePath);
        var directory = Path.GetDirectoryName(FilePath);
        CanOpenInFolder = State != DownloadState.Canceled &&
                          !string.IsNullOrEmpty(directory) &&
                          Directory.Exists(directory);
    }

    internal static string FormatBytes(long bytes)
    {
        if (bytes < 0)
        {
            return "0 B";
        }

        return bytes switch
        {
            < 1024 => $"{bytes} B",
            < 1024 * 1024 => $"{bytes / 1024.0:F1} KB",
            < 1024L * 1024 * 1024 => $"{bytes / (1024.0 * 1024):F1} MB",
            _ => $"{bytes / (1024.0 * 1024 * 1024):F2} GB"
        };
    }
}

public enum DownloadState
{
    InProgress,
    Completed,
    Canceled,
    Interrupted
}
