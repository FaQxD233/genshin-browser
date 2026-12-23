using GenshinBrowser.Models;
using GenshinBrowser.Services;

namespace GenshinBrowser.ViewModels;

/// <summary>分组列表里的一行。</summary>
public sealed class GroupRowViewModel : ViewModelBase
{
    private string _name = string.Empty;
    private string _countText = string.Empty;

    public GroupRowViewModel(VideoGroup group) => Group = group;

    public VideoGroup Group { get; }

    public string Name
    {
        get => _name;
        private set => SetProperty(ref _name, value);
    }

    /// <summary>右边的小字：有几个；筛选时是有几条匹配。</summary>
    public string CountText
    {
        get => _countText;
        private set => SetProperty(ref _countText, value);
    }

    /// <summary>关联的文件夹，没有关联时为空。</summary>
    public string Folder => Group.Folder;

    public bool HasFolder => Folder.Length > 0;

    /// <param name="matchCount">筛选时匹配的条数；没在筛选为 null。</param>
    internal void Update(int? matchCount)
    {
        Name = Group.Name;
        CountText = matchCount is { } count
            ? LocalizationService.Format("Groups.MatchCount", count)
            : LocalizationService.Format("Groups.Count", Group.Entries.Count);
        OnPropertyChanged(nameof(Folder));
        OnPropertyChanged(nameof(HasFolder));
    }
}
