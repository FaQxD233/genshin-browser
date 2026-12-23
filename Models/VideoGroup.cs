namespace GenshinBrowser.Models;

/// <summary>分组：一组本地视频和网址（groups.json）。可关联一个文件夹，里面新出现的视频会自动加进来。</summary>
public sealed class VideoGroup
{
    public string Id { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    /// <summary>关联的文件夹完整路径；空表示没有关联。</summary>
    public string Folder { get; set; } = string.Empty;

    /// <summary>连续播放时从后往前放。</summary>
    public bool Descending { get; set; }

    public List<GroupEntry> Entries { get; set; } = new();

    /// <summary>用户从分组里移除过的、还在关联文件夹里的视频（条目网址）：不再自动加回来。</summary>
    public List<string> Removed { get; set; } = new();
}

public sealed class GroupEntry : IUrlEntry
{
    public string Url { get; set; } = string.Empty;

    public string Title { get; set; } = string.Empty;

    public DateTime AddedAt { get; set; }

    DateTime IUrlEntry.Timestamp
    {
        get => AddedAt;
        set => AddedAt = value;
    }
}
