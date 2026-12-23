using GenshinBrowser.Models;
using GenshinBrowser.Services;
using GenshinBrowser.Utils;

namespace GenshinBrowser.ViewModels;

public sealed class ControlItemViewModel : ViewModelBase, IEquatable<ControlItemViewModel>
{
    private string _url = string.Empty;
    private string _displayUrl = string.Empty;
    private string _title = string.Empty;
    private string _timeDisplay = string.Empty;
    private bool _isMissing;
    // 分组里的条目：右边不显示时间，网址标「链接」
    private readonly bool _isInGroup;
    // 缓存上次格式化时间，避免未变化时重复 FormatRelativeTime（资源查找 + 字符串分配）
    private DateTime _lastFormattedUtc;
    // 上次格式化时的本地日期：相对时间文案（今天/昨天）跨天后必须重算，即使时间戳未变
    private DateTime _lastFormattedLocalDate;

    public ControlItemViewModel(IUrlEntry item, bool isInGroup = false)
    {
        _isInGroup = isInGroup;
        Update(item);
    }

    public string Url
    {
        get => _url;
        private set
        {
            if (SetProperty(ref _url, value))
            {
                DisplayUrl = EntryText.ToDisplayUrl(value);
                OnPropertyChanged(nameof(Address));
            }
        }
    }

    /// <summary>悬停提示和复制用的完整地址：网址，本地视频是文件路径。</summary>
    public string Address => LocalVideo.ToAddress(Url);

    public bool IsLocalVideo => LocalVideo.TryGetPath(Url, out _);

    /// <summary>列表第二行的简短地址；完整的见 <see cref="Address"/>。</summary>
    public string DisplayUrl
    {
        get => _displayUrl;
        private set => SetProperty(ref _displayUrl, value);
    }

    public string Title
    {
        get => _title;
        private set => SetProperty(ref _title, value);
    }

    public string TimeDisplay
    {
        get => _timeDisplay;
        private set
        {
            if (SetProperty(ref _timeDisplay, value))
            {
                OnPropertyChanged(nameof(SideText));
            }
        }
    }

    /// <summary>本地视频的文件已经不在了：列表里变淡。只有分组页会检查。</summary>
    public bool IsMissing
    {
        get => _isMissing;
        set
        {
            if (SetProperty(ref _isMissing, value))
            {
                OnPropertyChanged(nameof(SideText));
            }
        }
    }

    /// <summary>标题右边的小字：收藏和历史是时间；分组里网址标「链接」，不在的文件标「找不到」。</summary>
    public string SideText => !_isInGroup ? TimeDisplay
        : IsMissing ? LocalizationService.Get("Groups.Missing")
        : IsLocalVideo ? string.Empty
        : LocalizationService.Get("Groups.Link");

    public void Update(IUrlEntry item)
    {
        Url = item.Url;
        Title = item.Title;
        // 仅在时间戳或本地日期变化时才重新格式化；同一条历史被反复刷新时跳过资源查找与字符串分配。
        // 日期参与判定使跨午夜后第一次 Update 即刷新「今天/昨天」文案。
        if (_lastFormattedUtc != item.Timestamp || _lastFormattedLocalDate != DateTime.Now.Date)
        {
            _lastFormattedUtc = item.Timestamp;
            _lastFormattedLocalDate = DateTime.Now.Date;
            TimeDisplay = TimeFormatter.FormatRelativeTime(item.Timestamp);
        }
    }

    /// <summary>跨天时由控制窗 ViewModel 定时触发：重算相对时间文案并通知绑定。</summary>
    public void RefreshRelativeTime()
    {
        if (_lastFormattedUtc != default)
        {
            _lastFormattedLocalDate = DateTime.Now.Date;
            TimeDisplay = TimeFormatter.FormatRelativeTime(_lastFormattedUtc);
        }

        OnPropertyChanged(nameof(SideText));
    }

    public bool Equals(ControlItemViewModel? other)
    {
        return other is not null && string.Equals(Url, other.Url, StringComparison.OrdinalIgnoreCase);
    }

    public override bool Equals(object? obj) => Equals(obj as ControlItemViewModel);

    public override int GetHashCode() => StringComparer.OrdinalIgnoreCase.GetHashCode(Url);
}
