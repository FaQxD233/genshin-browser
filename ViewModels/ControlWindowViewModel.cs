using System.Collections.ObjectModel;
using System.IO;
using System.Text.Json;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using GenshinBrowser.Constants;
using GenshinBrowser.Models;
using GenshinBrowser.Services;
using GenshinBrowser.Utils;
using GenshinBrowser.Windows;

namespace GenshinBrowser.ViewModels;

public sealed class ControlWindowViewModel : ViewModelBase, IDisposable
{
    private readonly IControlBrowser _browser;
    private readonly DispatcherTimer _toastTimer;
    private readonly DispatcherTimer _relativeTimeTimer;
    private DateTime _lastRelativeRefreshDate = DateTime.Now.Date;
    private string _statusMessage = LocalizationService.Get("Status.InitBrowser", "正在初始化浏览器...");
    private string _currentAddress = string.Empty;
    private string _favoriteToggleText = LocalizationService.Get("Fav.Add", "收藏当前页");
    private bool _isCurrentFavorite;
    private string _searchText = string.Empty;
    private string _pendingQuery = string.Empty;
    private DispatcherTimer? _searchDebounceTimer;
    private ControlPage _page = ControlPage.Favorites;
    private string _toastMessage = string.Empty;
    private StatusLevel _toastSeverity = StatusLevel.Info;
    private bool _isToastVisible;
    private Visibility _toastVisibility = Visibility.Collapsed;
    private bool _canGoBack;
    private bool _canGoForward;
    private bool _isNavigating;

