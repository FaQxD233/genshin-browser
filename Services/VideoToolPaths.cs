using System.Diagnostics;
using System.IO;

namespace GenshinBrowser.Services;

/// <summary>视频下载要用的程序在哪。<see cref="Deno"/> 只有下 YouTube 时用得上，没有也行。</summary>
public sealed record VideoToolPaths(string YtDlp, string FfmpegFolder, string? Deno)
{
    public const string YtDlpName = "yt-dlp";
    public const string FfmpegName = "ffmpeg";
    public const string DenoName = "deno";

    /// <summary>
    /// 依次在几个文件夹里找，前面的优先。每个文件夹里认两种放法：程序直接放在里面（ytdlp-interface 那种），
    /// 或各自放在同名子文件夹里（本程序装的那种，ffmpeg 压缩包原样解开的 bin 也认）。缺 yt-dlp 或 ffmpeg 时返回 null。
    /// </summary>
    public static VideoToolPaths? Find(params string[] folders)
    {
        var ytDlp = FindTool(YtDlpName, folders);
        var ffmpeg = FindTool(FfmpegName, folders);
        return ytDlp is null || ffmpeg is null ? null : new VideoToolPaths(ytDlp, Path.GetDirectoryName(ffmpeg)!, FindTool(DenoName, folders));
    }

    /// <summary>找一个程序的 exe；没有返回 null。</summary>
    public static string? FindTool(string name, params string[] folders)
    {
        var file = name + ".exe";
        foreach (var folder in folders.Where(folder => folder.Length > 0))
        {
            string[] candidates = [Path.Combine(folder, name, file), Path.Combine(folder, name, "bin", file), Path.Combine(folder, file)];
            if (candidates.FirstOrDefault(File.Exists) is { } found)
            {
                return found;
            }
        }

        return null;
    }

    /// <summary>yt-dlp.exe 的版本（如 2026.12.22.232701，和发布页的标签一样）；读不到时为空。</summary>
    public static string ReadVersion(string ytDlp)
    {
        try
        {
            return FileVersionInfo.GetVersionInfo(ytDlp).FileVersion?.Trim() ?? string.Empty;
        }
        catch (IOException)
        {
            return string.Empty;
        }
    }
}
