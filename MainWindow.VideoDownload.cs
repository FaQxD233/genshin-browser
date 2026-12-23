using GenshinBrowser.Models;
using GenshinBrowser.Services;
using GenshinBrowser.Utils;

namespace GenshinBrowser;

/// <summary>视频下载（yt-dlp + ffmpeg）和主窗的接口：设置、登录信息、任务结束的提示。</summary>
public partial class MainWindow
{
    public VideoToolService VideoTools => _videoToolService;

    public VideoDownloadService VideoDownloads => _videoDownloadService;

    public VideoDownloadSettings VideoDownloadSettings
    {
        get => _settings.VideoDownload;
        set
        {
            if (_settings.VideoDownload != value)
            {
                _settings.VideoDownload = value;
                if (!_isShuttingDown)
                {
                    QueueSettingsSave();
                }
            }
        }
    }

    /// <summary>取浏览器里访问这个网址会带上的 Cookie，写成 yt-dlp 能读的文字；没有时返回 null。只在用户打开「用程序里登录的账号」时调用。</summary>
    private async Task<string?> ExportCookiesAsync(string url)
    {
        if (BrowserView.CoreWebView2 is not { } core)
        {
            return null;
        }

        var cookies = await core.CookieManager.GetCookiesAsync(url).ConfigureAwait(true);
        return NetscapeCookies.Format(cookies.Select(cookie => new BrowserCookie(
            cookie.Domain,
            cookie.Path,
            cookie.Name,
            cookie.Value,
            cookie.IsSecure,
            cookie.IsHttpOnly,
            cookie.IsSession ? null : new DateTimeOffset(cookie.Expires.ToUniversalTime()))));
    }

    private void VideoDownloads_OnChanged(object? sender, EventArgs e) => DownloadsChanged?.Invoke(this, EventArgs.Empty);

    private void VideoDownloads_OnFinished(object? sender, DownloadItem item) => SetStatusMessage(
        LocalizationService.Format(item.State == DownloadState.Completed ? "Status.DownloadCompleted" : "Status.DownloadInterrupted", item.FileName),
        item.State == DownloadState.Completed ? StatusLevel.Success : StatusLevel.Warning);

    /// <summary>下好的视频在程序里放，不交给系统的播放器。</summary>
    private bool TryPlayDownloadedVideo(DownloadItem item)
    {
        if (!item.IsVideo || !LocalVideo.IsSupported(item.FilePath))
        {
            return false;
        }

        // 下到了分组里：和从分组里打开一样，放完接着放下一个
        var url = EntryText.TryNormalizeEntryUrl(item.FilePath, out var normalized) ? normalized : string.Empty;
        if (_groupsService.Find(item.Video!.GroupId) is { } group && GroupsService.Contains(group, url))
        {
            OpenGroupEntry(group.Id, url);
        }
        else
        {
            NavigateTo(item.FilePath);
        }

        return true;
    }
}
