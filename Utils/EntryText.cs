using GenshinBrowser.Constants;

namespace GenshinBrowser.Utils;

/// <summary>
/// 历史 / 收藏等条目文本的统一处理。
/// </summary>
public static class EntryText
{
    /// <summary>
    /// 截断标题：去空白，超过 <see cref="AppConfig.Data.MaxEntryTitleLength"/> 时裁切。
    /// </summary>
    public static string TruncateTitle(string? title, int maxLength = AppConfig.Data.MaxEntryTitleLength)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return string.Empty;
        }

        if (maxLength < 1)
        {
            maxLength = AppConfig.Data.MaxEntryTitleLength;
        }

        var trimmed = title.Trim();
        if (trimmed.Length <= maxLength)
        {
            return trimmed;
        }

        // 切点恰好落在高位代理上时后退一位：孤立代理项会显示为替换符、
        // JSON 序列化时被替换为 U+FFFD（B 站标题常含 emoji）。
        var cut = maxLength;
        if (char.IsHighSurrogate(trimmed[cut - 1]))
        {
            cut--;
        }

        return trimmed[..cut];
    }

    public static bool TryNormalizeHttpUrl(string? url, out string normalizedUrl)
    {
        normalizedUrl = string.Empty;
        if (!TryValidateHttpUrl(url, out var validatedUrl))
        {
            return false;
        }

        var normalized = Services.UrlNormalizer.Normalize(validatedUrl);
        if (normalized.Length == 0 || normalized.Length > AppConfig.Data.MaxEntryUrlLength)
        {
            return false;
        }

        normalizedUrl = normalized;
        return true;
    }

    /// <summary>
    /// 收藏 / 历史 / 上次页面能存的地址：http(s) 网址（见 <see cref="TryNormalizeHttpUrl"/>），或支持的格式的本地视频
    /// （路径、file:/// 网址、播放页网址都认，统一存成 file:///，见 <see cref="LocalVideo"/>）。
    /// </summary>
    public static bool TryNormalizeEntryUrl(string? url, out string normalizedUrl)
    {
        if (!LocalVideo.TryGetPath(url, out var path))
        {
            // 播放页网址里没有有效路径时不能当普通网址存
            normalizedUrl = string.Empty;
            return !LocalVideo.IsPlayerPage(url) && TryNormalizeHttpUrl(url, out normalizedUrl);
        }

        normalizedUrl = LocalVideo.IsSupported(path) ? LocalVideo.ToEntryUrl(path) : string.Empty;
        if (normalizedUrl.Length is > 0 and <= AppConfig.Data.MaxEntryUrlLength)
        {
            return true;
        }

        normalizedUrl = string.Empty;
        return false;
    }

    /// <summary>
    /// 验证并保留原始 HTTP(S) URL。下载链接可能包含签名参数，不应走追踪参数规范化。
    /// </summary>
    public static bool TryValidateHttpUrl(string? url, out string validatedUrl)
    {
        validatedUrl = string.Empty;
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var trimmed = url.Trim();
        if (trimmed.Length > AppConfig.Data.MaxEntryUrlLength ||
            !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        validatedUrl = uri.OriginalString;
        return true;
    }

    /// <summary>
    /// 列表展示用的简短网址：去掉协议、www. 与末尾斜杠，解码百分号编码（搜索词等变得可读）。
    /// 完整网址仍用于打开与悬停提示；本地视频显示文件路径；无法解析为绝对地址时原样返回。
    /// </summary>
    public static string ToDisplayUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return url ?? string.Empty;
        }

        if (uri.IsFile)
        {
            return LocalVideo.ToAddress(url);
        }

        var host = uri.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? uri.Host[4..] : uri.Host;
        var port = uri.IsDefaultPort ? string.Empty : ":" + uri.Port;
        return Uri.UnescapeDataString(host + port + uri.AbsolutePath.TrimEnd('/') + uri.Query);
    }

    /// <summary>
    /// 收藏 / 历史的统一匹配规则：标题或网址包含查询串（忽略大小写）。
    /// 本地视频传文件路径，不传 file:/// 网址（中文在网址里是编码过的，搜不到）。
    /// </summary>
    public static bool MatchesQuery(string title, string url, string query)
    {
        return title.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               url.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    public static DateTime NormalizeUtcTimestamp(DateTime value, DateTime fallbackUtc)
    {
        if (value == default)
        {
            return fallbackUtc;
        }

        DateTime utc;
        try
        {
            utc = value.Kind switch
            {
                DateTimeKind.Utc => value,
                DateTimeKind.Local => value.ToUniversalTime(),
                _ => DateTime.SpecifyKind(value, DateTimeKind.Utc),
            };
        }
        catch (ArgumentException)
        {
            return fallbackUtc;
        }

        return utc < DateTime.UnixEpoch || utc > DateTime.UtcNow.AddDays(1)
            ? fallbackUtc
            : utc;
    }
}
