using System.IO;
using GenshinBrowser.Constants;
using GenshinBrowser.Models;
using GenshinBrowser.Utils;

namespace GenshinBrowser.Services;

/// <summary>
/// 分组（groups.json）：新的在前。只在 UI 线程上读写，内存立即生效，写盘交给 <see cref="DebouncedJsonSaver{TSnapshot}"/>；
/// 读不出来时原文件改名保留（见 <see cref="DataFile"/>）。删分组、移除条目都只改这里的记录，不碰视频文件。
/// </summary>
public sealed class GroupsService : IDisposable
{
    private readonly string _path;
    private readonly DebouncedJsonSaver<List<VideoGroup>> _saver;
    private List<VideoGroup> _groups = new();

    public GroupsService(string path)
    {
        _path = path;
        _saver = new DebouncedJsonSaver<List<VideoGroup>>(
            path, JsonFileWriter.CompactOptions, AppConfig.Data.GroupsSaveDebounceMs, "Save groups", new object(), () => Copy(_groups));
    }

    /// <summary>分组或里面的条目有变化。</summary>
    public event EventHandler? Changed;

    /// <summary>启动加载时读不出来的情况（原文件已改名保留，或改名失败、本次不写盘）；正常为 null。</summary>
    public DataFileProblem? LoadProblem { get; private set; }

    public IReadOnlyList<VideoGroup> Groups => _groups;

    /// <summary>从磁盘加载。必须从 UI 线程调用：读盘在线程池上，回到调用方线程后才填数据。</summary>
    public async Task InitializeAsync()
    {
        var (loaded, problem) = await DataFile.ReadAsync<List<VideoGroup?>>(
            _path, AppConfig.Data.MaxGroupsFileSizeBytes, options: null, "Load groups").ConfigureAwait(true);
        LoadProblem = problem;
        if (problem is { PreservedPath: null })
        {
            _saver.BlockWrites();
        }

        if (loaded is not null)
        {
            _groups = Sanitize(_groups.Concat(loaded));
            Changed?.Invoke(this, EventArgs.Empty);
        }
    }

    public VideoGroup? Find(string? id) => _groups.Find(group => group.Id == id);

    /// <summary>关联着这个文件夹的分组。</summary>
    public VideoGroup? FindByFolder(string folder) =>
        _groups.Find(group => group.Folder.Length > 0 && AppPaths.SamePath(group.Folder, folder));

    public bool IsNameTaken(string name, string? exceptId = null) =>
        _groups.Exists(group => group.Id != exceptId && string.Equals(group.Name, name.Trim(), StringComparison.OrdinalIgnoreCase));

    /// <summary>新建分组；和已有的重名时在后面加序号。分组满了返回 null。</summary>
    public VideoGroup? Create(string name, string folder = "")
    {
        if (_groups.Count >= AppConfig.Data.MaxGroups)
        {
            return null;
        }

        var group = new VideoGroup
        {
            Id = NewId(),
            Name = MakeUniqueName(name, _groups.Select(existing => existing.Name)),
            Folder = NormalizeFolder(folder),
        };
        _groups.Insert(0, group);
        OnChanged();
        return group;
    }

    public void Rename(VideoGroup group, string name)
    {
        var trimmed = EntryText.TruncateTitle(name, AppConfig.Data.MaxGroupNameLength);
        if (trimmed.Length > 0 && !string.Equals(trimmed, group.Name, StringComparison.Ordinal))
        {
            group.Name = trimmed;
            OnChanged();
        }
    }

    public void Delete(VideoGroup group)
    {
        if (_groups.Remove(group))
        {
            OnChanged();
        }
    }

    public void SetDescending(VideoGroup group, bool descending)
    {
        if (group.Descending != descending)
        {
            group.Descending = descending;
            OnChanged();
        }
    }

    /// <summary>换关联的文件夹（空 = 取消关联）。已有条目和文件都不动；移除记录只对原来的文件夹有意义，一起清掉。</summary>
    public void SetFolder(VideoGroup group, string folder)
    {
        var normalized = NormalizeFolder(folder);
        if (!string.Equals(normalized, group.Folder, StringComparison.OrdinalIgnoreCase))
        {
            group.Folder = normalized;
            group.Removed.Clear();
            OnChanged();
        }
    }

