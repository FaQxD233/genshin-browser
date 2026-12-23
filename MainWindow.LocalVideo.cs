using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using GenshinBrowser.Models;
using GenshinBrowser.Services;
using GenshinBrowser.Utils;
using Microsoft.Web.WebView2.Core;

namespace GenshinBrowser;

/// <summary>
/// 本地视频：在程序自带的播放页里放（直接打开文件时 mov 会变成下载、有的 mkv 放不出来）。
/// 播放页由 <see cref="BrowserView_OnWebResourceRequested"/> 应答；视频所在文件夹只在播放页开着时映射成
/// <see cref="LocalVideo.FilesHost"/>，离开就撤销，其它网页读不到本地文件。
/// </summary>
public partial class MainWindow
{
    private bool _localVideoFolderMapped;

    private static readonly Lazy<string> PlayerPageTemplate = new(() =>
    {
        using var stream = typeof(MainWindow).Assembly.GetManifestResourceStream("GenshinBrowser.Player.html")
                           ?? throw new InvalidOperationException("The embedded player page is missing.");
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    });

    /// <summary>打开本地视频；格式不支持、文件不在时提示，不离开当前页，返回 false。</summary>
    private bool OpenLocalVideo(string path)
    {
        if (!LocalVideo.IsSupported(path))
        {
            SetStatusMessage(
                LocalizationService.Format("Status.LocalVideoUnsupported", string.Join(" ", LocalVideo.Extensions)),
                StatusLevel.Warning);
            return false;
        }

        if (!File.Exists(path))
        {
            SetStatusMessage(LocalizationService.Format("Status.LocalVideoMissing", path), StatusLevel.Warning);
            return false;
        }

        NavigateToPage(GetPageUrl(path), path);
        return true;
    }

    /// <summary>
    /// 一个地址（网址、本地路径或 file:/// 条目）对应浏览器要打开的网址：本地视频换成播放页；
    /// 是上次记下进度的那个视频时带上 t= 接着放。
    /// </summary>
    private string GetPageUrl(string address)
    {
        var seconds = GetRememberedSeconds(address);
        return LocalVideo.TryGetPath(address, out var path)
            ? LocalVideo.ToPageUrl(path, seconds, GetCacheKey(path))
            : PlaybackResume.WithTime(address, seconds);
    }

    /// <summary>上次记下的进度（秒）；<paramref name="address"/> 不是那个视频时为 0。</summary>
    private double GetRememberedSeconds(string address) =>
        EntryText.TryNormalizeEntryUrl(address, out var normalized) &&
        string.Equals(normalized, _settings.LastPlaybackUrl, StringComparison.Ordinal)
            ? _settings.LastPlaybackSeconds
            : 0;

    private static string GetCacheKey(string path)
    {
        var writeTime = 0L;
        try
        {
            writeTime = File.GetLastWriteTimeUtc(path).Ticks;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // 读不到修改时间就只按路径区分
        }

        var pathHash = SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant()));
        return $"{Convert.ToHexString(pathHash, 0, 8)}-{writeTime:X}";
    }

    /// <summary>顶层页面开始跳转时调用：去播放页就映射视频所在的文件夹（前进 / 后退、刷新也走这里），去别的页就撤销。</summary>
    private void UpdateLocalVideoAccess(CoreWebView2 core, string targetUrl)
    {
        try
        {
            if (LocalVideo.IsPlayerPage(targetUrl) && LocalVideo.TryGetPath(targetUrl, out var path) &&
                LocalVideo.IsSupported(path) && Path.GetDirectoryName(path) is { } folder && Directory.Exists(folder))
            {
                core.SetVirtualHostNameToFolderMapping(LocalVideo.FilesHost, folder, CoreWebView2HostResourceAccessKind.DenyCors);
                _localVideoFolderMapped = true;
            }
            else if (_localVideoFolderMapped)
            {
                core.ClearVirtualHostNameToFolderMapping(LocalVideo.FilesHost);
                _localVideoFolderMapped = false;
            }
        }
        catch (Exception ex)
        {
            // 映射不了时播放页会显示放不了；浏览器进程退出时也会走到这里
            FileLogger.LogException(ex, "Map local video folder");
        }
    }

    private void BrowserView_OnWebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (!IsCurrentBrowserEventSender(sender) || _browserEventCore is not { } core || !LocalVideo.IsPlayerPage(e.Request.Uri))
        {
            return;
        }

        try
        {
            var html = PlayerPageTemplate.Value
                .Replace("{{FILES_HOST}}", LocalVideo.FilesHost, StringComparison.Ordinal)
                .Replace("{{ERROR}}", JavaScriptEncoder.Default.Encode(LocalizationService.Get("LocalVideo.CannotPlay")), StringComparison.Ordinal);
            e.Response = core.Environment.CreateWebResourceResponse(
                new MemoryStream(Encoding.UTF8.GetBytes(html)), 200, "OK", "Content-Type: text/html; charset=utf-8\r\nCache-Control: no-store");
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Serve local video player page");
        }
    }

    /// <summary>
    /// 播放页加载完就开始放。用带用户手势的脚本：浏览器不让没有用户操作的页面自动放有声视频，
    /// 而打开这个视频本来就是用户的操作。
    /// </summary>
    private async Task StartLocalVideoAsync(CoreWebView2 core)
    {
        try
        {
            await EvaluatePageScriptAsync(core, "document.querySelector('video')?.play().catch(() => {})", userGesture: true);
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Start local video");
        }
    }
}
