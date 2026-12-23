using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using GenshinBrowser.Models;

namespace GenshinBrowser.Services;

/// <summary>能下的一档：清晰度（1080 = 1080P，0 = 网站没说）、编码、yt-dlp 的格式编号、大小（字节，0 = 不知道）。</summary>
public sealed record VideoChoice(int Quality, string Codec, string Format, long Size);

/// <summary>B 站分 P 视频里的一个：BV 号、大标题、第几 P。</summary>
public sealed record SeriesPart(string VideoId, string SeriesTitle, int Number);

/// <summary>
/// yt-dlp 解析出来的一个视频（<c>-J</c> 的输出）：标题和能选的清晰度、编码。同一档有几个版本时取码率最高的；
/// 视频和音频分开的网站，编号写成「视频+音频」，由 ffmpeg 合成。
/// </summary>
public sealed partial class VideoInfo
{
    public const string H264 = "H.264";

    private static readonly int[] StandardQualities = [144, 240, 360, 480, 720, 1080, 1440, 2160, 4320];

    // 播放兼容性从好到差；没有选过的编码时按这个顺序挑
    private static readonly string[] CodecOrder = [H264, "HEVC", "AV1", "VP9", "VP8", "Dolby Vision"];

    private VideoInfo(string title, SeriesPart? series, double duration, string pageUrl, string json, IReadOnlyList<VideoChoice> videos, VideoChoice? audio)
    {
        Title = title;
        Series = series;
        Duration = duration;
        PageUrl = pageUrl;
        Json = json;
        Videos = videos;
        Audio = audio;
    }

    /// <summary>标题，也用作文件名。B 站分 P 视频是「P04 分 P 名」，见 <see cref="ReadTitle"/>。</summary>
    public string Title { get; }

    /// <summary>是分 P 视频里的哪一个；不分 P 的为 null。</summary>
    public SeriesPart? Series { get; }

    /// <summary>分 P 视频的大标题，用作分组名；不分 P 的为 null。</summary>
    public string? SeriesTitle => Series?.SeriesTitle;

    /// <summary>时长（秒），0 = 不知道。</summary>
    public double Duration { get; }

    public string PageUrl { get; }

    /// <summary>这个视频的原始解析结果：下载时直接用，不解析第二遍。</summary>
    public string Json { get; }

    /// <summary>清晰度从高到低，同一清晰度按编码的兼容性排。</summary>
    public IReadOnlyList<VideoChoice> Videos { get; }

    /// <summary>只要音频时下哪个；视频和音频没分开的网站为 null。</summary>
    public VideoChoice? Audio { get; }