    /// <summary>用户加进来的条目（以前移除过的也照加）。返回新加了几条；已经在里面的不重复加，分组满了不再加。</summary>
    public int AddEntries(VideoGroup group, IEnumerable<(string Url, string Title)> entries)
    {
        var valid = new List<(string Url, string Title)>();
        foreach (var (address, title) in entries)
        {
            if (EntryText.TryNormalizeEntryUrl(address, out var url))
            {
                group.Removed.RemoveAll(removed => SameUrl(removed, url));
                valid.Add((url, title));
            }
        }

        return Insert(group, valid);
    }

    /// <summary>把关联文件夹里的视频补进分组：已有的、用户移除过的跳过。返回新加了几条。</summary>
    public int SyncFolder(VideoGroup group, IEnumerable<string> videos)
    {
        var removed = new HashSet<string>(group.Removed, StringComparer.OrdinalIgnoreCase);
        var wanted = new List<(string Url, string Title)>();
        foreach (var path in videos)
        {
            if (EntryText.TryNormalizeEntryUrl(path, out var url) && !removed.Contains(url))
            {
                wanted.Add((url, string.Empty));
            }
        }

        return Insert(group, wanted);
    }

    /// <summary>从分组里移除一条，文件不删。它在关联文件夹里的话记下来，下次不再自动加回来。</summary>
    public void RemoveEntry(VideoGroup group, string url)
    {
        if (group.Entries.RemoveAll(entry => SameUrl(entry.Url, url)) == 0)
        {
            return;
        }

        if (group.Folder.Length > 0 && LocalVideo.TryGetPath(url, out var path) &&
            Path.GetDirectoryName(path) is { } folder && AppPaths.SamePath(folder, group.Folder))
        {
            group.Removed.Add(url);
            if (group.Removed.Count > AppConfig.Data.MaxGroupEntries)
            {
                group.Removed.RemoveAt(0);
            }
        }

        OnChanged();
    }

    /// <summary>
    /// 导入：<paramref name="merge"/> 为 true 时同一个分组（编号相同或同名）合并条目、其余加进来，为 false 时换成导入的。完成后立即落盘。
    /// </summary>
    public async Task ImportAsync(IReadOnlyList<VideoGroup> incoming, bool merge)
    {
        var groups = merge ? Copy(_groups) : new List<VideoGroup>();
        foreach (var source in Copy(incoming))
        {
            var target = groups.Find(group => group.Id == source.Id) ??
                         groups.Find(group => string.Equals(group.Name, source.Name, StringComparison.OrdinalIgnoreCase));
            if (target is null)
            {
                groups.Add(source);
                continue;
            }

            Merge(target, source.Entries);
        }

        _groups = Sanitize(groups);
        OnChanged();
        await FlushAsync().ConfigureAwait(true);
    }

    /// <summary>立即写入尚未落盘的改动。关闭前在 UI 线程调用；Dispose 不再写盘。</summary>
    public Task FlushAsync() => _saver.FlushAsync();

    /// <summary>关机 / 注销时用（见 <see cref="DebouncedJsonSaver{TSnapshot}.FlushDetachedAsync"/>）。</summary>
    public Task FlushForSessionEndAsync() => _saver.FlushDetachedAsync();

    public void Dispose() => _saver.Dispose();

    public static bool Contains(VideoGroup group, string url) => group.Entries.Exists(entry => SameUrl(entry.Url, url));

    internal static List<VideoGroup> Copy(IEnumerable<VideoGroup> groups) => groups.Select(group => new VideoGroup
    {
        Id = group.Id,
        Name = group.Name,
        Folder = group.Folder,
        Descending = group.Descending,
        Entries = group.Entries.Select(entry => new GroupEntry { Url = entry.Url, Title = entry.Title, AddedAt = entry.AddedAt }).ToList(),
        Removed = new List<string>(group.Removed),
    }).ToList();

