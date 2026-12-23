using System.IO;
using System.Runtime.InteropServices;
using GenshinBrowser.Models;

namespace GenshinBrowser.Utils;

/// <summary>分组里条目的先后，以及连续播放时接下来放哪个。</summary>
public static class GroupOrder
{
    /// <summary>按资源管理器里的规则比较文件名：数字按大小比，「第 2 集」排在「第 10 集」前面。</summary>
    public static int CompareNames(string left, string right) => StrCmpLogicalW(left, right);

    /// <summary>本地视频的文件名，网址为 null。</summary>
    public static string? GetLocalName(string url) => LocalVideo.TryGetPath(url, out var path) ? Path.GetFileName(path) : null;

    /// <summary>
    /// 新条目放在哪（两个参数都用 <see cref="GetLocalName"/> 的结果）：网址放最后；
    /// 本地视频按文件名插到已有本地视频中间，网址的位置不变，分组里没有本地视频时放最后。
    /// </summary>
    public static int GetInsertIndex(IReadOnlyList<string?> localNames, string? name)
    {
        if (name is null)
        {
            return localNames.Count;
        }

        // 从后往前找：文件夹里的视频是排好序依次加的，通常第一个就是
        var first = -1;
        for (var i = localNames.Count - 1; i >= 0; i--)
        {
            if (localNames[i] is not { } other)
            {
                continue;
            }

            if (CompareNames(other, name) <= 0)
            {
                return i + 1;
            }

            first = i;
        }

        return first < 0 ? localNames.Count : first;
    }

    /// <summary>
    /// 连续播放的下一个本地视频：从 <paramref name="currentUrl"/> 往后（<paramref name="descending"/> 时往前）找，
    /// 跳过网址和 <paramref name="exists"/> 说不在的文件。<paramref name="currentUrl"/> 为 null 时取第一个（倒序取最后一个）；
    /// 到头了、当前这个已经不在分组里时返回 null。
    /// </summary>
    public static GroupEntry? GetNext(IReadOnlyList<GroupEntry> entries, string? currentUrl, bool descending, Func<string, bool> exists)
    {
        var step = descending ? -1 : 1;
        var index = descending ? entries.Count - 1 : 0;
        if (currentUrl is not null)
        {
            var current = -1;
            for (var i = 0; i < entries.Count && current < 0; i++)
            {
                current = string.Equals(entries[i].Url, currentUrl, StringComparison.OrdinalIgnoreCase) ? i : -1;
            }

            if (current < 0)
            {
                return null;
            }

            index = current + step;
        }

        for (; index >= 0 && index < entries.Count; index += step)
        {
            if (LocalVideo.TryGetPath(entries[index].Url, out var path) && exists(path))
            {
                return entries[index];
            }
        }

        return null;
    }

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int StrCmpLogicalW(string left, string right);
}