    public ControlWindowViewModel(IControlBrowser browser)
    {
        _browser = browser;
        ToggleModeCommand = new RelayCommand(_browser.ToggleWindowMode);
        SetBrowsingModeCommand = new RelayCommand(() => _browser.SetWindowMode(WindowMode.Free));
        SetFloatingModeCommand = new RelayCommand(() => _browser.SetWindowMode(WindowMode.Fixed));
        TogglePlaybackCommand = new AsyncRelayCommand(_browser.ToggleVideoPlaybackAsync);
        ReloadCommand = new RelayCommand(_browser.ReloadPage);
        NavigateCommand = new RelayCommand(parameter => _browser.NavigateTo(parameter as string));
        NavigateFromAddressBarCommand = new RelayCommand(NavigateFromAddressBar);
        ToggleFavoriteCommand = new AsyncRelayCommand(ToggleFavoriteAsync);
        OpenItemCommand = new RelayCommand(NavigateToItem);
        RemoveFavoriteCommand = new AsyncRelayCommand(parameter => RemoveFavoriteAsync(parameter));
        RemoveHistoryCommand = new AsyncRelayCommand(parameter => RemoveHistoryAsync(parameter));
        Favorites = new EntryListViewModel(
            () => _browser.FavoriteEntries, "Page.Favorites", "Empty.Favorites", "Context.RemoveFavorite", OpenItemCommand, RemoveFavoriteCommand);
        History = new EntryListViewModel(
            () => _browser.HistoryEntries, "Page.History", "Empty.History", "Context.RemoveHistory", OpenItemCommand, RemoveHistoryCommand);
        Groups = new GroupsViewModel(_browser, (message, level) => ShowToast(message, level));
        Video = new VideoDownloadViewModel(_browser, (message, level) => ShowToast(message, level));
        Video.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(VideoDownloadViewModel.IsOpen))
            {
                OnPropertyChanged(nameof(ShowDownloadsEmptyText));
            }
        };
        ToggleDownloadLogCommand = new RelayCommand(parameter => ToggleDownloadLog(parameter));
        GoBackCommand = new RelayCommand(_browser.GoBack, () => _browser.CanGoBack);
        GoForwardCommand = new RelayCommand(_browser.GoForward, () => _browser.CanGoForward);
        _hotkeyRows = HotkeySlots.All.Select(slot => new HotkeyRowViewModel(this, slot)).ToArray();
        ToggleTouchModeCommand = new RelayCommand(() => SetToggle(
            _browser.TouchMode,
            !_browser.TouchMode,
            enabled => _browser.TouchMode = enabled,
            "Toast.TouchModeOn",
            "Toast.TouchModeOff"));

        ZoomInCommand = new RelayCommand(() => _browser.ZoomFactor = Math.Clamp(_browser.ZoomFactor + 0.1, 0.25, 5.0));
        ZoomOutCommand = new RelayCommand(() => _browser.ZoomFactor = Math.Clamp(_browser.ZoomFactor - 0.1, 0.25, 5.0));
        ResetZoomCommand = new RelayCommand(() => _browser.ZoomFactor = 1.0);
        // 不透明度步进 5%，与设置区 −/+ 按钮一致
        OpacityInCommand = new RelayCommand(() => WindowOpacity = Math.Clamp(WindowOpacity + 0.05, 0.1, 1.0));
        OpacityOutCommand = new RelayCommand(() => WindowOpacity = Math.Clamp(WindowOpacity - 0.05, 0.1, 1.0));
        ResetOpacityCommand = new RelayCommand(() => WindowOpacity = 1.0);
        RestoreDefaultSettingsCommand = new RelayCommand(RestoreDefaults);
        ClearBrowsingDataCommand = new AsyncRelayCommand(ClearBrowsingDataAsync);
        CancelDownloadCommand = new RelayCommand(parameter => CancelDownload(parameter));
        RetryDownloadCommand = new RelayCommand(parameter => RetryDownload(parameter));
        OpenDownloadFileCommand = new RelayCommand(parameter => OpenDownloadFile(parameter));
        OpenDownloadFolderCommand = new RelayCommand(parameter => OpenDownloadFolder(parameter));
        ClearFinishedDownloadsCommand = new RelayCommand(_browser.ClearFinishedDownloads);
        SetThemeDarkCommand = new RelayCommand(() => SetTheme(ThemeService.Dark));
        SetThemeLightCommand = new RelayCommand(() => SetTheme(ThemeService.Light));
        SetThemeSystemCommand = new RelayCommand(() => SetTheme(ThemeService.System));
        SetHotkeyScopeBlacklistCommand = new RelayCommand(() => SetHotkeyScope(HotkeyScope.Blacklist));
        SetHotkeyScopeAllAppsCommand = new RelayCommand(() => SetHotkeyScope(HotkeyScope.AllApps));
        SetHotkeyScopeOffCommand = new RelayCommand(() => SetHotkeyScope(HotkeyScope.Off));
        SetLanguageZhCommand = new RelayCommand(() => SetLanguage(LocalizationService.ZhCn));
        SetLanguageEnCommand = new RelayCommand(() => SetLanguage(LocalizationService.EnUs));
        MoveBrowserToCornerCommand = new RelayCommand(MoveBrowserToCorner);
        ApplyWindowSizeCommand = new RelayCommand(ApplyWindowSizeFromInput);
        ApplyOpacityCommand = new RelayCommand(ApplyOpacityFromInput);
        ApplyZoomCommand = new RelayCommand(ApplyZoomFromInput);

        _toastTimer = new DispatcherTimer { Interval = DefaultToastDuration };
        _toastTimer.Tick += ToastTimer_OnTick;
        // 相对时间文案（今天/昨天）跨天后不会随时间戳变化自动刷新：
        // 每分钟比对一次本地日期，跨天时全量重算两个列表的 TimeDisplay。
        _relativeTimeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
        _relativeTimeTimer.Tick += RelativeTimeTimer_OnTick;
        _relativeTimeTimer.Start();
        _browser.BrowserStateChanged += Browser_OnBrowserStateChanged;
        _browser.ZoomChanged += Browser_OnZoomChanged;
        _browser.DownloadsChanged += Browser_OnDownloadsChanged;
        _browser.Downloads.CollectionChanged += Downloads_CollectionChanged;
        LocalizationService.LanguageChanged += Localization_OnLanguageChanged;
        UpdateDownloadsBadge();
        SyncWindowSizeTexts();
        SyncOpacityZoomTexts();
        RefreshThemeLanguageFlags();
        // 首次全量对齐
        RefreshFromBrowser(BrowserStateChangeKind.All);
    }

    public EntryListViewModel Favorites { get; }

    public EntryListViewModel History { get; }

    public GroupsViewModel Groups { get; }

    /// <summary>下载页上面的「下载视频」面板，和设置里的「下载组件」。</summary>
    public VideoDownloadViewModel Video { get; }

    public RelayCommand GoBackCommand { get; }

    public RelayCommand GoForwardCommand { get; }

    public RelayCommand ToggleModeCommand { get; }

    public RelayCommand SetBrowsingModeCommand { get; }

    public RelayCommand SetFloatingModeCommand { get; }

    public AsyncRelayCommand TogglePlaybackCommand { get; }

    public RelayCommand ReloadCommand { get; }

    public RelayCommand NavigateCommand { get; }

    public RelayCommand NavigateFromAddressBarCommand { get; }

    public AsyncRelayCommand ToggleFavoriteCommand { get; }

    public RelayCommand OpenItemCommand { get; }

    public AsyncRelayCommand RemoveFavoriteCommand { get; }

    public AsyncRelayCommand RemoveHistoryCommand { get; }

    // 按键绑定面板的五行（下标为 HotkeySlot）；XAML 按名字绑定下面五个属性
    private readonly HotkeyRowViewModel[] _hotkeyRows;

    public HotkeyRowViewModel ToggleModeHotkey => _hotkeyRows[(int)HotkeySlot.ToggleMode];

    public HotkeyRowViewModel PlaybackHotkey => _hotkeyRows[(int)HotkeySlot.Playback];

    public HotkeyRowViewModel HideHotkey => _hotkeyRows[(int)HotkeySlot.Hide];

    public HotkeyRowViewModel SeekBackwardHotkey => _hotkeyRows[(int)HotkeySlot.SeekBackward];

    public HotkeyRowViewModel SeekForwardHotkey => _hotkeyRows[(int)HotkeySlot.SeekForward];

    public RelayCommand ZoomInCommand { get; }

    public RelayCommand ZoomOutCommand { get; }

    public RelayCommand ResetZoomCommand { get; }

    public RelayCommand OpacityInCommand { get; }

    public RelayCommand OpacityOutCommand { get; }

    public RelayCommand ResetOpacityCommand { get; }

    public RelayCommand RestoreDefaultSettingsCommand { get; }

    public AsyncRelayCommand ClearBrowsingDataCommand { get; }

    public RelayCommand CancelDownloadCommand { get; }

    public RelayCommand RetryDownloadCommand { get; }

    public RelayCommand OpenDownloadFileCommand { get; }

    public RelayCommand OpenDownloadFolderCommand { get; }

    public RelayCommand ClearFinishedDownloadsCommand { get; }

    public RelayCommand ToggleDownloadLogCommand { get; }

    public RelayCommand SetThemeDarkCommand { get; }

    public RelayCommand SetThemeLightCommand { get; }

    public RelayCommand SetThemeSystemCommand { get; }

    public RelayCommand SetHotkeyScopeBlacklistCommand { get; }

    public RelayCommand SetHotkeyScopeAllAppsCommand { get; }

    public RelayCommand SetHotkeyScopeOffCommand { get; }

    public RelayCommand SetLanguageZhCommand { get; }

    public RelayCommand SetLanguageEnCommand { get; }

    public RelayCommand MoveBrowserToCornerCommand { get; }

    public RelayCommand ApplyWindowSizeCommand { get; }

    public RelayCommand ApplyOpacityCommand { get; }

    public RelayCommand ApplyZoomCommand { get; }

    /// <summary>当前是否为浏览模式（分段控件高亮）。</summary>
    public bool IsBrowsingMode => _browser.CurrentMode == WindowMode.Free;

    /// <summary>当前是否为浮窗模式（分段控件高亮）。</summary>
    public bool IsFloatingMode => _browser.CurrentMode == WindowMode.Fixed;

    /// <summary>切换到浏览的动作型 tooltip（含当前快捷键）。</summary>
    public string SwitchToBrowsingTooltip =>
        LocalizationService.Format("Mode.SwitchToBrowsingTooltip", FormatHotkey(HotkeySlot.ToggleMode));

    /// <summary>切换到浮窗的动作型 tooltip（含当前快捷键）。</summary>
    public string SwitchToFloatingTooltip =>
        LocalizationService.Format("Mode.SwitchToFloatingTooltip", FormatHotkey(HotkeySlot.ToggleMode));

    /// <summary>播放按钮 tooltip（含当前快捷键）。</summary>
    public string PlaybackTooltip =>
        LocalizationService.Format("Toolbar.PlaybackTooltip", FormatHotkey(HotkeySlot.Playback));

    /// <summary>
    /// 播放按钮图标，和主窗标题栏的一样显示点下去会做的事：视频在播放时显示暂停（E769），暂停 / 没有视频时显示播放（E768）。
    /// 状态来自页面的播放事件（见 <see cref="IControlBrowser.IsVideoPlaying"/>）。
    /// </summary>
    public string PlaybackGlyph => _browser.IsVideoPlaying ? "" : "";

    /// <summary>鼠标穿透说明 tooltip（含模式快捷键：穿透时只能按它回浏览模式调整）；触屏模式下说明这项不生效。</summary>
    public string ClickThroughTooltip => _browser.TouchMode
        ? LocalizationService.Get("Settings.TouchModeOverrides")
        : LocalizationService.Format("Settings.ClickThroughTooltip", FormatHotkey(HotkeySlot.ToggleMode));

    /// <summary>隐藏标题栏说明 tooltip；触屏模式下说明这项不生效。</summary>
    public string AutoHideTitleBarTooltip => LocalizationService.Get(
        _browser.TouchMode ? "Settings.TouchModeOverrides" : "Settings.AutoHideTitleBarTooltip");

    /// <summary>控制按钮说明 tooltip；触屏模式下说明这项不生效。</summary>
    public string TitleBarControlsTooltip => LocalizationService.Get(
        _browser.TouchMode ? "Settings.TouchModeOverrides" : "Settings.TitleBarControlsTooltip");

    public string StatusMessage
    {
        get => _statusMessage;
        private set => SetProperty(ref _statusMessage, value);
    }

    public string CurrentAddress
    {
        get => _currentAddress;
        private set => SetProperty(ref _currentAddress, value);
    }

    public string FavoriteToggleText
    {
        get => _favoriteToggleText;
        private set => SetProperty(ref _favoriteToggleText, value);
    }

    public bool IsCurrentFavorite
    {
        get => _isCurrentFavorite;
        private set => SetProperty(ref _isCurrentFavorite, value);
    }

    public bool CanGoBack
    {
        get => _canGoBack;
        private set => SetProperty(ref _canGoBack, value);
    }

    public bool CanGoForward
    {
        get => _canGoForward;
        private set => SetProperty(ref _canGoForward, value);
    }

    public bool IsNavigating
    {
        get => _isNavigating;
        private set => SetProperty(ref _isNavigating, value);
    }

    /// <summary>侧栏当前页。切到列表页时从源同步一次：隐藏期间的变更没有跟着刷新。</summary>
    public ControlPage Page
    {
        get => _page;
        set
        {
            var previous = _page;
            if (!SetProperty(ref _page, value))
            {
                return;
            }

            if (previous == ControlPage.Keys)
            {
                // 录制中离开按键页：看不到键帽了，不能继续挂起热键等按键
                CancelActiveRecording();
            }

            VisibleList?.Refresh();
            Groups.SetVisible(IsGroupsPage);
            if (IsDownloadsPage)
            {
                Video.CheckForUpdateDaily();
            }

            OnPropertyChanged(nameof(IsFavoritesPage));
            OnPropertyChanged(nameof(IsHistoryPage));
            OnPropertyChanged(nameof(IsGroupsPage));
            OnPropertyChanged(nameof(IsDownloadsPage));
            OnPropertyChanged(nameof(IsKeysPage));
            OnPropertyChanged(nameof(IsSettingsPage));
        }
    }

    // 侧栏单选按钮的双向绑定：只响应选中，取消选中由另一个按钮的选中带来
    public bool IsFavoritesPage { get => IsPage(ControlPage.Favorites); set => SelectPage(ControlPage.Favorites, value); }

    public bool IsHistoryPage { get => IsPage(ControlPage.History); set => SelectPage(ControlPage.History, value); }

    public bool IsGroupsPage { get => IsPage(ControlPage.Groups); set => SelectPage(ControlPage.Groups, value); }

    public bool IsDownloadsPage { get => IsPage(ControlPage.Downloads); set => SelectPage(ControlPage.Downloads, value); }

    public bool IsKeysPage { get => IsPage(ControlPage.Keys); set => SelectPage(ControlPage.Keys, value); }

    public bool IsSettingsPage { get => IsPage(ControlPage.Settings); set => SelectPage(ControlPage.Settings, value); }

    private bool IsPage(ControlPage page) => _page == page;

    private void SelectPage(ControlPage page, bool selected)
    {
        if (selected)
        {
            Page = page;
        }
    }

    private EntryListViewModel? VisibleList => _page switch
    {
        ControlPage.Favorites => Favorites,
        ControlPage.History => History,
        _ => null,
    };

    /// <summary>筛选列表用的关键词（来自地址栏），空 = 不筛选。</summary>
    public string SearchText
    {
        get => _searchText;
        private set
        {
            if (SetProperty(ref _searchText, value))
            {
                OnPropertyChanged(nameof(SearchHint));
                OnPropertyChanged(nameof(HasSearchHint));
            }
        }
    }

    /// <summary>筛选时列表下面的提示：回车会去 B 站搜索。输入的是网址（如 bilibili.com）时回车是打开它，不提示。</summary>
    public string SearchHint => HasSearchHint ? LocalizationService.Format("Search.EnterHint", _searchText) : string.Empty;

    public bool HasSearchHint => _searchText.Length > 0 && NavigationTarget.IsSearch(_searchText);

    /// <summary>
    /// 用户在地址栏输入时按关键词筛选收藏、历史和分组（停手后才筛，避免每敲一键都全量比对）；清空或变回网址时立即恢复完整列表。
    /// 当前页不是列表时先切到收藏页。
    /// </summary>
    public void SearchFromAddressBar(string? input)
    {
        var query = NavigationTarget.GetListQuery(input, _browser.CurrentAddress);
        if (query.Length == 0)
        {
            ClearSearch();
            return;
        }

        _pendingQuery = query;
        if (_searchDebounceTimer is null)
        {
            _searchDebounceTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(AppConfig.Ui.SearchDebounceMs),
            };
            _searchDebounceTimer.Tick += SearchDebounceTimer_OnTick;
        }

        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    public void ClearSearch()
    {
        _searchDebounceTimer?.Stop();
        ApplySearch(string.Empty);
    }

    private void SearchDebounceTimer_OnTick(object? sender, EventArgs e)
    {
        _searchDebounceTimer?.Stop();
        ApplySearch(_pendingQuery);
    }

    private void ApplySearch(string query)
    {
        if (query.Length > 0 && VisibleList is null && !IsGroupsPage)
        {
            Page = ControlPage.Favorites;
        }

        SearchText = query;
        Favorites.SetQuery(query, visible: IsFavoritesPage);
        History.SetQuery(query, visible: IsHistoryPage);
        Groups.SetQuery(query);
    }

    public string ToastMessage
    {
        get => _toastMessage;
        private set => SetProperty(ref _toastMessage, value);
    }

    /// <summary>
    /// 当前 Toast 的严重度（Info/Success/Warning/Error）。
    /// XAML 端用 DataTrigger 据此切换图标与强调色。
    /// </summary>
    public StatusLevel ToastSeverity
    {
        get => _toastSeverity;
        private set => SetProperty(ref _toastSeverity, value);
    }

    public bool IsToastVisible
    {
        get => _isToastVisible;
        private set => SetProperty(ref _isToastVisible, value);
    }

    public Visibility ToastVisibility
    {
        get => _toastVisibility;
        private set => SetProperty(ref _toastVisibility, value);
    }

    /// <summary>
    /// 当前页面缩放百分比文本，如 "120%"。
    /// </summary>
    public string ZoomPercentageText => $"{Math.Round(_browser.ZoomFactor * 100)}%";

    /// <summary>
    /// 下载列表，直接转发自浏览器宿主。
    /// </summary>
    public ObservableCollection<DownloadItem> Downloads => _browser.Downloads;

    /// <summary>
    /// 下载按钮角标文本（进行中数量，无括号）。
    /// </summary>
    public string DownloadsBadgeText
    {
        get => _downloadsBadgeText;
        private set => SetProperty(ref _downloadsBadgeText, value);
    }

    private string _downloadsBadgeText = string.Empty;

    /// <summary>是否显示下载角标（有进行中任务时）。</summary>
    public bool HasDownloadsBadge => _hasDownloadsBadge;
    private bool _hasDownloadsBadge;

    /// <summary>
    /// 是否存在中断的下载任务（用于角标变红警示，提醒用户重试或处理）。
    /// 仅在角标可见（仍有进行中任务）时联动显示。
    /// </summary>
    public bool HasInterruptedDownloads
    {
        get => _hasInterruptedDownloads;
        private set => SetProperty(ref _hasInterruptedDownloads, value);
    }

    private bool _hasInterruptedDownloads;

    /// <summary>有两个以上在下（含排队的）时显示「全部取消」。</summary>
    public bool CanCancelAllDownloads
    {
        get => _canCancelAllDownloads;
        private set => SetProperty(ref _canCancelAllDownloads, value);
    }

    private bool _canCancelAllDownloads;

    internal void CancelAllDownloads()
    {
        foreach (var item in Downloads.Where(item => item.CanCancel).ToList())
        {
            _browser.CancelDownload(item);
        }
    }

    /// <summary>下载列表是否为空（用于空状态展示）。</summary>
    public bool HasNoDownloads => _hasNoDownloads;
    private bool _hasNoDownloads = true;

    /// <summary>没有下载任务，「下载视频」面板也没开着。</summary>
    public bool ShowDownloadsEmptyText => _hasNoDownloads && !Video.IsOpen;

    /// <summary>
    /// 下载列表为空时的提示文案。缓存本地化字符串，仅在语言切换时刷新。
    /// </summary>
    public string DownloadsEmptyText => _downloadsEmptyText;
    private string _downloadsEmptyText = LocalizationService.Get("Downloads.Empty");

    /// <summary>
    /// 全量刷新（兼容旧调用点，如恢复默认设置）。
    /// </summary>
    public void RefreshFromBrowser() => RefreshFromBrowser(BrowserStateChangeKind.All);

    /// <summary>
    /// 按 <paramref name="kind"/> 增量刷新控制窗状态，避免状态文案变化时同步历史/收藏列表。
    /// </summary>
    public void RefreshFromBrowser(BrowserStateChangeKind kind)
    {
        if (kind == BrowserStateChangeKind.None)
        {
            return;
        }

        var previousStatus = StatusMessage;

        if (kind.HasFlag(BrowserStateChangeKind.Mode))
        {
            OnPropertyChanged(nameof(IsBrowsingMode));
            OnPropertyChanged(nameof(IsFloatingMode));
            NotifyHotkeyDependentTexts();
            RefreshHotkeyScopeFlags();
            RefreshClickThroughFlags();
        }

        if (kind.HasFlag(BrowserStateChangeKind.Status))
        {
            StatusMessage = _browser.StatusMessage;
        }

        if (kind.HasFlag(BrowserStateChangeKind.Navigation))
        {
            CurrentAddress = _browser.CurrentAddress;
            CanGoBack = _browser.CanGoBack;
            CanGoForward = _browser.CanGoForward;
            IsNavigating = _browser.IsNavigating;

            RefreshCurrentFavorite();

            GoBackCommand.RaiseCanExecuteChanged();
            GoForwardCommand.RaiseCanExecuteChanged();
        }

        if (kind.HasFlag(BrowserStateChangeKind.Favorites))
        {
            // 只刷新正在显示的页，其它页切过去时再从源同步
            if (IsFavoritesPage)
            {
                Favorites.Refresh();
            }

            // 收藏列表变更时同步当前页星标（即使未带 Navigation）
            if (!kind.HasFlag(BrowserStateChangeKind.Navigation))
            {
                RefreshCurrentFavorite();
            }
        }

        if (kind.HasFlag(BrowserStateChangeKind.History) && IsHistoryPage)
        {
            History.Refresh();
        }

        if (kind.HasFlag(BrowserStateChangeKind.Status)
            && !string.Equals(previousStatus, StatusMessage, StringComparison.Ordinal)
            && ShouldToast(_browser.LastStatusLevel))
        {
            ShowToast(StatusMessage, _browser.LastStatusLevel);
        }

        if (kind.HasFlag(BrowserStateChangeKind.Playback))
        {
            OnPropertyChanged(nameof(PlaybackGlyph));
        }

        if (kind.HasFlag(BrowserStateChangeKind.Appearance))
        {
            OnPropertyChanged(nameof(ZoomPercentageText));
            OnPropertyChanged(nameof(OpacityPercentageText));
            OnPropertyChanged(nameof(WindowOpacity));
            // 回填在 SyncOpacityZoomTexts 内部按焦点逐框跳过：正在编辑（含清空重输）的
            // 输入框不被覆盖。窗口尺寸由 ControlWindow.RefreshWindowSizeDisplay 在焦点安全时同步。
            SyncOpacityZoomTexts();
        }
    }

    /// <summary>同步当前页收藏态与收藏按钮文案（导航、收藏列表变更、语言切换时调用）。</summary>
    private void RefreshCurrentFavorite()
    {
        IsCurrentFavorite = _browser.IsFavorite(_browser.CurrentAddress);
        FavoriteToggleText = IsCurrentFavorite
            ? LocalizationService.Get("Fav.Added", "已收藏")
            : LocalizationService.Get("Fav.Add", "收藏当前页");
    }

    public void Dispose()
    {
        if (IsRecordingAnyKey)
        {
            StopHotkeyRecording();
        }

        _browser.BrowserStateChanged -= Browser_OnBrowserStateChanged;
        _browser.ZoomChanged -= Browser_OnZoomChanged;
        _browser.DownloadsChanged -= Browser_OnDownloadsChanged;
        _browser.Downloads.CollectionChanged -= Downloads_CollectionChanged;
        Groups.Dispose();
        Video.Dispose();
        LocalizationService.LanguageChanged -= Localization_OnLanguageChanged;
        _toastTimer.Stop();
        _toastTimer.Tick -= ToastTimer_OnTick;
        _relativeTimeTimer.Stop();
        _relativeTimeTimer.Tick -= RelativeTimeTimer_OnTick;

        if (_searchDebounceTimer is not null)
        {
            _searchDebounceTimer.Stop();
            _searchDebounceTimer.Tick -= SearchDebounceTimer_OnTick;
            _searchDebounceTimer = null;
        }
    }

    private void RelativeTimeTimer_OnTick(object? sender, EventArgs e)
    {
        var today = DateTime.Now.Date;
        if (today == _lastRelativeRefreshDate)
        {
            return;
        }

        _lastRelativeRefreshDate = today;
        RefreshAllRelativeTimes();
    }

    /// <summary>重算收藏 / 历史条目的相对时间文案（跨天、切换语言时调用）。</summary>
    private void RefreshAllRelativeTimes()
    {
        Favorites.RefreshRelativeTimes();
        History.RefreshRelativeTimes();
    }

    private async Task ToggleFavoriteAsync()
    {
        if (IsCurrentFavorite)
        {
            await _browser.RemoveFavoriteAsync(_browser.CurrentAddress).ConfigureAwait(true);
            return;
        }

        await _browser.AddCurrentPageToFavoritesAsync().ConfigureAwait(true);
    }

    private void NavigateToItem(object? parameter)
    {
        if (parameter is ControlItemViewModel item)
        {
            _browser.NavigateTo(item.Url);
        }
    }

    private void NavigateFromAddressBar(object? parameter)
    {
        if (parameter is string input && input.Length > 0)
        {
            // 粘贴的是文件夹路径：和「打开文件夹」一样变成分组
            if (LocalVideo.TryGetPath(input, out var path) && Directory.Exists(path))
            {
                _ = OpenFolderAsync(path);
                return;
            }

            _browser.NavigateTo(input);
        }
    }

    /// <summary>「下载视频」：转到下载页，解析当前网页。</summary>
    internal void DownloadCurrentVideo() => DownloadVideos([(CurrentAddress, string.Empty)]);

    /// <summary>下载列表里选中的一个或几个网页里的视频。</summary>
    internal void DownloadVideos(IReadOnlyList<(string Url, string Title)> videos)
    {
        Video.Open(videos);
        if (Video.IsOpen)
        {
            Page = ControlPage.Downloads;
        }
    }

    /// <summary>「打开文件夹」：正开着一个分组时把里面的视频加进去，否则变成一个新分组并打开。</summary>
    internal Task OpenFolderAsync(string folder)
    {
        if (IsGroupsPage && Groups.Current is { } group)
        {
            return Groups.AddFolderAsync(group, folder);
        }

        Page = ControlPage.Groups;
        return Groups.CreateFromFolderAsync(folder);
    }

    private async Task RemoveFavoriteAsync(object? parameter)
    {
        foreach (var item in EntryListViewModel.ToItems(parameter))
        {
            await _browser.RemoveFavoriteAsync(item.Url).ConfigureAwait(true);
        }
    }

    private async Task RemoveHistoryAsync(object? parameter)
    {
        foreach (var item in EntryListViewModel.ToItems(parameter))
        {
            await _browser.RemoveHistoryEntryAsync(item.Url).ConfigureAwait(true);
        }
    }

    private void Browser_OnBrowserStateChanged(object? sender, BrowserStateChangedEventArgs e)
        => RefreshFromBrowser(e.Kind);

    private void Browser_OnZoomChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(ZoomPercentageText));
        // 回填按焦点逐框跳过（提交/失焦时由 Apply 路径刷新），与 RefreshFromBrowser(Appearance) 策略一致
        SyncOpacityZoomTexts();
    }

    private void Browser_OnDownloadsChanged(object? sender, EventArgs e)
    {
        // DownloadsEmptyText 仅在语言切换时变化（已缓存），无需每次下载进度更新都通知。
        // HasNoDownloads 跨边界时的 EmptyText 通知由 UpdateDownloadsBadge 内部处理。
        UpdateDownloadsBadge();
    }

    private void Downloads_CollectionChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        // 新增下载时自动切到下载页
        if (e.Action == System.Collections.Specialized.NotifyCollectionChangedAction.Add && _browser.Downloads.Count > 0)
        {
            Page = ControlPage.Downloads;
        }
        // 角标与空状态文案由 Browser_OnDownloadsChanged 统一刷新，
        // 避免双订阅（CollectionChanged + DownloadsChanged）重复计算 O(n) 扫描。
    }

    private void UpdateDownloadsBadge()
    {
        var inProgress = 0;
        var interrupted = 0;
        foreach (var item in _browser.Downloads)
        {
            if (item.State == DownloadState.InProgress) inProgress++;
            else if (item.State == DownloadState.Interrupted) interrupted++;
        }
        DownloadsBadgeText = inProgress > 0
            ? inProgress.ToString()
            : interrupted > 0
                ? interrupted.ToString()
                : string.Empty;
        HasInterruptedDownloads = interrupted > 0;
        CanCancelAllDownloads = inProgress > 1;

        // 仅在值实际变化时通知，避免下载进行中每 100ms 触发无意义的绑定重算
        var newHasBadge = !string.IsNullOrEmpty(DownloadsBadgeText);
        if (_hasDownloadsBadge != newHasBadge)
        {
            _hasDownloadsBadge = newHasBadge;
            OnPropertyChanged(nameof(HasDownloadsBadge));
        }
        var newHasNoDownloads = _browser.Downloads.Count == 0;
        if (_hasNoDownloads != newHasNoDownloads)
        {
            _hasNoDownloads = newHasNoDownloads;
            OnPropertyChanged(nameof(HasNoDownloads));
            OnPropertyChanged(nameof(ShowDownloadsEmptyText));
            OnPropertyChanged(nameof(DownloadsEmptyText));
        }
    }

    private void RestoreDefaults()
    {
        _browser.RestoreDefaultSettings();
        RefreshFromBrowser();
        SyncOpacityZoomTexts();
        SyncWindowSizeTexts();
        ShowToast(LocalizationService.Get("Toast.RestoredDefaults", "已恢复默认设置"), StatusLevel.Success);
    }

    private async Task ClearBrowsingDataAsync()
    {
        try
        {
            if (!await _browser.ClearBrowsingDataAsync().ConfigureAwait(true))
            {
                StatusMessage = _browser.StatusMessage;
            }
        }
        catch (Exception ex)
        {
            var msg = LocalizationService.Format("Status.ClearBrowsingDataFailed", ex.Message);
            StatusMessage = msg;
            ShowToast(msg, StatusLevel.Error);
        }
    }

    /// <summary>导出配置到 <paramref name="path"/>，结果用 Toast 提示。</summary>
    public async Task ExportConfigAsync(string path)
    {
        try
        {
            var (favorites, history, groups) = await _browser.ExportConfigAsync(path).ConfigureAwait(true);
            ShowToast(LocalizationService.Format("Toast.ConfigExported", favorites, history, groups), StatusLevel.Success);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            FileLogger.LogException(ex, "Export config");
            ShowToast(LocalizationService.Format("Status.ConfigExportFailed", ex.Message), StatusLevel.Error);
        }
    }

    /// <summary>读取并校验要导入的配置文件；不可用时 Toast 提示原因并返回 null。</summary>
    public async Task<ConfigBundle?> ReadConfigAsync(string path)
    {
        try
        {
            return await ConfigBackupService.ReadAsync(path).ConfigureAwait(true);
        }
        catch (ConfigImportException ex)
        {
            ShowToast(LocalizationService.Get(ex.Error switch
            {
                ConfigImportError.NotConfigFile => "Status.ConfigNotRecognized",
                ConfigImportError.NewerVersion => "Status.ConfigNewerVersion",
                ConfigImportError.TooLarge => "Status.ConfigTooLarge",
                _ => "Status.ConfigCorrupted",
            }), StatusLevel.Warning);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            FileLogger.LogException(ex, "Read config");
            ShowToast(LocalizationService.Format("Status.ConfigImportFailed", ex.Message), StatusLevel.Error);
        }

        return null;
    }

    /// <summary>
    /// 现有收藏 / 浏览记录 / 分组里是否有文件里没有的内容：有时替换会去掉它们，需要先问用户（文件不含某一段时那一份不动）。
    /// 没有时合并与替换结果相同，不必询问。
    /// </summary>
    public bool ConfigWouldReplaceEntries(ConfigBundle bundle) =>
        (bundle.Favorites is { } favorites && EntryMerge.CountMissing(_browser.FavoriteEntries, favorites, e => e.Url) > 0) ||
        (bundle.History is { } history && EntryMerge.CountMissing(_browser.HistoryEntries, history, e => e.Url) > 0) ||
        (bundle.Groups is { } groups && _browser.Groups.Groups.Any(current =>
            groups.Find(group => group.Id == current.Id) is not { } same ||
            !string.Equals(same.Name, current.Name, StringComparison.Ordinal) ||
            EntryMerge.CountMissing(current.Entries, same.Entries, e => e.Url) > 0));

    /// <summary>文件里的窗口大小 / 位置与当前比较；文件不含设置段时返回 null（不涉及窗口）。</summary>
    public ImportWindowBoundsDiff? CompareImportedWindowBounds(ConfigBundle bundle) =>
        bundle.Settings is { } settings ? _browser.CompareImportedWindowBounds(settings) : null;

    /// <summary>
    /// 导入已校验的配置并刷新界面；<paramref name="mergeLists"/> 决定收藏 / 浏览记录合并还是替换，
    /// <paramref name="applyWindowBounds"/> 决定窗口大小与位置用文件里的还是保持现在的。
    /// </summary>
    public async Task ImportConfigAsync(ConfigBundle bundle, bool mergeLists, bool applyWindowBounds)
    {
        try
        {
            await _browser.ImportConfigAsync(bundle, mergeLists, applyWindowBounds).ConfigureAwait(true);
            RefreshFromBrowser();
            SyncOpacityZoomTexts();
            SyncWindowSizeTexts();
            ShowToast(
                LocalizationService.Format(
                    "Toast.ConfigImported", bundle.Favorites?.Count ?? 0, bundle.History?.Count ?? 0, bundle.Groups?.Count ?? 0),
                StatusLevel.Success);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            FileLogger.LogException(ex, "Import config");
            ShowToast(LocalizationService.Format("Status.ConfigImportFailed", ex.Message), StatusLevel.Error);
        }
    }

    private void CancelDownload(object? parameter)
    {
        if (parameter is DownloadItem item)
        {
            _browser.CancelDownload(item);
        }
    }

    private void RetryDownload(object? parameter)
    {
        if (parameter is DownloadItem item)
        {
            _browser.RetryDownload(item);
        }
    }

    private void OpenDownloadFile(object? parameter)
    {
        if (parameter is DownloadItem item)
        {
            _browser.OpenDownloadFile(item);
        }
    }

    private static void ToggleDownloadLog(object? parameter)
    {
        if (parameter is DownloadItem item)
        {
            item.IsLogOpen = !item.IsLogOpen;
        }
    }

    private void OpenDownloadFolder(object? parameter)
    {
        if (parameter is DownloadItem item)
        {
            _browser.OpenDownloadFolder(item);
        }
    }

    private static bool ShouldToast(StatusLevel level)
    {
        return level is StatusLevel.Success or StatusLevel.Warning or StatusLevel.Error;
    }

    /// <summary>控制窗代码里的操作结果提示（如更改数据目录时的校验）。</summary>
    /// <param name="duration">显示多久；null 用默认时长（较长的说明性提示可以给长一些）。</param>
    public void ShowNotice(string message, StatusLevel level, TimeSpan? duration = null) => ShowToast(message, level, duration);

    private static readonly TimeSpan DefaultToastDuration = TimeSpan.FromSeconds(2.4);

    private void ShowToast(string message) => ShowToast(message, StatusLevel.Info);

    private void ShowToast(string message, StatusLevel severity, TimeSpan? duration = null)
    {
        ToastMessage = message;
        ToastSeverity = severity;
        IsToastVisible = true;
        ToastVisibility = Visibility.Visible;
        _toastTimer.Stop();
        _toastTimer.Interval = duration ?? DefaultToastDuration;
        _toastTimer.Start();
    }

    private void ToastTimer_OnTick(object? sender, EventArgs e)
    {
        _toastTimer.Stop();
        IsToastVisible = false;
        _ = HideToastAfterAnimationAsync();
    }

    private async Task HideToastAfterAnimationAsync()
    {
        await Task.Delay(180).ConfigureAwait(true);
        if (!IsToastVisible)
        {
            ToastVisibility = Visibility.Collapsed;
        }
    }

    // 当前正在录制的热键槽位（同一时刻至多一个），null 为未在录制
    private HotkeySlot? _recordingSlot;
    private ModifierKeys _currentRecordingModifiers;

    internal HotkeySlot? RecordingSlot => _recordingSlot;

    public bool IsRecordingAnyKey => _recordingSlot is not null;

    /// <summary>键帽文字：录制中显示已按住的修饰键加省略号，否则显示当前热键。</summary>
    internal string GetHotkeyText(HotkeySlot slot) => _recordingSlot == slot
        ? HotkeyFormatter.GetModifiersString(_currentRecordingModifiers) + "..."
        : FormatHotkey(slot);

    /// <summary>
    /// 录制用的实际按键：Alt 组合报 System、输入法处理中（中文输入法开着时的字母键）报 ImeProcessed、死键报 DeadCharProcessed，
    /// 真实键分别在 SystemKey / ImeProcessedKey / DeadCharProcessedKey 里。直接用 Key 会把占位键录成热键，永远不触发。
    /// </summary>
    internal static Key ResolveRecordedKey(Key key, Key systemKey, Key imeProcessedKey, Key deadCharProcessedKey) => key switch
    {
        Key.System => systemKey,
        Key.ImeProcessed => imeProcessedKey,
        Key.DeadCharProcessed => deadCharProcessedKey,
        _ => key,
    };

    /// <summary>开始录制：一次只录一组（切到别的组时原来的作废），挂起内置热键并提示。</summary>
    internal void StartRecording(HotkeySlot slot)
    {
        _recordingSlot = slot;
        _currentRecordingModifiers = ModifierKeys.None;
        _browser.SetHotkeyRecordingActive(true);
        NotifyHotkeyDependentTexts();
        ShowToast(LocalizationService.Get($"Toast.Record{slot}"), StatusLevel.Info);
    }

    public void UpdateRecordingModifiers(ModifierKeys modifiers)
    {
        _currentRecordingModifiers = modifiers;
        if (_recordingSlot is { } slot)
        {
            _hotkeyRows[(int)slot].Refresh();
        }
    }

    public void FinishRecordingKey(Key key, ModifierKeys modifiers)
    {
        if (_recordingSlot is not { } slot)
        {
            return;
        }

        if (key == Key.Escape)
        {
            StopHotkeyRecording();
            NotifyHotkeyDependentTexts();
            ShowToast(LocalizationService.Get("Toast.RecordCanceled"), StatusLevel.Warning);
            return;
        }

        // 成功时读回实际生效值并提示；失败提示被占用（可能被五组热键任一组占用）
        if (_browser.TrySetHotkey(slot, key, modifiers))
        {
            ShowToast(LocalizationService.Format($"Toast.{slot}Set", FormatHotkey(slot)), StatusLevel.Success);
        }
        else
        {
            ShowToast(LocalizationService.Get("Toast.HotkeyInUse"), StatusLevel.Warning);
        }

        StopHotkeyRecording();
        NotifyHotkeyDependentTexts();
    }

    /// <summary>
    /// 静默取消进行中的录制并恢复钩子（不弹 toast）。
    /// 供控制窗被程序化隐藏前调用（如录制中切到浮窗模式）。
    /// </summary>
    public void CancelActiveRecording()
    {
        if (!IsRecordingAnyKey)
        {
            return;
        }

        StopHotkeyRecording();
        NotifyHotkeyDependentTexts();
    }

    private void StopHotkeyRecording()
    {
        _recordingSlot = null;
        _currentRecordingModifiers = ModifierKeys.None;
        _browser.SetHotkeyRecordingActive(false);
    }


    public string BrowserWindowWidthText
    {
        get => _browserWindowWidthText;
        // 输入中不立刻改窗体，失焦 / 回车由 Apply 提交
        set => SetProperty(ref _browserWindowWidthText, value ?? string.Empty);
    }

    public string BrowserWindowHeightText
    {
        get => _browserWindowHeightText;
        set => SetProperty(ref _browserWindowHeightText, value ?? string.Empty);
    }

    private string _browserWindowWidthText = string.Empty;
    private string _browserWindowHeightText = string.Empty;

    /// <summary>
    /// 用主窗当前尺寸刷新设置里的宽高文本（调用方需确保用户未在编辑输入框）。
    /// </summary>
    public void SyncWindowSizeTexts()
    {
        var widthText = Math.Round(_browser.BrowserWindowWidth).ToString();
        var heightText = Math.Round(_browser.BrowserWindowHeight).ToString();

        if (string.Equals(_browserWindowWidthText, widthText, StringComparison.Ordinal)
            && string.Equals(_browserWindowHeightText, heightText, StringComparison.Ordinal))
        {
            return;
        }

        _browserWindowWidthText = widthText;
        _browserWindowHeightText = heightText;
        OnPropertyChanged(nameof(BrowserWindowWidthText));
        OnPropertyChanged(nameof(BrowserWindowHeightText));
    }

    /// <summary>提交输入框里的窗口大小（回车或失焦）；和现在一样时什么都不做。</summary>
    private void ApplyWindowSizeFromInput(object? parameter = null)
    {
        if (string.Equals(_browserWindowWidthText, Math.Round(_browser.BrowserWindowWidth).ToString(), StringComparison.Ordinal) &&
            string.Equals(_browserWindowHeightText, Math.Round(_browser.BrowserWindowHeight).ToString(), StringComparison.Ordinal))
        {
            return;
        }

        if (!TryParseSize(_browserWindowWidthText, out var width) ||
            !TryParseSize(_browserWindowHeightText, out var height))
        {
            SyncWindowSizeTexts();
            ShowToast(LocalizationService.Get("Toast.InvalidWindowSize", "请输入有效的窗口宽高（像素）"), StatusLevel.Warning);
            return;
        }

        _browser.BrowserWindowWidth = width;
        _browser.BrowserWindowHeight = height;
        SyncWindowSizeTexts();
        ShowToast(LocalizationService.Format("Toast.WindowSizeApplied", Math.Round(width), Math.Round(height)), StatusLevel.Success);
    }

    private static bool TryParseSize(string? text, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        if (!double.TryParse(text.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value) &&
            !double.TryParse(text.Trim(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out value))
        {
            return false;
        }

        return value >= 100 && value <= 10000;
    }


    public string OpacityPercentText
    {
        get => _opacityPercentText;
        set => SetProperty(ref _opacityPercentText, value ?? string.Empty);
    }

    public string ZoomPercentText
    {
        get => _zoomPercentText;
        set => SetProperty(ref _zoomPercentText, value ?? string.Empty);
    }

    private string _opacityPercentText = string.Empty;
    private string _zoomPercentText = string.Empty;
    // 由 View 层在 Got/LostKeyboardFocus 时同步：正在编辑的输入框不被回填覆盖
    private bool _opacityInputFocused;
    private bool _zoomInputFocused;

    /// <summary>
    /// View 层焦点变化时同步百分比输入框的焦点状态。
    /// 回填据此逐框跳过：用户清空输入框准备重输时，旧值不会被整体回填覆盖。
    /// </summary>
    public void UpdatePercentInputFocus(bool opacityFocused, bool zoomFocused)
    {
        _opacityInputFocused = opacityFocused;
        _zoomInputFocused = zoomFocused;
    }

    /// <param name="forceOpacity">为 true 时无视焦点守卫强制回填不透明度框（提交非法值后重置）。</param>
    /// <param name="forceZoom">为 true 时无视焦点守卫强制回填缩放框（提交非法值后重置）。</param>
    private void SyncOpacityZoomTexts(bool forceOpacity = false, bool forceZoom = false)
    {
        // 经属性赋值：值未变时 SetProperty 不触发通知；正在编辑的框跳过回填
        if (forceOpacity || !_opacityInputFocused)
        {
            OpacityPercentText = Math.Round(_browser.WindowOpacity * 100).ToString();
        }

        if (forceZoom || !_zoomInputFocused)
        {
            ZoomPercentText = Math.Round(_browser.ZoomFactor * 100).ToString();
        }

        OnPropertyChanged(nameof(OpacityPercentageText));
        OnPropertyChanged(nameof(ZoomPercentageText));
        OnPropertyChanged(nameof(CanResetOpacity));
        OnPropertyChanged(nameof(CanResetZoom));
    }

    private void ApplyOpacityFromInput(object? parameter = null)
    {
        if (!TryParsePercent(_opacityPercentText, out var percent) || percent < 10 || percent > 100)
        {
            // 提交失败强制回填：焦点守卫只保护「编辑中」，不能把已提交的非法文本留在框内
            SyncOpacityZoomTexts(forceOpacity: true);
            ShowToast(LocalizationService.Get("Toast.InvalidOpacity", "请输入 10–100 的不透明度"), StatusLevel.Warning);
            return;
        }

        WindowOpacity = percent / 100.0;
        SyncOpacityZoomTexts();
    }

    private void ApplyZoomFromInput(object? parameter = null)
    {
        if (!TryParsePercent(_zoomPercentText, out var percent) || percent < 25 || percent > 500)
        {
            SyncOpacityZoomTexts(forceZoom: true);
            ShowToast(LocalizationService.Get("Toast.InvalidZoom", "请输入 25–500 的缩放百分比"), StatusLevel.Warning);
            return;
        }

        _browser.ZoomFactor = percent / 100.0;
        SyncOpacityZoomTexts();
    }

    private void MoveBrowserToCorner(object? parameter)
    {
        var corner = parameter as string ?? "TopRight";
        _browser.MoveBrowserToCorner(corner);
    }

    private static bool TryParsePercent(string? text, out double value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text))
        {
            return false;
        }

        var raw = text.Trim().TrimEnd('%');
        if (!double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out value) &&
            !double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.CurrentCulture, out value))
        {
            return false;
        }

        return !double.IsNaN(value) && !double.IsInfinity(value);
    }

    public double WindowOpacity
    {
        get => _browser.WindowOpacity;
        set
        {
            if (Math.Abs(_browser.WindowOpacity - value) > 0.001)
            {
                _browser.WindowOpacity = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(OpacityPercentageText));
                OnPropertyChanged(nameof(CanResetOpacity));
                _opacityPercentText = Math.Round(value * 100).ToString();
                OnPropertyChanged(nameof(OpacityPercentText));
            }
        }
    }

    public string OpacityPercentageText => $"{Math.Round(_browser.WindowOpacity * 100)}%";

    /// <summary>不透明度 / 缩放不是 100% 时才显示「重置」。</summary>
    public bool CanResetOpacity => Math.Abs(_browser.WindowOpacity - 1.0) > 0.001;

    public bool CanResetZoom => Math.Abs(_browser.ZoomFactor - 1.0) > 0.001;


    public bool IsThemeDark => string.Equals(_browser.ThemeMode, ThemeService.Dark, StringComparison.OrdinalIgnoreCase);

    public bool IsThemeLight => string.Equals(_browser.ThemeMode, ThemeService.Light, StringComparison.OrdinalIgnoreCase);

    public bool IsThemeSystem => string.Equals(_browser.ThemeMode, ThemeService.System, StringComparison.OrdinalIgnoreCase);

    public bool IsHotkeyScopeBlacklist => _browser.HotkeyScope == HotkeyScope.Blacklist;

    public bool IsHotkeyScopeAllApps => _browser.HotkeyScope == HotkeyScope.AllApps;

    public bool IsHotkeyScopeOff => _browser.HotkeyScope == HotkeyScope.Off;

    /// <summary>「远程按键」开关（双向绑定 ToggleSwitch）；写入含 Toast。</summary>
    public bool IsRemoteKeysOn
    {
        get => _browser.HotkeysAcceptInjectedInput;
        set => SetToggle(
            _browser.HotkeysAcceptInjectedInput,
            value,
            enabled => _browser.HotkeysAcceptInjectedInput = enabled,
            "Toast.RemoteKeysOn",
            "Toast.RemoteKeysOff");
    }

    /// <summary>浮窗鼠标穿透开关（双向绑定 ToggleSwitch）；写入走 <see cref="SetFloatingClickThrough"/>，含 Toast。</summary>
    public bool IsClickThroughOn
    {
        get => _browser.FloatingClickThrough;
        set => SetFloatingClickThrough(value);
    }

    /// <summary>触屏模式（右上角的按钮，按下态 = 开）。</summary>
    public bool IsTouchModeOn => _browser.TouchMode;

    /// <summary>键鼠浮窗的鼠标穿透、控制按钮、隐藏标题栏只在键鼠模式生效：触屏模式下置灰。</summary>
    public bool IsKeyMouseFloatOptionsEnabled => !_browser.TouchMode;

    public RelayCommand ToggleTouchModeCommand { get; }

    /// <summary>浮窗自动隐藏标题栏开关；写入含 Toast。</summary>
    public bool IsAutoHideTitleBarOn
    {
        get => _browser.FloatingAutoHideTitleBar;
        set => SetToggle(
            _browser.FloatingAutoHideTitleBar,
            value,
            enabled => _browser.FloatingAutoHideTitleBar = enabled,
            "Toast.AutoHideTitleBarOn",
            "Toast.AutoHideTitleBarOff");
    }

    /// <summary>浮窗标题栏控制按钮开关；写入含 Toast。</summary>
    public bool IsTitleBarControlsOn
    {
        get => _browser.FloatingTitleBarControls;
        set => SetToggle(
            _browser.FloatingTitleBarControls,
            value,
            enabled => _browser.FloatingTitleBarControls = enabled,
            "Toast.TitleBarControlsOn",
            "Toast.TitleBarControlsOff");
    }

    public bool IsLanguageZh => string.Equals(_browser.UiLanguage, LocalizationService.ZhCn, StringComparison.OrdinalIgnoreCase);

    public bool IsLanguageEn => string.Equals(_browser.UiLanguage, LocalizationService.EnUs, StringComparison.OrdinalIgnoreCase);

    private void SetTheme(string mode)
    {
        _browser.ThemeMode = mode;
        RefreshThemeLanguageFlags();
        var toast = mode switch
        {
            ThemeService.Light => LocalizationService.Get("Toast.ThemeLight", "已切换到亮色主题"),
            ThemeService.System => LocalizationService.Get("Toast.ThemeSystem", "已切换到跟随系统主题"),
            _ => LocalizationService.Get("Toast.ThemeDark", "已切换到暗色主题"),
        };
        ShowToast(toast, StatusLevel.Success);
    }

    private void SetHotkeyScope(HotkeyScope scope)
    {
        if (_browser.HotkeyScope == scope)
        {
            return;
        }

        _browser.HotkeyScope = scope;
        RefreshHotkeyScopeFlags();
        var toast = scope switch
        {
            HotkeyScope.AllApps => LocalizationService.Get("Toast.HotkeyScopeAllApps", "热键范围：全部应用"),
            HotkeyScope.Off => LocalizationService.Get("Toast.HotkeyScopeOff", "热键范围：已关闭"),
            _ => LocalizationService.Get("Toast.HotkeyScopeBlacklist", "热键范围：黑名单外"),
        };
        ShowToast(toast, StatusLevel.Success);
    }

    private void RefreshHotkeyScopeFlags()
    {
        OnPropertyChanged(nameof(IsHotkeyScopeBlacklist));
        OnPropertyChanged(nameof(IsHotkeyScopeAllApps));
        OnPropertyChanged(nameof(IsHotkeyScopeOff));
        OnPropertyChanged(nameof(IsRemoteKeysOn));
    }

    /// <summary>
    /// 布尔设置开关的统一写入：值没变不动；变了交给浏览器侧写入并弹 Toast。
    /// 开关状态由浏览器侧的 Mode 状态通知刷新（见 <see cref="RefreshFromBrowser(BrowserStateChangeKind)"/>）。
    /// </summary>
    private void SetToggle(bool current, bool value, Action<bool> apply, string onToastKey, string offToastKey)
    {
        if (current == value)
        {
            return;
        }

        apply(value);
        ShowToast(LocalizationService.Get(value ? onToastKey : offToastKey), StatusLevel.Success);
    }

    private void SetFloatingClickThrough(bool enabled)
    {
        if (_browser.FloatingClickThrough == enabled)
        {
            return;
        }

        _browser.FloatingClickThrough = enabled;
        RefreshClickThroughFlags();
        ShowToast(
            enabled
                ? LocalizationService.Format("Toast.ClickThroughOn", FormatHotkey(HotkeySlot.ToggleMode))
                : LocalizationService.Get("Toast.ClickThroughOff", "浮窗鼠标穿透：已关闭"),
            StatusLevel.Success);
    }

    private void RefreshClickThroughFlags()
    {
        OnPropertyChanged(nameof(IsClickThroughOn));
        OnPropertyChanged(nameof(IsTitleBarControlsOn));
        OnPropertyChanged(nameof(IsAutoHideTitleBarOn));
        OnPropertyChanged(nameof(IsTouchModeOn));
        OnPropertyChanged(nameof(IsKeyMouseFloatOptionsEnabled));
        OnPropertyChanged(nameof(ClickThroughTooltip));
        OnPropertyChanged(nameof(TitleBarControlsTooltip));
        OnPropertyChanged(nameof(AutoHideTitleBarTooltip));
    }

    private void SetLanguage(string language)
    {
        _browser.UiLanguage = language;
        RefreshLocalizedTexts();
        RefreshThemeLanguageFlags();
        ShowToast(language == LocalizationService.EnUs
            ? LocalizationService.Get("Toast.LanguageEn", "Language: English")
            : LocalizationService.Get("Toast.LanguageZh", "界面语言：中文"), StatusLevel.Success);
    }

    private void Localization_OnLanguageChanged(object? sender, EventArgs e)
    {
        RefreshLocalizedTexts();
        RefreshThemeLanguageFlags();
        // 「今天/昨天」只在时间戳或日期变化时才重新格式化，语言切换须显式重算
        RefreshAllRelativeTimes();
        // 下载状态文案依赖语言资源
        foreach (var item in Downloads)
        {
            item.NotifyLanguageChanged();
        }
    }

    private void RefreshThemeLanguageFlags()
    {
        OnPropertyChanged(nameof(IsThemeDark));
        OnPropertyChanged(nameof(IsThemeLight));
        OnPropertyChanged(nameof(IsThemeSystem));
        OnPropertyChanged(nameof(IsLanguageZh));
        OnPropertyChanged(nameof(IsLanguageEn));
    }

    private void RefreshLocalizedTexts()
    {
        OnPropertyChanged(nameof(IsBrowsingMode));
        OnPropertyChanged(nameof(IsFloatingMode));
        RefreshCurrentFavorite();
        _downloadsEmptyText = LocalizationService.Get("Downloads.Empty");
        Favorites.RefreshTexts();
        History.RefreshTexts();
        Groups.RefreshTexts();
        Video.RefreshTexts();
        OnPropertyChanged(nameof(SearchHint));
        OnPropertyChanged(nameof(DownloadsEmptyText));
        NotifyHotkeyDependentTexts();
        StatusMessage = _browser.StatusMessage;
    }

    private void NotifyHotkeyDependentTexts()
    {
        // 录制态与按键文案在同一时机变化（开始/结束/取消录制），一并通知录制按钮高亮
        foreach (var row in _hotkeyRows)
        {
            row.Refresh();
        }

        OnPropertyChanged(nameof(SwitchToBrowsingTooltip));
        OnPropertyChanged(nameof(SwitchToFloatingTooltip));
        OnPropertyChanged(nameof(PlaybackTooltip));
        OnPropertyChanged(nameof(ClickThroughTooltip));
        // 不含快捷键，但和上面一样随语言切换刷新
        OnPropertyChanged(nameof(TitleBarControlsTooltip));
        OnPropertyChanged(nameof(AutoHideTitleBarTooltip));
    }

    private string FormatHotkey(HotkeySlot slot) => HotkeyFormatter.Format(_browser.GetHotkey(slot));
}