    /// <summary>
    /// 从 yt-dlp 的输出读。页面里有好几个视频（合集、播放列表）时只取第一个。不是视频、一档都没有时返回 null。
    /// </summary>
    public static VideoInfo? Parse(string json, string requestedUrl)
    {
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        while (GetText(root, "_type") is "playlist" or "multi_video")
        {
            if (!root.TryGetProperty("entries", out var entries) || entries.ValueKind != JsonValueKind.Array)
            {
                return null;
            }

            var first = entries.EnumerateArray().FirstOrDefault(entry => entry.ValueKind == JsonValueKind.Object);
            if (first.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            root = first;
        }

        var duration = GetNumber(root, "duration") ?? 0;
        var formats = root.TryGetProperty("formats", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(format => ReadFormat(format, duration)).OfType<Format>().ToList()
            : new List<Format>();
        var audio = formats.Where(format => format.IsAudioOnly)
            .OrderByDescending(format => format.LanguagePreference)
            .ThenByDescending(format => format.IsAac)
            .ThenBy(format => format.Bitrate)
            .GroupBy(format => (format.LanguagePreference, format.IsAac))
            .FirstOrDefault()?.Last();
        var videos = formats.Where(format => !format.IsAudioOnly)
            .GroupBy(format => (format.Quality, format.Codec))
            .Select(group => group
                .Reverse() // 码率一样时 yt-dlp 排在后面的更好
                .OrderByDescending(format => audio is not null && format.IsVideoOnly)
                .ThenByDescending(format => format.IsSdr)
                .ThenByDescending(format => format.Bitrate)
                .First())
            .Select(format => format.IsVideoOnly && audio is not null
                ? new VideoChoice(
                    format.Quality,
                    format.Codec,
                    $"{format.Id}+{audio.Id}/{Fallback(format.Quality)}",
                    format.Size > 0 ? format.Size + audio.Size : 0)
                : new VideoChoice(format.Quality, format.Codec, $"{format.Id}/{Fallback(format.Quality)}", format.Size))
            .OrderByDescending(choice => choice.Quality)
            .ThenBy(choice => CodecRank(choice.Codec))
            .ToList();
        if (videos.Count == 0 && audio is null)
        {
            return null;
        }

        var pageUrl = GetText(root, "webpage_url") is { Length: > 0 } url ? url : requestedUrl;
        var (title, series) = ReadTitle(root);
        return new VideoInfo(
            title.Length > 0 ? title : pageUrl, series, duration, pageUrl, root.GetRawText(), videos,
            audio is null ? null : new VideoChoice(0, string.Empty, $"{audio.Id}/ba/b", audio.Size));
    }

    /// <summary>按上次的选择挑一档：清晰度取不超过 <paramref name="quality"/> 的最高一档（都超过就取最低的），再看编码。</summary>
    public VideoChoice? Pick(int quality, string codec)
    {
        var best = Videos.FirstOrDefault(choice => choice.Quality <= quality) ?? Videos.LastOrDefault();
        return best is null
            ? null
            : Videos.FirstOrDefault(choice => choice.Quality == best.Quality && choice.Codec == codec) ??
              Videos.First(choice => choice.Quality == best.Quality);
    }

    /// <summary>批量下载时按同一个要求挑：只要音频但网站没把音频分开时，退回带画面的。</summary>
    public VideoChoice Choose(VideoPreference preference) =>
        (preference.AudioOnly ? Audio : null) ?? Pick(preference.Quality, preference.Codec) ?? Audio!;

    /// <summary>给人看的选择，如「1080P H.264」「仅音频」。</summary>
    public string Describe(VideoChoice choice) => choice == Audio
        ? LocalizationService.Get("VideoDownload.AudioOnly")
        : string.Join(' ', new[] { DescribeQuality(choice.Quality), choice.Codec }.Where(text => text.Length > 0));

    public static string DescribeQuality(int quality) => quality switch
    {
        <= 0 => LocalizationService.Get("VideoDownload.OriginalQuality"),
        2160 => "4K",
        4320 => "8K",
        _ => quality + "P",
    };

    /// <summary>格式编号对不上时（隔了很久再重试，网站换了编号）退一步按清晰度找。</summary>
    private static string Fallback(int quality) =>
        quality > 0 ? $"bv*[height<={quality}]+ba/b[height<={quality}]/bv*+ba/b" : "bv*+ba/b";

    private static int CodecRank(string codec)
    {
        var index = Array.IndexOf(CodecOrder, codec);
        return index < 0 ? CodecOrder.Length : index;
    }

    private sealed record Format(
        string Id, int Quality, string Codec, bool IsAudioOnly, bool IsVideoOnly, bool IsAac, bool IsSdr, double LanguagePreference, double Bitrate, long Size);

    private static Format? ReadFormat(JsonElement format, double duration)
    {
        var id = GetText(format, "format_id");
        var videoCodec = GetText(format, "vcodec");
        var audioCodec = GetText(format, "acodec");
        // 两样都没有的是预览图；有版权保护的下了也放不了
        if (string.IsNullOrEmpty(id) || (videoCodec == "none" && audioCodec == "none") ||
            (format.TryGetProperty("has_drm", out var drm) && drm.ValueKind == JsonValueKind.True))
        {
            return null;
        }

        var bitrate = GetNumber(format, "tbr") ?? GetNumber(format, "vbr") ?? GetNumber(format, "abr") ?? 0;
        var size = GetNumber(format, "filesize") ?? GetNumber(format, "filesize_approx") ?? bitrate * 1000 / 8 * duration;
        return new Format(
            id,
            ReadQuality(format),
            DescribeCodec(videoCodec),
            IsAudioOnly: videoCodec == "none",
            IsVideoOnly: audioCodec == "none",
            IsAac: audioCodec?.StartsWith("mp4a", StringComparison.OrdinalIgnoreCase) == true,
            IsSdr: GetText(format, "dynamic_range") is null or "SDR",
            format.TryGetProperty("language_preference", out var language) && language.ValueKind == JsonValueKind.Number ? language.GetDouble() : -1,
            bitrate,
            (long)size);
    }

    /// <summary>一个分 P 的标题，规则见 <see cref="ReadTitle"/>。</summary>
    public static string FormatPartTitle(string seriesTitle, int number, string partName)
    {
        var part = partName.Trim();
        return part.Length == 0 || NumberOnlyPattern().IsMatch(part) ? $"{seriesTitle} p{number:00} {part}".Trim() : $"P{number:00} {part}";
    }

    /// <summary>
    /// B 站分 P 视频，yt-dlp 给的标题是「大标题 p04 分 P 名」：大标题常常很长，列表里就看不到是哪一 P 了，所以只留「P04 分 P 名」。
    /// 序号留着：分组按文件名排，少了它顺序会乱。分 P 名只是个序号（「4」「P4」「第4集」）时说明不了是什么视频，仍用完整的标题。
    /// </summary>
    private static (string Title, SeriesPart? Series) ReadTitle(JsonElement root)
    {
        var title = GetText(root, "title") ?? string.Empty;
        if (PartIdPattern().Match(GetText(root, "id") ?? string.Empty) is not { Success: true } match)
        {
            return (title, null);
        }

        var number = int.Parse(match.Groups[2].Value, CultureInfo.InvariantCulture);
        var marker = $" p{number:00} ";
        var index = title.LastIndexOf(marker, StringComparison.Ordinal);
        if (index <= 0)
        {
            return (title, null);
        }

        var series = new SeriesPart(match.Groups[1].Value, title[..index].Trim(), number);
        return (FormatPartTitle(series.SeriesTitle, number, title[(index + marker.Length)..]), series);
    }

    /// <summary>
    /// 清晰度：网站自己写了 1080P 之类的就用它，否则按画面大小算。宽银幕（1920×800）、竖屏（1080×1920）都算 1080P。
    /// </summary>
    private static int ReadQuality(JsonElement format)
    {
        if (QualityPattern().Match(GetText(format, "format_note") ?? string.Empty) is { Success: true } match)
        {
            return int.Parse(match.Groups[1].Value, CultureInfo.InvariantCulture);
        }

        var width = GetNumber(format, "width") ?? 0;
        var height = GetNumber(format, "height") ?? 0;
        var lines = Math.Max(Math.Min(width, height), Math.Max(width, height) * 9 / 16);
        if (width <= 0)
        {
            lines = height;
        }

        var nearest = StandardQualities.MinBy(quality => Math.Abs(quality - lines));
        return Math.Abs(nearest - lines) <= nearest * 0.08 ? nearest : (int)Math.Round(lines);
    }

    private static string DescribeCodec(string? codec) => codec?.Split('.')[0].ToLowerInvariant() switch
    {
        "avc1" or "avc3" or "h264" => H264,
        "hev1" or "hvc1" or "hevc" or "h265" => "HEVC",
        "av01" or "av1" => "AV1",
        "vp09" or "vp9" => "VP9",
        "vp08" or "vp8" => "VP8",
        "dvh1" or "dvhe" => "Dolby Vision",
        null or "none" => string.Empty,
        var other => other.ToUpperInvariant(),
    };

    private static string? GetText(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static double? GetNumber(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.GetDouble() is var number && number > 0
            ? number
            : null;

    [GeneratedRegex(@"(?<![\d.])(\d{3,4})[pP](?![a-zA-Z])")]
    private static partial Regex QualityPattern();

    /// <summary>B 站分 P 的编号，如 BV1PyxQ6sEbH_p4。</summary>
    [GeneratedRegex(@"^(BV\w+)_p(\d{1,4})$")]
    private static partial Regex PartIdPattern();

    [GeneratedRegex(@"^\W*(?:[Pp]|第)?\s*\d+\s*[集话期章]?\W*$")]
    private static partial Regex NumberOnlyPattern();
}
