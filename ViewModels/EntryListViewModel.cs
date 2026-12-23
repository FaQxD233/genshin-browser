using System.Collections.ObjectModel;
using GenshinBrowser.Models;
using GenshinBrowser.Services;
using GenshinBrowser.Utils;

namespace GenshinBrowser.ViewModels;

/// <summary>
/// 控制台里的一个条目列表（收藏、历史、打开的分组）：从服务层真源取条目，按关键词筛选，对齐到界面集合。
/// 列表只在该页可见时同步（<see cref="Refresh"/>），隐藏时只算匹配条数（<see cref="SetQuery"/>）。
/// </summary>
public sealed class EntryListViewModel : ViewModelBase
{
    private readonly Func<IReadOnlyList<IUrlEntry>> _source;
    private readonly string _titleKey;
    private readonly string _emptyKey;
    private readonly string _removeKey;
    private readonly bool _isGroup;
    // 分组里文件已经不在的条目（网址）
    private HashSet<string> _missing = new(StringComparer.OrdinalIgnoreCase);
    private string _query = string.Empty;
    private int _matchCount;

    internal EntryListViewModel(
        Func<IReadOnlyList<IUrlEntry>> source,
        string titleKey,
        string emptyKey,
        string removeKey,
        RelayCommand openCommand,
        AsyncRelayCommand removeCommand,
        bool isGroup = false)
    {
        _source = source;
        _titleKey = titleKey;
        _emptyKey = emptyKey;
        _removeKey = removeKey;
        OpenCommand = openCommand;
        RemoveCommand = removeCommand;
        _isGroup = isGroup;
    }

    public ObservableCollection<ControlItemViewModel> Items { get; } = new();

    public RelayCommand OpenCommand { get; }

    /// <summary>移除条目，参数是一个或一组 <see cref="ControlItemViewModel"/>。</summary>
    public AsyncRelayCommand RemoveCommand { get; }

    /// <summary>命令参数里的条目：一个，或列表里多选的一组。</summary>
    internal static IReadOnlyList<ControlItemViewModel> ToItems(object? parameter) => parameter switch
    {
        ControlItemViewModel item => [item],
        IReadOnlyList<ControlItemViewModel> items => items,
        _ => [],
    };

    public string Title => LocalizationService.Get(_titleKey);

    /// <summary>右键菜单里移除一项的文字。</summary>
    public string RemoveHeader => LocalizationService.Get(_removeKey);

    /// <summary>当前筛选的关键词，空 = 不筛选；列表里匹配的字据此标出。</summary>
    public string Query => _query;

    public bool IsFiltering => _query.Length > 0;

    /// <summary>侧栏角标：筛选时有几条匹配，没在筛选或没有匹配时为空（不显示）。</summary>
    public string MatchBadge => IsFiltering && _matchCount > 0 ? _matchCount.ToString() : string.Empty;

    /// <summary>页标题右边的说明，如「2 条匹配「宝箱」」。</summary>
    public string MatchText => IsFiltering ? LocalizationService.Format("Search.MatchCount", _matchCount, _query) : string.Empty;

    /// <summary>列表为空时的提示，区分「没有数据」与「没有匹配」。</summary>
    public string EmptyText => LocalizationService.Get(IsFiltering ? "Empty.NoMatch" : _emptyKey);

    public bool IsEmpty => Items.Count == 0;

    /// <summary>换关键词。<paramref name="visible"/> 为 false（该页没显示）时只算匹配条数，切过去再同步列表。</summary>
    internal void SetQuery(string query, bool visible)
    {
        if (string.Equals(_query, query, StringComparison.Ordinal))
        {
            return;
        }

        _query = query;
        OnPropertyChanged(nameof(Query));
        OnPropertyChanged(nameof(IsFiltering));
        if (visible)
        {
            Refresh();
        }
        else
        {
            SetMatchCount(CountMatches());
        }
    }

    /// <summary>从真源重新取条目并筛选，尽量原地更新：保留选中项和滚动位置，不重建列表项。</summary>
    internal void Refresh()
    {
        var wanted = new List<IUrlEntry>();
        var wantedUrls = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in _source())
        {
            if (Matches(entry))
            {
                wanted.Add(entry);
                wantedUrls.Add(entry.Url);
            }
        }

        var existing = new Dictionary<string, ControlItemViewModel>(StringComparer.OrdinalIgnoreCase);
        for (var i = Items.Count - 1; i >= 0; i--)
        {
            if (wantedUrls.Contains(Items[i].Url))
            {
                existing[Items[i].Url] = Items[i];
            }
            else
            {
                Items.RemoveAt(i);
            }
        }

        for (var i = 0; i < wanted.Count; i++)
        {
            if (!existing.TryGetValue(wanted[i].Url, out var item))
            {
                Items.Insert(i, new ControlItemViewModel(wanted[i], _isGroup) { IsMissing = _missing.Contains(wanted[i].Url) });
                continue;
            }

            item.Update(wanted[i]);
            if (!ReferenceEquals(Items[i], item))
            {
                Items.Move(Items.IndexOf(item), i);
            }
        }

        SetMatchCount(wanted.Count);
        OnPropertyChanged(nameof(IsEmpty));
    }

    /// <summary>标出文件已经不在的条目（网址）。</summary>
    internal void SetMissing(HashSet<string> urls)
    {
        _missing = urls;
        foreach (var item in Items)
        {
            item.IsMissing = urls.Contains(item.Url);
        }
    }

    /// <summary>跨天、切换语言时重算右边的小字（「今天 / 昨天」等）。</summary>
    internal void RefreshRelativeTimes()
    {
        foreach (var item in Items)
        {
            item.RefreshRelativeTime();
        }
    }

    /// <summary>符合当前关键词的有几条（<see cref="Items"/> 没跟着刷新时用）。</summary>
    internal static int CountMatches(IEnumerable<IUrlEntry> entries, string query) => entries.Count(entry => Matches(entry, query));

    internal void RefreshTexts()
    {
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(MatchText));
        OnPropertyChanged(nameof(EmptyText));
    }

    private bool Matches(IUrlEntry entry) => !IsFiltering || Matches(entry, _query);

    private static bool Matches(IUrlEntry entry, string query) =>
        EntryText.MatchesQuery(entry.Title, LocalVideo.ToAddress(entry.Url), query);

    private int CountMatches() => _source().Count(Matches);

    private void SetMatchCount(int count)
    {
        _matchCount = count;
        OnPropertyChanged(nameof(MatchBadge));
        OnPropertyChanged(nameof(MatchText));
        OnPropertyChanged(nameof(EmptyText));
    }
}
