namespace GenshinBrowser.Models;

/// <summary>视频下载的设置，存在 settings.json 里。都是本机路径和这台电脑上的选择，不随配置导出。</summary>
public sealed record VideoDownloadSettings
{
    /// <summary>用户指定的、已有 yt-dlp 和 ffmpeg 的文件夹：只使用，不升级里面的程序。空 = 用程序自己装在数据目录 tools 里的。</summary>
    public string ToolsFolder { get; set; } = string.Empty;

    /// <summary>不下载到分组时存到哪；空 = 系统的「下载」文件夹。没有关联文件夹的分组默认在它下面建同名文件夹。</summary>
    public string SaveFolder { get; set; } = string.Empty;

    /// <summary>上次下载到哪个分组（编号）；空 = 只存到文件夹。</summary>
    public string GroupId { get; set; } = string.Empty;

    /// <summary>分 P 视频下载到以大标题命名的分组（没有就建），不用 <see cref="GroupId"/>；不分 P 的不受影响。</summary>
    public bool GroupByTitle { get; set; } = true;

    /// <summary>上次选的清晰度（1080 = 1080P）；没有这一档时选比它低的里面最高的。</summary>
    public int Quality { get; set; } = 1080;

    /// <summary>上次选的编码（见 <see cref="Services.VideoInfo"/>）。</summary>
    public string Codec { get; set; } = "H.264";

    public bool AudioOnly { get; set; }

    /// <summary>下载时带上程序里登录的账号。</summary>
    public bool UseLogin { get; set; }

    /// <summary>上次检查 yt-dlp 更新的时间；每天最多自动查一次。</summary>
    public DateTime LastUpdateCheckUtc { get; set; } = DateTime.MinValue;

    /// <summary>已经问过要不要装 deno（下载 YouTube 用），用户选了跳过。</summary>
    public bool DenoDeclined { get; set; }
}
