namespace GenshinBrowser.Models;

/// <summary>批量下载时要什么：清晰度（1080 = 1080P）、编码，或只要音频。每个视频解析完再按它挑最接近的一档。</summary>
public sealed record VideoPreference(int Quality, string Codec, bool AudioOnly);

/// <summary>一次视频下载要什么、存到哪。和下载记录一起存盘，重启后还能重试。</summary>
public sealed record VideoDownloadRequest
{
    public string PageUrl { get; init; } = string.Empty;

    /// <summary>yt-dlp 的 --format，如 30080+30280/…；还没解析时为空，见 <see cref="Preference"/>。</summary>
    public string Format { get; init; } = string.Empty;

    /// <summary>批量下载里还没解析的：轮到它时先解析，再按这个挑一档、定文件名。解析过的为 null。</summary>
    public VideoPreference? Preference { get; init; }

    /// <summary>给人看的清晰度，如「1080P H.264」。</summary>
    public string QualityText { get; init; } = string.Empty;

    public string Folder { get; init; } = string.Empty;

    /// <summary>文件名，不含扩展名。</summary>
    public string FileName { get; init; } = string.Empty;

    /// <summary>下完加进哪个分组（编号）；空 = 不加。</summary>
    public string GroupId { get; init; } = string.Empty;

    /// <summary>批量下载里还没解析的：是分 P 视频就放进以大标题命名的分组，<see cref="Folder"/> 是那个分组文件夹的上一级。</summary>
    public bool GroupByTitle { get; init; }

    public bool UseLogin { get; init; }

    /// <summary>放没下完的文件的临时文件夹名，在 <see cref="Folder"/> 里；失败后重试接着用它。</summary>
    public string TempName { get; init; } = string.Empty;
}
