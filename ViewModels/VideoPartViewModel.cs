using GenshinBrowser.Services;
using GenshinBrowser.Utils;

namespace GenshinBrowser.ViewModels;

/// <summary>挑选分 P 时列表里的一行。</summary>
public sealed class VideoPartViewModel : ViewModelBase
{
    private readonly Action _selectionChanged;
    private bool _isSelected;
    private bool _isExisting;

    internal VideoPartViewModel(VideoPart part, string title, Action selectionChanged)
    {
        Part = part;
        Title = title;
        _selectionChanged = selectionChanged;
    }

    public VideoPart Part { get; }

    /// <summary>「P04 分 P 名」，和下载后的文件名一样。</summary>
    public string Title { get; }

    /// <summary>右边的小字：时长；目标文件夹里已经有的标「已有」。</summary>
    public string SideText => IsExisting ? LocalizationService.Get("VideoDownload.PartExists") : TimeFormatter.FormatDuration(Part.Duration);

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (SetProperty(ref _isSelected, value))
            {
                _selectionChanged();
            }
        }
    }

    /// <summary>目标文件夹里已经有这一 P，或正在往里下。</summary>
    public bool IsExisting
    {
        get => _isExisting;
        internal set
        {
            if (SetProperty(ref _isExisting, value))
            {
                OnPropertyChanged(nameof(SideText));
            }
        }
    }
}
