using System.Globalization;
using System.IO;
using System.Text;
using GenshinBrowser.Models;

namespace GenshinBrowser.Services;

/// <summary>下载到哪一步了。</summary>
public enum VideoDownloadStage
{
    /// <summary>前面还有别的在下。</summary>
    Queued,

    /// <summary>批量下载里的，轮到它了，先解析网页。</summary>
    Parsing,
    Preparing,
    Video,
    Audio,
    Merging,
}

/// <summary>一行进度。大小、速度、剩余时间不知道时为 0。</summary>
public readonly record struct VideoProgress(VideoDownloadStage Stage, long Received, long Total, double BytesPerSecond, double SecondsLeft);

/// <summary>
/// 怎么调用 yt-dlp：参数写进配置文件（命令行长度有限，见 <see cref="ToolProcess"/>），输出里我们要的几种行带上自己的记号。
/// </summary>
internal static class YtDlp
{
    private const string ProgressMark = "@P|";
    private const string StepMark = "@M|";
    private const string FileMark = "@F|";

    private const string ProgressTemplate =
        "download:" + ProgressMark + "%(progress.downloaded_bytes)s|%(progress.total_bytes,progress.total_bytes_estimate)s|" +
        "%(progress.speed)s|%(progress.eta)s|%(info.vcodec)s";

    /// <summary>解析一个网页：输出一行 JSON。合集、播放列表只看第一个。</summary>
    public static string BuildInfoConfig(string pageUrl, VideoToolPaths tools, string? cookieFile) => Build(
        tools,
        cookieFile,
        ["--playlist-items", "1"],
        ["--dump-single-json"],
        [pageUrl]);

    /// <summary>
    /// 下载：没下完的放临时文件夹，合成好才移到目标文件夹（分组扫文件夹时看不到半成品）。
    /// <paramref name="infoFile"/> 是之前解析的结果，给了就不再解析一遍；它过期时 yt-dlp 自己会按网址重来。
    /// </summary>
    public static string BuildDownloadConfig(VideoDownloadRequest request, VideoToolPaths tools, string? infoFile, string? cookieFile) => Build(
        tools,
        cookieFile,
        ["--format", request.Format],
        ["--merge-output-format", "mp4/mkv"],
        ["--paths", "home:" + request.Folder],
        ["--paths", "temp:" + Path.Combine(request.Folder, request.TempName)],
        // 输出模板里 % 是特殊字符
        ["--output", request.FileName.Replace("%", "%%", StringComparison.Ordinal) + ".%(ext)s"],
        ["--no-mtime"],
        ["--newline"],
        // --print 会让 yt-dlp 安静下来、只模拟，这里都要
        ["--no-simulate"],
        ["--no-quiet"],
        ["--progress"],
        ["--progress-template", ProgressTemplate],
        ["--progress-template", "postprocess:" + StepMark + "%(progress.status)s|%(progress.postprocessor)s"],
        ["--print", "after_move:" + FileMark + "%(filepath)s"],
        infoFile is null ? ["--playlist-items", "1"] : ["--load-info-json", infoFile],
        infoFile is null ? [request.PageUrl] : []);

    /// <summary>认出进度行；其它的返回 null，当普通日志。</summary>
    public static VideoProgress? ParseProgress(string line)
    {
        if (line.StartsWith(StepMark, StringComparison.Ordinal))
        {
            return line.EndsWith("|Merger", StringComparison.Ordinal) || line.Contains("|Fixup", StringComparison.Ordinal)
                ? new VideoProgress(VideoDownloadStage.Merging, 0, 0, 0, 0)
                : null;
        }

        if (!line.StartsWith(ProgressMark, StringComparison.Ordinal) || line[ProgressMark.Length..].Split('|') is not { Length: 5 } parts)
        {
            return null;
        }

        return new VideoProgress(
            parts[4] == "none" ? VideoDownloadStage.Audio : VideoDownloadStage.Video,
            (long)ReadNumber(parts[0]), (long)ReadNumber(parts[1]), ReadNumber(parts[2]), ReadNumber(parts[3]));
    }

