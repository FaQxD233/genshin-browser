using System.Collections.ObjectModel;
using System.IO;
using GenshinBrowser.Constants;
using GenshinBrowser.Models;
using GenshinBrowser.Services;
using GenshinBrowser.Utils;
using GenshinBrowser.Windows;

namespace GenshinBrowser.ViewModels;

/// <summary>
/// 控制台「分组」页：没打开分组时是分组列表，打开后是里面的条目。
/// 打开分组（或切到这一页）时看一眼关联的文件夹，新出现的视频加进来，不在的标淡。
/// </summary>
public sealed class GroupsViewModel : ViewModelBase, IDisposable
{
    private readonly IControlBrowser _browser;
    private readonly GroupsService _groups;
    private readonly Action<string, StatusLevel> _notify;
    private VideoGroup? _current;
    private string _query = string.Empty;
    private bool _isVisible;
    private bool _isFolderMissing;

    internal GroupsViewModel(IControlBrowser browser, Action<string, StatusLevel> notify)
    {
        _browser = browser;
        _groups = browser.Groups;
        _notify = notify;
        Entries = new EntryListViewModel(
            () => _current?.Entries ?? (IReadOnlyList<IUrlEntry>)[],
            "Page.Groups",
            "Empty.Group",
            "Context.RemoveFromGroup",
            new RelayCommand(OpenEntry),
            new AsyncRelayCommand(RemoveEntryAsync),
            isGroup: true);
        BackCommand = new RelayCommand(() => Open(null));
        PlayCommand = new RelayCommand(Play);
        SetAscendingCommand = new RelayCommand(() => SetDescending(false));
        SetDescendingCommand = new RelayCommand(() => SetDescending(true));
        _groups.Changed += Groups_OnChanged;
        RefreshRows();
    }

    public ObservableCollection<GroupRowViewModel> Rows { get; } = new();

    /// <summary>打开的分组里的条目。</summary>
    public EntryListViewModel Entries { get; }

    public RelayCommand BackCommand { get; }

    public RelayCommand PlayCommand { get; }

    public RelayCommand SetAscendingCommand { get; }

    public RelayCommand SetDescendingCommand { get; }

    /// <summary>打开的分组；null = 显示分组列表。</summary>
    public VideoGroup? Current => _current;

    public bool IsGroupOpen => _current is not null;

    public bool IsListShown => _current is null;

    public string Title => _current?.Name ?? string.Empty;

    public string Folder => _current?.Folder ?? string.Empty;

    public bool HasFolder => Folder.Length > 0;

    /// <summary>标题下面那行：关联的文件夹，不在时说明。</summary>
    public string FolderText => _isFolderMissing ? LocalizationService.Format("Groups.FolderMissing", Folder) : Folder;

    public bool IsDescending => _current?.Descending ?? false;

    public bool IsAscending => !IsDescending;

    /// <summary>侧栏角标：筛选时这一页会列出几行，没在筛选或没有匹配时为空。</summary>
    public string MatchBadge
    {
        get
        {
            var count = _query.Length == 0 ? 0 : _current is null ? Rows.Count : EntryListViewModel.CountMatches(_current.Entries, _query);
            return count > 0 ? count.ToString() : string.Empty;
        }
    }

    public bool HasNoRows => Rows.Count == 0;

    public string EmptyText => LocalizationService.Get(_query.Length > 0 ? "Empty.NoMatch" : "Empty.Groups");

    /// <summary>打开一个分组；null 回到分组列表。</summary>
    public void Open(VideoGroup? group)
    {
        _current = group;
        _isFolderMissing = false;
        Entries.SetMissing(new HashSet<string>());
        // 分组名匹配、里面却没有匹配的条目时，打开后不筛
        Entries.SetQuery(group is not null && EntryListViewModel.CountMatches(group.Entries, _query) > 0 ? _query : string.Empty, visible: false);
        Entries.Refresh();
        NotifyCurrentChanged();
        if (group is not null)
        {
            _ = SyncFolderAsync(group);
        }
    }

    public void Dispose() => _groups.Changed -= Groups_OnChanged;

    /// <summary>这一页显示 / 离开时调用；显示时同步一次关联的文件夹。</summary>
    internal void SetVisible(bool visible)
    {
        var shown = visible && !_isVisible;
        _isVisible = visible;
        if (shown && _current is { } group)
        {
            _ = SyncFolderAsync(group);
        }
    }

