using System.Collections.ObjectModel;
using GenshinBrowser.Models;
using GenshinBrowser.Services;
using System.Windows;
using System.Windows.Input;

namespace GenshinBrowser.Windows;

public interface IControlBrowser
{
    /// <summary>
    /// 浏览器状态变化。订阅方应根据 <see cref="BrowserStateChangedEventArgs.Kind"/> 做增量刷新，
    /// 避免每次状态文案变化都同步历史/收藏列表。
    /// </summary>
    event EventHandler<BrowserStateChangedEventArgs>? BrowserStateChanged;

    WindowMode CurrentMode { get; }

    double WindowOpacity { get; set; }

    /// <summary>某组热键当前的主键与修饰键。</summary>
    HotkeyBinding GetHotkey(HotkeySlot slot);

    /// <summary>
    /// 原子设置一组热键。与其它任一组最终组合冲突、或主键不能用作热键时返回 false，不写半份状态。
    /// </summary>
    bool TrySetHotkey(HotkeySlot slot, Key key, ModifierKeys modifiers);

    string CurrentAddress { get; }

    string StatusMessage { get; }

    bool CanGoBack { get; }

    bool CanGoForward { get; }

    /// <summary>
    /// 是否正在导航加载中（用于地址栏进度指示）。
    /// </summary>
    bool IsNavigating { get; }

    /// <summary>
    /// 页面视频是否在播放（页面播放事件报来的，标题栏与控制台的播放键据此显示暂停 / 播放图标）；变化时发 <see cref="BrowserStateChangeKind.Playback"/>。
    /// </summary>
    bool IsVideoPlaying { get; }

    /// <summary>
    /// 最近一次状态消息的级别，供控制窗决定是否弹出 Toast。
    /// </summary>
    StatusLevel LastStatusLevel { get; }

    /// <summary>
    /// 当前页面缩放系数，1.0 = 100%。
    /// </summary>
    double ZoomFactor { get; set; }

    /// <summary>
    /// 缩放系数变化时触发，供控制窗口刷新百分比显示。
    /// </summary>
    event EventHandler? ZoomChanged;

    /// <summary>
    /// 下载列表（可观察），供下载面板绑定。
    /// </summary>
    ObservableCollection<DownloadItem> Downloads { get; }

    /// <summary>
    /// 下载列表发生变化（新增 / 状态变更）时触发。
    /// </summary>
    event EventHandler? DownloadsChanged;

    void GoBack();

    void GoForward();

    IReadOnlyList<HistoryEntry> HistoryEntries { get; }

    IReadOnlyList<FavoriteEntry> FavoriteEntries { get; }

    /// <summary>分组；增删改直接用它的方法，变化时发 <see cref="GroupsService.Changed"/>。</summary>
    GroupsService Groups { get; }

    /// <summary>视频下载用的组件（yt-dlp、ffmpeg、deno）。</summary>
    VideoToolService VideoTools { get; }

    /// <summary>用 yt-dlp 解析、下载视频。</summary>
    VideoDownloadService VideoDownloads { get; }

    /// <summary>视频下载的设置；换成新的一份即保存。</summary>
    VideoDownloadSettings VideoDownloadSettings { get; set; }

    /// <summary>当前页的标题；还没有时为空。</summary>
    string CurrentTitle { get; }

    /// <summary>打开分组里的一条；是本地视频时放完接着放分组里的下一个。</summary>
    void OpenGroupEntry(string groupId, string url);

    /// <summary>从头连续播放一个分组里的本地视频；没有能放的返回 false。</summary>
    bool PlayGroup(string groupId);

    bool IsFavorite(string url);

    void ToggleWindowMode();

    /// <summary>
    /// 切换到指定窗口模式（浏览 / 浮窗）。已是目标模式时为 no-op。
    /// </summary>
    void SetWindowMode(WindowMode mode);

    Task ToggleVideoPlaybackAsync();

    void ReloadPage();

    void NavigateTo(string? input);

    Task AddCurrentPageToFavoritesAsync();

    Task RemoveFavoriteAsync(string url);

    Task RemoveHistoryEntryAsync(string url);

    void SaveControlWindowBounds(double left, double top, double width, double height);

    bool RestoreControlWindowBounds(Window controlWindow);

    /// <summary>
    /// 恢复浮窗设置（不透明度、快捷键、缩放、鼠标穿透、标题栏）为默认值。
    /// </summary>
    void RestoreDefaultSettings();