    /// <summary>是我们自己加的记号行，不进日志。</summary>
    public static bool IsMarkerLine(string line) =>
        line.StartsWith(ProgressMark, StringComparison.Ordinal) || line.StartsWith(StepMark, StringComparison.Ordinal);

    /// <summary>下好的文件的完整路径；不是这种行返回 null。</summary>
    public static string? ParseFinishedFile(string line) =>
        line.StartsWith(FileMark, StringComparison.Ordinal) ? line[FileMark.Length..].Trim() : null;

    /// <summary>yt-dlp 报的错误（ERROR: 开头的行），去掉前缀；不是错误行返回 null。</summary>
    public static string? ParseError(string line) =>
        line.StartsWith("ERROR:", StringComparison.Ordinal) ? line["ERROR:".Length..].Trim() : null;

    /// <summary>
    /// 把标题变成能用的文件名：Windows 不许用的字符换成长得像的全角字符（和 yt-dlp 的做法一样），去掉首尾的点和空格，太长的截短。
    /// </summary>
    public static string ToFileName(string title)
    {
        var builder = new StringBuilder();
        foreach (var character in title)
        {
            builder.Append(character switch
            {
                '"' => '＂',
                '*' => '＊',
                ':' => '：',
                '<' => '＜',
                '>' => '＞',
                '?' => '？',
                '|' => '｜',
                '/' => '⧸',
                '\\' => '⧹',
                _ when char.IsControl(character) => ' ',
                _ => character,
            });
        }

        var name = Utils.EntryText.TruncateTitle(builder.ToString(), Constants.AppConfig.Video.MaxFileNameLength).Trim(' ', '.');
        // CON、NUL 这些在 Windows 里是设备名，带扩展名也不行
        return name.Length == 0 ? "video" : IsReservedName(name) ? "_" + name : name;
    }

    /// <summary>文件夹里已有同名视频时在后面加序号，免得覆盖或被当成「已经下过」。</summary>
    public static string MakeUniqueFileName(string folder, string name)
    {
        var unique = name;
        for (var number = 2; Utils.LocalVideo.Extensions.Any(extension => File.Exists(Path.Combine(folder, unique + extension))); number++)
        {
            unique = $"{name} ({number})";
        }

        return unique;
    }

    /// <summary>生成配置文件的内容：一行一个选项，按 yt-dlp 的规则（shell 的写法）加引号。开头的 BOM 让它按 UTF-8 读。</summary>
    private static string Build(VideoToolPaths tools, string? cookieFile, params string[][] options)
    {
        var builder = new StringBuilder("\uFEFF");
        string[][] common =
        [
            ["--encoding", "utf-8"],
            ["--color", "never"],
            ["--verbose"],
            ["--no-playlist"],
            ["--ffmpeg-location", tools.FfmpegFolder],
            // 只用我们找到的 deno：它自己会翻 PATH 里的每个文件夹，碰到打不开的链接会直接崩掉（2026-12-23 实测）
            ["--no-js-runtimes"],
            tools.Deno is null ? [] : ["--js-runtimes", "deno:" + tools.Deno],
            cookieFile is null ? [] : ["--cookies", cookieFile],
        ];
        foreach (var option in common.Concat(options).Where(option => option.Length > 0))
        {
            builder.AppendJoin(' ', option.Select(Quote)).Append('\n');
        }

        return builder.ToString();
    }

    private static string Quote(string value) => "'" + value.Replace("\n", " ", StringComparison.Ordinal).Replace("'", "'\"'\"'", StringComparison.Ordinal) + "'";

    private static double ReadNumber(string text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var number) && double.IsFinite(number) && number > 0 ? number : 0;

    private static bool IsReservedName(string name)
    {
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        return stem is "CON" or "PRN" or "AUX" or "NUL" || (stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && char.IsAsciiDigit(stem[3]));
    }
}
