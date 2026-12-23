using System.Globalization;
using System.Text;

namespace GenshinBrowser.Services;

/// <summary>一条 Cookie；<see cref="Expires"/> 为 null 表示关浏览器就失效的。</summary>
public sealed record BrowserCookie(string Domain, string Path, string Name, string Value, bool IsSecure, bool IsHttpOnly, DateTimeOffset? Expires);

/// <summary>把 Cookie 写成 yt-dlp 能读的 Netscape 文本格式：一行一条，用 Tab 分开。</summary>
public static class NetscapeCookies
{
    /// <returns>没有可写的返回 null。</returns>
    public static string? Format(IEnumerable<BrowserCookie> cookies)
    {
        var builder = new StringBuilder("# Netscape HTTP Cookie File\n");
        var isEmpty = true;
        foreach (var cookie in cookies)
        {
            string[] fields =
            [
                (cookie.IsHttpOnly ? "#HttpOnly_" : string.Empty) + cookie.Domain,
                // 域名以点开头：子域名也带上
                cookie.Domain.StartsWith('.') ? "TRUE" : "FALSE",
                cookie.Path.Length == 0 ? "/" : cookie.Path,
                cookie.IsSecure ? "TRUE" : "FALSE",
                (cookie.Expires?.ToUnixTimeSeconds() ?? 0).ToString(CultureInfo.InvariantCulture),
                cookie.Name,
                cookie.Value,
            ];
            // 带 Tab、换行的写进去会串行
            if (cookie.Domain.Length == 0 || cookie.Name.Length == 0 || fields.Any(field => field.IndexOfAny(['\t', '\r', '\n']) >= 0))
            {
                continue;
            }

            builder.AppendJoin('\t', fields).Append('\n');
            isEmpty = false;
        }

        return isEmpty ? null : builder.ToString();
    }
}
