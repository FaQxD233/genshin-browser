using System.Globalization;
using System.IO;

namespace GenshinBrowser.Utils;

/// <summary>
/// 本地视频的三种写法与互相转换：
/// 文件路径（E:\攻略\1.mp4，地址栏和列表里显示的）、条目网址（file:///E:/…，收藏 / 历史 / 设置里存的）、
/// 播放页网址（浏览器实际打开的，见 <see cref="ToPageUrl"/>）。只管写法，不碰磁盘。
/// </summary>
public static class LocalVideo
{
    /// <summary>播放页的主机名。用 .example 这个保留域名：不会真的存在，WebView2 也不必先等域名解析。</summary>
    public const string PlayerHost = "genshinbrowser-player.example";

    /// <summary>播放期间映射到视频所在文件夹的主机名。</summary>
    public const string FilesHost = "genshinbrowser-video.example";

    /// <summary>浏览器内核能播的格式（2026-12-23 逐个实测；avi、flv 不行）。m4a 是只下载音频时得到的。</summary>
    public static readonly IReadOnlyList<string> Extensions = [".mp4", ".mkv", ".webm", ".mov", ".m4v", ".m4a"];

    private const string PlayerPrefix = "https://" + PlayerHost + "/";

    public static bool IsSupported(string path) =>
        Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 输入是不是本地路径：盘符或 \\ 开头的完整路径（资源管理器「复制文件地址」带的引号会去掉）、file:/// 网址、播放页网址。
    /// 是的话给出规整后的完整路径；不检查文件是否存在、格式是否支持。
    /// </summary>
    public static bool TryGetPath(string? input, out string path)
    {
        path = string.Empty;
        var text = input?.Trim().Trim('"') ?? string.Empty;
        if (text.StartsWith(PlayerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            text = GetQueryValue(text, "path");
        }
        else if (text.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            text = Uri.TryCreate(text, UriKind.Absolute, out var uri) && uri.IsFile ? uri.LocalPath : string.Empty;
        }

        // 只认反斜杠开头的网络路径：// 开头的可能是省略了协议的网址
        var isDrivePath = text.Length > 2 && char.IsAsciiLetter(text[0]) && text[1] == ':' && text[2] is '\\' or '/';
        if (!isDrivePath && !text.StartsWith(@"\\", StringComparison.Ordinal))
        {
            return false;
        }

        try
        {
            path = Path.GetFullPath(text);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>存进收藏 / 历史 / 设置的网址。</summary>
    public static string ToEntryUrl(string path) => new Uri(path).AbsoluteUri;

    /// <summary>
    /// 播放页网址，<paramref name="startSeconds"/> 大于 0 时从那里开始。
    /// <paramref name="cacheKey"/> 区分不同文件夹里的同名文件和被替换过的文件，免得浏览器拿缓存里的另一个来放。
    /// </summary>
    public static string ToPageUrl(string path, double startSeconds, string cacheKey)
    {
        var url = $"{PlayerPrefix}?path={Uri.EscapeDataString(path)}&k={Uri.EscapeDataString(cacheKey)}";
        return startSeconds >= 1
            ? url + "&t=" + Math.Floor(startSeconds).ToString(CultureInfo.InvariantCulture)
            : url;
    }

    public static bool IsPlayerPage(string? url) =>
        url is not null && url.StartsWith(PlayerPrefix, StringComparison.OrdinalIgnoreCase);

    /// <summary>给人看的地址：本地视频的条目网址、播放页网址换成文件路径，其它原样。</summary>
    public static string ToAddress(string url) =>
        (IsPlayerPage(url) || url.StartsWith("file:", StringComparison.OrdinalIgnoreCase)) && TryGetPath(url, out var path)
            ? path
            : url;

    private static string GetQueryValue(string url, string name)
    {
        var start = url.IndexOf('?');
        foreach (var pair in start < 0 ? [] : url[(start + 1)..].Split('#')[0].Split('&'))
        {
            if (pair.StartsWith(name + "=", StringComparison.Ordinal))
            {
                return Uri.UnescapeDataString(pair[(name.Length + 1)..]);
            }
        }

        return string.Empty;
    }
}