    internal void SetQuery(string query)
    {
        if (string.Equals(_query, query, StringComparison.Ordinal))
        {
            return;
        }

        if (_query.Length == 0 && !_isVisible)
        {
            // 在别的页开始搜索：回到分组列表，搜的是全部分组
            Open(null);
        }

        _query = query;
        RefreshRows();
        Entries.SetQuery(_current is null ? string.Empty : query, visible: true);
        OnPropertyChanged(nameof(MatchBadge));
        OnPropertyChanged(nameof(EmptyText));
    }

    /// <summary>打开文件夹：里面的视频成为一个分组并打开它；已经关联着某个分组时直接打开那个分组。</summary>
    internal async Task CreateFromFolderAsync(string folder)
    {
        if (_groups.FindByFolder(folder) is { } existing)
        {
            Open(existing);
            _notify(LocalizationService.Format("Toast.GroupExists", existing.Name), StatusLevel.Info);
            return;
        }

        if (await ReadFolderAsync(folder).ConfigureAwait(true) is not { } content)
        {
            return;
        }

        var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(folder));
        if (_groups.Create(name.Length == 0 ? folder : name, folder) is not { } group)
        {
            _notify(LocalizationService.Format("Status.GroupsFull", AppConfig.Data.MaxGroups), StatusLevel.Warning);
            return;
        }

