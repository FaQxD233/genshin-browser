using System.IO;
using GenshinBrowser.Utils;

namespace GenshinBrowser.Services;

/// <summary>一个文件夹里（只看这一层）能放的视频，按文件名自然排序；以及放不了的视频有几个。</summary>
public sealed record VideoFolder(IReadOnlyList<string> Videos, int UnsupportedCount)
{
    // 常见的、但浏览器内核放不了的视频格式：只用来告诉用户跳过了几个，图片、字幕这类文件不算
    private static readonly HashSet<string> UnsupportedVideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".avi", ".flv", ".f4v", ".wmv", ".asf", ".ts", ".m2ts", ".mts", ".rm", ".rmvb", ".mpg", ".mpeg", ".vob", ".3gp", ".ogv",
    };

    /// <summary>读文件夹；不存在、读不了（盘没接上、没有权限）时返回 null。</summary>
    public static VideoFolder? Read(string folder)
    {
        try
        {
            var videos = new List<string>();
            var unsupported = 0;
            foreach (var path in Directory.EnumerateFiles(folder))
            {
                if (LocalVideo.IsSupported(path))
                {
                    videos.Add(path);
                }
                else if (UnsupportedVideoExtensions.Contains(Path.GetExtension(path)))
                {
                    unsupported++;
                }
            }

            videos.Sort((left, right) => GroupOrder.CompareNames(Path.GetFileName(left), Path.GetFileName(right)));
            return new VideoFolder(videos, unsupported);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            FileLogger.LogDebug($"Read video folder failed: {ex.GetType().Name}: {ex.Message}");
            return null;
        }
    }
}