    /// <summary>清洗外部来的分组（磁盘文件、导入的配置）：编号、名字不重复，文件夹须是完整路径，条目规则同收藏，数量不超过上限。</summary>
    internal static List<VideoGroup> Sanitize(IEnumerable<VideoGroup?> loaded)
    {
        var result = new List<VideoGroup>();
        var fallbackTime = DateTime.UtcNow;
        foreach (var source in loaded.OfType<VideoGroup>().Take(AppConfig.Data.MaxGroups))
        {
            var group = new VideoGroup
            {
                Id = Guid.TryParseExact(source.Id, "N", out _) && !result.Exists(other => other.Id == source.Id) ? source.Id : NewId(),
                Name = MakeUniqueName(source.Name, result.Select(other => other.Name)),
                Folder = NormalizeFolder(source.Folder),
                Descending = source.Descending,
            };
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in source.Entries ?? [])
            {
                if (group.Entries.Count < AppConfig.Data.MaxGroupEntries && entry is not null &&
                    EntryText.TryNormalizeEntryUrl(entry.Url, out var url) && seen.Add(url))
                {
                    group.Entries.Add(CreateEntry(url, entry.Title, EntryText.NormalizeUtcTimestamp(entry.AddedAt, fallbackTime)));
                }
            }

            foreach (var removed in source.Removed ?? [])
            {
                if (group.Removed.Count < AppConfig.Data.MaxGroupEntries && LocalVideo.TryGetPath(removed, out _) &&
                    EntryText.TryNormalizeEntryUrl(removed, out var url) && seen.Add(url))
                {
                    group.Removed.Add(url);
                }
            }

            result.Add(group);
        }

        return result;
    }

    private int Insert(VideoGroup group, IEnumerable<(string Url, string Title)> entries)
    {
        var added = Merge(group, entries.Select(entry => CreateEntry(entry.Url, entry.Title, DateTime.UtcNow)));
        if (added > 0)
        {
            OnChanged();
        }

        return added;
    }

    /// <summary>把条目加进分组，位置见 <see cref="GroupOrder.GetInsertIndex"/>；已有的跳过，满了不再加。返回加了几条。</summary>
    private static int Merge(VideoGroup group, IEnumerable<GroupEntry> entries)
    {
        var urls = new HashSet<string>(group.Entries.Select(entry => entry.Url), StringComparer.OrdinalIgnoreCase);
        var localNames = group.Entries.Select(entry => GroupOrder.GetLocalName(entry.Url)).ToList();
        var added = 0;
        foreach (var entry in entries)
        {
            if (group.Entries.Count >= AppConfig.Data.MaxGroupEntries || !urls.Add(entry.Url))
            {
                continue;
            }

            var name = GroupOrder.GetLocalName(entry.Url);
            var index = GroupOrder.GetInsertIndex(localNames, name);
            group.Entries.Insert(index, entry);
            localNames.Insert(index, name);
            added++;
        }

        return added;
    }

    /// <summary>本地视频的标题一律用文件名；网址没有标题时用网址。</summary>
    private static GroupEntry CreateEntry(string url, string? title, DateTime addedAt)
    {
        var text = LocalVideo.TryGetPath(url, out var path) ? Path.GetFileName(path) : EntryText.TruncateTitle(title);
        return new GroupEntry { Url = url, Title = text.Length == 0 ? url : text, AddedAt = addedAt };
    }

    private static string MakeUniqueName(string? name, IEnumerable<string> existing)
    {
        var text = EntryText.TruncateTitle(name, AppConfig.Data.MaxGroupNameLength);
        text = text.Length == 0 ? LocalizationService.Get("Groups.DefaultName", "分组") : text;
        var taken = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        var unique = text;
        for (var number = 2; taken.Contains(unique); number++)
        {
            unique = $"{text} ({number})";
        }

        return unique;
    }

    private static string NormalizeFolder(string? folder)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(folder) && Path.IsPathFullyQualified(folder.Trim())
                ? Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder.Trim()))
                : string.Empty;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or IOException)
        {
            return string.Empty;
        }
    }

    private static bool SameUrl(string left, string right) => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string NewId() => Guid.NewGuid().ToString("N");

    private void OnChanged()
    {
        _saver.MarkChanged();
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
