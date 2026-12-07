namespace GenshinBrowser.Models;

/// <summary>往收藏 / 浏览记录里加一条的结果。</summary>
public enum EntryAddResult
{
    /// <summary>已加入（同一网址已在列表里时为更新并移到最前）。</summary>
    Added,

    /// <summary>网址不是 http(s) 或过长，没有加入。</summary>
    InvalidUrl,

    /// <summary>列表已满、这个网址又不在列表里，没有加入（只有收藏会这样，浏览记录满了挤掉最旧的）。</summary>
    Full,
}