        var added = _groups.SyncFolder(group, content.Videos);
        Open(group);
        _notify(LocalizationService.Format("Toast.GroupCreated", group.Name, added) + DescribeSkipped(content.UnsupportedCount), StatusLevel.Success);
    }

    /// <summary>把一个文件夹里的视频加进分组（不改关联的文件夹）。</summary>
    internal async Task AddFolderAsync(VideoGroup group, string folder)
    {
        if (await ReadFolderAsync(folder).ConfigureAwait(true) is { } content)
        {
            Add(group, content.Videos.Select(path => (path, string.Empty)), content.UnsupportedCount);
        }
    }

    /// <summary>把网址或本地视频加进分组，提示结果。</summary>
    internal void Add(VideoGroup group, IEnumerable<(string Url, string Title)> entries, int unsupportedCount = 0)
    {
        var added = _groups.AddEntries(group, entries);
        _notify(
            (added > 0
                ? LocalizationService.Format("Toast.GroupAdded", added, group.Name)
                : LocalizationService.Format("Toast.GroupNothingAdded", group.Name)) + DescribeSkipped(unsupportedCount),
            added > 0 ? StatusLevel.Success : StatusLevel.Info);
    }

    /// <summary>名字不能用时提示原因并返回 false。</summary>
    internal bool CheckName(string name, VideoGroup? renaming)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return false;
        }

        if (_groups.IsNameTaken(name, renaming?.Id))
        {
            _notify(LocalizationService.Format("Status.GroupNameTaken", name.Trim()), StatusLevel.Warning);
            return false;
        }

        return true;
    }

    /// <summary>新建空分组；分组满了提示并返回 null。</summary>
    internal VideoGroup? Create(string name)
    {
        var group = _groups.Create(name);
        if (group is null)
        {
            _notify(LocalizationService.Format("Status.GroupsFull", AppConfig.Data.MaxGroups), StatusLevel.Warning);
        }

        return group;
    }

    internal void Rename(VideoGroup group, string name) => _groups.Rename(group, name);

    internal void Delete(VideoGroup group)
    {
        _groups.Delete(group);
        _notify(LocalizationService.Format("Toast.GroupDeleted", group.Name), StatusLevel.Success);
    }

    /// <summary>换关联的文件夹（空 = 取消关联），并把里面的视频加进来。</summary>
    internal async Task SetFolderAsync(VideoGroup group, string folder)
    {
        _groups.SetFolder(group, folder);
        await SyncFolderAsync(group).ConfigureAwait(true);
    }

    internal void RefreshTexts()
    {
        RefreshRows();
        Entries.RefreshTexts();
        Entries.RefreshRelativeTimes();
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(FolderText));
    }

    private async Task<VideoFolder?> ReadFolderAsync(string folder)
    {
        var content = await Task.Run(() => VideoFolder.Read(folder)).ConfigureAwait(true);
        if (content is null)
        {
            _notify(LocalizationService.Format("Status.FolderUnreadable", folder), StatusLevel.Warning);
            return null;
        }

        if (content.Videos.Count == 0)
        {
            _notify(LocalizationService.Get("Status.FolderHasNoVideos") + DescribeSkipped(content.UnsupportedCount), StatusLevel.Warning);
            return null;
        }

        return content;
    }

    private static string DescribeSkipped(int count) =>
        count > 0 ? LocalizationService.Format("Toast.GroupSkipped", count) : string.Empty;

    /// <summary>读关联的文件夹（后台），把新视频加进来，标出文件已经不在的条目。</summary>
    private async Task SyncFolderAsync(VideoGroup group)
    {
        var folder = group.Folder;
        var paths = group.Entries.Where(entry => LocalVideo.TryGetPath(entry.Url, out _)).Select(entry => entry.Url).ToList();
        var (content, missing) = await Task.Run(() =>
        {
            var read = folder.Length == 0 ? null : VideoFolder.Read(folder);
            var gone = paths.Where(url => LocalVideo.TryGetPath(url, out var path) && !File.Exists(path));
            return (read, gone.ToHashSet(StringComparer.OrdinalIgnoreCase));
        }).ConfigureAwait(true);

        // 等的这一会儿里分组可能被删、换了文件夹
        if (!ReferenceEquals(_groups.Find(group.Id), group) || !string.Equals(group.Folder, folder, StringComparison.Ordinal))
        {
            return;
        }

        if (content is not null)
        {
            _groups.SyncFolder(group, content.Videos);
        }

        if (ReferenceEquals(_current, group))
        {
            _isFolderMissing = folder.Length > 0 && content is null;
            OnPropertyChanged(nameof(FolderText));
            Entries.SetMissing(missing);
        }
    }

    private void Groups_OnChanged(object? sender, EventArgs e)
    {
        RefreshRows();
        if (_current is not null)
        {
            // 导入配置会换成新的对象，按编号重新找；被删了就回到分组列表
            var current = _groups.Find(_current.Id);
            if (current is null)
            {
                Open(null);
                return;
            }

            _current = current;
            Entries.Refresh();
            NotifyCurrentChanged();
        }

        OnPropertyChanged(nameof(MatchBadge));
    }

    private void RefreshRows()
    {
        var index = 0;
        foreach (var group in _groups.Groups)
        {
            var matches = _query.Length == 0 ? 0 : EntryListViewModel.CountMatches(group.Entries, _query);
            if (_query.Length > 0 && matches == 0 && !group.Name.Contains(_query, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // 尽量留着原来的行：选中和滚动位置不跳
            var existing = Rows.FirstOrDefault(row => ReferenceEquals(row.Group, group));
            if (existing is null)
            {
                existing = new GroupRowViewModel(group);
                Rows.Insert(index, existing);
            }
            else if (Rows.IndexOf(existing) != index)
            {
                Rows.Move(Rows.IndexOf(existing), index);
            }

            existing.Update(_query.Length == 0 ? null : matches);
            index++;
        }

        while (Rows.Count > index)
        {
            Rows.RemoveAt(Rows.Count - 1);
        }

        OnPropertyChanged(nameof(HasNoRows));
    }

    private void NotifyCurrentChanged()
    {
        OnPropertyChanged(nameof(Current));
        OnPropertyChanged(nameof(IsGroupOpen));
        OnPropertyChanged(nameof(IsListShown));
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Folder));
        OnPropertyChanged(nameof(HasFolder));
        OnPropertyChanged(nameof(FolderText));
        OnPropertyChanged(nameof(IsAscending));
        OnPropertyChanged(nameof(IsDescending));
        OnPropertyChanged(nameof(MatchBadge));
    }

    private void OpenEntry(object? parameter)
    {
        if (_current is { } group && parameter is ControlItemViewModel item)
        {
            _browser.OpenGroupEntry(group.Id, item.Url);
        }
    }

    private Task RemoveEntryAsync(object? parameter)
    {
        if (_current is { } group)
        {
            foreach (var item in EntryListViewModel.ToItems(parameter))
            {
                _groups.RemoveEntry(group, item.Url);
            }
        }

        return Task.CompletedTask;
    }

    private void Play()
    {
        if (_current is { } group && !_browser.PlayGroup(group.Id))
        {
            _notify(LocalizationService.Get("Status.GroupNothingToPlay"), StatusLevel.Warning);
        }
    }

    private void SetDescending(bool descending)
    {
        if (_current is { } group)
        {
            _groups.SetDescending(group, descending);
        }
    }
}
