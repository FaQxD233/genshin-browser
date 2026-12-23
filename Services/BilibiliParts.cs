using System.Net.Http;
using System.Text.Json;

namespace GenshinBrowser.Services;

/// <summary>B 站分 P 视频的一个分 P：第几个、名字、时长（秒）。</summary>
public sealed record VideoPart(int Number, string Name, double Duration);

/// <summary>
/// 读一个 B 站视频有哪些分 P。用网站自己的公开接口：yt-dlp 列分 P 时只给网址，不给名字，
/// 逐个解析又太慢。读不到时不影响下载当前这一 P。
/// </summary>
internal static class BilibiliParts
{
    private static readonly HttpClient Http = CreateClient();

    public static string GetPageUrl(string videoId, int number) => $"https://www.bilibili.com/video/{videoId}?p={number}";

    /// <param name="videoId">BV 号。</param>
    public static async Task<IReadOnlyList<VideoPart>> ReadAsync(string videoId, CancellationToken cancellationToken) =>
        Parse(await Http.GetStringAsync(
            $"https://api.bilibili.com/x/player/pagelist?bvid={Uri.EscapeDataString(videoId)}", cancellationToken).ConfigureAwait(false));

    /// <summary>读接口的返回；不是预期的样子时返回空。</summary>
    internal static IReadOnlyList<VideoPart> Parse(string json)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Object ||
            !document.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var parts = new List<VideoPart>();
        foreach (var page in data.EnumerateArray())
        {
            if (page.ValueKind == JsonValueKind.Object &&
                page.TryGetProperty("page", out var number) && number.TryGetInt32(out var value) && value > 0)
            {
                parts.Add(new VideoPart(
                    value,
                    page.TryGetProperty("part", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString()!.Trim() : string.Empty,
                    page.TryGetProperty("duration", out var duration) && duration.TryGetDouble(out var seconds) ? Math.Max(0, seconds) : 0));
            }
        }

        return parts;
    }

    private static HttpClient CreateClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(8) };
        // 没有浏览器标识的请求会被网站拒绝
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0");
        return http;
    }
}
