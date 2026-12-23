using System.Globalization;
using GenshinBrowser.Services;

namespace GenshinBrowser.Utils;

internal static class TimeFormatter
{
    /// <summary>时长，如 10:48、1:02:03；不知道（0）时为空。</summary>
    public static string FormatDuration(double seconds)
    {
        var time = TimeSpan.FromSeconds(Math.Round(seconds));
        return time <= TimeSpan.Zero ? string.Empty
            : time.TotalHours >= 1 ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{time.Minutes}:{time.Seconds:00}";
    }

    /// <summary>
    /// 格式化 UTC 时间为友好的本地时间显示。时间文案走本地化资源，
    /// 避免硬编码中文在 en-US 界面下显示「今天/昨天」。
    /// </summary>
    public static string FormatRelativeTime(DateTime utcTime)
    {
        var localTime = utcTime.ToLocalTime();
        var now = DateTime.Now;

        if (localTime.Date == now.Date)
        {
            return LocalizationService.Format("Time.Today", localTime.ToString("HH:mm", CultureInfo.CurrentCulture));
        }

        if (localTime.Date == now.Date.AddDays(-1))
        {
            return LocalizationService.Format("Time.Yesterday", localTime.ToString("HH:mm", CultureInfo.CurrentCulture));
        }

        if ((now - localTime).TotalDays < 7)
        {
            return localTime.ToString("MM-dd HH:mm", CultureInfo.CurrentCulture);
        }

        return localTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.CurrentCulture);
    }
}
