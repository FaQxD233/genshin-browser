using System.IO;
using GenshinBrowser.Services;
using GenshinBrowser.Utils;

namespace GenshinBrowser;

/// <summary>
/// 分组里的连续播放：从分组里打开本地视频时记下是哪个分组，放完（播放页发来 <see cref="LocalVideoEndedMessage"/>）接着放下一个。
/// 顺序、跳过哪些见 <see cref="GroupOrder.GetNext"/>；从别处打开网页或视频就不再接着放。
/// </summary>
public partial class MainWindow
{
    // 和 Resources/Player/player.html 里的一致
    private const string LocalVideoEndedMessage = "gb-local-video-ended";

    public GroupsService Groups => _groupsService;

    /// <summary>当前页的标题；还没有时为空。</summary>
    public string CurrentTitle => BrowserView.CoreWebView2?.DocumentTitle ?? string.Empty;

    /// <summary>打开分组里的一条；是本地视频时放完接着放分组里的下一个。</summary>
    public void OpenGroupEntry(string groupId, string url)
    {
        if (BrowserView.CoreWebView2 is null || !LocalVideo.TryGetPath(url, out var path))
        {
            NavigateTo(url);
        }
        else if (OpenLocalVideo(path))
        {
            SetPlayingGroup(groupId);
        }
    }

    /// <summary>从头连续播放一个分组（倒序时从最后一个开始）。没有能放的本地视频时返回 false。</summary>
    public bool PlayGroup(string groupId)
    {
        if (_groupsService.Find(groupId) is not { } group ||
            GroupOrder.GetNext(group.Entries, currentUrl: null, group.Descending, File.Exists) is not { } entry)
        {
            return false;
        }

        OpenGroupEntry(groupId, entry.Url);
        return true;
    }

    /// <summary>播放页放完了：正从分组里放的话接着放下一个，到头就停。</summary>
    private void PlayNextInGroup(string playerPageUrl)
    {
        if (!_isShuttingDown && _groupsService.Find(_settings.PlayingGroupId) is { } group &&
            EntryText.TryNormalizeEntryUrl(playerPageUrl, out var current) &&
            GroupOrder.GetNext(group.Entries, current, group.Descending, File.Exists) is { } next)
        {
            OpenGroupEntry(group.Id, next.Url);
        }
    }

    private void SetPlayingGroup(string groupId)
    {
        if (!string.Equals(_settings.PlayingGroupId, groupId, StringComparison.Ordinal))
        {
            _settings.PlayingGroupId = groupId;
            QueueSettingsSave();
        }
    }
}
