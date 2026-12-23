using System.IO;
using System.Runtime.InteropServices;

namespace GenshinBrowser.Services;

internal static class KnownFolders
{
    private static readonly Guid DownloadsId = new("374DE290-123F-4565-9164-39C4925E467B");

    /// <summary>系统的「下载」文件夹（用户挪过位置的话是挪过之后的）。.NET 没有现成的，要问 Shell。</summary>
    public static string Downloads
    {
        get
        {
            var result = SHGetKnownFolderPath(DownloadsId, 0, IntPtr.Zero, out var path);
            try
            {
                return result == 0 && Marshal.PtrToStringUni(path) is { Length: > 0 } folder
                    ? folder
                    : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
            }
            finally
            {
                Marshal.FreeCoTaskMem(path);
            }
        }
    }

    [DllImport("shell32.dll", ExactSpelling = true)]
    private static extern int SHGetKnownFolderPath([MarshalAs(UnmanagedType.LPStruct)] Guid id, uint flags, IntPtr token, out IntPtr path);
}