    /// <summary>重启程序（更改数据目录后生效）。新进程启动失败时提示原因、不关闭。</summary>
    void RestartApplication();

    /// <summary>导出配置（设置、收藏、浏览记录、分组）到文件，返回写入的收藏 / 浏览记录条数、分组个数。</summary>
    Task<(int Favorites, int History, int Groups)> ExportConfigAsync(string path);

    /// <summary>导入配置里的窗口大小 / 位置与当前比较（位置不在任何屏幕内时只算大小）。</summary>
    ImportWindowBoundsDiff CompareImportedWindowBounds(AppSettings imported);

    /// <summary>
    /// 导入已校验的配置：先备份当前配置再即时应用；<paramref name="mergeLists"/> 为 true 时收藏 / 浏览记录 / 分组与现有合并，false 时替换；
    /// <paramref name="applyWindowBounds"/> 为 false 时窗口大小与位置保持现在的。
    /// </summary>
    Task ImportConfigAsync(ConfigBundle bundle, bool mergeLists, bool applyWindowBounds);

    /// <summary>
    /// 当前主题偏好：Dark / Light / System。
    /// </summary>
    string ThemeMode { get; set; }

    /// <summary>
    /// 当前界面语言：zh-CN / en-US。
    /// </summary>
    string UiLanguage { get; set; }

    /// <summary>
    /// 全局热键生效范围（黑名单外 / 全部应用 / 关闭）。
    /// </summary>
    HotkeyScope HotkeyScope { get; set; }

    /// <summary>
    /// 远程按键（默认关）：开启后远程控制软件、按键映射工具发出的（注入的）按键也触发全局热键。
    /// </summary>
    bool HotkeysAcceptInjectedInput { get; set; }

    /// <summary>
    /// 浮窗模式鼠标穿透（默认关）：开启后浮窗不接收鼠标，点击落到下层窗口；浏览模式不受影响。
    /// </summary>
    bool FloatingClickThrough { get; set; }

    /// <summary>
    /// 触屏模式（默认关）：浮窗固定为鼠标穿透、标题栏常驻并换成三个视频控制按钮（整条标题栏可点）；
    /// 不改键鼠用的鼠标穿透、控制按钮、隐藏标题栏设置。
    /// </summary>
    bool TouchMode { get; set; }

    /// <summary>
    /// 浮窗模式自动隐藏标题栏（默认开）；关闭后浮窗标题栏常驻。
    /// </summary>
    bool FloatingAutoHideTitleBar { get; set; }

    /// <summary>
    /// 浮窗标题栏的控制按钮（默认关）：标题换成倒退 / 播放暂停 / 快进三个按钮，和鼠标穿透、隐藏标题栏各自独立。
    /// </summary>
    bool FloatingTitleBarControls { get; set; }

    /// <summary>
    /// 浏览器主窗当前宽度（逻辑像素）。
    /// </summary>
    double BrowserWindowWidth { get; set; }

    /// <summary>
    /// 浏览器主窗当前高度（逻辑像素）。
    /// </summary>
    double BrowserWindowHeight { get; set; }

    /// <summary>
    /// 将浏览器主窗贴到当前显示器工作区指定角（无边距）。
    /// corner: TopLeft / TopRight / BottomLeft / BottomRight
    /// </summary>
    void MoveBrowserToCorner(string corner);

    void CancelDownload(DownloadItem item);

    void RetryDownload(DownloadItem item);

    void OpenDownloadFile(DownloadItem item);

    void OpenDownloadFolder(DownloadItem item);

    void ClearFinishedDownloads();

    /// <summary>
    /// 录制全局快捷键期间暂停/恢复内置热键，避免低级钩子在录制时误触发模式切换或播放。
    /// </summary>
    void SetHotkeyRecordingActive(bool active);

    /// <summary>
    /// 清理 WebView2 浏览数据（磁盘缓存、CacheStorage、Service Worker；手动清理额外清 DOM 存储）。
    /// 保留 Cookie、浏览历史、下载记录、自动填充和已保存密码；应用内收藏夹/历史不受影响。
    /// </summary>
    /// <param name="automatic">为 true 时是超阈值自动清理：静默，且不清 DOM 存储（站点本地设置）。</param>
    Task<bool> ClearBrowsingDataAsync(bool automatic = false);
}
