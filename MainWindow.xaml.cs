using System.Collections.Concurrent;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using GenshinBrowser.Constants;
using GenshinBrowser.Models;
using GenshinBrowser.Services;
using GenshinBrowser.Utils;
using GenshinBrowser.Windows;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.Wpf;
using Application = System.Windows.Application;
using KeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace GenshinBrowser;

public partial class MainWindow : Window, IControlBrowser
{
    private readonly string _dataRoot;
    private readonly SettingsService _settingsService;
    private readonly HistoryService _historyService;
    private readonly FavoritesService _favoritesService;
    private readonly WindowModeService _windowModeService;
    private readonly KeyboardHookService _keyboardHookService;
    private readonly DownloadsService _downloadsService;
    private readonly GroupsService _groupsService;
    private readonly VideoToolService _videoToolService;
    private readonly VideoDownloadService _videoDownloadService;

    private AppSettings _settings = new();
    private bool _browserReady;
    private WebView2CompositionControl? _browserEventControl;
    private CoreWebView2? _browserEventCore;
    private bool _isShuttingDown;
    private bool _closeCleanupStarted;
    private bool _isRealClose;
    private bool _isNavigating;
    private bool _browserRecoveryInProgress;
    private int _rendererUnresponsiveCount;
    private DateTime _lastRendererUnresponsiveUtc = DateTime.MinValue;
    /// <summary>
    /// 首屏 NavigationCompleted 后才触发自动缓存检查，避免与首屏加载抢 IO。
    /// </summary>
    private bool _autoCacheCheckScheduled;
    // 启动提示（数据目录、数据文件读不出来）只在首屏导航结束后发一次
    private bool _startupNoticesReported;
    private CancellationTokenSource? _cacheCheckCts;
    private Task? _cacheCheckTask;
    private string? _webViewUserDataFolder;
    // 启动预加载的 WebView2 环境：OnLoaded 一开始就并行拉起浏览器进程
    //（启动最慢一环），首次初始化消费一次；失败/缺运行时返回 null 走原路径
    private Task<CoreWebView2Environment?>? _environmentPreloadTask;
    // 完整版发布包内置的 WebView2 固定版本运行时目录；标准版与开发构建为 null，用系统的 Evergreen 运行时
    private readonly string? _bundledWebView2Runtime = WebView2RuntimeLocator.FindBundledRuntime(AppContext.BaseDirectory);
    /// <summary>
    /// 为 false 时忽略 Location/SizeChanged 对边界的写回，
    /// 防止启动默认坐标在配置恢复前覆盖 settings.json。
    /// </summary>
    private bool _persistWindowBounds;
    private string _currentAddress = string.Empty;
    private string _statusMessage = LocalizationService.Get("Status.InitBrowser", "正在初始化浏览器...");
    private StatusLevel _lastStatusLevel = StatusLevel.Info;
    private ControlWindow? _controlWindow;
    // 配置保存防抖改用 DispatcherTimer，避免每次 UI 事件 new CTS + Cancel + Dispose 的分配开销
    private DispatcherTimer? _settingsSaveTimer;
    // SPA 连续切集时取消前序未完成的 RecordHistoryForCurrentSourceAsync 延迟任务
    private CancellationTokenSource? _recordHistoryCts;

    // 浮窗模式下热键临时隐藏：再按一次恢复；切回浏览模式时自动恢复显示
    private bool _hiddenByHotkey;

    // 视频进度取样：播放中定时读、退出前再读一次，下次打开同一视频页时带 t= 接着放（见 PlaybackResume）
    private static readonly TimeSpan PlaybackSampleInterval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PlaybackFinalSampleTimeout = TimeSpan.FromMilliseconds(800);
    private DispatcherTimer? _playbackSampleTimer;
    private bool _playbackSampleInFlight;

    // 同一文档里换地址后补读播放状态（标题栏播放图标），见 SchedulePlaybackIconRefresh
    private static readonly TimeSpan PlaybackIconRefreshDelay = TimeSpan.FromSeconds(1);
    private DispatcherTimer? _playbackIconRefreshTimer;
    // 页面视频是否在播放（页面播放事件报来的），标题栏与控制台的播放键图标跟它走
    private bool _isVideoPlaying;

    // 鼠标移出窗口检测：光标离开后向页面补发鼠标事件，避免播放器控件停在移出前的位置常驻
    private DispatcherTimer? _mouseLeaveWatchTimer;
    private bool _mouseOutsideNotified;
    // 页面上是否已打 data-gb-mouse-out 强制隐藏标记（离开→回到窗口内的一次性闩锁）
    private bool _mouseOutForcedOnPage;

    // 最大化状态：透明无边框窗口不能用 WindowState.Maximized（会覆盖任务栏），
    // 这里用手工记录工作区矩形并保存还原前的边界。
    private bool _isMaximized;
    private Rect _savedBounds;

    // 页面是否有全屏元素（视频铺满）：WebView2 ContainsFullScreenElementChanged 的缓存，驱动标题栏按钮与 Esc 退出
    private bool _isVideoFilled;

    /// <summary>
    /// 浏览器光标强制可见的描述符与回调。退出时需要显式解绑，避免 WebView2 与窗口之间的事件订阅泄漏。
    /// </summary>
    private System.ComponentModel.DependencyPropertyDescriptor? _cursorDescriptor;
    private EventHandler? _cursorForceArrowHandler;
    private WebView2CompositionControl? _cursorGuardBrowser;

    // 标题栏：浏览模式常驻；浮窗模式默认自动隐藏（顶部感应唤出），可设为常驻；
    // 触屏模式的浮窗常驻并换成视频控制按钮（规则见 TitleBarLayout）。
    // 显示时窗口向下 +30，不挤占 WebView 内容高度。
    // 内容区高度是尺寸真源：标题栏显隐只做 Height = content ± 30 的绝对赋值，
    // 禁止用 ActualHeight 累加减，否则 DPI/布局取整会每次漂移 1px。
    private bool _isTitleBarVisible = true;
    private bool _adjustingTitleBarBounds;
    private double _contentAreaHeight = 370;
    private DispatcherTimer? _titleBarHideTimer;
    // 穿透时盖在标题栏上接收点击的不激活窗口，按需创建
    private TitleBarClickLayer? _titleBarClickLayer;

    // 触屏 / 键鼠模式的提示：键鼠模式收到手指触摸时问要不要切到触屏，触屏模式收到实体键鼠操作时问要不要切回键鼠。
    // 浏览模式在控制台提示，浮窗模式弹询问卡片；每次在触屏和键鼠之间切换后各重新问一次，拒绝或超时后到下次切换前不再问
    private bool _touchHintShownInBrowse;
    private bool _touchPromptShownInFloat;
    private bool _keyMouseHintShownInBrowse;
    private bool _keyMousePromptShownInFloat;
    private ModePromptKind _modePromptKind;
    private DispatcherTimer? _modePromptTimer;
    private static readonly TimeSpan ModePromptTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan ModeHintDuration = TimeSpan.FromSeconds(6);

    /// <summary>浮窗询问卡片问的是哪种切换。</summary>
    private enum ModePromptKind
    {
        /// <summary>收到手指触摸：切到触屏模式？</summary>
        Touch,

        /// <summary>触屏模式下收到实体键鼠操作：切回键鼠模式？</summary>
        KeyMouse,
    }
    private DispatcherTimer? _mainToastTimer;
    private bool _isApplyingZoom;

    // 主窗移动/缩放时，控制窗尺寸显示与跟随位置的 UI 防抖
    private DispatcherTimer? _windowBoundsUiDebounceTimer;

    // WebView2 下载事件可能高频触发。这里只保留每个任务的最新状态，统一按 100ms 刷新 UI。
    // 用 ConcurrentDictionary 让非 UI 线程的 BytesReceivedChanged 直接写入，避免每事件 Dispatcher.InvokeAsync 闭包堆积。
    private readonly ConcurrentDictionary<CoreWebView2DownloadOperation, DownloadItem> _downloadItemsByOperation = new();
    private readonly ConcurrentDictionary<DownloadItem, CoreWebView2DownloadOperation> _pendingDownloadProgress = new();
    // 反向字典：DownloadItem → operation，供 CancelDownload O(1) 查找（替代 FirstOrDefault 线性扫描）
    private readonly ConcurrentDictionary<DownloadItem, CoreWebView2DownloadOperation> _operationsByItem = new();
    // 0=无待处理 dispatch，1=已入队 dispatch。配合 ConcurrentDictionary 实现"仅入队一次启动 timer"
    private int _isProgressDispatchPending;
    private DispatcherTimer? _downloadProgressTimer;
    private PendingDownloadRetry? _pendingDownloadRetry;
    private DispatcherTimer? _pendingDownloadRetryWatchdog;
    private const int DownloadRetryPendingSeconds = 30;

    public event EventHandler<BrowserStateChangedEventArgs>? BrowserStateChanged;
    public event EventHandler? ZoomChanged;
    public event EventHandler? DownloadsChanged;

    public MainWindow()
    {
        InitializeComponent();

        _dataRoot = AppPaths.DataRoot;
        Directory.CreateDirectory(_dataRoot);

        _settingsService = new SettingsService(Path.Combine(_dataRoot, "settings.json"));
        _historyService = new HistoryService(Path.Combine(_dataRoot, "history.json"));
        _favoritesService = new FavoritesService(Path.Combine(_dataRoot, "favorites.json"));
        _downloadsService = new DownloadsService(Path.Combine(_dataRoot, "downloads.json"));
        _groupsService = new GroupsService(Path.Combine(_dataRoot, "groups.json"));
        _windowModeService = new WindowModeService(this);
        _keyboardHookService = new KeyboardHookService();

        // 在窗口首次显示前同步加载并恢复边界，避免先以默认位置出现再跳、
        // 以及 Loaded 异步期间默认坐标被错误写回 settings.json。
        _settings = _settingsService.Load();
        _videoToolService = new VideoToolService(_dataRoot, () => _settings.VideoDownload, value => VideoDownloadSettings = value);
        _videoDownloadService = new VideoDownloadService(_dataRoot, _videoToolService, _downloadsService, _groupsService, ExportCookiesAsync);
        _videoDownloadService.Changed += VideoDownloads_OnChanged;
        _videoDownloadService.Finished += VideoDownloads_OnFinished;
        RestoreWindowBounds();
        ThemeService.Apply(_settings.ThemeMode);
        LocalizationService.Apply(_settings.Language);
        ApplyWindowOpacity(_settings.WindowOpacity);
        ApplyWindowMode();
        UpdateTitleBarButtons();

        Loaded += MainWindow_OnLoaded;
        Closing += MainWindow_OnClosing;
        StateChanged += MainWindow_OnStateChanged;
        DragBar.MouseLeftButtonDown += (_, e) =>
        {
            if (e.Source is System.Windows.Controls.Button) return;
            if (e.ClickCount >= 2)
            {
                ToggleMaximize();
                return;
            }
            if (_isMaximized)
            {
                // 最大化时拖动标题栏 → 还原并跟随鼠标
                RestoreFromMaximizeOnDrag(e);
                return;
            }
            DragMove();
        };
        PreviewKeyDown += MainWindow_OnPreviewKeyDown;
        LocationChanged += MainWindow_OnLocationOrSizeChanged;
        SizeChanged += MainWindow_OnLocationOrSizeChanged;
        SourceInitialized += MainWindow_OnSourceInitialized;
        ContentRendered += MainWindow_OnContentRendered;
        // 看收到的是手指还是鼠标（钩子由窗口的 HwndSource 持有，不用另存）
        _ = new PointerInputWatcher(this, OnTouchInputDetected, OnKeyMouseInputDetected);
    }

    public WindowMode CurrentMode => _settings.WindowMode;

    public double WindowOpacity
    {
        get => _settings.WindowOpacity;
        set
        {
            if (Math.Abs(_settings.WindowOpacity - value) > 0.001)
            {
                _settings.WindowOpacity = value;
                ApplyWindowOpacity(value);
                QueueSettingsSave();
            }
        }
    }

    public HotkeyBinding GetHotkey(HotkeySlot slot) => _settings.GetHotkey(slot);

    public bool TrySetHotkey(HotkeySlot slot, Key key, ModifierKeys modifiers)
    {
        var binding = new HotkeyBinding(key, modifiers);
        if (_settings.GetHotkey(slot) == binding)
        {
            return true;
        }

        // 先查其它槽位（仅 UI 线程读写 settings），再交钩子服务原子更新注册
        if (HotkeySlots.All.Any(other => other != slot && _settings.GetHotkey(other) == binding) ||
            !_keyboardHookService.TrySetHotkey(slot, KeyInterop.VirtualKeyFromKey(key), modifiers))
        {
            return false;
        }

        _settings.SetHotkey(slot, binding);
        QueueSettingsSave();
        OnHotkeysChanged();
        return true;
    }

    private string FormatHotkey(HotkeySlot slot) => HotkeyFormatter.Format(_settings.GetHotkey(slot));

    private void OnHotkeysChanged()
    {
        UpdateTitleBarButtons();
        NotifyBrowserState(BrowserStateChangeKind.Mode);
    }

    public double ZoomFactor
    {
        get
        {
            // WebView2 初始化前访问 ZoomFactor 会抛异常；控制窗 VM 构造时就会读一次。
            try
            {
                return BrowserView.CoreWebView2 is null ? _settings.ZoomFactor : BrowserView.ZoomFactor;
            }
            catch
            {
                return _settings.ZoomFactor;
            }
        }
        set => SetZoom(value);
    }

    public ObservableCollection<DownloadItem> Downloads => _downloadsService.Downloads;

    public string CurrentAddress => _currentAddress;

    public string StatusMessage => _statusMessage;

    public StatusLevel LastStatusLevel => _lastStatusLevel;

    public bool CanGoBack => BrowserView.CoreWebView2?.CanGoBack ?? false;

    public bool CanGoForward => BrowserView.CoreWebView2?.CanGoForward ?? false;

    public bool IsNavigating => _isNavigating;

    public void GoBack()
    {
        if (CanGoBack)
        {
            BrowserView.GoBack();
        }
    }

    public void GoForward()
    {
        if (CanGoForward)
        {
            BrowserView.GoForward();
        }
    }

    public IReadOnlyList<HistoryEntry> HistoryEntries => _historyService.GetEntries();

    public IReadOnlyList<FavoriteEntry> FavoriteEntries => _favoritesService.GetEntries();

    private void MainWindow_OnSourceInitialized(object? sender, EventArgs e)
    {
        // HWND / DPI 已就绪：再 clamp 一次，确保高分屏上位置不偏移
        RestoreWindowBounds();
        // 鼠标穿透是 Win32 扩展样式，构造函数里句柄未创建时应用不上，这里补一次
        ApplyWindowMode();
        // 任务栏跳转列表的菜单项：新起的进程把命令转到主窗；询问卡片显示时点浮窗不激活
        if (System.Windows.Interop.HwndSource.FromHwnd(new System.Windows.Interop.WindowInteropHelper(this).Handle) is { } source)
        {
            source.AddHook(AppCommandHook);
            source.AddHook(ModePromptActivationHook);
        }
    }

    private void MainWindow_OnContentRendered(object? sender, EventArgs e)
    {
        // 首帧渲染完成后再允许持久化边界，避免启动过程中的默认坐标写回磁盘
        _persistWindowBounds = true;
        ContentRendered -= MainWindow_OnContentRendered;
        // 点击层要对齐已显示的标题栏，窗口出现后才能放
        UpdateTitleBarClickLayer();
    }

    private async void MainWindow_OnLoaded(object sender, RoutedEventArgs e)
    {
        try
        {
            // 配置已在构造函数同步加载并恢复；此处只接键盘钩子 / 控制窗 / WebView
            _statusMessage = LocalizationService.Get("Status.InitBrowser", "正在初始化浏览器...");

            if (_isShuttingDown)
            {
                return;
            }

            // 浏览器进程拉起是启动最慢的一环：先并行预创建环境，
            // 与下面的数据服务加载、控制窗构造同时进行
            StartEnvironmentPreload();

            // 启动时 settings 已 Sanitize 无冲突；批量原子应用——逐个 TrySet 会被
            // 「交叉占用」配置（后写槽位的目标键是未更新槽位的默认键）整批拒绝
            if (!_keyboardHookService.TrySetBuiltInHotkeys(HotkeySlots.All.ToDictionary(
                    slot => slot,
                    slot => (KeyInterop.VirtualKeyFromKey(_settings.GetHotkey(slot).Key), _settings.GetHotkey(slot).Modifiers))))
            {
                FileLogger.LogException(
                    new InvalidOperationException(
                        "Hotkeys in settings could not be applied (internal conflict): " +
                        string.Join(", ", HotkeySlots.All.Select(slot => $"{slot}={_settings.GetHotkey(slot)}")) +
                        ". Falling back to built-in defaults."),
                    "Apply hotkeys from settings");
            }
            _keyboardHookService.IsGamingMode = _settings.WindowMode == WindowMode.Fixed;
            _keyboardHookService.HotkeyScope = _settings.HotkeyScope;
            _keyboardHookService.AcceptInjectedInput = _settings.HotkeysAcceptInjectedInput;
            UpdateWindowTitle();

            // 异步初始化历史/收藏/下载/分组服务（构造函数不再同步读盘）。
            // 并行加载，不阻塞 UI 线程；完成后再构造控制窗（它会读取这些数据）。
            // 几个任务同时启动，但逐个独立兜底：单个服务读盘失败只按空数据继续，
            // 不像 Task.WhenAll 那样任一异常拖垮整个启动流程。
            var initTasks = new[]
            {
                _historyService.InitializeAsync(),
                _favoritesService.InitializeAsync(),
                _downloadsService.InitializeAsync(),
                _groupsService.InitializeAsync(),
            };
            foreach (var initTask in initTasks)
            {
                try
                {
                    await initTask.ConfigureAwait(true);
                }
                catch (Exception ex)
                {
                    FileLogger.LogException(ex, "Initialize data service");
                }
            }

            _controlWindow = new ControlWindow(this);
            _ = new PointerInputWatcher(_controlWindow, OnTouchInputDetected, OnKeyMouseInputDetected);
            UpdateControlWindowVisibility();
            NotifyBrowserState(BrowserStateChangeKind.All);

            // 运行时检查/安装移入 GetOrCreateBrowserEnvironmentAsync：
            // 常见路径下预启动环境已就绪，这里直接消费
            await InitializeBrowserAsync();
            if (_isShuttingDown)
            {
                return;
            }

            _keyboardHookService.HotkeyPressed += KeyboardHookService_OnHotkeyPressed;
            _keyboardHookService.PhysicalKeyPressed += KeyboardHookService_OnPhysicalKeyPressed;
            StartKeyboardHook();
            UpdatePhysicalKeyWatch();
            EnsureMouseLeaveWatchStarted();
            EnsurePlaybackSamplingStarted();

            // 跟踪应用前台状态：浏览模式下离开前台时禁用全局 K，避免影响其它软件输入
            Application.Current.Activated += App_OnActivated;
            Application.Current.Deactivated += App_OnDeactivated;
            // 关机 / 注销：WPF 随后直接退出、不等关闭时的异步保存，在这里先同步存一次
            Application.Current.SessionEnding += App_OnSessionEnding;
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "MainWindow_OnLoaded");
            System.Windows.MessageBox.Show(
                LocalizationService.Format("Status.StartupFailed", ex.GetType().Name, ex.Message),
                LocalizationService.Get("App.Title", "Genshin Browser"),
                MessageBoxButton.OK);
        }
    }

    private void App_OnActivated(object? sender, EventArgs e)
    {
        _keyboardHookService.IsAppActive = true;
    }

    private void App_OnDeactivated(object? sender, EventArgs e)
    {
        _keyboardHookService.IsAppActive = false;
    }

    private static readonly TimeSpan SessionEndSaveTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SessionEndLogFlushTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// 关机 / 重启 / 注销：WPF 在 SessionEnding 之后立刻 Shutdown，窗口 Closing 照样触发但取消无效、也不等
    /// <see cref="CleanupAndSaveAsync"/> 的异步部分，进程随即结束。这里同步把设置、收藏、浏览记录、下载记录写一次
    /// （最多等 <see cref="SessionEndSaveTimeout"/>，系统给的时间约 5 秒）。视频进度不再临时读（要等浏览器异步返回），
    /// 用最近一次取样，最多旧 10 秒。写盘都在线程池里做、不回 UI 线程，这里同步等不会死锁。
    /// </summary>
    private void App_OnSessionEnding(object? sender, SessionEndingCancelEventArgs e)
    {
        if (_isShuttingDown)
        {
            return;
        }

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        FileLogger.LogDebug($"Session ending ({e.ReasonSessionEnding}): saving state.");

        // 先把窗口位置大小、控制台位置、当前网址、缩放写进内存设置（控制台记位置会重新排一次防抖保存，所以之后再停计时器）
        SaveWindowBounds();
        _controlWindow?.SaveWindowBounds();
        CaptureCurrentUrlToSettings();
        CaptureCurrentZoomToSettings();
        _settingsSaveTimer?.Stop();

        Task[] saves =
        [
            _settingsService.SaveDetachedAsync(_settings),
            _favoritesService.FlushForSessionEndAsync(),
            _historyService.FlushForSessionEndAsync(),
            _downloadsService.FlushForSessionEndAsync(),
            _groupsService.FlushForSessionEndAsync(),
        ];
        try
        {
            if (!Task.WaitAll(saves, SessionEndSaveTimeout))
            {
                FileLogger.LogDebug($"Session ending: saving timed out after {SessionEndSaveTimeout.TotalSeconds:0} s.");
            }
        }
        catch (AggregateException ex)
        {
            // 单个文件写失败（各自已记日志）不影响其它文件
            FileLogger.LogException(ex, "Save state on session end");
        }

        FileLogger.LogDebug($"Session ending: state saved in {stopwatch.ElapsedMilliseconds} ms.");
        try
        {
            Task.Run(() => FileLogger.FlushAsync((int)SessionEndLogFlushTimeout.TotalMilliseconds))
                .Wait(SessionEndLogFlushTimeout + TimeSpan.FromMilliseconds(200));
        }
        catch (AggregateException)
        {
            // 日志没写完不影响退出
        }
    }

    private void MainWindow_OnStateChanged(object? sender, EventArgs e)
    {
        UpdateWebViewMemoryTargetLevel();

        // 任务栏图标点击 / Alt-Tab 恢复：从热键隐藏（最小化）回到可见状态时结束隐藏态。
        // 程序化恢复（RestoreFromHotkeyHide）先清标志，不会走到这里二次处理。
        if (_hiddenByHotkey && WindowState != WindowState.Minimized)
        {
            _hiddenByHotkey = false;
            _keyboardHookService.AlwaysAllowHideToggle = false;
            UpdateControlWindowVisibility();
        }

        // 最小化（含 F7 隐藏）时收起点击层，恢复后重新对齐显示
        UpdateTitleBarClickLayer();
    }

    /// <summary>
    /// 只在窗口最小化（含热键隐藏）时请求 WebView2 使用低内存目标，可见时一律 Normal。
    /// 官方文档说 Low 用于不活动或隐藏的 WebView、可能把内存换出到磁盘；2026-11-04 实测它还会周期性修剪工作集、
    /// 伴随大量缺页，类游戏负载下跳帧多约 20%（见视频播放卡顿计划 S1），而边玩边看时浮窗正可见。
    /// </summary>
    private void UpdateWebViewMemoryTargetLevel(CoreWebView2? core = null)
    {
        try
        {
            core ??= BrowserView.CoreWebView2;
        }
        catch
        {
            return;
        }

        if (core is null)
        {
            return;
        }

        var target = WindowState == WindowState.Minimized
            ? CoreWebView2MemoryUsageTargetLevel.Low
            : CoreWebView2MemoryUsageTargetLevel.Normal;

        try
        {
            if (core.MemoryUsageTargetLevel != target)
            {
                core.MemoryUsageTargetLevel = target;
            }
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Set WebView2 MemoryUsageTargetLevel");
        }
    }

    /// <summary>
    /// 并行预创建 WebView2 环境（拉起浏览器进程）。运行时缺失或创建失败时返回 null，
    /// 正式初始化走原路径（含运行时安装交互）。异常全部吞掉，预启动只是优化。
    /// </summary>
    private void StartEnvironmentPreload()
    {
        if (_environmentPreloadTask is not null || _isShuttingDown)
        {
            return;
        }

        var userDataFolder = AppPaths.WebViewProfile;
        _webViewUserDataFolder = userDataFolder;
        _environmentPreloadTask = Task.Run(async () =>
        {
            try
            {
                var runtimeFolder = PrepareBundledWebView2Runtime();
                if (runtimeFolder is null && !IsWebView2RuntimeInstalled())
                {
                    return null;
                }

                return await CoreWebView2Environment.CreateAsync(runtimeFolder, userDataFolder);
            }
            catch
            {
                return null;
            }
        });
    }

    /// <summary>
    /// 有内置运行时就确保 Windows 10 上渲染进程能读取它（见 <see cref="WebView2RuntimeLocator.EnsureAppContainerAccess"/>），
    /// 返回运行时目录；没有返回 null，调用方走系统 Evergreen 运行时。授权失败只记日志：Windows 11 不受影响。
    /// </summary>
    private string? PrepareBundledWebView2Runtime()
    {
        if (_bundledWebView2Runtime is null)
        {
            return null;
        }

        try
        {
            if (WebView2RuntimeLocator.EnsureAppContainerAccess(_bundledWebView2Runtime))
            {
                FileLogger.LogDebug($"Granted AppContainer read access to bundled WebView2 runtime: {_bundledWebView2Runtime}");
            }
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Grant AppContainer access to bundled WebView2 runtime");
        }

        return _bundledWebView2Runtime;
    }

    /// <summary>
    /// 取可用的 WebView2 环境：优先消费启动预加载（仅首次初始化使用一次，
    /// 浏览器进程崩溃后的重建路径必须重新创建，旧环境对象随进程失效）；
    /// 无预加载或预加载失败时按原路径检查运行时并创建。
    /// </summary>
    private async Task<CoreWebView2Environment> GetOrCreateBrowserEnvironmentAsync()
    {
        var preload = _environmentPreloadTask;
        if (preload is not null)
        {
            _environmentPreloadTask = null;
            if (await preload.ConfigureAwait(true) is { } preloaded)
            {
                return preloaded;
            }
        }

        var runtimeFolder = PrepareBundledWebView2Runtime();
        if (runtimeFolder is null)
        {
            await EnsureWebView2RuntimeAsync();
        }

        var userDataFolder = AppPaths.WebViewProfile;
        _webViewUserDataFolder = userDataFolder;
        return await CoreWebView2Environment.CreateAsync(runtimeFolder, userDataFolder);
    }

    private bool IsWebView2RuntimeInstalled()
    {
        try
        {
            return !string.IsNullOrEmpty(CoreWebView2Environment.GetAvailableBrowserVersionString());
        }
        catch
        {
            return false;
        }
    }

    private async Task EnsureWebView2RuntimeAsync()
    {
        if (IsWebView2RuntimeInstalled())
            return;

        var bootstrapperPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "MicrosoftEdgeWebview2Setup.exe");
        if (!File.Exists(bootstrapperPath))
        {
            var msg = LocalizationService.Format(
                "Status.WebView2MissingInstaller",
                LocalizationService.Get("Status.WebView2ManualHint"));
            throw new InvalidOperationException(msg);
        }

        _statusMessage = LocalizationService.Get("Status.InstallingWebView2", "正在安装 WebView2 Runtime...");
        NotifyBrowserState(BrowserStateChangeKind.Status);
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
        {
            FileName = bootstrapperPath,
            // 官方文档的静默安装命令：MicrosoftEdgeWebview2Setup.exe /silent /install
            Arguments = "/silent /install",
            UseShellExecute = true
        }) ?? throw new InvalidOperationException(LocalizationService.Get("Status.WebView2InstallerStartFailed"));

        await process.WaitForExitAsync();

        if (!IsWebView2RuntimeInstalled())
            throw new InvalidOperationException(LocalizationService.Get("Status.WebView2InstallFailed", "WebView2 Runtime 自动安装失败，请手动安装。"));
    }

    private async Task<bool> InitializeBrowserAsync(string? requestedStartUrl = null)
    {
        if (_isShuttingDown)
        {
            return false;
        }

        var browser = BrowserView;
        try
        {
            var environment = await GetOrCreateBrowserEnvironmentAsync();
            FileLogger.LogDebug(
                $"WebView2 runtime {environment.BrowserVersionString} ({(_bundledWebView2Runtime is null ? "system" : "bundled")})");
            await browser.EnsureCoreWebView2Async(environment);
            if (_isShuttingDown || !ReferenceEquals(browser, BrowserView))
            {
                return false;
            }

            var core = browser.CoreWebView2
                       ?? throw new InvalidOperationException(LocalizationService.Get("Status.WebView2CoreUnavailable"));
            core.Settings.IsStatusBarEnabled = false;
            core.Settings.AreDefaultContextMenusEnabled = true;
            core.Settings.AreDevToolsEnabled = true;
            // 浏览模式保留 Ctrl+F/F5/Ctrl+R 等浏览器快捷键；
            // 浮窗模式禁用，避免与游戏输入和全局热键冲突。
            core.Settings.AreBrowserAcceleratorKeysEnabled = ShouldEnableBrowserAcceleratorKeys(_settings.WindowMode);
            // CompositionControl + 透明浮窗必须用真正的 Transparent，非 0 alpha 会导致白屏/合成失败。
            // 光标问题用窗口近透明背景解决，切勿把 DefaultBackgroundColor 改成 Alpha>0。
            browser.DefaultBackgroundColor = System.Drawing.Color.Transparent;
            ApplyWindowOpacity(_settings.WindowOpacity);
            ApplyStoredZoom(browser);
            UpdateWebViewMemoryTargetLevel(core);

            // 页面初始化脚本：透明背景 + 取消播放器 cursor:none
            await core.AddScriptToExecuteOnDocumentCreatedAsync(PageBootstrapScript);
            if (_isShuttingDown || !ReferenceEquals(browser, BrowserView))
            {
                return false;
            }

            AttachBrowserEvents(browser, core);
            AttachCursorGuard(browser);

            // 启动与浏览器进程崩溃重建都走这里：上次的视频页带 t= 接着放
            var startUrl = GetPageUrl(NavigationTarget.GetStartupUrl(requestedStartUrl ?? _settings.LastUrl));
            _currentAddress = LocalVideo.ToAddress(startUrl);
            _browserReady = true;
            SetNavigating(true);
            core.Navigate(startUrl);
            // 按当前窗口模式应用标题栏（浏览常驻 / 浮窗隐藏）
            ApplyTitleBarForCurrentMode(forceHideInFixed: true);
            UpdateWindowTitle();
            SetStatusMessage(
                LocalizationService.Get("Status.BrowserReady"),
                StatusLevel.Success,
                BrowserStateChangeKind.Navigation | BrowserStateChangeKind.Mode | BrowserStateChangeKind.Appearance);
            // 自动缓存检查延后到首屏 NavigationCompleted，见 TryScheduleAutoCacheCheck
            return true;
        }
        catch (Exception ex)
        {
            DetachBrowserEvents(browser);
            DetachCursorGuard(browser);
            FileLogger.LogException(ex, "Initialize browser");
            if (!ReferenceEquals(browser, BrowserView) || _isShuttingDown)
            {
                return false;
            }

            _browserReady = false;
            SetNavigating(false);
            SetStatusMessage(LocalizationService.Format("Status.InitFailed", ex.Message), StatusLevel.Error);
            return false;
        }
    }

    private void AttachBrowserEvents(WebView2CompositionControl browser, CoreWebView2 core)
    {
        browser.NavigationStarting += BrowserView_OnNavigationStarting;
        browser.NavigationCompleted += BrowserView_OnNavigationCompleted;
        browser.ZoomFactorChanged += BrowserView_OnZoomFactorChanged;
        core.DocumentTitleChanged += BrowserView_OnDocumentTitleChanged;
        core.SourceChanged += BrowserView_OnSourceChanged;
        core.NewWindowRequested += BrowserView_OnNewWindowRequested;
        core.HistoryChanged += BrowserView_OnHistoryChanged;
        core.DownloadStarting += BrowserView_OnDownloadStarting;
        core.ProcessFailed += BrowserView_OnProcessFailed;
        core.ContainsFullScreenElementChanged += BrowserView_OnContainsFullScreenElementChanged;
        core.LaunchingExternalUriScheme += BrowserView_OnLaunchingExternalUriScheme;
        core.WebMessageReceived += BrowserView_OnWebMessageReceived;
        core.AddWebResourceRequestedFilter($"https://{LocalVideo.PlayerHost}/*", CoreWebView2WebResourceContext.Document);
        core.WebResourceRequested += BrowserView_OnWebResourceRequested;
        _browserEventControl = browser;
        _browserEventCore = core;
    }

    private bool IsCurrentBrowserEventSender(object? sender)
    {
        return ReferenceEquals(_browserEventControl, BrowserView) &&
               (ReferenceEquals(sender, _browserEventControl) || ReferenceEquals(sender, _browserEventCore));
    }

    private void DetachBrowserEvents(WebView2CompositionControl browser)
    {
        try
        {
            browser.NavigationStarting -= BrowserView_OnNavigationStarting;
            browser.NavigationCompleted -= BrowserView_OnNavigationCompleted;
            browser.ZoomFactorChanged -= BrowserView_OnZoomFactorChanged;
        }
        catch
        {
            // 已释放的控件不再需要解绑 WPF 事件。
        }

        var isTrackedBrowser = ReferenceEquals(browser, _browserEventControl);
        var core = isTrackedBrowser ? _browserEventCore : null;
        if (core is null)
        {
            try { core = browser.CoreWebView2; }
            catch { /* 浏览器进程退出后可能无法再读取 CoreWebView2。 */ }
        }

        if (core is not null)
        {
            try
            {
                core.DocumentTitleChanged -= BrowserView_OnDocumentTitleChanged;
                core.SourceChanged -= BrowserView_OnSourceChanged;
                core.NewWindowRequested -= BrowserView_OnNewWindowRequested;
                core.HistoryChanged -= BrowserView_OnHistoryChanged;
                core.DownloadStarting -= BrowserView_OnDownloadStarting;
                core.ProcessFailed -= BrowserView_OnProcessFailed;
                core.ContainsFullScreenElementChanged -= BrowserView_OnContainsFullScreenElementChanged;
                core.LaunchingExternalUriScheme -= BrowserView_OnLaunchingExternalUriScheme;
                core.WebMessageReceived -= BrowserView_OnWebMessageReceived;
                core.WebResourceRequested -= BrowserView_OnWebResourceRequested;
            }
            catch
            {
                // COM 进程已退出时解绑可能失败；控件随后会被释放。
            }
        }

        if (isTrackedBrowser)
        {
            _browserEventControl = null;
            _browserEventCore = null;
            _isVideoFilled = false;
            _localVideoFolderMapped = false;
            _playbackIconRefreshTimer?.Stop();
            SetVideoPlaying(playing: false);
            UpdateTitleBarButtons();
        }
    }

    private void AttachCursorGuard(WebView2CompositionControl browser)
    {
        browser.Cursor = System.Windows.Input.Cursors.Arrow;
        _cursorDescriptor = System.ComponentModel.DependencyPropertyDescriptor.FromProperty(
            FrameworkElement.CursorProperty, typeof(FrameworkElement));
        _cursorForceArrowHandler = (_, _) =>
        {
            if (browser.Cursor is null || ReferenceEquals(browser.Cursor, System.Windows.Input.Cursors.None))
            {
                browser.Cursor = System.Windows.Input.Cursors.Arrow;
            }
        };
        _cursorGuardBrowser = browser;
        _cursorDescriptor?.AddValueChanged(browser, _cursorForceArrowHandler);
    }

    private void DetachCursorGuard(WebView2CompositionControl browser)
    {
        if (!ReferenceEquals(browser, _cursorGuardBrowser))
        {
            return;
        }

        if (_cursorDescriptor is not null && _cursorForceArrowHandler is not null)
        {
            try
            {
                _cursorDescriptor.RemoveValueChanged(browser, _cursorForceArrowHandler);
            }
            catch
            {
                // 浏览器进程异常退出时控件可能已处于释放状态。
            }
        }

        _cursorDescriptor = null;
        _cursorForceArrowHandler = null;
        _cursorGuardBrowser = null;
    }

    private void BrowserView_OnProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e)
    {
        if (!IsCurrentBrowserEventSender(sender))
        {
            return;
        }

        FileLogger.LogDebug(
            $"WebView2 process failed: Kind={e.ProcessFailedKind}, Reason={e.Reason}, ExitCode={e.ExitCode}");

        if (_isShuttingDown)
        {
            return;
        }

        switch (e.ProcessFailedKind)
        {
            case CoreWebView2ProcessFailedKind.BrowserProcessExited:
                _ = Dispatcher.InvokeAsync(() => _ = RecreateBrowserAsync());
                break;
            case CoreWebView2ProcessFailedKind.RenderProcessExited:
                _ = Dispatcher.InvokeAsync(RecoverRendererProcess);
                break;
            case CoreWebView2ProcessFailedKind.RenderProcessUnresponsive:
                _ = Dispatcher.InvokeAsync(HandleRendererUnresponsive);
                break;
        }
    }

    private void RecoverRendererProcess()
    {
        if (_isShuttingDown || BrowserView.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            SetStatusMessage(LocalizationService.Get("Status.RendererRecovering", "页面渲染进程异常，正在重新加载..."), StatusLevel.Warning);
            ReloadAtRememberedPosition();
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Recover WebView2 renderer");
            _ = RecreateBrowserAsync();
        }
    }

    private void HandleRendererUnresponsive()
    {
        var now = DateTime.UtcNow;
        _rendererUnresponsiveCount = now - _lastRendererUnresponsiveUtc <= TimeSpan.FromSeconds(10)
            ? _rendererUnresponsiveCount + 1
            : 1;
        _lastRendererUnresponsiveUtc = now;

        if (_rendererUnresponsiveCount < 2 || BrowserView.CoreWebView2 is null)
        {
            return;
        }

        _rendererUnresponsiveCount = 0;
        try
        {
            SetStatusMessage(LocalizationService.Get("Status.RendererUnresponsive", "页面长时间无响应，正在重新加载..."), StatusLevel.Warning);
            BrowserView.CoreWebView2.Stop();
            ReloadAtRememberedPosition();
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Recover unresponsive WebView2 renderer");
            _ = RecreateBrowserAsync();
        }
    }

    private async Task RecreateBrowserAsync()
    {
        if (_browserRecoveryInProgress || _isShuttingDown)
        {
            return;
        }

        _browserRecoveryInProgress = true;
        var recoveryUrl = EntryText.TryNormalizeEntryUrl(_currentAddress, out var normalizedUrl)
            ? normalizedUrl
            : AppConfig.Browser.DefaultUrl;

        try
        {
            SetStatusMessage(LocalizationService.Get("Status.BrowserRecovering", "浏览器进程异常，正在恢复..."), StatusLevel.Warning);
            _browserReady = false;
            SetNavigating(false);
            ClearPendingDownloadRetry();
            DetachAllDownloadOperations(markInterrupted: true);

            var oldBrowser = BrowserView;
            DetachBrowserEvents(oldBrowser);
            DetachCursorGuard(oldBrowser);
            BrowserHost.Children.Remove(oldBrowser);
            try
            {
                oldBrowser.Dispose();
            }
            catch (Exception ex)
            {
                FileLogger.LogException(ex, "Dispose failed WebView2 during recovery");
            }

            var replacement = CreateBrowserControl();
            BrowserView = replacement;
            BrowserHost.Children.Add(replacement);

            await Task.Delay(300).ConfigureAwait(true);
            if (_isShuttingDown)
            {
                return;
            }

            if (await InitializeBrowserAsync(recoveryUrl).ConfigureAwait(true))
            {
                SetStatusMessage(LocalizationService.Get("Status.BrowserRecovered", "浏览器已恢复。"), StatusLevel.Success);
            }
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Recreate WebView2");
            SetStatusMessage(LocalizationService.Format("Status.BrowserRecoveryFailed", ex.Message), StatusLevel.Error);
        }
        finally
        {
            _browserRecoveryInProgress = false;
        }
    }

    private WebView2CompositionControl CreateBrowserControl()
    {
        var browser = new WebView2CompositionControl
        {
            Cursor = System.Windows.Input.Cursors.Arrow,
            ForceCursor = true,
            DefaultBackgroundColor = System.Drawing.Color.Transparent,
        };
        ((FrameworkElement)browser).Opacity = Math.Clamp(_settings.WindowOpacity, 0.1, 1.0);
        return browser;
    }

    /// <summary>
    /// 异步检查 WebView2 可回收缓存目录大小，超过阈值时静默自动清理（只清可再生缓存，不动站点本地数据）。
    /// 在后台线程计算，避免阻塞 UI。
    /// 24 小时内已检查过则跳过，避免每次启动都递归枚举 WebViewProfile 目录造成 IO 压力。
    /// 自动清理不弹状态提示，避免打扰正在浏览的用户。
    /// </summary>
    private async Task CheckWebView2CacheSizeAsync(string userDataFolder, CancellationToken cancellationToken)
    {
        // 频率限制：上次检查时间戳在 _settings 中，24 小时内跳过
        var nowUtc = DateTime.UtcNow;
        if ((nowUtc - _settings.LastWebView2CacheCheckUtc) < TimeSpan.FromHours(24))
        {
            return;
        }

        long? sizeBytes;
        try
        {
            sizeBytes = await WebViewDataSizeCalculator.CalculateAsync(userDataFolder, cancellationToken)
                .ConfigureAwait(true);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        if (sizeBytes is null || cancellationToken.IsCancellationRequested || _isShuttingDown)
        {
            return;
        }

        if (sizeBytes.Value > AppConfig.Data.WebView2CacheThresholdBytes)
        {
            // 超阈值自动清理：只清可再生缓存，不写状态栏，不 Toast
            await ClearBrowsingDataAsync(automatic: true);
            return;
        }

        cancellationToken.ThrowIfCancellationRequested();
        _settings.LastWebView2CacheCheckUtc = nowUtc;
        QueueSettingsSave();
    }

    /// <summary>
    /// 清理 WebView2 浏览数据：磁盘缓存、CacheStorage 与 Service Worker；手动清理额外清站点本地数据（DOM 存储）。
    /// 自动填充和已保存密码始终保留。
    /// 保留 Cookie（登录态）、浏览历史、下载记录；应用内收藏夹/历史不在 WebView2 数据内，不受影响。
    /// </summary>
    /// <param name="automatic">
    /// 为 true 时是超阈值自动清理：不写状态栏、不刷新控制窗，且不清 DOM 存储——B 站播放器的音量、
    /// 弹幕设置、屏蔽词等存在 localStorage（bpx_player_profile），静默清掉会让这些设置无提示地被重置。
    /// </param>
    public async Task<bool> ClearBrowsingDataAsync(bool automatic = false)
    {
        CoreWebView2? core;
        try
        {
            core = BrowserView.CoreWebView2;
        }
        catch
        {
            core = null;
        }

        if (core is null)
        {
            if (!automatic)
            {
                SetStatusMessage(LocalizationService.Get("Status.BrowserNotReady"), StatusLevel.Warning);
            }
            return false;
        }

        try
        {
            if (!automatic)
            {
                SetStatusMessage(LocalizationService.Get("Status.ClearingBrowsingData"), StatusLevel.Info);
            }

            // 清「可再生」数据；保留 Cookie / 浏览历史 / 下载记录 / 自动填充 / 已保存密码
            // 注意：1.0.4022.49 版本枚举不含 NetworkCache，DiskCache 已覆盖磁盘缓存
            // 自动清理的范围须与 WebViewDataSizeCalculator 统计的目录一致，否则阈值长期超标会每 24 小时空清一次
            var kinds =
                CoreWebView2BrowsingDataKinds.DiskCache |
                CoreWebView2BrowsingDataKinds.CacheStorage |
                CoreWebView2BrowsingDataKinds.ServiceWorkers;
            if (!automatic)
            {
                // 手动清理（设置面板 tooltip 已写明）：AllDomStorage 覆盖 LocalStorage / IndexedDB 等站点本地数据
                kinds |= CoreWebView2BrowsingDataKinds.AllDomStorage;
            }

            await core.Profile.ClearBrowsingDataAsync(kinds);

            if (!_isShuttingDown)
            {
                _settings.LastWebView2CacheCheckUtc = DateTime.UtcNow;
                QueueSettingsSave();
            }

            if (!automatic)
            {
                SetStatusMessage(LocalizationService.Get("Status.BrowsingDataCleared"), StatusLevel.Success);
            }

            return true;
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, automatic ? "Clear browsing data (auto)" : "Clear browsing data");
            if (!automatic)
            {
                SetStatusMessage(LocalizationService.Format("Status.ClearBrowsingDataFailed", ex.Message), StatusLevel.Error);
            }

            return false;
        }
    }

    private void BrowserView_OnNavigationStarting(object? sender, CoreWebView2NavigationStartingEventArgs e)
    {
        if (!IsCurrentBrowserEventSender(sender))
        {
            return;
        }

        if (_browserEventCore is { } core)
        {
            UpdateLocalVideoAccess(core, e.Uri);
        }

        if (e.IsRedirected)
        {
            return;
        }

        SetNavigating(true);
    }

    private async void BrowserView_OnNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!IsCurrentBrowserEventSender(sender) || !_browserReady || BrowserView.CoreWebView2 is null)
        {
            return;
        }

        try
        {
            // 使用当前 Source 而不是 _currentAddress，避免竞态条件
            if (e.IsSuccess)
            {
                var currentUrl = BrowserView.CoreWebView2.Source;
                var title = BrowserView.CoreWebView2.DocumentTitle;
                if (LocalVideo.IsPlayerPage(currentUrl))
                {
                    _ = StartLocalVideoAsync(BrowserView.CoreWebView2);
                }

                await _historyService.AddEntryAsync(currentUrl, string.IsNullOrWhiteSpace(title) ? currentUrl : title);
                // PageBootstrapScript 已通过 AddScriptToExecuteOnDocumentCreatedAsync 注册，
                // 会自动在每个新文档执行；脚本内部用 id 去重，无需在此重复执行。

                CompleteNavigation(
                    LocalizationService.Format(
                        "Status.PageLoaded",
                        FormatHotkey(HotkeySlot.Playback),
                        FormatHotkey(HotkeySlot.ToggleMode)),
                    StatusLevel.Success,
                    BrowserStateChangeKind.History);
            }
            else if (e.WebErrorStatus is CoreWebView2WebErrorStatus.ConnectionAborted or CoreWebView2WebErrorStatus.OperationCanceled)
            {
                // 不是加载失败：点下载链接（导航转为下载）、被新导航顶掉、页面 window.stop() 都以 ConnectionAborted 收尾，
                // 取消导航为 OperationCanceled。只收起加载态，不弹「加载失败」。
                SetNavigating(false);
                // 还留在本地视频的播放页：跳转开始时撤掉的文件夹访问要还回去，否则正在放的视频会断
                UpdateLocalVideoAccess(BrowserView.CoreWebView2, BrowserView.CoreWebView2.Source);
            }
            else
            {
                CompleteNavigation(
                    LocalizationService.Format("Status.LoadFailed", e.WebErrorStatus),
                    StatusLevel.Error);
            }
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Navigation completed handling");
            CompleteNavigation(
                LocalizationService.Format("Status.RecordStateFailed", ex.Message),
                StatusLevel.Error);
        }
        finally
        {
            // 成功或失败都调度一次：首屏失败时仍应有机会腾空间，避免坏缓存卡住后续启动
            TryScheduleAutoCacheCheck();
            ReportStartupNoticesOnce();
        }
    }

    /// <summary>
    /// 首屏导航结束后再异步检查/清理 WebView2 缓存，避免与首屏加载抢磁盘 IO。
    /// 每次启动只调度一次，常驻期间不再检查：按设计如此（用户 2026-11-04 确认），不要挂到定时器上。
    /// 24 小时节流与阈值判断在 CheckWebView2CacheSizeAsync 内。
    /// </summary>
    private void TryScheduleAutoCacheCheck()
    {
        if (_autoCacheCheckScheduled || string.IsNullOrEmpty(_webViewUserDataFolder))
        {
            return;
        }

        _autoCacheCheckScheduled = true;
        _cacheCheckCts = new CancellationTokenSource();
        _cacheCheckTask = CheckWebView2CacheSizeAsync(_webViewUserDataFolder, _cacheCheckCts.Token);
    }

    private async Task StopAutoCacheCheckAsync()
    {
        var cts = _cacheCheckCts;
        var task = _cacheCheckTask;
        _cacheCheckCts = null;
        _cacheCheckTask = null;

        cts?.Cancel();
        if (task is not null)
        {
            try
            {
                await task.ConfigureAwait(true);
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown.
            }
            catch (Exception ex)
            {
                FileLogger.LogException(ex, "Stop automatic WebView2 cache check");
            }
        }

        cts?.Dispose();
    }

    private void BrowserView_OnDocumentTitleChanged(object? sender, object e)
    {
        if (!IsCurrentBrowserEventSender(sender))
        {
            return;
        }

        UpdateWindowTitle();
    }

    private void BrowserView_OnSourceChanged(object? sender, CoreWebView2SourceChangedEventArgs e)
    {
        if (!IsCurrentBrowserEventSender(sender))
        {
            return;
        }

        // 当页面 URL 改变时（包括用户点击链接、重定向、B 站 SPA 切集等），立即更新地址栏与 LastUrl
        // 关闭流程开始后忽略：此时服务可能已 Dispose，晚到的 QueueSettingsSave 会打到已释放的保存闸。
        if (!_browserReady || BrowserView.CoreWebView2 is null || _isShuttingDown)
        {
            return;
        }

        // 同一文档里换地址（SPA）：视频可能被直接移除、不发事件，过一会儿补读播放图标；新文档由注入脚本自己报
        if (!e.IsNewDocument)
        {
            SchedulePlaybackIconRefresh();
        }

        try
        {
            if (CaptureCurrentUrlToSettings())
            {
                QueueSettingsSave();
                NotifyBrowserState(BrowserStateChangeKind.Navigation);
                // SPA（如 B 站分 P / 相关推荐）不一定触发完整 NavigationCompleted，补记历史
                _ = RecordHistoryForCurrentSourceAsync();
            }
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Source changed handling");
            SetStatusMessage(LocalizationService.Format("Status.AddressUpdateFailed", ex.Message), StatusLevel.Error);
        }
    }

    /// <summary>
    /// 将 WebView 当前 Source 同步到内存中的地址与 LastUrl。返回是否发生了变化。
    /// </summary>
    private bool CaptureCurrentUrlToSettings()
    {
        if (BrowserView.CoreWebView2 is null)
        {
            return false;
        }

        try
        {
            var source = BrowserView.CoreWebView2.Source;
            if (string.IsNullOrWhiteSpace(source))
            {
                return false;
            }

            // 播放页的网址换成文件路径，地址栏、收藏、续播都按路径走
            var newUrl = LocalVideo.ToAddress(source);

            var addressChanged = !string.Equals(_currentAddress, newUrl, StringComparison.Ordinal);
            var canPersist = EntryText.TryNormalizeEntryUrl(newUrl, out var persistedUrl);
            var persistedUrlChanged = canPersist &&
                                      !string.Equals(_settings.LastUrl, persistedUrl, StringComparison.Ordinal);
            if (!addressChanged && !persistedUrlChanged)
            {
                return false;
            }

            _currentAddress = newUrl;
            if (persistedUrlChanged)
            {
                _settings.LastUrl = persistedUrl;
            }
            return true;
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Capture current URL");
            return false;
        }
    }

    private async Task RecordHistoryForCurrentSourceAsync()
    {
        if (!_browserReady || BrowserView.CoreWebView2 is null || _isShuttingDown)
        {
            return;
        }

        // 取消前序未完成的记录任务：SPA 连续切集时避免堆积多个 Task.Delay(400) 延迟任务
        _recordHistoryCts?.Cancel();
        _recordHistoryCts?.Dispose();
        _recordHistoryCts = new CancellationTokenSource();
        var token = _recordHistoryCts.Token;

        try
        {
            var currentUrl = BrowserView.CoreWebView2.Source;
            if (string.IsNullOrWhiteSpace(currentUrl))
            {
                return;
            }

            // 给 SPA 一点时间更新 document.title
            await Task.Delay(400, token).ConfigureAwait(true);
            if (_isShuttingDown || BrowserView.CoreWebView2 is null || token.IsCancellationRequested)
            {
                return;
            }

            // 若这 400ms 内又切到了别的地址，丢弃这次记录（由新的 SourceChanged 负责）
            if (!string.Equals(BrowserView.CoreWebView2.Source, currentUrl, StringComparison.Ordinal))
            {
                return;
            }

            var title = BrowserView.CoreWebView2.DocumentTitle;
            await _historyService.AddEntryAsync(currentUrl, string.IsNullOrWhiteSpace(title) ? currentUrl : title)
                .ConfigureAwait(true);
            if (!_isShuttingDown)
            {
                NotifyBrowserState(BrowserStateChangeKind.History);
            }
        }
        catch (OperationCanceledException)
        {
            // 被新的 SourceChanged 取消，预期行为
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Record history for source change");
        }
    }

    private void BrowserView_OnNewWindowRequested(object? sender, CoreWebView2NewWindowRequestedEventArgs e)
    {
        if (!IsCurrentBrowserEventSender(sender))
        {
            return;
        }

        // 拦截「在新窗口打开」的链接，统一在当前浏览器内导航，避免弹出无控制窗口的裸 WebView2。
        // 网页脚本自己触发（IsUserInitiated=false）的弹窗同样在当前页打开：按设计如此（用户 2026-11-04 确认），不要改成拦截
        if (string.IsNullOrEmpty(e.Uri))
        {
            return;
        }

        if (Uri.TryCreate(e.Uri, UriKind.Absolute, out var uri) && NavigationTarget.IsHttpOrHttps(uri))
        {
            e.Handled = true;
            BrowserView.CoreWebView2.Navigate(e.Uri);
        }
    }

    private void BrowserView_OnHistoryChanged(object? sender, object e)
    {
        if (!IsCurrentBrowserEventSender(sender))
        {
            return;
        }

        // WebView 前进/后退栈变化，不涉及应用内 history.json
        NotifyBrowserState(BrowserStateChangeKind.Navigation);
    }

    private void BrowserView_OnContainsFullScreenElementChanged(object? sender, object e)
    {
        if (!IsCurrentBrowserEventSender(sender))
        {
            return;
        }

        try
        {
            _isVideoFilled = _browserEventCore?.ContainsFullScreenElement == true;
        }
        catch (Exception ex)
        {
            // 浏览器进程退出后读属性可能抛 COMException，按未铺满处理
            FileLogger.LogException(ex, "Read ContainsFullScreenElement");
            _isVideoFilled = false;
        }

        UpdateTitleBarButtons();
    }

    /// <summary>
    /// 网页要打开外部程序（xxx:// 等系统登记过的协议）。WebView2 默认对话框点「打开」后由浏览器进程启动，
    /// 带本程序的管理员权限，所以一律取消默认处理：非用户点击触发的直接拦掉；用户点击触发的自己确认，
    /// 确认后经资源管理器以普通权限打开（见 <see cref="ShellLauncher"/>）。
    /// </summary>
    private void BrowserView_OnLaunchingExternalUriScheme(object? sender, CoreWebView2LaunchingExternalUriSchemeEventArgs e)
    {
        if (!IsCurrentBrowserEventSender(sender))
        {
            return;
        }

        e.Cancel = true;
        var uri = e.Uri;
        if (!e.IsUserInitiated)
        {
            FileLogger.LogDebug($"Blocked external URI scheme launch without user gesture: {uri}");
            return;
        }

        var origin = string.IsNullOrWhiteSpace(e.InitiatingOrigin)
            ? LocalizationService.Get("ExternalApp.UnknownOrigin")
            : e.InitiatingOrigin;
        // 事件回调里不弹模态框：放到下一轮消息循环，WebView2 这边已经取消、不必等
        _ = Dispatcher.InvokeAsync(() => ConfirmAndLaunchExternalUri(uri, origin));
    }

    private void ConfirmAndLaunchExternalUri(string uri, string origin)
    {
        if (_isShuttingDown)
        {
            return;
        }

        var answer = System.Windows.MessageBox.Show(
            this,
            LocalizationService.Format("ExternalApp.Body", origin, uri),
            LocalizationService.Get("ExternalApp.Title"),
            MessageBoxButton.YesNo,
            MessageBoxImage.Question,
            MessageBoxResult.No);
        if (answer == MessageBoxResult.Yes && !ShellLauncher.TryOpen(uri))
        {
            SetStatusMessage(LocalizationService.Format("Status.ExternalAppFailed", uri), StatusLevel.Warning);
        }
    }

    private void MainWindow_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        // 视频铺满时 Esc 退出：主窗收到按键时直接处理，不依赖页面或 WebView2 自己响应
        if (e.Key == Key.Escape && Keyboard.Modifiers == ModifierKeys.None && _isVideoFilled)
        {
            e.Handled = true;
            _ = ToggleVideoFillAsync();
            return;
        }

        // 精确匹配 Ctrl 单个修饰键：HasFlag 会把 Ctrl+Shift+= / Ctrl+Alt+= 也当成缩放
        // 并吞掉，导致这些组合无法到达页面。仅当修饰键恰好是 Ctrl 时才拦截。
        if (Keyboard.Modifiers != ModifierKeys.Control)
        {
            return;
        }

        // Ctrl+= / Ctrl+(numpad +)：放大
        if (e.Key == Key.OemPlus || e.Key == Key.Add)
        {
            e.Handled = true;
            ZoomBy(0.1);
        }
        // Ctrl+- / Ctrl-(numpad -)：缩小
        else if (e.Key == Key.OemMinus || e.Key == Key.Subtract)
        {
            e.Handled = true;
            ZoomBy(-0.1);
        }
        // Ctrl+0 / Ctrl+(numpad 0)：重置缩放
        else if (e.Key == Key.D0 || e.Key == Key.NumPad0)
        {
            e.Handled = true;
            SetZoom(1.0);
        }
    }

    private void BrowserView_OnDownloadStarting(object? sender, CoreWebView2DownloadStartingEventArgs e)
    {
        if (!IsCurrentBrowserEventSender(sender))
        {
            return;
        }

        // 隐藏 WebView2 默认下载弹窗：下载统一由控制窗下载面板展示，避免两套 UI 同时出现。
        // 必须在事件回调内同步设置，下方异步投递分支返回后再设无效。
        e.Handled = true;

        // WebView2 事件可能从后台线程触发（与 BytesReceivedChanged/StateChanged 一致）。
        // 这里只捕获 COM operation 引用与结果路径字符串，避免在非 UI 线程改 UI 绑定状态；
        // 事件参数本身不跨线程使用。
        if (!Dispatcher.CheckAccess())
        {
            var operation = e.DownloadOperation;
            var resultFilePath = e.ResultFilePath;
            _ = Dispatcher.InvokeAsync(() => HandleDownloadStarting(operation, resultFilePath));
            return;
        }

        HandleDownloadStarting(e.DownloadOperation, e.ResultFilePath);
    }

    private void HandleDownloadStarting(CoreWebView2DownloadOperation? operation, string? resultFilePath)
    {
        DownloadItem? item = null;
        try
        {
            if (operation is null)
            {
                throw new InvalidOperationException("DownloadStarting event carried no download operation.");
            }

            var filePath = resultFilePath ?? string.Empty;
            var fileName = !string.IsNullOrEmpty(filePath) ? Path.GetFileName(filePath) : LocalizationService.Get("Downloads.DefaultFileName", "下载文件");

            var sourceUri = operation.Uri ?? string.Empty;
            var totalBytes = operation.TotalBytesToReceive > 0 ? (long)operation.TotalBytesToReceive : 0;
            var receivedBytes = (long)operation.BytesReceived;
            var retryItem = TakePendingDownloadRetry(sourceUri);
            if (retryItem is not null)
            {
                item = retryItem;
                _downloadsService.Restart(
                    item,
                    operation,
                    sourceUri,
                    filePath,
                    totalBytes,
                    receivedBytes);
            }
            else
            {
                item = new DownloadItem
                {
                    FileName = fileName,
                    FilePath = filePath,
                    SourceUri = sourceUri,
                    TotalBytes = totalBytes,
                    ReceivedBytes = receivedBytes,
                    StartedAtUtc = DateTime.UtcNow,
                };
                _downloadsService.Track(item, operation);
            }

            _downloadItemsByOperation[operation] = item;
            _operationsByItem[item] = operation;
            operation.BytesReceivedChanged += DownloadOperation_OnBytesReceivedChanged;
            operation.StateChanged += DownloadOperation_OnStateChanged;

            SetStatusMessage(LocalizationService.Format("Status.DownloadStarted", item.FileName), StatusLevel.Info);
            DownloadsChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            if (operation is not null)
            {
                DetachDownloadOperation(operation);
            }

            if (item is not null)
            {
                _pendingDownloadProgress.TryRemove(item, out _);
                _operationsByItem.TryRemove(item, out _);
                var isVisible = Downloads.Contains(item);
                _downloadsService.MarkInterrupted(item);
                if (isVisible)
                {
                    DownloadsChanged?.Invoke(this, EventArgs.Empty);
                }
            }

            FileLogger.LogException(ex, "DownloadStarting");
        }
    }

    private void DownloadOperation_OnBytesReceivedChanged(object? sender, object e)
    {
        if (sender is not CoreWebView2DownloadOperation operation)
        {
            return;
        }

        if (_isShuttingDown)
        {
            return;
        }

        // 非 UI 线程：直接写 ConcurrentDictionary，仅入队一次 dispatch 启动 timer。
        // 避免每事件都 Dispatcher.InvokeAsync 闭包入队（快下载时每秒数百事件 → 队列堆积）。
        if (!_downloadItemsByOperation.TryGetValue(operation, out var item))
        {
            return;
        }

        _pendingDownloadProgress[item] = operation;

        // 仅当没有待处理 dispatch 时才入队启动 timer
        if (Interlocked.CompareExchange(ref _isProgressDispatchPending, 1, 0) == 0)
        {
            _ = Dispatcher.InvokeAsync(EnsureDownloadProgressTimerStarted);
        }
    }

    private void EnsureDownloadProgressTimerStarted()
    {
        Volatile.Write(ref _isProgressDispatchPending, 0);
        _downloadProgressTimer ??= CreateDownloadProgressTimer();
        if (!_downloadProgressTimer.IsEnabled)
        {
            _downloadProgressTimer.Start();
        }
    }

    private void BrowserView_OnZoomFactorChanged(object? sender, object e)
    {
        if (_isApplyingZoom || !IsCurrentBrowserEventSender(sender) || _isShuttingDown)
        {
            return;
        }

        try
        {
            var zoom = Math.Clamp(BrowserView.ZoomFactor, 0.25, 5.0);
            StoreZoomFactor(zoom);
            ZoomChanged?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Capture WebView2 zoom factor");
        }
    }

    private DispatcherTimer CreateDownloadProgressTimer()
    {
        var timer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(100),
        };
        timer.Tick += DownloadProgressTimer_OnTick;
        return timer;
    }

    private void DownloadProgressTimer_OnTick(object? sender, EventArgs e)
    {
        _downloadProgressTimer?.Stop();
        if (_isShuttingDown || _pendingDownloadProgress.Count == 0)
        {
            return;
        }

        foreach (var pair in _pendingDownloadProgress)
        {
            try
            {
                ApplyDownloadProgress(pair.Key, pair.Value);
            }
            catch (Exception ex)
            {
                FileLogger.LogException(ex, "Update download progress");
            }
        }
        _pendingDownloadProgress.Clear();
        DownloadsChanged?.Invoke(this, EventArgs.Empty);
    }

    private static void ApplyDownloadProgress(DownloadItem item, CoreWebView2DownloadOperation operation)
    {
        var resultFilePath = operation.ResultFilePath;
        if (!string.IsNullOrWhiteSpace(resultFilePath) &&
            !string.Equals(item.FilePath, resultFilePath, StringComparison.Ordinal))
        {
            item.FilePath = resultFilePath;
            var fileName = Path.GetFileName(resultFilePath);
            if (!string.IsNullOrEmpty(fileName))
            {
                item.FileName = fileName;
            }
        }

        item.ReceivedBytes = (long)operation.BytesReceived;
        if (operation.TotalBytesToReceive > 0)
        {
            item.TotalBytes = (long)operation.TotalBytesToReceive;
        }
    }

    private void DownloadOperation_OnStateChanged(object? sender, object e)
    {
        if (sender is not CoreWebView2DownloadOperation operation)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(() => HandleDownloadStateChanged(operation));
            return;
        }

        HandleDownloadStateChanged(operation);
    }

    private void HandleDownloadStateChanged(CoreWebView2DownloadOperation operation)
    {
        if (!_downloadItemsByOperation.TryGetValue(operation, out var item))
        {
            return;
        }

        try
        {
            ApplyDownloadProgress(item, operation);
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Read final download state");
            _downloadsService.MarkInterrupted(item);
            _pendingDownloadProgress.TryRemove(item, out _);
            DetachDownloadOperation(operation);
            DownloadsChanged?.Invoke(this, EventArgs.Empty);
            return;
        }
        _pendingDownloadProgress.TryRemove(item, out _);

        switch (operation.State)
        {
            case CoreWebView2DownloadState.Completed:
                _downloadsService.MarkCompleted(item);
                SetStatusMessage(LocalizationService.Format("Status.DownloadCompleted", item.FileName), StatusLevel.Success);
                DetachDownloadOperation(operation);
                break;
            case CoreWebView2DownloadState.Interrupted:
                if (item.State == DownloadState.Canceled ||
                    operation.InterruptReason == CoreWebView2DownloadInterruptReason.UserCanceled)
                {
                    var wasAlreadyCanceled = item.State == DownloadState.Canceled;
                    _downloadsService.MarkCanceled(item);
                    if (!wasAlreadyCanceled)
                    {
                        SetStatusMessage(LocalizationService.Format("Status.DownloadCanceled", item.FileName), StatusLevel.Success);
                    }
                }
                else
                {
                    _downloadsService.MarkInterrupted(item);
                    SetStatusMessage(LocalizationService.Format("Status.DownloadInterrupted", item.FileName), StatusLevel.Warning);
                }
                DetachDownloadOperation(operation);
                break;
        }

        DownloadsChanged?.Invoke(this, EventArgs.Empty);
    }

    private void DetachDownloadOperation(CoreWebView2DownloadOperation operation)
    {
        try { operation.BytesReceivedChanged -= DownloadOperation_OnBytesReceivedChanged; }
        catch { /* 浏览器进程退出后 operation 可能已失效。 */ }

        try { operation.StateChanged -= DownloadOperation_OnStateChanged; }
        catch { /* 浏览器进程退出后 operation 可能已失效。 */ }

        if (_downloadItemsByOperation.TryRemove(operation, out var item))
        {
            _operationsByItem.TryRemove(item, out _);
        }
    }

    private void DetachAllDownloadOperations(bool markInterrupted = false)
    {
        _downloadProgressTimer?.Stop();
        if (_downloadProgressTimer is not null)
        {
            _downloadProgressTimer.Tick -= DownloadProgressTimer_OnTick;
            _downloadProgressTimer = null;
        }

        _pendingDownloadProgress.Clear();
        _operationsByItem.Clear();
        var changed = false;
        foreach (var pair in _downloadItemsByOperation.ToArray())
        {
            if (markInterrupted && pair.Value.State == DownloadState.InProgress)
            {
                _downloadsService.MarkInterrupted(pair.Value);
                changed = true;
            }

            DetachDownloadOperation(pair.Key);
        }

        if (changed)
        {
            DownloadsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void KeyboardHookService_OnHotkeyPressed(object? sender, HotkeySlot slot)
    {
        if (_isShuttingDown)
        {
            return;
        }

        _ = Dispatcher.InvokeAsync(() =>
        {
            switch (slot)
            {
                case HotkeySlot.ToggleMode:
                    ToggleWindowMode();
                    return;
                case HotkeySlot.Hide:
                    ToggleFloatingHidden();
                    return;
            }

            // 播放与快进快退：控制窗地址栏 / 搜索框输入中不误触
            if (IsKeyboardFocusInTextInput())
            {
                return;
            }

            _ = slot switch
            {
                HotkeySlot.Playback => ToggleVideoPlaybackAsync(),
                HotkeySlot.SeekBackward => SeekVideoAsync(-5),
                _ => SeekVideoAsync(5),
            };
        });
    }

    /// <summary>
    /// 键盘焦点是否在本应用的文本输入控件上（控制窗地址栏/搜索框/数值输入框等）。
    /// 热键触发时静默忽略，避免打字误触播放/快进；页面内输入框由脚本侧
    /// 焦点检测（见 VideoHotkeyScriptPrelude）。
    /// </summary>
    private static bool IsKeyboardFocusInTextInput() =>
        System.Windows.Input.Keyboard.FocusedElement switch
        {
            System.Windows.Controls.Primitives.TextBoxBase => true,
            System.Windows.Controls.PasswordBox => true,
            System.Windows.Controls.ComboBox { IsEditable: true } => true,
            _ => false,
        };

    /// <summary>
    /// 任务栏跳转列表的命令：点菜单项时新起的进程把命令转成注册窗口消息投到主窗（见 <see cref="AppCommands"/>）。
    /// 窗口过程里只认消息，执行投递出去，不在窗口过程里切模式、改窗口。
    /// </summary>
    private IntPtr AppCommandHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (AppCommands.TryRead(msg, wParam, out var command))
        {
            handled = true;
            _ = Dispatcher.InvokeAsync(() => ExecuteAppCommand(command));
        }

        return IntPtr.Zero;
    }

    /// <summary>执行任务栏跳转列表的命令：和对应的热键、控制台按钮走同一套方法。</summary>
    private void ExecuteAppCommand(AppCommand command)
    {
        if (_isShuttingDown)
        {
            return;
        }

        FileLogger.LogDebug($"Jump list command: {command}.");
        switch (command)
        {
            case AppCommand.ToggleMode:
                ToggleWindowMode();
                break;
            case AppCommand.ToggleTouchMode:
                TouchMode = !TouchMode;
                // 浮窗里 TouchMode 自己弹 OSD；浏览模式在控制台提示，和点工具栏的触屏按钮一样
                if (_settings.WindowMode != WindowMode.Fixed)
                {
                    _controlWindow?.ShowNotice(
                        LocalizationService.Get(TouchMode ? "Toast.TouchModeOn" : "Toast.TouchModeOff"), StatusLevel.Success);
                }

                break;
            case AppCommand.ToggleHide:
                ToggleFloatingHidden();
                break;
            case AppCommand.TogglePlayback:
                _ = ToggleVideoPlaybackAsync();
                break;
        }
    }

    /// <summary>
    /// 临时隐藏/恢复显示窗口（热键 F7 默认），浏览与浮窗模式均可用。
    /// 用最小化而非 Hide()：任务栏图标保留，点击图标即可恢复（与再按 F7 等效），
    /// Alt-Tab 也能找回；隐藏时控制窗一并收起，视频继续播放（保留声音）。
    /// 隐藏期间隐藏键是唯一热键恢复入口：钩子层 AlwaysAllowHideToggle 使其不受生效范围限制。
    /// </summary>
    public void ToggleFloatingHidden()
    {
        if (_isShuttingDown)
        {
            return;
        }

        if (_hiddenByHotkey)
        {
            RestoreFromHotkeyHide();
            SetStatusMessage(LocalizationService.Get("Status.WindowShown"), StatusLevel.Success);
        }
        else
        {
            _hiddenByHotkey = true;
            _keyboardHookService.AlwaysAllowHideToggle = true;
            try
            {
                _controlWindow?.Hide();
            }
            catch (Exception ex)
            {
                FileLogger.LogException(ex, "Hide control window");
            }

            WindowState = WindowState.Minimized;
            SetStatusMessage(
                LocalizationService.Format("Status.WindowHidden", FormatHotkey(HotkeySlot.Hide)),
                StatusLevel.Info);
        }
    }

    /// <summary>
    /// 结束热键隐藏态并恢复窗口。SW_SHOWNOACTIVATE 从最小化恢复但不抢前台焦点
    /// （游戏中按 F7 恢复浮窗不切走游戏焦点）；失败兜底走 WPF 恢复（会激活）。
    /// </summary>
    private void RestoreFromHotkeyHide()
    {
        _hiddenByHotkey = false;
        _keyboardHookService.AlwaysAllowHideToggle = false;

        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero || !ShowWindow(hwnd, SwShowNoActivate))
        {
            WindowState = WindowState.Normal;
        }

        // 控制窗同样不激活，保持「恢复不抢前台焦点」语义
        UpdateControlWindowVisibility(withoutControlWindowActivation: true);
    }

    /// <summary>视频快进/倒退（秒）。找到当前可见的视频元素并钳制在 [0, duration] 内跳转。</summary>
    public async Task SeekVideoAsync(double deltaSeconds)
    {
        if (double.IsNaN(deltaSeconds) || double.IsInfinity(deltaSeconds) || Math.Abs(deltaSeconds) < 0.001)
        {
            return;
        }

        var core = BrowserView.CoreWebView2;
        if (!_browserReady || core is null)
        {
            SetStatusMessage(LocalizationService.Get("Status.BrowserNotReady"), StatusLevel.Warning);
            return;
        }

        try
        {
            var result = await EvaluatePageScriptAsync(core, BuildSeekScript(deltaSeconds), userGesture: true);
            var secondsText = Math.Abs(deltaSeconds).ToString("0");
            var backward = deltaSeconds < 0;
            switch (result)
            {
                case "typing":
                    // 正在页面输入框中打字，静默忽略
                    break;
                case "ok":
                    ReportVideoHotkeyResult(
                        LocalizationService.Format(backward ? "Status.SeekBackward" : "Status.SeekForward", secondsText),
                        StatusLevel.Success,
                        backward ? OsdGlyphRewind : OsdGlyphFastForward,
                        LocalizationService.Format(backward ? "Osd.SeekBackward" : "Osd.SeekForward", secondsText));
                    break;
                case "no-video":
                    ReportVideoHotkeyResult(LocalizationService.Get("Status.NoVideo"), StatusLevel.Warning, OsdGlyphWarning);
                    break;
                case "at-edge":
                    ReportVideoHotkeyResult(LocalizationService.Get("Status.SeekAtEdge"), StatusLevel.Info, OsdGlyphInfo);
                    break;
                default:
                    // live 流（duration=Infinity）等无时长的视频：命令已发出但不跳转
                    SetStatusMessage(LocalizationService.Get("Status.PlaybackCommandSent"), StatusLevel.Info);
                    break;
            }
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Seek video");
            SetStatusMessage(LocalizationService.Format("Status.PlaybackFailed", ex.Message), StatusLevel.Error);
        }
    }

    private static string BuildSeekScript(double deltaSeconds) =>
        SeekVideoScriptTemplate.Replace("DELTA", deltaSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>
    /// 视频热键脚本的公共前段：正在页面里打字时返回 'typing'，否则把目标视频放进 video（找不到返回 'no-video'）。
    /// 焦点沿 shadowRoot 下钻：B 站新版评论区等 Web Components 里的输入框，document.activeElement 只返回最外层宿主；
    /// 只有文本类输入算打字：点过弹幕开关等复选框后焦点会停在 INPUT 上，不能因此吞掉热键。
    /// </summary>
    private const string VideoHotkeyScriptPrelude = """
  // 页面聚焦且焦点在文本输入上时视为正在打字（浮窗叠游戏时页面无焦点，不影响热键）
  if (document.hasFocus()) {
    let active = document.activeElement;
    while (active && active.shadowRoot && active.shadowRoot.activeElement) {
      active = active.shadowRoot.activeElement;
    }
    const nonTextInputTypes = ['checkbox', 'radio', 'range', 'button', 'submit', 'reset', 'file', 'color', 'image'];
    if (active && (active.tagName === 'TEXTAREA' || active.isContentEditable ||
        (active.tagName === 'INPUT' && !nonTextInputTypes.includes(active.type)))) {
      return 'typing';
    }
  }
""" + "\n" + FindVideoScript;

    /// <summary>取目标视频放进 video：优先有尺寸（可见）的，找不到返回 'no-video'。视频热键与视频铺满脚本共用。</summary>
    private const string FindVideoScript = """
  const videos = Array.from(document.querySelectorAll('video'));
  const video = videos.find(v => {
    const rect = v.getBoundingClientRect();
    return rect.width > 0 && rect.height > 0;
  }) || videos[0];
  if (!video) return 'no-video';
""";

    /// <summary>快进/倒退脚本，DELTA 由 <see cref="BuildSeekScript"/> 替换为秒数。</summary>
    private const string SeekVideoScriptTemplate = "(() => {\n" + VideoHotkeyScriptPrelude + "\n" + """
  const duration = video.duration;
  if (!isFinite(duration)) return 'no-duration';
  const target = Math.max(0, Math.min(duration, video.currentTime + DELTA));
  if (Math.abs(target - video.currentTime) < 0.001) return 'at-edge';
  video.currentTime = target;
  return 'ok';
})()
""";

    /// <summary>
    /// 播放/暂停脚本。play() 返回 Promise，由 <see cref="EvaluatePageScriptAsync"/> 等待其结算：
    /// 被自动播放策略拦截（NotAllowedError）时返回 'play-blocked'，不误报为已播放；
    /// 缓冲中又被暂停等操作打断（AbortError 等）返回 'play-interrupted'，以后一次操作的结果为准。
    /// </summary>
    private const string TogglePlaybackScript = "(() => {\n" + VideoHotkeyScriptPrelude + "\n" + """
  if (video.paused) {
    const p = video.play();
    return p && typeof p.then === 'function'
      ? p.then(() => 'play', e => e && e.name === 'NotAllowedError' ? 'play-blocked' : 'play-interrupted')
      : 'play';
  }

  video.pause();
  return 'pause';
})()
""";

    /// <summary>
    /// 视频铺满（标题栏按钮 / 铺满时按 Esc）：已有全屏元素时退出；B 站点播放器自己的全屏按钮（播放器把自身容器全屏，
    /// 弹幕与控制栏都保留），其它网站对视频元素请求全屏。主窗不处理 ContainsFullScreenElementChanged 的窗口化，
    /// 全屏元素只铺满 WebView 区域、不占满屏幕。进入时等 fullscreenchange / fullscreenerror 结算，1.5 秒仍无结果按当前状态判断。
    /// 退出直接 exitFullscreen：B 站在播放器容器上监听 fullscreenchange，会自己同步按钮状态。
    /// </summary>
    private const string ToggleVideoFillScript = "(() => {\n" + """
  if (document.fullscreenElement) {
    return document.exitFullscreen().then(() => 'exit', () => 'exit-failed');
  }

  const settle = request => new Promise(resolve => {
    const finish = result => {
      clearTimeout(timer);
      document.removeEventListener('fullscreenchange', onChange);
      document.removeEventListener('fullscreenerror', onError);
      resolve(result);
    };
    const onChange = () => finish(document.fullscreenElement ? 'fill' : 'blocked');
    const onError = () => finish('blocked');
    const timer = setTimeout(() => finish(document.fullscreenElement ? 'fill' : 'blocked'), 1500);
    document.addEventListener('fullscreenchange', onChange);
    document.addEventListener('fullscreenerror', onError);
    request();
  });

  const biliFull = document.querySelector('.bpx-player-ctrl-full');
  if (biliFull) return settle(() => biliFull.click());
""" + "\n" + FindVideoScript + "\n" + """
  return settle(() => video.requestFullscreen().catch(() => {}));
})()
""";

    /// <summary>读当前视频的进度，返回「当前秒|总时长」（总时长未知时为 NaN）；找不到视频返回 'no-video'。只读不改，后台取样用。</summary>
    private const string PlaybackPositionScript = "(() => {\n" + FindVideoScript + "\n" + """
  return video.currentTime + '|' + video.duration;
})()
""";

    /// <summary>
    /// 经 CDP Runtime.evaluate 在页面主上下文执行脚本，返回脚本的字符串结果；脚本异常或结果非字符串时返回 null。
    /// 不用 ExecuteScriptAsync：它不等待 Promise，play() 的结果会变成 "{}"（awaitPromise 取结算值）；
    /// 而且 WebView2 把它当成用户操作，每次都给页面一次用户激活。
    /// <paramref name="userGesture"/>：热键、标题栏按钮本就是用户操作，传 true，play() 不被自动播放策略拦截，requestFullscreen() 也需要它；
    /// 读播放进度、鼠标移出 / 移回窗口这类后台行为必须传 false，否则每次都给页面一次用户激活，页面能借机弹窗、全屏或唤起外部程序。
    /// </summary>
    private static async Task<string?> EvaluatePageScriptAsync(CoreWebView2 core, string script, bool userGesture)
    {
        var parameters = JsonSerializer.Serialize(new
        {
            expression = script,
            awaitPromise = true,
            returnByValue = true,
            userGesture,
        });
        var response = await core.CallDevToolsProtocolMethodAsync("Runtime.evaluate", parameters);
        using var document = JsonDocument.Parse(response);
        var root = document.RootElement;
        return !root.TryGetProperty("exceptionDetails", out _) &&
               root.TryGetProperty("result", out var result) &&
               result.TryGetProperty("value", out var value) &&
               value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    // 浮窗 OSD 图标（Segoe Fluent Icons 与 Segoe MDL2 Assets 同码位同含义）与显示时长
    private const string OsdGlyphPlay = "\uE768";
    private const string OsdGlyphPause = "\uE769";
    private const string OsdGlyphRewind = "\uEB9E";
    private const string OsdGlyphFastForward = "\uEB9D";
    private const string OsdGlyphWarning = "\uE7BA";
    private const string OsdGlyphInfo = "\uE946";
    // TouchPointer 字形：触屏模式切换的 OSD 用
    private const string OsdGlyphTouch = "\uE7C9";
    private const string OsdGlyphMouse = "\uE962";
    private static readonly TimeSpan OsdShortDuration = TimeSpan.FromSeconds(0.9);
    private static readonly TimeSpan OsdNoticeDuration = TimeSpan.FromSeconds(1.2);
    private static readonly TimeSpan OsdWarningDuration = TimeSpan.FromSeconds(2);

    /// <summary>
    /// 视频热键 / 标题栏视频按钮的结果：写状态消息（浏览模式下由控制窗 Toast 显示）；浮窗模式下控制窗是隐藏的，
    /// 再在主窗底部显示 OSD，否则边玩边按 K / 快进快退没有任何可见反馈。
    /// 最小化（含 F7 隐藏）时不显示。<paramref name="osdMessage"/> 为 null 时 OSD 沿用状态消息。
    /// </summary>
    private void ReportVideoHotkeyResult(string statusMessage, StatusLevel level, string glyph, string? osdMessage = null)
    {
        SetStatusMessage(statusMessage, level);
        if (_settings.WindowMode != WindowMode.Fixed || WindowState == WindowState.Minimized)
        {
            return;
        }

        var duration = level switch
        {
            StatusLevel.Warning or StatusLevel.Error => OsdWarningDuration,
            StatusLevel.Info => OsdNoticeDuration,
            _ => OsdShortDuration,
        };
        ShowMainToast(osdMessage ?? statusMessage, duration, glyph, level);
    }

    /// <summary>
    /// 低频轮询光标是否已离开窗口（WebView 捕获输入时 WPF 的 MouseLeave 不可靠，
    /// 用 GetCursorPos + 窗口物理矩形判断）。离开后向页面补发一次鼠标事件，
    /// 让播放器感知「鼠标已不在」并收起控制栏；回到窗口内后重置标志。
    /// </summary>
    private void EnsureMouseLeaveWatchStarted()
    {
        if (_isShuttingDown)
        {
            return;
        }

        _mouseLeaveWatchTimer ??= new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(250),
        };
        _mouseLeaveWatchTimer.Tick -= MouseLeaveWatchTimer_OnTick;
        _mouseLeaveWatchTimer.Tick += MouseLeaveWatchTimer_OnTick;
        if (!_mouseLeaveWatchTimer.IsEnabled)
        {
            _mouseLeaveWatchTimer.Start();
        }
    }

    private void MouseLeaveWatchTimer_OnTick(object? sender, EventArgs e)
    {
        if (_isShuttingDown || !_browserReady || _hiddenByHotkey || WindowState == WindowState.Minimized)
        {
            _mouseOutsideNotified = false;
            ClearMouseOutFromPage();
            return;
        }

        if (IsCursorInteractingWithWindow())
        {
            if (_mouseOutsideNotified)
            {
                _mouseOutsideNotified = false;
                ClearMouseOutFromPage();
            }

            return;
        }

        if (!_mouseOutsideNotified)
        {
            _mouseOutsideNotified = true;
            _ = DispatchMouseLeftPageAsync();
        }
    }

    private void EnsurePlaybackSamplingStarted()
    {
        if (_isShuttingDown)
        {
            return;
        }

        _playbackSampleTimer ??= new DispatcherTimer { Interval = PlaybackSampleInterval };
        _playbackSampleTimer.Tick -= PlaybackSampleTimer_OnTick;
        _playbackSampleTimer.Tick += PlaybackSampleTimer_OnTick;
        _playbackSampleTimer.Start();
    }

    private void PlaybackSampleTimer_OnTick(object? sender, EventArgs e) => _ = SamplePlaybackPositionAsync();

    /// <summary>
    /// 读当前页视频的进度记进设置。只读 B 站 / YouTube 视频页和本地视频（见 <see cref="PlaybackResume.CanResume"/>）；
    /// 读不到（没有视频、时长还未知、页面正在跳转）时不动已记的，免得刚打开、播放器还没跳到 t= 时把进度清掉。
    /// </summary>
    private async Task SamplePlaybackPositionAsync()
    {
        if (!_browserReady || _playbackSampleInFlight)
        {
            return;
        }

        CoreWebView2? core;
        string source;
        try
        {
            core = BrowserView.CoreWebView2;
            source = core?.Source ?? string.Empty;
        }
        catch
        {
            return;
        }

        if (core is null || !EntryText.TryNormalizeEntryUrl(source, out var url) || !PlaybackResume.CanResume(url))
        {
            return;
        }

        _playbackSampleInFlight = true;
        try
        {
            var parts = (await EvaluatePageScriptAsync(core, PlaybackPositionScript, userGesture: false).ConfigureAwait(true))?.Split('|');
            if (parts is { Length: 2 } &&
                double.TryParse(parts[0], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var position) &&
                double.TryParse(parts[1], System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var duration) &&
                double.IsFinite(position) && double.IsFinite(duration))
            {
                RememberPlaybackPosition(url, position, duration);
            }
        }
        catch
        {
            // 浏览器进程退出、页面正在跳转等：这次不记，下一次取样再来（每 10 秒一次，不写日志免得刷屏）
        }
        finally
        {
            _playbackSampleInFlight = false;
        }
    }

    /// <summary>记下进度；开头 / 结尾附近（见 <see cref="PlaybackResume.ShouldRemember"/>）清掉，下次从头放。</summary>
    private void RememberPlaybackPosition(string url, double position, double duration)
    {
        var (playbackUrl, seconds) = PlaybackResume.ShouldRemember(position, duration)
            ? (url, Math.Floor(position))
            : (string.Empty, 0d);
        if (string.Equals(playbackUrl, _settings.LastPlaybackUrl, StringComparison.Ordinal) &&
            seconds.Equals(_settings.LastPlaybackSeconds))
        {
            return;
        }

        _settings.LastPlaybackUrl = playbackUrl;
        _settings.LastPlaybackSeconds = seconds;
        if (!_isShuttingDown)
        {
            QueueSettingsSave();
        }
    }

    /// <summary>
    /// 重新加载当前页（渲染进程崩溃 / 卡死后恢复用）。是上次记下进度的视频页时改为带 t= 打开，
    /// 接着刚才的位置放，而不是从头或从启动时网址里的旧 t 放。
    /// </summary>
    private void ReloadAtRememberedPosition()
    {
        if (GetRememberedSeconds(_currentAddress) > 0)
        {
            BrowserView.CoreWebView2.Navigate(GetPageUrl(_currentAddress));
        }
        else
        {
            BrowserView.Reload();
        }
    }

    /// <summary>清除页面上的「鼠标在外」强制隐藏态（窗口重新可见/光标回到窗口内时调用）。</summary>
    private void ClearMouseOutFromPage()
    {
        if (!_mouseOutForcedOnPage)
        {
            return;
        }

        _mouseOutForcedOnPage = false;
        _ = DispatchMouseReenteredPageAsync();
    }

    /// <summary>
    /// 光标在窗口上且窗口能收到鼠标。鼠标穿透时光标经过浮窗也到不了页面，按「在窗口外」处理：
    /// 保持播放器控制栏强制隐藏，也不把真实光标位置同步给页面（否则光标经过浮窗会唤出控制栏）。
    /// </summary>
    private bool IsCursorInteractingWithWindow() => !IsClickThroughActive && IsCursorOverWindow();

    private bool IsCursorOverWindow()
    {
        try
        {
            if (!GetCursorPos(out var cursor))
            {
                return true;
            }

            var origin = PointToScreen(new Point(0, 0));
            var source = PresentationSource.FromVisual(this);
            if (source?.CompositionTarget is null)
            {
                return true;
            }

            var transform = source.CompositionTarget.TransformToDevice;
            var width = ActualWidth * transform.M11;
            var height = ActualHeight * transform.M22;
            const double tolerance = 2;
            return cursor.X >= origin.X - tolerance && cursor.X <= origin.X + width + tolerance &&
                   cursor.Y >= origin.Y - tolerance && cursor.Y <= origin.Y + height + tolerance;
        }
        catch
        {
            // 句柄尚未创建/已销毁等：按「在窗口内」处理，避免误发事件
            return true;
        }
    }

    private async Task DispatchMouseLeftPageAsync()
    {
        CoreWebView2? core;
        try
        {
            core = BrowserView.CoreWebView2;
        }
        catch
        {
            return;
        }

        if (core is null)
        {
            return;
        }

        _mouseOutForcedOnPage = true;

        try
        {
            // 后台行为：不带用户手势（见 EvaluatePageScriptAsync），鼠标移出窗口不给页面用户激活
            await EvaluatePageScriptAsync(core, MouseLeftPageScript, userGesture: false);
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Notify mouse left page");
        }

        // 合成 MouseEvent 是 untrusted，改变不了 Chromium 内部悬停状态（光标快速离开时
        // hover 会卡在最后位置，正是控制栏常驻的根因）。经 CDP 派发 trusted mouseMoved
        // 到左上角，与真实鼠标移动等效地修正内部 :hover 与播放器闲置计时。
        // 派发前再确认光标仍在窗外：离开后一个轮询周期内快速返回时，晚到的 (2,2) 会
        // 覆盖真实位置，使停在窗内的光标按 (2,2) 处元素的光标渲染（自定义光标站点
        // 常为 none）→ 光标「概率性消失」的来源（鼠标穿透时光标不属于本窗口，照常派发）
        if (!IsCursorInteractingWithWindow())
        {
            try
            {
                await core.CallDevToolsProtocolMethodAsync(
                    "Input.dispatchMouseEvent",
                    """{"type":"mouseMoved","x":2,"y":2}""");
            }
            catch (Exception ex)
            {
                FileLogger.LogException(ex, "Dispatch trusted mouse move via CDP");
            }
        }
    }

    private async Task DispatchMouseReenteredPageAsync()
    {
        CoreWebView2? core;
        try
        {
            core = BrowserView.CoreWebView2;
        }
        catch
        {
            return;
        }

        if (core is null)
        {
            return;
        }

        try
        {
            await EvaluatePageScriptAsync(core, MouseReenteredPageScript, userGesture: false);
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Notify mouse reentered page");
        }

        // 把 Chromium 的可信位置同步回真实光标处：清掉此前 (2,2) 派发的残留，
        // 立即恢复正确的悬停与光标形态，不必等下一次真实 mousemove
        if (TryGetCursorPagePosition() is { } point)
        {
            try
            {
                var payload =
                    "{\"type\":\"mouseMoved\",\"x\":" +
                    ((int)Math.Clamp(point.X, 0, Math.Max(0, BrowserView.ActualWidth))).ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    ",\"y\":" +
                    ((int)Math.Clamp(point.Y, 0, Math.Max(0, BrowserView.ActualHeight))).ToString(System.Globalization.CultureInfo.InvariantCulture) +
                    "}";
                await core.CallDevToolsProtocolMethodAsync("Input.dispatchMouseEvent", payload);
            }
            catch (Exception ex)
            {
                FileLogger.LogException(ex, "Resync trusted mouse position");
            }
        }
    }

    /// <summary>真实光标在 WebView 视口内的页面坐标（DIP→CSS 像素，超出时钳制到边缘）。失败返回 null。</summary>
    private System.Windows.Point? TryGetCursorPagePosition()
    {
        try
        {
            if (!GetCursorPos(out var cursor))
            {
                return null;
            }

            var origin = BrowserView.PointToScreen(new Point(0, 0));
            var source = PresentationSource.FromVisual(BrowserView);
            if (source?.CompositionTarget is null)
            {
                return null;
            }

            var transform = source.CompositionTarget.TransformToDevice;
            if (transform.M11 <= 0 || transform.M22 <= 0)
            {
                return null;
            }

            return new System.Windows.Point(
                (cursor.X - origin.X) / transform.M11,
                (cursor.Y - origin.Y) / transform.M22);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 鼠标离开窗口时注入：给 html 打 data-gb-mouse-out 标记，CSS 强制隐藏 B 站两代
    /// 播放器的控制栏/顶栏（不依赖播放器自身逻辑，untrusted 事件说服不了它时的兜底）；
    /// 同时补发合成 mouseleave/mouseout 促使播放器收起。回到窗口内时移除标记恢复。
    /// </summary>
    private const string MouseLeftPageScript = """
(() => {
  try {
    if (!document.getElementById('gb-mouse-out-style')) {
      const s = document.createElement('style');
      s.id = 'gb-mouse-out-style';
      s.textContent =
        'html[data-gb-mouse-out] .bpx-player-control-wrap,' +
        'html[data-gb-mouse-out] .bilibili-player-video-control,' +
        'html[data-gb-mouse-out] .bpx-player-top-wrap,' +
        'html[data-gb-mouse-out] .bilibili-player-video-top' +
        '{opacity:0 !important;visibility:hidden !important;pointer-events:none !important;}';
      (document.head || document.documentElement || document.body).appendChild(s);
    }
    document.documentElement.setAttribute('data-gb-mouse-out', '');

    document.dispatchEvent(new MouseEvent('mousemove', {
      bubbles: true, cancelable: true, view: window, clientX: 2, clientY: 2
    }));
    const selectors = '.bpx-player-container,.bpx-player-video-wrap,.bilibili-player-video-wrap,' +
                      '.bilibili-player-video-perch,.bilibili-player-area,video';
    for (const el of document.querySelectorAll(selectors)) {
      el.dispatchEvent(new MouseEvent('mouseleave', { bubbles: false, cancelable: true, view: window }));
      el.dispatchEvent(new MouseEvent('mouseout', { bubbles: true, cancelable: true, view: window }));
    }
  } catch (_) {}
})();
""";

    private const string MouseReenteredPageScript = """
(() => {
  try {
    document.documentElement.removeAttribute('data-gb-mouse-out');
  } catch (_) {}
})();
""";

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Win32Point lpPoint);

    private const int SwShowNoActivate = 4;

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [StructLayout(LayoutKind.Sequential)]
    private struct Win32Point
    {
        public int X;
        public int Y;
    }

    public async Task ToggleVideoPlaybackAsync()
    {
        var core = BrowserView.CoreWebView2;
        if (!_browserReady || core is null)
        {
            SetStatusMessage(LocalizationService.Get("Status.BrowserNotReady"), StatusLevel.Warning);
            return;
        }

        try
        {
            var result = await EvaluatePageScriptAsync(core, TogglePlaybackScript, userGesture: true);
            switch (result)
            {
                case "typing":
                    // 正在页面输入框中打字，静默忽略
                    break;
                case "play":
                    // 当场改图标；页面随后的 play 事件也会报一次（见 PageBootstrapScript）
                    SetVideoPlaying(playing: true);
                    ReportVideoHotkeyResult(
                        LocalizationService.Get("Status.Played"), StatusLevel.Success, OsdGlyphPlay, LocalizationService.Get("Osd.Play"));
                    break;
                case "play-blocked":
                    ReportVideoHotkeyResult(LocalizationService.Get("Status.PlaybackBlocked"), StatusLevel.Warning, OsdGlyphWarning);
                    break;
                case "play-interrupted":
                    // 缓冲中被随后的暂停等操作打断：后一次操作已更新状态，这里不覆盖
                    break;
                case "pause":
                    SetVideoPlaying(playing: false);
                    ReportVideoHotkeyResult(
                        LocalizationService.Get("Status.Paused"), StatusLevel.Success, OsdGlyphPause, LocalizationService.Get("Osd.Pause"));
                    break;
                case "no-video":
                    ReportVideoHotkeyResult(LocalizationService.Get("Status.NoVideo"), StatusLevel.Warning, OsdGlyphWarning);
                    break;
                default:
                    SetStatusMessage(LocalizationService.Get("Status.PlaybackCommandSent"), StatusLevel.Info);
                    break;
            }
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Toggle video playback");
            SetStatusMessage(LocalizationService.Format("Status.PlaybackFailed", ex.Message), StatusLevel.Error);
        }
    }

    /// <summary>标题栏「视频铺满」按钮与铺满时的 Esc：进入或退出页面全屏，见 <see cref="ToggleVideoFillScript"/>。</summary>
    private async Task ToggleVideoFillAsync()
    {
        var core = BrowserView.CoreWebView2;
        if (!_browserReady || core is null)
        {
            SetStatusMessage(LocalizationService.Get("Status.BrowserNotReady"), StatusLevel.Warning);
            return;
        }

        try
        {
            // WebView2 运行时 157（Chromium 157）起，网页所在视图没有键盘焦点时全屏请求一律被拒，带用户手势也不行
            // （SuppressFullscreenFromUnfocusedView）。点标题栏按钮时焦点在 WPF 上：进入前先把焦点交给网页，退出不需要。
            // 旧版运行时不检查焦点，多给一次焦点不影响
            if (!_isVideoFilled)
            {
                BrowserView.Focus();
            }

            var result = await EvaluatePageScriptAsync(core, ToggleVideoFillScript, userGesture: true);
            switch (result)
            {
                case "fill":
                case "exit":
                    // 画面变化本身就是反馈；按钮图标由 ContainsFullScreenElementChanged 同步
                    break;
                case "no-video":
                    ReportVideoHotkeyResult(LocalizationService.Get("Status.NoVideo"), StatusLevel.Warning, OsdGlyphWarning);
                    break;
                default:
                    ReportVideoHotkeyResult(LocalizationService.Get("Status.VideoFillBlocked"), StatusLevel.Warning, OsdGlyphWarning);
                    break;
            }
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Toggle video fill");
            SetStatusMessage(LocalizationService.Format("Status.VideoFillFailed", ex.Message), StatusLevel.Error);
        }
    }

    public void ToggleWindowMode()
    {
        SetWindowMode(_settings.WindowMode == WindowMode.Fixed ? WindowMode.Free : WindowMode.Fixed);
    }

    public void SetWindowMode(WindowMode mode)
    {
        if (_settings.WindowMode == mode)
        {
            return;
        }

        // 热键隐藏状态下切模式：先结束隐藏态恢复窗口（回浏览模式允许激活）
        if (_hiddenByHotkey)
        {
            _hiddenByHotkey = false;
            _keyboardHookService.AlwaysAllowHideToggle = false;
            WindowState = WindowState.Normal;
        }

        // 切换前先记下当前位置/尺寸，浏览/浮窗共用同一组边界
        SaveWindowBounds();

        _settings.WindowMode = mode;

        // 置顶、穿透与标题栏（浏览常驻；浮窗按状态表，向下延长策略不改内容区高度）
        ApplyWindowMode();
        UpdatePhysicalKeyWatch();
        _keyboardHookService.IsGamingMode = _settings.WindowMode == WindowMode.Fixed;
        UpdateBrowserAcceleratorKeys();
        UpdateTitleBarButtons();

        var enteringFloating = _settings.WindowMode == WindowMode.Fixed;
        // 键鼠开着鼠标穿透时浮窗点不到、标题栏也唤不出，提示里写明只能按模式快捷键回浏览调整；触屏模式的标题栏可点
        var (firstHintKey, floatingToastKey) = _settings.TouchMode
            ? ("Mode.FirstFloatingHintTouch", "Mode.ToastFloatingTouch")
            : IsClickThroughActive
                ? ("Mode.FirstFloatingHintClickThrough", "Mode.ToastFloatingClickThrough")
                : ("Mode.FirstFloatingHint", "Mode.ToastFloating");
        // 首次进入浮窗：较长引导；之后仅短 toast + 描边闪
        if (enteringFloating && !_settings.HasSeenFloatingModeHint)
        {
            _settings.HasSeenFloatingModeHint = true;
            ShowMainToast(
                LocalizationService.Format(firstHintKey, FormatHotkey(HotkeySlot.ToggleMode)),
                TimeSpan.FromSeconds(3.2));
            SetStatusMessage(
                LocalizationService.Format("Mode.FixedOn", FormatHotkey(HotkeySlot.ToggleMode)),
                StatusLevel.Success);
        }
        else
        {
            ShowMainToast(
                enteringFloating
                    ? LocalizationService.Get(floatingToastKey)
                    : LocalizationService.Get("Mode.ToastBrowsing", "浏览"),
                TimeSpan.FromSeconds(1.1));
            SetStatusMessage(
                enteringFloating
                    ? LocalizationService.Format("Mode.FixedOn", FormatHotkey(HotkeySlot.ToggleMode))
                    : LocalizationService.Get("Mode.FreeOn"),
                StatusLevel.Info);
        }

        FlashModeBorder(enteringFloating);
        UpdateControlWindowVisibility();
        if (!enteringFloating)
        {
            // 控制台被关成最小化（见 ControlWindow.OnClosing）：切回浏览就是要用它，还原出来
            _controlWindow?.RestoreIfMinimized();
        }
        NotifyBrowserState(BrowserStateChangeKind.Mode | BrowserStateChangeKind.Navigation | BrowserStateChangeKind.Appearance);
        UpdateWindowTitle();
        QueueSettingsSave();
    }

    public void ReloadPage()
    {
        if (BrowserView.CoreWebView2 is null)
        {
            SetStatusMessage(LocalizationService.Get("Status.BrowserNotReady"), StatusLevel.Warning);
            return;
        }

        try
        {
            SetNavigating(true);
            BrowserView.Reload();
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Reload page");
            SetNavigating(false);
            SetStatusMessage(LocalizationService.Format("Status.ReloadFailed", ex.Message), StatusLevel.Error);
        }
    }

    public async Task AddCurrentPageToFavoritesAsync()
    {
        if (string.IsNullOrWhiteSpace(_currentAddress))
        {
            return;
        }

        try
        {
            var title = BrowserView.CoreWebView2?.DocumentTitle;
            var result = await _favoritesService.AddOrUpdateAsync(_currentAddress, string.IsNullOrWhiteSpace(title) ? _currentAddress : title);
            switch (result)
            {
                case EntryAddResult.Full:
                    // 收藏满了不挤掉最旧的（用户自己挑的），让用户先删
                    SetStatusMessage(
                        LocalizationService.Format("Status.FavoritesFull", AppConfig.Data.MaxFavoriteEntries),
                        StatusLevel.Warning);
                    return;
                case EntryAddResult.InvalidUrl:
                    SetStatusMessage(LocalizationService.Get("Status.FavoriteUnsupported"), StatusLevel.Warning);
                    return;
            }

            SetStatusMessage(
                LocalizationService.Get("Status.FavoriteAdded"),
                StatusLevel.Success,
                BrowserStateChangeKind.Favorites | BrowserStateChangeKind.Navigation);
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Add current page to favorites");
            SetStatusMessage(LocalizationService.Format("Status.FavoriteAddFailed", ex.Message), StatusLevel.Error);
        }
    }

    public async Task RemoveFavoriteAsync(string url)
    {
        try
        {
            await _favoritesService.RemoveAsync(url);
            SetStatusMessage(
                LocalizationService.Get("Status.FavoriteRemoved"),
                StatusLevel.Success,
                BrowserStateChangeKind.Favorites | BrowserStateChangeKind.Navigation);
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Remove favorite");
            SetStatusMessage(LocalizationService.Format("Status.FavoriteRemoveFailed", ex.Message), StatusLevel.Error);
        }
    }

    public bool IsFavorite(string url)
    {
        return !string.IsNullOrWhiteSpace(url) && _favoritesService.Contains(url);
    }

    public async Task RemoveHistoryEntryAsync(string url)
    {
        try
        {
            await _historyService.RemoveAsync(url);
            SetStatusMessage(
                LocalizationService.Get("Status.HistoryRemoved"),
                StatusLevel.Success,
                BrowserStateChangeKind.History);
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Remove history entry");
            SetStatusMessage(LocalizationService.Format("Status.HistoryRemoveFailed", ex.Message), StatusLevel.Error);
        }
    }

    public void SaveControlWindowBounds(double left, double top, double width, double height)
    {
        _settings.ControlWindowLeft = left;
        _settings.ControlWindowTop = top;
        _settings.HasControlWindowPosition = true;
        _settings.ControlWindowWidth = width;
        _settings.ControlWindowHeight = height;
        if (!_isShuttingDown)
        {
            QueueSettingsSave();
        }
    }

    public bool RestoreControlWindowBounds(Window controlWindow)
    {
        if (_settings.ControlWindowWidth > 0)
        {
            controlWindow.Width = _settings.ControlWindowWidth;
        }

        if (_settings.ControlWindowHeight > 0)
        {
            controlWindow.Height = _settings.ControlWindowHeight;
        }

        var restoredPosition = false;
        if (_settings.HasControlWindowPosition)
        {
            controlWindow.Left = _settings.ControlWindowLeft;
            controlWindow.Top = _settings.ControlWindowTop;
            restoredPosition = true;
        }

        WindowBoundsHelper.ClampToWorkArea(controlWindow);
        return restoredPosition;
    }

    public void NavigateTo(string? input)
    {
        if (BrowserView.CoreWebView2 is null || string.IsNullOrWhiteSpace(input))
        {
            return;
        }

        if (LocalVideo.TryGetPath(input, out var path))
        {
            if (OpenLocalVideo(path))
            {
                SetPlayingGroup(string.Empty);
            }

            return;
        }

        var target = NavigationTarget.Build(input);
        if (target is null)
        {
            SetStatusMessage(LocalizationService.Get("Status.OnlyHttp"), StatusLevel.Warning);
            return;
        }

        SetPlayingGroup(string.Empty);
        NavigateToPage(target, target);
    }

    /// <summary>让浏览器打开 <paramref name="pageUrl"/>，地址栏和提示里显示 <paramref name="address"/>（本地视频是文件路径）。</summary>
    private void NavigateToPage(string pageUrl, string address)
    {
        try
        {
            SetNavigating(true);
            BrowserView.CoreWebView2.Navigate(pageUrl);
            _currentAddress = address;
            SetStatusMessage(
                LocalizationService.Format("Status.Opening", address),
                StatusLevel.Info,
                BrowserStateChangeKind.Navigation);
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Navigate to target");
            SetNavigating(false);
            SetStatusMessage(LocalizationService.Format("Status.OpenFailed", ex.Message), StatusLevel.Error);
        }
    }

    public void RestoreDefaultSettings()
    {
        var defaults = new AppSettings();
        WindowOpacity = 1.0;
        ApplyWindowOpacity(1.0);
        FloatingClickThrough = defaults.FloatingClickThrough;
        TouchMode = defaults.TouchMode;
        FloatingAutoHideTitleBar = defaults.FloatingAutoHideTitleBar;
        FloatingTitleBarControls = defaults.FloatingTitleBarControls;
        // 生效范围、远程按键与热键同属「快捷键」设置，一并恢复默认
        HotkeyScope = defaults.HotkeyScope;
        HotkeysAcceptInjectedInput = defaults.HotkeysAcceptInjectedInput;
        RestoreDefaultHotkeys();
        SetZoom(1.0);
        QueueSettingsSave();
    }

    /// <summary>
    /// 启动时的提示：数据目录不可用 / 刚搬完数据（旧数据还在）/ 搬运失败，以及数据文件读不出来（原文件改名保留或本次不写盘）。
    /// 首屏导航结束后一起发（只发一次），免得被就绪、页面已加载的提示盖掉；有几条就分行显示。
    /// </summary>
    private void ReportStartupNoticesOnce()
    {
        if (_startupNoticesReported || _isShuttingDown)
        {
            return;
        }

        _startupNoticesReported = true;
        var notices = new List<string>();
        var level = StatusLevel.Success;
        if (AppPaths.UnavailableConfiguredDirectory is { } unavailable)
        {
            notices.Add(LocalizationService.Format("Status.DataDirUnavailable", unavailable));
            level = StatusLevel.Warning;
        }
        else if (AppPaths.MoveFailure is { } failure)
        {
            notices.Add(LocalizationService.Format("Status.DataDirMoveFailed", failure));
            level = StatusLevel.Warning;
        }
        else if (AppPaths.MovedFromDirectory is { } movedFrom)
        {
            notices.Add(LocalizationService.Format("Status.DataDirMoved", movedFrom));
        }

        var problems = new[]
        {
            _settingsService.LoadProblem, _favoritesService.LoadProblem, _historyService.LoadProblem, _downloadsService.LoadProblem,
            _groupsService.LoadProblem,
        };
        foreach (var problem in problems.OfType<DataFileProblem>())
        {
            notices.Add(problem.PreservedPath is { } preservedPath
                ? LocalizationService.Format("Status.DataFilePreserved", problem.FileName, Path.GetFileName(preservedPath))
                : LocalizationService.Format("Status.DataFileBlocked", problem.FileName));
            level = StatusLevel.Warning;
        }

        if (notices.Count > 0)
        {
            SetStatusMessage(string.Join(Environment.NewLine, notices), level);
        }
    }

    /// <summary>重启程序（更改数据目录后生效）：带 <see cref="App.RestartArgument"/> 启动新进程，再照常关闭本窗口保存数据。</summary>
    public void RestartApplication()
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = Environment.ProcessPath ?? throw new InvalidOperationException("Process path is unavailable."),
                Arguments = App.RestartArgument,
                UseShellExecute = false,
            });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            FileLogger.LogException(ex, "Restart application");
            SetStatusMessage(LocalizationService.Format("Status.RestartFailed", ex.Message), StatusLevel.Error);
            return;
        }

        Close();
    }

    /// <summary>导出配置（设置、收藏、浏览记录、分组）到 <paramref name="path"/>，返回写入的收藏 / 浏览记录条数、分组个数。</summary>
    public async Task<(int Favorites, int History, int Groups)> ExportConfigAsync(string path)
    {
        // 先把窗口此刻的位置大小与当前页面写进内存设置，导出的才是现在的状态
        SaveWindowBounds();
        _controlWindow?.SaveWindowBounds();
        CaptureCurrentUrlToSettings();
        var bundle = ConfigBackupService.Create(
            _settings, _favoritesService.GetEntries(), _historyService.GetEntries(), _groupsService.Groups, DateTime.UtcNow);
        await ConfigBackupService.WriteAsync(path, bundle).ConfigureAwait(true);
        return (bundle.Favorites?.Count ?? 0, bundle.History?.Count ?? 0, bundle.Groups?.Count ?? 0);
    }

    /// <summary>导入配置里的窗口大小 / 位置与当前比较，导入前据此询问用哪一套。</summary>
    public ImportWindowBoundsDiff CompareImportedWindowBounds(AppSettings imported)
    {
        var importedMain = ImportedMainWindowRect(imported);
        var main = WindowBoundsChange.Create(
            new Rect(Left, Top, BrowserWindowWidth, BrowserWindowHeight),
            importedMain,
            importedHasPosition: true,
            importedOnScreen: WindowBoundsHelper.IsOnAnyScreen(this, importedMain));

        // 控制窗与 ControlWindow.SaveWindowBounds 一样按 Width / Height 计
        var currentControl = _controlWindow is { } controlWindow
            ? new Rect(controlWindow.Left, controlWindow.Top, controlWindow.Width, controlWindow.Height)
            : new Rect(_settings.ControlWindowLeft, _settings.ControlWindowTop, _settings.ControlWindowWidth, _settings.ControlWindowHeight);
        var importedControl = ImportedControlWindowRect(imported);
        var control = WindowBoundsChange.Create(
            currentControl,
            importedControl,
            importedHasPosition: imported.HasControlWindowPosition,
            importedOnScreen: WindowBoundsHelper.IsOnAnyScreen(this, importedControl));
        return new ImportWindowBoundsDiff(main, control);
    }

    // 主窗高度存的是内容区高度（不含标题栏），与设置面板「窗口大小」一致
    private static Rect ImportedMainWindowRect(AppSettings imported) =>
        new(imported.WindowLeft, imported.WindowTop, imported.WindowWidth, imported.WindowHeight);

    private static Rect ImportedControlWindowRect(AppSettings imported) =>
        new(imported.ControlWindowLeft, imported.ControlWindowTop, imported.ControlWindowWidth, imported.ControlWindowHeight);

    /// <summary>
    /// 导入已经 <see cref="ConfigBackupService.Parse"/> 校验清洗过的配置：先把当前配置备份到数据目录下的
    /// backups 文件夹（before-import.json），再即时应用设置、按 <paramref name="mergeLists"/> 合并或替换收藏、浏览记录与分组，
    /// 最后打开文件里记录的上次页面。<paramref name="applyWindowBounds"/> 为 false 时窗口大小与位置保持现在的。
    /// </summary>
    public async Task ImportConfigAsync(ConfigBundle bundle, bool mergeLists, bool applyWindowBounds)
    {
        await ExportConfigAsync(Path.Combine(_dataRoot, ConfigBackupService.BackupFolderName, ConfigBackupService.PreImportBackupFileName))
            .ConfigureAwait(true);

        if (bundle.Settings is { } settings)
        {
            ApplyImportedSettings(settings, applyWindowBounds);
        }

        if (bundle.Favorites is { } favorites)
        {
            await _favoritesService.ImportAsync(favorites, mergeLists).ConfigureAwait(true);
        }

        if (bundle.History is { } history)
        {
            await _historyService.ImportAsync(history, mergeLists).ConfigureAwait(true);
        }

        if (bundle.Groups is { } groups)
        {
            await _groupsService.ImportAsync(groups, mergeLists).ConfigureAwait(true);
        }

        NotifyBrowserState(BrowserStateChangeKind.All);
        if (!string.IsNullOrEmpty(bundle.Settings?.LastUrl))
        {
            NavigateTo(bundle.Settings.LastUrl);
        }
    }

    /// <summary>
    /// 即时应用导入的设置，走与界面操作相同的 setter，不重启。窗口模式不应用：
    /// 导入只在浏览模式的控制窗里发起，切成浮窗会把控制台藏起来。
    /// </summary>
    private void ApplyImportedSettings(AppSettings imported, bool applyWindowBounds)
    {
        ThemeMode = imported.ThemeMode;
        UiLanguage = imported.Language;
        WindowOpacity = imported.WindowOpacity;
        SetZoom(imported.ZoomFactor);
        FloatingClickThrough = imported.FloatingClickThrough;
        FloatingAutoHideTitleBar = imported.FloatingAutoHideTitleBar;
        FloatingTitleBarControls = imported.FloatingTitleBarControls;
        HotkeyScope = imported.HotkeyScope;
        HotkeysAcceptInjectedInput = imported.HotkeysAcceptInjectedInput;
        ApplyHotkeys(imported);

        if (applyWindowBounds)
        {
            ApplyImportedWindowBounds(imported);
        }

        QueueSettingsSave();
    }

    /// <summary>
    /// 应用导入的窗口大小与位置。文件里的位置不在任何屏幕内（换过电脑或显示器布局）时只导入大小、位置保持现在的；
    /// 落在屏幕上的位置设好后钳制到工作区，大小超过屏幕的同样收进来。
    /// </summary>
    private void ApplyImportedWindowBounds(AppSettings imported)
    {
        // 主窗：尺寸走设置面板「应用」同一路径（含工作区钳制与标题栏高度换算）
        ApplyBrowserWindowSize(imported.WindowWidth, imported.WindowHeight);
        if (WindowBoundsHelper.IsOnAnyScreen(this, ImportedMainWindowRect(imported)))
        {
            Left = imported.WindowLeft;
            Top = imported.WindowTop;
            WindowBoundsHelper.ClampToWorkArea(this);
        }

        SaveWindowBounds();

        // 控制窗：先写进设置再按设置恢复（RestoreControlWindowBounds 同样钳制）；位置不可用时沿用设置里现在的位置
        _settings.ControlWindowWidth = imported.ControlWindowWidth;
        _settings.ControlWindowHeight = imported.ControlWindowHeight;
        if (imported.HasControlWindowPosition && WindowBoundsHelper.IsOnAnyScreen(this, ImportedControlWindowRect(imported)))
        {
            _settings.ControlWindowLeft = imported.ControlWindowLeft;
            _settings.ControlWindowTop = imported.ControlWindowTop;
            _settings.HasControlWindowPosition = true;
        }

        if (_controlWindow is not null)
        {
            RestoreControlWindowBounds(_controlWindow);
        }
    }

    /// <summary>
    /// 恢复默认热键（默认值取自 <see cref="AppSettings"/>：模式=F8、播放=K、隐藏=F7、倒退=;、快进='）。
    /// </summary>
    private void RestoreDefaultHotkeys() => ApplyHotkeys(new AppSettings());

    /// <summary>
    /// 把五组热键批量设为 <paramref name="targets"/> 里的值（恢复默认、导入配置共用；目标须两两不冲突，Sanitize 已保证）。
    /// 逐组直接写会被「目标组合正被另一组占用」拦下，所以先把要改的组泊到目标之外的空闲键，再逐个写目标。
    /// </summary>
    private void ApplyHotkeys(AppSettings targets)
    {
        var changing = HotkeySlots.All.Where(slot => _settings.GetHotkey(slot) != targets.GetHotkey(slot)).ToList();
        if (changing.Count == 0)
        {
            return;
        }

        // 泊位须避开所有目标键，且个数 ≥ 槽位数（5）：目标最多占掉其中 5 个，所以 F9-F12、F6（与 SettingsService.HotkeyFallbackKeys
        // 同源）之外再备 F13-F17（多数键盘没有这些键，临时泊在上面没有副作用），全部槽位都需让位时仍有空位
        ReadOnlySpan<Key> parkingKeys = [Key.F9, Key.F10, Key.F11, Key.F12, Key.F6, Key.F13, Key.F14, Key.F15, Key.F16, Key.F17];
        var targetKeys = HotkeySlots.All.Select(slot => targets.GetHotkey(slot).Key).ToHashSet();
        foreach (var slot in changing)
        {
            // 泊位须避开：目标键集合、以及其它槽位当前已占的键
            foreach (var park in parkingKeys)
            {
                if (targetKeys.Contains(park) ||
                    HotkeySlots.All.Any(other => other != slot && _settings.GetHotkey(other).Key == park))
                {
                    continue;
                }

                if (TrySetHotkey(slot, park, ModifierKeys.None))
                {
                    break;
                }
            }
        }

        // 逐个写目标：泊位已腾出目标组合，正常应全部成功
        foreach (var slot in changing)
        {
            var (targetKey, targetModifiers) = targets.GetHotkey(slot);
            TrySetHotkey(slot, targetKey, targetModifiers);
        }
    }

    /// <summary>全局热键生效范围（黑名单外 / 全部应用 / 关闭），对所有内置热键统一生效。</summary>
    public HotkeyScope HotkeyScope
    {
        get => _settings.HotkeyScope;
        set
        {
            if (!Enum.IsDefined(value) || _settings.HotkeyScope == value)
            {
                return;
            }

            _settings.HotkeyScope = value;
            _keyboardHookService.HotkeyScope = value;
            QueueSettingsSave();
            NotifyBrowserState(BrowserStateChangeKind.Mode);
        }
    }

    /// <summary>远程按键（默认关）：远程控制软件、按键映射工具发出的（注入的）按键也触发全局热键。</summary>
    public bool HotkeysAcceptInjectedInput
    {
        get => _settings.HotkeysAcceptInjectedInput;
        set
        {
            if (_settings.HotkeysAcceptInjectedInput == value)
            {
                return;
            }

            _settings.HotkeysAcceptInjectedInput = value;
            _keyboardHookService.AcceptInjectedInput = value;
            QueueSettingsSave();
            NotifyBrowserState(BrowserStateChangeKind.Mode);
        }
    }

    /// <summary>浮窗模式鼠标穿透（默认关）。开启后浮窗不接收鼠标，点击落到下层窗口；浏览模式不受影响。</summary>
    public bool FloatingClickThrough
    {
        get => _settings.FloatingClickThrough;
        set
        {
            if (_settings.FloatingClickThrough == value)
            {
                return;
            }

            _settings.FloatingClickThrough = value;
            ApplyWindowMode();
            QueueSettingsSave();
            NotifyBrowserState(BrowserStateChangeKind.Mode);
        }
    }

    /// <summary>
    /// 触屏模式（默认关）：浮窗固定为鼠标穿透、标题栏常驻并换成三个视频控制按钮（经点击层整条标题栏可点）；
    /// 不改键鼠用的鼠标穿透、控制按钮、隐藏标题栏，关掉即回到它们。浮窗模式下切换时用 OSD 提示。
    /// </summary>
    public bool TouchMode
    {
        get => _settings.TouchMode;
        set
        {
            if (_settings.TouchMode == value)
            {
                return;
            }

            _settings.TouchMode = value;
            // 在触屏和键鼠之间切换了：两边的询问 / 提示各重新问一次
            _touchHintShownInBrowse = _touchPromptShownInFloat = false;
            _keyMouseHintShownInBrowse = _keyMousePromptShownInFloat = false;
            ApplyWindowMode();
            UpdatePhysicalKeyWatch();
            if (_settings.WindowMode == WindowMode.Fixed && WindowState != WindowState.Minimized)
            {
                ShowMainToast(
                    LocalizationService.Get(value ? "Osd.TouchModeOn" : "Osd.TouchModeOff"),
                    TimeSpan.FromSeconds(1.6),
                    OsdGlyphTouch);
            }

            QueueSettingsSave();
            NotifyBrowserState(BrowserStateChangeKind.Mode);
        }
    }

    /// <summary>浮窗模式自动隐藏标题栏（默认开）；关闭后浮窗标题栏常驻。</summary>
    public bool FloatingAutoHideTitleBar
    {
        get => _settings.FloatingAutoHideTitleBar;
        set
        {
            if (_settings.FloatingAutoHideTitleBar == value)
            {
                return;
            }

            _settings.FloatingAutoHideTitleBar = value;
            ApplyTitleBarForCurrentMode(forceHideInFixed: true);
            QueueSettingsSave();
            NotifyBrowserState(BrowserStateChangeKind.Mode);
        }
    }

    /// <summary>
    /// 浮窗标题栏的控制按钮（默认关）：标题换成倒退 / 播放暂停 / 快进三个按钮，和鼠标穿透、隐藏标题栏各自独立
    /// （穿透且标题栏常驻时经点击层可点，见 <see cref="TitleBarLayout"/>）。
    /// </summary>
    public bool FloatingTitleBarControls
    {
        get => _settings.FloatingTitleBarControls;
        set
        {
            if (_settings.FloatingTitleBarControls == value)
            {
                return;
            }

            _settings.FloatingTitleBarControls = value;
            ApplyTitleBarForCurrentMode(forceHideInFixed: true);
            QueueSettingsSave();
            NotifyBrowserState(BrowserStateChangeKind.Mode);
        }
    }

    /// <summary>
    /// 浮窗要不要穿透：键鼠看「鼠标穿透」设置，触屏模式固定穿透；浮窗中间的询问卡片显示期间暂停穿透，
    /// 鼠标、手指才点得到卡片（触屏浮窗问要不要切回键鼠；键鼠浮窗穿透时手指点了标题栏点击层，问要不要切到触屏）。
    /// </summary>
    private bool EffectiveClickThrough =>
        (_settings.FloatingClickThrough || _settings.TouchMode) && !IsModePromptShowing;

    /// <summary>当前是否鼠标穿透中（浮窗模式且穿透）：窗口收不到鼠标，悬停相关逻辑一律按「光标不在窗口上」处理。</summary>
    private bool IsClickThroughActive =>
        _settings.WindowMode == WindowMode.Fixed && EffectiveClickThrough;

    /// <summary>
    /// 按当前模式应用置顶、缩放策略与穿透，再按状态表应用标题栏（常驻 / 控制按钮 / 点击层）。
    /// 穿透是 Win32 扩展样式：构造函数里句柄还没创建时应用不上，SourceInitialized 再调一次。
    /// </summary>
    private void ApplyWindowMode()
    {
        // 模式或穿透变了，浮窗的询问卡片不再适用（收起时键鼠询问暂停的穿透也一并恢复）
        HideModePrompt();
        _windowModeService.ApplyMode(_settings.WindowMode, EffectiveClickThrough);
        ApplyTitleBarForCurrentMode(forceHideInFixed: true);
    }

    /// <summary>
    /// 主窗、控制窗或标题栏点击层收到手指触摸（在窗口过程里调用，只改标记、把界面改动投递出去）：还不是触屏模式时，
    /// 浮窗模式弹询问卡片，浏览模式在控制台提示，切换触屏 / 键鼠模式前各一次。键鼠浮窗开着穿透时只有点击层
    /// （控制按钮开、标题栏常驻时才有）收得到触摸，卡片显示期间暂停穿透。
    /// </summary>
    private void OnTouchInputDetected()
    {
        if (_isShuttingDown || _settings.TouchMode)
        {
            return;
        }

        if (_settings.WindowMode == WindowMode.Fixed)
        {
            if (!_touchPromptShownInFloat)
            {
                _touchPromptShownInFloat = true;
                _ = Dispatcher.InvokeAsync(() => ShowModePrompt(ModePromptKind.Touch), DispatcherPriority.Background);
            }
        }
        else if (!_touchHintShownInBrowse)
        {
            _touchHintShownInBrowse = true;
            ShowModeHint("TouchHint.Browse");
        }
    }

    /// <summary>
    /// 触屏模式开着时有人用实体键鼠：键盘钩子报的实体按键（任何窗口在前台都算），或者用鼠标点了本程序的窗口
    /// （钩子回调 / 窗口过程里调用，只改标记、把界面改动投递出去）。浮窗模式弹询问卡片，浏览模式在控制台提示，切换前各一次。
    /// </summary>
    private void OnKeyMouseInputDetected()
    {
        if (_isShuttingDown || !_settings.TouchMode)
        {
            return;
        }

        if (_settings.WindowMode == WindowMode.Fixed)
        {
            // F7 隐藏（最小化）时先不问：卡片看不到，留到窗口恢复后的下一次操作
            if (!_keyMousePromptShownInFloat && WindowState != WindowState.Minimized)
            {
                _keyMousePromptShownInFloat = true;
                _ = Dispatcher.InvokeAsync(() => ShowModePrompt(ModePromptKind.KeyMouse), DispatcherPriority.Background);
            }
        }
        else if (!_keyMouseHintShownInBrowse)
        {
            _keyMouseHintShownInBrowse = true;
            ShowModeHint("KeyMouseHint.Browse");
        }

        UpdatePhysicalKeyWatch();
    }

    private void KeyboardHookService_OnPhysicalKeyPressed(object? sender, EventArgs e) => OnKeyMouseInputDetected();

    /// <summary>触屏模式开着、当前模式（浮窗 / 浏览）这次还没问过要不要切回键鼠时，让键盘钩子报下一次实体按键。</summary>
    private void UpdatePhysicalKeyWatch() =>
        _keyboardHookService.WatchPhysicalKeys = !_isShuttingDown && _settings.TouchMode &&
            !(_settings.WindowMode == WindowMode.Fixed ? _keyMousePromptShownInFloat : _keyMouseHintShownInBrowse);

    /// <summary>浏览模式在控制台提示可以切换触屏 / 键鼠模式（投递出去执行）。</summary>
    private void ShowModeHint(string key) =>
        _ = Dispatcher.InvokeAsync(
            () => _controlWindow?.ShowNotice(LocalizationService.Get(key), StatusLevel.Info, ModeHintDuration),
            DispatcherPriority.Background);

    private bool IsModePromptShowing => ModePromptCard.Visibility == Visibility.Visible;

    /// <summary>
    /// 浮窗中间的询问卡片：切到触屏模式（<see cref="ModePromptKind.Touch"/>）或切回键鼠模式（<see cref="ModePromptKind.KeyMouse"/>），
    /// 一段时间没回应按拒绝处理。卡片显示期间暂停穿透（见 <see cref="EffectiveClickThrough"/>），鼠标、手指才点得到卡片；
    /// 卡片显示时点浮窗不激活（见 <see cref="ModePromptActivationHook"/>）。
    /// </summary>
    private void ShowModePrompt(ModePromptKind kind)
    {
        var toTouch = kind == ModePromptKind.Touch;
        if (_isShuttingDown || _settings.TouchMode == toTouch || _settings.WindowMode != WindowMode.Fixed ||
            WindowState == WindowState.Minimized)
        {
            return;
        }

        var keyPrefix = toTouch ? "TouchPrompt" : "KeyMousePrompt";
        ModePromptIcon.Text = toTouch ? OsdGlyphTouch : OsdGlyphMouse;
        // 文案按种类挂资源引用：卡片显示时切换界面语言也跟着变
        ModePromptTitle.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty, keyPrefix + ".Title");
        ModePromptBody.SetResourceReference(System.Windows.Controls.TextBlock.TextProperty, keyPrefix + ".Body");
        ModePromptDeclineButton.SetResourceReference(System.Windows.Controls.ContentControl.ContentProperty, keyPrefix + ".Decline");
        ModePromptAcceptButton.SetResourceReference(System.Windows.Controls.ContentControl.ContentProperty, keyPrefix + ".Accept");
        _modePromptKind = kind;
        ModePromptCard.Visibility = Visibility.Visible;
        _windowModeService.SetNoActivate(true);
        _windowModeService.ApplyMode(_settings.WindowMode, EffectiveClickThrough);

        if (_modePromptTimer is null)
        {
            _modePromptTimer = new DispatcherTimer { Interval = ModePromptTimeout };
            _modePromptTimer.Tick += (_, _) => HideModePrompt();
        }

        _modePromptTimer.Stop();
        _modePromptTimer.Start();
    }

    private void HideModePrompt()
    {
        _modePromptTimer?.Stop();
        if (ModePromptCard.Visibility != Visibility.Visible)
        {
            return;
        }

        ModePromptCard.Visibility = Visibility.Collapsed;
        _windowModeService.SetNoActivate(false);
        // 恢复询问期间暂停的穿透
        _windowModeService.ApplyMode(_settings.WindowMode, EffectiveClickThrough);
    }

    /// <summary>
    /// 询问卡片显示时点浮窗不激活：游戏不丢焦点。卡片显示期间主窗还带 WS_EX_NOACTIVATE（前台不转过来），
    /// 触摸挡不住，要在这里回答不激活；卡片按钮不可聚焦（见 MainWindow.xaml），点它也不会去抢焦点。
    /// </summary>
    private IntPtr ModePromptActivationHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (ModePromptCard.Visibility != Visibility.Visible)
        {
            return IntPtr.Zero;
        }

        switch (msg)
        {
            case PointerMessages.WmMouseActivate:
                handled = true;
                return PointerMessages.MaNoActivate;
            case PointerMessages.WmPointerActivate:
                handled = true;
                return PointerMessages.PaNoActivate;
            default:
                return IntPtr.Zero;
        }
    }

    private void ModePromptAcceptButton_OnClick(object sender, RoutedEventArgs e) =>
        TouchMode = _modePromptKind == ModePromptKind.Touch;

    private void ModePromptDeclineButton_OnClick(object sender, RoutedEventArgs e) => HideModePrompt();

    public string ThemeMode
    {
        get => ThemeService.Normalize(_settings.ThemeMode);
        set
        {
            var mode = ThemeService.Normalize(value);
            if (string.Equals(_settings.ThemeMode, mode, StringComparison.OrdinalIgnoreCase))
            {
                ThemeService.Apply(mode);
                return;
            }

            _settings.ThemeMode = mode;
            ThemeService.Apply(mode);
            QueueSettingsSave();
        }
    }

    public string UiLanguage
    {
        get => LocalizationService.Normalize(_settings.Language);
        set
        {
            var lang = LocalizationService.Normalize(value);
            if (string.Equals(_settings.Language, lang, StringComparison.OrdinalIgnoreCase))
            {
                LocalizationService.Apply(lang);
                UpdateTitleBarButtons();
                return;
            }

            _settings.Language = lang;
            LocalizationService.Apply(lang);
            UpdateTitleBarButtons();
            QueueSettingsSave();
        }
    }

    public double BrowserWindowWidth
    {
        get => ActualWidth > 0 ? ActualWidth : Width;
        set => ApplyBrowserWindowSize(value, BrowserWindowHeight);
    }

    public double BrowserWindowHeight
    {
        // 控制面板显示的是内容区高度（不含临时加高的标题栏）
        get => GetContentAreaHeight();
        set => ApplyBrowserWindowSize(BrowserWindowWidth, value);
    }

    public void MoveBrowserToCorner(string corner)
    {
        if (_isMaximized)
        {
            ToggleMaximize();
        }

        var workArea = WindowBoundsHelper.GetWorkArea(this);
        var key = (corner ?? string.Empty).Trim();
        // 贴边：无空隙
        var left = workArea.Left;
        var top = workArea.Top;
        switch (key)
        {
            case "TopRight":
                left = workArea.Right - Width;
                top = workArea.Top;
                break;
            case "BottomLeft":
                left = workArea.Left;
                top = workArea.Bottom - Height;
                break;
            case "BottomRight":
                left = workArea.Right - Width;
                top = workArea.Bottom - Height;
                break;
            default:
                // TopLeft
                left = workArea.Left;
                top = workArea.Top;
                break;
        }

        Left = left;
        Top = top;
        WindowBoundsHelper.ClampToWorkArea(this, workArea);
        SaveWindowBounds();
        QueueSettingsSave();
        NotifyBrowserState(BrowserStateChangeKind.Appearance);

        var toastKey = key switch
        {
            "TopRight" => "Toast.MovedTopRight",
            "BottomLeft" => "Toast.MovedBottomLeft",
            "BottomRight" => "Toast.MovedBottomRight",
            _ => "Toast.MovedTopLeft",
        };
        var fallback = key switch
        {
            "TopRight" => "已移动到右上角",
            "BottomLeft" => "已移动到左下角",
            "BottomRight" => "已移动到右下角",
            _ => "已移动到左上角",
        };
        SetStatusMessage(LocalizationService.Get(toastKey, fallback), StatusLevel.Success);
    }

    private void ApplyBrowserWindowSize(double width, double height)
    {
        if (_isMaximized)
        {
            ToggleMaximize();
        }

        var workArea = WindowBoundsHelper.GetWorkArea(this);
        // 最小尺寸以 MainWindow.xaml 的 MinWidth/MinHeight 为唯一来源
        var minWidth = MinWidth;
        var minHeight = MinHeight;
        var maxWidth = Math.Max(minWidth, workArea.Width);
        // height 参数是内容区高度；标题栏显示时窗口再 +30
        var contentHeight = Math.Clamp(height, minHeight, Math.Max(minHeight, workArea.Height));
        _contentAreaHeight = contentHeight;
        var windowHeight = contentHeight + (_isTitleBarVisible ? TitleBarExpandedHeight : 0);
        var maxHeight = Math.Max(minHeight, workArea.Height);

        _adjustingTitleBarBounds = true;
        try
        {
            Width = Math.Clamp(width, minWidth, maxWidth);
            Height = Math.Clamp(windowHeight, minHeight, maxHeight);
            WindowBoundsHelper.ClampToWorkArea(this, workArea);
        }
        finally
        {
            _adjustingTitleBarBounds = false;
        }

        SaveWindowBounds();
        QueueSettingsSave();
        NotifyBrowserState(BrowserStateChangeKind.Appearance);
    }

    /// <summary>
    /// 内容区（WebView）高度：优先用内部真源，避免 ActualHeight 取整误差。
    /// </summary>
    private double GetContentAreaHeight()
    {
        if (_contentAreaHeight > 0)
        {
            return _contentAreaHeight;
        }

        var height = Height > 0 ? Height : ActualHeight;
        if (_isTitleBarVisible)
        {
            height = Math.Max(MinHeight, height - TitleBarExpandedHeight);
        }

        return height;
    }

    /// <summary>
    /// 用户拖拽/设置改尺寸后，把内容区高度同步为真源。
    /// 标题栏程序化加减高度时不要调用。
    /// </summary>
    private void CaptureContentAreaHeightFromWindow()
    {
        var windowHeight = ActualHeight > 0 ? ActualHeight : Height;
        if (windowHeight <= 0)
        {
            return;
        }

        _contentAreaHeight = _isTitleBarVisible
            ? Math.Max(MinHeight, windowHeight - TitleBarExpandedHeight)
            : Math.Max(MinHeight, windowHeight);
    }

    public void CancelDownload(DownloadItem item)
    {
        if (item.IsVideo)
        {
            _videoDownloadService.Cancel(item);
            return;
        }

        if (_downloadsService.TryCancel(item))
        {
            _pendingDownloadProgress.TryRemove(item, out _);
            // 用反向字典 O(1) 查找，替代 FirstOrDefault O(n) 线性扫描
            if (_operationsByItem.TryGetValue(item, out var operation))
            {
                DetachDownloadOperation(operation);
            }

            SetStatusMessage(LocalizationService.Format("Status.DownloadCanceled", item.FileName), StatusLevel.Success);
            DownloadsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public void RetryDownload(DownloadItem item)
    {
        if (item.IsVideo)
        {
            _videoDownloadService.Retry(item);
            return;
        }

        if (_isShuttingDown || !item.CanRetry ||
            !EntryText.TryValidateHttpUrl(item.SourceUri, out var retryUri))
        {
            SetStatusMessage(LocalizationService.Get("Status.DownloadRetryUnavailable"), StatusLevel.Warning);
            return;
        }

        CoreWebView2? core;
        try
        {
            core = BrowserView.CoreWebView2;
        }
        catch
        {
            core = null;
        }

        if (core is null)
        {
            SetStatusMessage(LocalizationService.Get("Status.BrowserNotReady"), StatusLevel.Warning);
            return;
        }

        try
        {
            // 不在当前文档 Navigate：优先隐藏 iframe 触发下载，保留攻略/视频页。
            // pending 仅在 URI 匹配或过期时消费；脚本失败时回退宿主级 Navigate。
            BeginPendingDownloadRetry(item, retryUri);
            _ = TriggerDownloadRetryAsync(core, retryUri, item.FileName);
        }
        catch (Exception ex)
        {
            ClearPendingDownloadRetry();
            FileLogger.LogException(ex, "Retry download");
            SetStatusMessage(
                LocalizationService.Format("Status.DownloadRetryFailed", ex.Message),
                StatusLevel.Error);
        }
    }

    private void BeginPendingDownloadRetry(DownloadItem item, string retryUri)
    {
        _pendingDownloadRetry = new PendingDownloadRetry(
            item,
            retryUri,
            DateTime.UtcNow.AddSeconds(DownloadRetryPendingSeconds));
        SchedulePendingDownloadRetryWatchdog();
    }

    private void ClearPendingDownloadRetry()
    {
        _pendingDownloadRetry = null;
        CancelPendingDownloadRetryWatchdog();
    }

    private void SchedulePendingDownloadRetryWatchdog()
    {
        CancelPendingDownloadRetryWatchdog();
        _pendingDownloadRetryWatchdog = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(DownloadRetryPendingSeconds),
        };
        _pendingDownloadRetryWatchdog.Tick += PendingDownloadRetryWatchdog_OnTick;
        _pendingDownloadRetryWatchdog.Start();
    }

    private void CancelPendingDownloadRetryWatchdog()
    {
        if (_pendingDownloadRetryWatchdog is null)
        {
            return;
        }

        _pendingDownloadRetryWatchdog.Stop();
        _pendingDownloadRetryWatchdog.Tick -= PendingDownloadRetryWatchdog_OnTick;
        _pendingDownloadRetryWatchdog = null;
    }

    private void PendingDownloadRetryWatchdog_OnTick(object? sender, EventArgs e)
    {
        CancelPendingDownloadRetryWatchdog();
        if (_pendingDownloadRetry is null || _isShuttingDown)
        {
            return;
        }

        // 超时仍未匹配到 DownloadStarting：常见于 CSP 拦 iframe、非附件响应、或 URI 与 SourceUri 完全无关
        var fileName = _pendingDownloadRetry.Item.FileName;
        ClearPendingDownloadRetry();
        SetStatusMessage(
            LocalizationService.Format("Status.DownloadRetryTimedOut", fileName),
            StatusLevel.Warning);
    }

    private async Task TriggerDownloadRetryAsync(CoreWebView2 core, string retryUri, string fileName)
    {
        try
        {
            // 优先 iframe：不挤掉当前页。用 JSON 字符串嵌入避免手工转义漏洞。
            var uriLiteral = JsonSerializer.Serialize(retryUri);
            var script =
                "(function(){" +
                "try{" +
                "if(!document||!document.documentElement)return 'no-dom';" +
                "var f=document.createElement('iframe');" +
                "f.style.cssText='position:fixed;width:0;height:0;border:0;left:-9999px;top:-9999px;';" +
                "f.src=" + uriLiteral + ";" +
                "document.documentElement.appendChild(f);" +
                "setTimeout(function(){try{f.remove();}catch(e){}},60000);" +
                "return 'ok';" +
                "}catch(e){return 'error';}" +
                "})();";

            var result = await core.ExecuteScriptAsync(script).ConfigureAwait(true);
            if (_isShuttingDown)
            {
                return;
            }

            // ExecuteScriptAsync 返回 JSON 字符串，成功时约 "\"ok\""
            if (result is not null && result.Contains("ok", StringComparison.Ordinal))
            {
                SetStatusMessage(
                    LocalizationService.Format("Status.DownloadRetrying", fileName),
                    StatusLevel.Info);
                return;
            }

            // 无 DOM / 脚本失败：回退宿主级 Navigate（会离开当前页，但能绕过 CSP/无 document）
            FileLogger.LogDebug($"Retry download iframe failed (result={result}); falling back to Navigate");
            if (!IsPendingDownloadRetryActiveFor(retryUri))
            {
                return;
            }

            SetNavigating(true);
            core.Navigate(retryUri);
            SetStatusMessage(
                LocalizationService.Format("Status.DownloadRetryNavigateFallback", fileName),
                StatusLevel.Warning);
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Retry download via iframe");
            if (_isShuttingDown)
            {
                return;
            }

            // 异常路径同样尝试宿主 Navigate 回退
            try
            {
                if (!IsPendingDownloadRetryActiveFor(retryUri))
                {
                    return;
                }

                SetNavigating(true);
                core.Navigate(retryUri);
                SetStatusMessage(
                    LocalizationService.Format("Status.DownloadRetryNavigateFallback", fileName),
                    StatusLevel.Warning);
            }
            catch (Exception navEx)
            {
                ClearPendingDownloadRetry();
                FileLogger.LogException(navEx, "Retry download Navigate fallback");
                SetNavigating(false);
                SetStatusMessage(
                    LocalizationService.Format("Status.DownloadRetryFailed", navEx.Message),
                    StatusLevel.Error);
            }
        }
    }

    private bool IsPendingDownloadRetryActiveFor(string retryUri)
    {
        var pending = _pendingDownloadRetry;
        return pending is not null &&
               pending.ExpiresAtUtc >= DateTime.UtcNow &&
               string.Equals(pending.SourceUri, retryUri, StringComparison.Ordinal);
    }

    public void OpenDownloadFile(DownloadItem item)
    {
        if (!TryPlayDownloadedVideo(item) && !_downloadsService.OpenFile(item))
        {
            SetStatusMessage(LocalizationService.Get("Status.CannotOpenFile"), StatusLevel.Warning);
        }
    }

    public void OpenDownloadFolder(DownloadItem item)
    {
        if (!_downloadsService.OpenFolder(item))
        {
            SetStatusMessage(LocalizationService.Get("Status.CannotOpenFolder"), StatusLevel.Warning);
        }
    }

    public void ClearFinishedDownloads()
    {
        _downloadsService.ClearFinished();
        DownloadsChanged?.Invoke(this, EventArgs.Empty);
    }

    private DownloadItem? TakePendingDownloadRetry(string sourceUri)
    {
        var pending = _pendingDownloadRetry;
        if (pending is null)
        {
            return null;
        }

        // 过期或条目不可用：清掉，避免悬挂
        if (pending.ExpiresAtUtc < DateTime.UtcNow ||
            !Downloads.Contains(pending.Item) ||
            !pending.Item.CanRetry)
        {
            ClearPendingDownloadRetry();
            return null;
        }

        // 不匹配则保留 pending（keep-until-match）：CDN 重定向 / 无关下载不应吃掉重试窗口
        if (!DownloadUrisMatch(pending.SourceUri, sourceUri))
        {
            return null;
        }

        ClearPendingDownloadRetry();
        return pending.Item;
    }

    /// <summary>
    /// 重试 URI 匹配：host 大小写不敏感；path 忽略默认端口与末尾斜杠；query 按键值集合比较（顺序无关）。
    /// token 大小写仍敏感，避免把不同签名当成同一下载。
    /// </summary>
    internal static bool DownloadUrisMatch(string expected, string actual)
    {
        if (!Uri.TryCreate(expected, UriKind.Absolute, out var expectedUri) ||
            !Uri.TryCreate(actual, UriKind.Absolute, out var actualUri))
        {
            return false;
        }

        if (!string.Equals(expectedUri.Scheme, actualUri.Scheme, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(expectedUri.Host, actualUri.Host, StringComparison.OrdinalIgnoreCase) ||
            expectedUri.Port != actualUri.Port)
        {
            return false;
        }

        var expectedPath = expectedUri.AbsolutePath.TrimEnd('/');
        var actualPath = actualUri.AbsolutePath.TrimEnd('/');
        if (!string.Equals(expectedPath, actualPath, StringComparison.Ordinal))
        {
            return false;
        }

        return QuerySetsEqual(expectedUri.Query, actualUri.Query);
    }

    private static bool QuerySetsEqual(string expectedQuery, string actualQuery)
    {
        static Dictionary<string, string> Parse(string query)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            if (string.IsNullOrEmpty(query))
            {
                return map;
            }

            var q = query[0] == '?' ? query[1..] : query;
            foreach (var part in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = part.IndexOf('=');
                if (eq < 0)
                {
                    map[Uri.UnescapeDataString(part)] = string.Empty;
                }
                else
                {
                    var key = Uri.UnescapeDataString(part[..eq]);
                    var value = Uri.UnescapeDataString(part[(eq + 1)..]);
                    map[key] = value;
                }
            }

            return map;
        }

        var a = Parse(expectedQuery);
        var b = Parse(actualQuery);
        if (a.Count != b.Count)
        {
            return false;
        }

        foreach (var pair in a)
        {
            if (!b.TryGetValue(pair.Key, out var other) ||
                !string.Equals(pair.Value, other, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    private void ModeToggleButton_OnClick(object sender, RoutedEventArgs e) => ToggleWindowMode();

    private void VideoFillButton_OnClick(object sender, RoutedEventArgs e) => _ = ToggleVideoFillAsync();

    private void MinButton_OnClick(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaxButton_OnClick(object sender, RoutedEventArgs e) => ToggleMaximize();

    /// <summary>
    /// 同步标题栏按钮图标与动作型 tooltip（模式、热键、语言、视频铺满状态变化时调用）：
    /// 模式按钮浮窗=锁、浏览=解锁，快捷键文案跟当前设置走，避免改键后仍显示默认 F8；
    /// 视频铺满按钮按当前是否铺满显示「铺满 / 退出」。
    /// </summary>
    private void UpdateTitleBarButtons()
    {
        if (ModeToggleIcon is not null)
        {
            // 浮窗 E785(锁)，浏览 E718(解锁) — 与 ControlWindowViewModel 一致
            ModeToggleIcon.Text = _settings.WindowMode == WindowMode.Fixed ? "" : "";
        }

        if (ModeToggleButton is not null)
        {
            var hotkey = FormatHotkey(HotkeySlot.ToggleMode);
            // 动作型 tooltip：写清点下去会进入哪一侧
            ModeToggleButton.ToolTip = _settings.WindowMode == WindowMode.Fixed
                ? LocalizationService.Format("Mode.SwitchToBrowsingTooltip", hotkey)
                : LocalizationService.Format("Mode.SwitchToFloatingTooltip", hotkey);
        }

        if (VideoFillButton is not null && VideoFillIcon is not null)
        {
            // E740 铺满 / E73F 退出（最大化按钮用标准标题栏码位 E922/E923，不与这里重复）
            VideoFillIcon.Text = _isVideoFilled ? "\uE73F" : "\uE740";
            VideoFillButton.ToolTip = LocalizationService.Get(_isVideoFilled ? "TitleBar.VideoFillExit" : "TitleBar.VideoFill");
        }
    }

    /// <summary>
    /// 主窗底部居中的短提示：模式切换、首次浮窗引导、浮窗热键反馈共用。
    /// <paramref name="glyph"/> 为图标字体码位，null 时不显示图标；警告级图标用警告色。
    /// </summary>
    private void ShowMainToast(string message, TimeSpan duration, string? glyph = null, StatusLevel level = StatusLevel.Info)
    {
        if (MainToastBorder is null || MainToastText is null || MainToastIcon is null)
        {
            return;
        }

        MainToastText.Text = message;
        if (glyph is null)
        {
            MainToastIcon.Visibility = Visibility.Collapsed;
        }
        else
        {
            MainToastIcon.Text = glyph;
            MainToastIcon.SetResourceReference(
                System.Windows.Controls.TextBlock.ForegroundProperty,
                level == StatusLevel.Warning ? "AccentWarning" : "TextPrimary");
            MainToastIcon.Visibility = Visibility.Visible;
        }

        // 已在显示（含淡出途中）时从当前值续播：浮窗里连按快进 / 快退，提示不会每次从 0 闪一下
        var wasHidden = MainToastBorder.Visibility != Visibility.Visible;
        MainToastBorder.Visibility = Visibility.Visible;

        var fadeIn = new System.Windows.Media.Animation.DoubleAnimation(1, TimeSpan.FromMilliseconds(140))
        {
            From = wasHidden ? 0 : null,
            EasingFunction = new System.Windows.Media.Animation.CubicEase
            {
                EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut
            }
        };
        var slide = new System.Windows.Media.Animation.DoubleAnimation(0, TimeSpan.FromMilliseconds(140))
        {
            From = wasHidden ? 10 : null,
            EasingFunction = new System.Windows.Media.Animation.CubicEase
            {
                EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut
            }
        };
        MainToastBorder.BeginAnimation(UIElement.OpacityProperty, fadeIn);
        if (MainToastBorder.RenderTransform is System.Windows.Media.TranslateTransform tt)
        {
            tt.BeginAnimation(System.Windows.Media.TranslateTransform.YProperty, slide);
        }

        if (_mainToastTimer is null)
        {
            _mainToastTimer = new DispatcherTimer();
            _mainToastTimer.Tick += MainToastTimer_OnTick;
        }
        _mainToastTimer.Interval = duration;
        _mainToastTimer.Stop();
        _mainToastTimer.Start();
    }

    private void MainToastTimer_OnTick(object? sender, EventArgs e)
    {
        _mainToastTimer?.Stop();
        if (MainToastBorder is null)
        {
            return;
        }

        var fadeOut = new System.Windows.Media.Animation.DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(160));
        fadeOut.Completed += (_, _) =>
        {
            if (MainToastBorder is not null)
            {
                MainToastBorder.Visibility = Visibility.Collapsed;
            }
        };
        MainToastBorder.BeginAnimation(UIElement.OpacityProperty, fadeOut);
    }

    /// <summary>
    /// 模式切换时主窗边缘短暂描边闪（浏览紫 / 浮窗琥珀，色值来自主题 token）。
    /// </summary>
    private void FlashModeBorder(bool floating)
    {
        if (ModeFlashBorder is null)
        {
            return;
        }

        var key = floating ? "ModeFloatingAccent" : "ModeBrowsingAccent";
        ModeFlashBorder.BorderBrush = TryFindResource(key) as System.Windows.Media.Brush
            ?? new System.Windows.Media.SolidColorBrush(
                floating
                    ? System.Windows.Media.Color.FromRgb(0xF0, 0xA0, 0x20)
                    : System.Windows.Media.Color.FromRgb(0x70, 0x49, 0xC4));

        var anim = new System.Windows.Media.Animation.DoubleAnimationUsingKeyFrames();
        anim.KeyFrames.Add(new System.Windows.Media.Animation.LinearDoubleKeyFrame(0, System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.Zero)));
        anim.KeyFrames.Add(new System.Windows.Media.Animation.EasingDoubleKeyFrame(0.95, System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(90)))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut }
        });
        anim.KeyFrames.Add(new System.Windows.Media.Animation.EasingDoubleKeyFrame(0, System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(720)))
        {
            EasingFunction = new System.Windows.Media.Animation.CubicEase { EasingMode = System.Windows.Media.Animation.EasingMode.EaseIn }
        });
        ModeFlashBorder.BeginAnimation(UIElement.OpacityProperty, anim);
    }

    private void ToggleMaximize()
    {
        if (!_isMaximized)
        {
            _savedBounds = new Rect(Left, Top, Width, Height);
            var work = WindowBoundsHelper.GetWorkArea(this);
            // 先置标志再赋值：Left/Top/Width/Height 赋值会同步触发 LocationChanged/SizeChanged，
            // 守卫若未生效会把最大化边界写入 settings，关闭时丢失还原前的窗口位置。
            _isMaximized = true;
            Left = work.Left;
            Top = work.Top;
            Width = work.Width;
            Height = work.Height;
            MaxIcon.Text = "\uE923";
        }
        else
        {
            // 赋值期间 _isMaximized 仍为 true：还原后的边界不落盘，等用户随后的移动/缩放再写
            Left = _savedBounds.Left;
            Top = _savedBounds.Top;
            Width = _savedBounds.Width;
            Height = _savedBounds.Height;
            _isMaximized = false;
            MaxIcon.Text = "\uE922";
        }

        // 赋值期间的位置/尺寸事件已被 _isMaximized 守卫拦截，
        // 控制窗跟随与尺寸显示在这里显式补一次（防抖）
        QueueControlWindowBoundsUiRefresh();
    }

    private void RestoreFromMaximizeOnDrag(MouseButtonEventArgs e)
    {
        // 拖动最大化窗口标题栏时还原窗口尺寸，并让窗口跟随鼠标
        var work = WindowBoundsHelper.GetWorkArea(this);
        var ratio = e.GetPosition(this).X / ActualWidth;
        ToggleMaximize();
        // GetPosition(null) 返回的是事件触发时刻鼠标相对「最大化窗口」原点的客户区坐标：
        // MouseDevice 缓存最后一次鼠标移动时的客户区坐标，窗口移动后仅按当前窗口位置
        // 做 client→screen→client 往返，返回值不随窗口移动变化。而自定义最大化的原点
        // 恰为 work.Left/work.Top（见 ToggleMaximize），故鼠标屏幕坐标 = work 原点 + pos。
        var pos = e.GetPosition(null);
        Left = work.Left + pos.X - _savedBounds.Width * ratio;
        Top = work.Top + pos.Y - SystemParameters.CaptionHeight / 2.0;
        Left = Math.Max(work.Left, Math.Min(Left, work.Right - Width));
        Top = Math.Max(work.Top, Math.Min(Top, work.Bottom - Height));
        DragMove();
    }

    private void CloseButton_OnClick(object sender, RoutedEventArgs e) => Close();

    private async void MainWindow_OnClosing(object? sender, CancelEventArgs e)
    {
        if (_isRealClose)
        {
            return;
        }

        // 拦截当前的关闭，并在后台进行清理和异步保存
        e.Cancel = true;
        if (_closeCleanupStarted)
        {
            return;
        }

        _closeCleanupStarted = true;

        try
        {
            await CleanupAndSaveAsync();
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Unhandled main window cleanup failure");
        }
        finally
        {
            // 重新调用 Close，此时 _isRealClose 为 true，将直接返回并退出
            _isRealClose = true;
            Close();
        }
    }

    private async Task CleanupAndSaveAsync()
    {
        _isShuttingDown = true;

        await StopAutoCacheCheckAsync();

        // 立即停止键盘钩子
        try
        {
            _keyboardHookService.Dispose();
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Dispose keyboard hook");
        }

        // 取消前台状态跟踪与关机保存
        StateChanged -= MainWindow_OnStateChanged;
        if (Application.Current is not null)
        {
            Application.Current.Activated -= App_OnActivated;
            Application.Current.Deactivated -= App_OnDeactivated;
            Application.Current.SessionEnding -= App_OnSessionEnding;
        }

        // 取消待处理的保存操作与历史记录延迟任务
        if (_settingsSaveTimer is not null)
        {
            _settingsSaveTimer.Stop();
            _settingsSaveTimer.Tick -= SettingsSaveTimer_OnTick;
            _settingsSaveTimer = null;
        }

        _recordHistoryCts?.Cancel();
        _recordHistoryCts?.Dispose();
        _recordHistoryCts = null;

        if (_mouseLeaveWatchTimer is not null)
        {
            _mouseLeaveWatchTimer.Stop();
            _mouseLeaveWatchTimer.Tick -= MouseLeaveWatchTimer_OnTick;
            _mouseLeaveWatchTimer = null;
        }

        if (_playbackSampleTimer is not null)
        {
            _playbackSampleTimer.Stop();
            _playbackSampleTimer.Tick -= PlaybackSampleTimer_OnTick;
            _playbackSampleTimer = null;
        }

        if (_playbackIconRefreshTimer is not null)
        {
            _playbackIconRefreshTimer.Stop();
            _playbackIconRefreshTimer.Tick -= PlaybackIconRefreshTimer_OnTick;
            _playbackIconRefreshTimer = null;
        }

        _keyboardHookService.HotkeyPressed -= KeyboardHookService_OnHotkeyPressed;
        _keyboardHookService.PhysicalKeyPressed -= KeyboardHookService_OnPhysicalKeyPressed;

        if (_windowBoundsUiDebounceTimer is not null)
        {
            _windowBoundsUiDebounceTimer.Stop();
            _windowBoundsUiDebounceTimer.Tick -= WindowBoundsUiDebounceTimer_OnTick;
            _windowBoundsUiDebounceTimer = null;
        }

        if (_titleBarHideTimer is not null)
        {
            _titleBarHideTimer.Stop();
            _titleBarHideTimer.Tick -= TitleBarHideTimer_OnTick;
            _titleBarHideTimer = null;
        }

        _modePromptTimer?.Stop();
        _keyboardHookService.WatchPhysicalKeys = false;

        if (_mainToastTimer is not null)
        {
            _mainToastTimer.Stop();
            _mainToastTimer.Tick -= MainToastTimer_OnTick;
            _mainToastTimer = null;
        }

        DetachAllDownloadOperations(markInterrupted: true);
        ClearPendingDownloadRetry();
        _videoDownloadService.Dispose();
        _videoToolService.Dispose();

        // 取消事件订阅
        LocationChanged -= MainWindow_OnLocationOrSizeChanged;
        SizeChanged -= MainWindow_OnLocationOrSizeChanged;

        // 立即关闭控制窗口（不等待保存）
        if (_controlWindow is not null)
        {
            _controlWindow.SaveWindowBounds();
            _controlWindow.AllowClose = true;
            _controlWindow.Close();
            _controlWindow = null;
        }

        // 保存窗口位置到内存（最大化时保留还原前的边界）
        SaveWindowBounds();

        // 退出前再读一次视频进度（最多等 0.8 秒，读不到就用最近一次取样），下次启动接着放
        await Task.WhenAny(SamplePlaybackPositionAsync(), Task.Delay(PlaybackFinalSampleTimeout));

        // 退出前强制用当前页面 URL 刷新 LastUrl，避免 SPA 导航 / 防抖取消导致恢复到旧地址
        CaptureCurrentUrlToSettings();
        CaptureCurrentZoomToSettings();

        try
        {
            DetachBrowserEvents(BrowserView);
            DetachCursorGuard(BrowserView);
            BrowserHost.Children.Remove(BrowserView);
            BrowserView.Dispose();
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Dispose WebView2");
        }

        try
        {
            await _settingsService.SaveAsync(_settings);
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Save settings before close");
        }

        try
        {
            await _historyService.FlushAsync();
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Flush history before close");
        }

        try
        {
            await _favoritesService.FlushAsync();
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Flush favorites before close");
        }

        try
        {
            await _downloadsService.FlushAsync();
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Flush downloads before close");
        }

        try
        {
            await _groupsService.FlushAsync();
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Flush groups before close");
        }

        try { _settingsService.Dispose(); }
        catch (Exception ex) { FileLogger.LogException(ex, "Dispose settings service"); }

        try { _historyService.Dispose(); }
        catch (Exception ex) { FileLogger.LogException(ex, "Dispose history service"); }

        try { _favoritesService.Dispose(); }
        catch (Exception ex) { FileLogger.LogException(ex, "Dispose favorites service"); }

        try { _downloadsService.Dispose(); }
        catch (Exception ex) { FileLogger.LogException(ex, "Dispose downloads service"); }

        try { _groupsService.Dispose(); }
        catch (Exception ex) { FileLogger.LogException(ex, "Dispose groups service"); }

        // 最后等待后台日志队列排空，避免进程退出丢日志。
        await FileLogger.FlushAsync();
    }

    private void MainWindow_OnLocationOrSizeChanged(object? sender, EventArgs e)
    {
        // 点击层跟着标题栏走：最大化、标题栏扩展窗口时也要对齐，放在下面的守卫之前
        _titleBarClickLayer?.AlignToTitleBar();

        // 启动恢复 / 最大化 / 标题栏扩展窗口期间不写回边界
        if (!_persistWindowBounds || _isMaximized || _isShuttingDown || _adjustingTitleBarBounds)
        {
            return;
        }

        // 用户拖拽/系统改尺寸：刷新内容区真源，再持久化
        CaptureContentAreaHeightFromWindow();

        // 浏览 / 浮窗模式都记住主窗位置与尺寸（落盘已有 QueueSettingsSave 防抖）
        SaveWindowBounds();
        QueueSettingsSave();

        // 控制窗宽高显示 / 跟随位置：防抖，避免拖动时每帧全量刷新列表
        QueueControlWindowBoundsUiRefresh();
    }

    private void QueueControlWindowBoundsUiRefresh()
    {
        if (_controlWindow is null || _isShuttingDown)
        {
            return;
        }

        if (_windowBoundsUiDebounceTimer is null)
        {
            _windowBoundsUiDebounceTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(AppConfig.Ui.WindowBoundsUiDebounceMs),
            };
            _windowBoundsUiDebounceTimer.Tick += WindowBoundsUiDebounceTimer_OnTick;
        }
        _windowBoundsUiDebounceTimer.Stop();
        _windowBoundsUiDebounceTimer.Start();
    }

    private void WindowBoundsUiDebounceTimer_OnTick(object? sender, EventArgs e)
    {
        _windowBoundsUiDebounceTimer?.Stop();
        if (_isShuttingDown || _controlWindow is null)
        {
            return;
        }

        _controlWindow.RefreshWindowSizeDisplay();

        if (_settings.WindowMode == WindowMode.Free)
        {
            _controlWindow.ShowNearBrowserWindow();
        }
    }

    private void RestoreWindowBounds()
    {
        var width = _settings.WindowWidth > 0 ? _settings.WindowWidth : Width;
        // settings 存的是内容区高度；标题栏常驻时窗口额外 +30（浮窗自动隐藏时启动先收起）
        var contentHeight = _settings.WindowHeight > 0 ? _settings.WindowHeight : GetContentAreaHeight();
        contentHeight = Math.Max(MinHeight, contentHeight);
        _contentAreaHeight = contentHeight;
        var titleBarLayout = CurrentTitleBarLayout;
        var showTitleBar = titleBarLayout.Pinned;
        var height = contentHeight + (showTitleBar ? TitleBarExpandedHeight : 0);
        var left = _settings.WindowLeft;
        var top = _settings.WindowTop;

        if (double.IsNaN(left) || double.IsInfinity(left))
        {
            left = 100;
        }

        if (double.IsNaN(top) || double.IsInfinity(top))
        {
            top = 100;
        }

        // 与将要应用的标题栏状态对齐，避免先用错高度再闪一下
        _isTitleBarVisible = showTitleBar;
        if (TitleBarRow is not null)
        {
            TitleBarRow.Height = new GridLength(showTitleBar ? TitleBarExpandedHeight : 0);
        }

        if (TitleBarHitZone is not null)
        {
            TitleBarHitZone.IsHitTestVisible = !showTitleBar;
        }

        ShowTitleBarControls(titleBarLayout.ShowControls);

        Width = width;
        Height = height;
        Left = left;
        Top = top;
        if (WindowBoundsHelper.HasHandle(this))
        {
            WindowBoundsHelper.ClampToWorkArea(this);
        }
    }

    private void SaveWindowBounds()
    {
        if (WindowState != WindowState.Normal || _isMaximized || _adjustingTitleBarBounds)
        {
            return;
        }

        // 优先用 Actual*（布局完成后更准）；未完成布局时回退到 Width/Height
        var width = ActualWidth > 0 ? ActualWidth : Width;
        if (width <= 0 || double.IsNaN(Left) || double.IsNaN(Top))
        {
            return;
        }

        // 持久化内容区高度真源，不用 ActualHeight 反推（会引入 DPI 取整漂移）
        var height = GetContentAreaHeight();
        if (height <= 0)
        {
            return;
        }

        _settings.WindowLeft = Left;
        _settings.WindowTop = Top;
        _settings.WindowWidth = width;
        _settings.WindowHeight = height;
    }

    private void StartKeyboardHook()
    {
        if (_isShuttingDown)
        {
            return;
        }

        if (!_keyboardHookService.Start(out var errorCode))
        {
            // Dispose 后 Start 失败是关闭竞态的预期结果，不弹错误
            if (errorCode == KeyboardHookService.ObjectDisposedErrorCode)
            {
                return;
            }

            SetStatusMessage(LocalizationService.Format("Status.HotkeyInstallFailed", errorCode), StatusLevel.Error);
        }
    }

    /// <summary>
    /// 录制全局快捷键期间暂停内置热键，避免 PreviewKeyDown 挡不住 WH_KEYBOARD_LL。
    /// </summary>
    public void SetHotkeyRecordingActive(bool active)
    {
        _keyboardHookService.SuspendBuiltInHotkeys = active;
    }

    private async Task SaveSettingsAsync()
    {
        try
        {
            await _settingsService.SaveAsync(_settings);
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Save settings");
            if (!_isShuttingDown)
            {
                SetStatusMessage(LocalizationService.Format("Status.SaveSettingsFailed", ex.Message), StatusLevel.Error);
            }
        }
    }

    private void QueueSettingsSave()
    {
        // 用 DispatcherTimer 防抖，避免每次 UI 事件 new CTS + Cancel + Dispose 的分配开销。
        // 拖拽/缩放/透明度/导航等 16+ 处调用，拖拽时 30-60 次/秒。
        _settingsSaveTimer ??= new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(AppConfig.Ui.SettingsSaveDebounceMs),
        };
        _settingsSaveTimer.Stop();
        _settingsSaveTimer.Tick -= SettingsSaveTimer_OnTick;
        _settingsSaveTimer.Tick += SettingsSaveTimer_OnTick;
        _settingsSaveTimer.Start();
    }

    private async void SettingsSaveTimer_OnTick(object? sender, EventArgs e)
    {
        _settingsSaveTimer?.Stop();
        await SaveSettingsAsync().ConfigureAwait(true);
    }

    /// <param name="withoutControlWindowActivation">
    /// 为 true 时控制窗用 ShowActivated=false 显示（热键恢复路径：主窗已用 SW_SHOWNOACTIVATE
    /// 不抢前台焦点，控制窗 Show() 若激活会抵消该语义）；任务栏点击恢复等用户主动路径用默认 false。
    /// </param>
    private void UpdateControlWindowVisibility(bool withoutControlWindowActivation = false)
    {
        if (_controlWindow is null || _isShuttingDown)
        {
            return;
        }

        if (_settings.WindowMode == WindowMode.Free)
        {
            _controlWindow.ShowNearBrowserWindow();
            if (withoutControlWindowActivation)
            {
                _controlWindow.ShowActivated = false;
                try
                {
                    _controlWindow.Show();
                }
                finally
                {
                    _controlWindow.ShowActivated = true;
                }
            }
            else
            {
                _controlWindow.Show();
            }

            UpdateWindowTitle();
            return;
        }

        // Hide() 不经过 OnClosing 的取消录制逻辑：录制中切到浮窗模式会把
        // SuspendBuiltInHotkeys=true 永久残留（F8 恰是被挂起的键），先显式取消
        _controlWindow.CancelHotkeyRecordingIfActive();
        _controlWindow.Hide();
        UpdateWindowTitle();
    }

    /// <summary>
    /// 按切片通知控制窗刷新。浮窗模式下控制窗已 Hide 时仍推送，便于再次显示时数据一致；
    /// ViewModel 侧按 Kind 跳过列表同步。
    /// </summary>
    private void NotifyBrowserState(BrowserStateChangeKind kind)
    {
        if (kind == BrowserStateChangeKind.None || _isShuttingDown)
        {
            return;
        }

        if (!Dispatcher.CheckAccess())
        {
            // 非 UI 线程：异步投递，避免阻塞 WebView2 / 钩子回调
            _ = Dispatcher.InvokeAsync(() => NotifyBrowserState(kind));
            return;
        }

        BrowserStateChanged?.Invoke(this, new BrowserStateChangedEventArgs(kind));
    }

    private void SetStatusMessage(string message, StatusLevel level = StatusLevel.Info, BrowserStateChangeKind extra = BrowserStateChangeKind.None)
    {
        _statusMessage = message;
        _lastStatusLevel = level;
        // 默认仅刷状态/Toast；调用方可合并 Navigation/History 等切片，避免连续两次刷新
        NotifyBrowserState(BrowserStateChangeKind.Status | extra);
    }

    /// <summary>
    /// 导航结束统一收口：清加载态 + 状态文案 + Navigation（及可选 History 等）一次合并通知。
    /// 禁止在成功路径裸写 <c>_isNavigating</c>，避免日后漏带 Navigation 切片导致加载条卡住。
    /// </summary>
    private void CompleteNavigation(string message, StatusLevel level, BrowserStateChangeKind extra = BrowserStateChangeKind.None)
    {
        _isNavigating = false;
        SetStatusMessage(message, level, BrowserStateChangeKind.Navigation | extra);
    }

    private void SetNavigating(bool isNavigating)
    {
        if (_isNavigating == isNavigating)
        {
            return;
        }

        _isNavigating = isNavigating;
        NotifyBrowserState(BrowserStateChangeKind.Navigation);
    }

    private void UpdateWindowTitle()
    {
        var documentTitle = BrowserView.CoreWebView2 is null || string.IsNullOrWhiteSpace(BrowserView.CoreWebView2.DocumentTitle)
            ? null
            : BrowserView.CoreWebView2.DocumentTitle;

        var pageTitle = documentTitle is null
            ? "Genshin Browser"
            : $"{documentTitle} - Genshin Browser";

        Title = pageTitle;

        // 标题栏内显示短标题，避免被右侧按钮挤掉
        if (TitleBarTitleText is not null)
        {
            TitleBarTitleText.Text = documentTitle ?? LocalizationService.Get("App.Title", "Genshin Browser");
        }
    }

    private const double TitleBarExpandedHeight = 30;

    /// <summary>
    /// 注入到每个页面：透明背景 + 取消播放器 cursor:none +
    /// 预置「鼠标在外」强制隐藏控制栏的样式（标记本身由鼠标离开检测动态打/移除）。
    /// </summary>
    private const string PageBootstrapScript = """
(() => {
  try {
    if (!document.getElementById('gb-page-bootstrap-style')) {
      const s = document.createElement('style');
      s.id = 'gb-page-bootstrap-style';
      s.textContent = [
        'html,body{background:transparent !important;}',
        'video,video *{cursor:default !important;}',
        '.bpx-player-container,.bpx-player-video-wrap,.bpx-player-video-area,',
        '.bpx-player-video-perch,.bilibili-player,.bilibili-player-area,',
        '.bilibili-player-video-wrap,.bilibili-player-video-perch{cursor:default !important;}',
        'html[data-gb-mouse-out] .bpx-player-control-wrap,',
        'html[data-gb-mouse-out] .bilibili-player-video-control,',
        'html[data-gb-mouse-out] .bpx-player-top-wrap,',
        'html[data-gb-mouse-out] .bilibili-player-video-top',
        '{opacity:0 !important;visibility:hidden !important;pointer-events:none !important;}'
      ].join('');
      (document.documentElement || document.head || document.body).appendChild(s);
    }
  } catch (_) {}

  // 标题栏播放键的图标跟着视频走：只在顶层页面，视频开始 / 暂停 / 播完 / 换片时按热键脚本同一规则取目标视频
  //（第一个有尺寸的，没有就第一个），状态变了才告诉主窗（见 BrowserView_OnWebMessageReceived）；文档一创建先报一次（没视频算暂停）
  try {
    if (window.top === window && window.chrome && window.chrome.webview && !window.__gbPlaybackWatch) {
      window.__gbPlaybackWatch = true;
      let last = '';
      const report = () => {
        const videos = Array.from(document.querySelectorAll('video'));
        const video = videos.find(v => {
          const rect = v.getBoundingClientRect();
          return rect.width > 0 && rect.height > 0;
        }) || videos[0];
        const state = video && !video.paused ? 'playing' : 'paused';
        if (state !== last) {
          last = state;
          window.chrome.webview.postMessage('gb-playback:' + state);
        }
      };
      for (const type of ['play', 'playing', 'pause', 'ended', 'emptied', 'loadstart']) {
        document.addEventListener(type, report, true);
      }
      report();
    }
  } catch (_) {}
})();
""";

    // 页面报给主窗的播放状态（见 PageBootstrapScript）；网页都能发消息，只认这两个，其它一律不理
    private const string PlaybackStatePlayingMessage = "gb-playback:playing";
    private const string PlaybackStatePausedMessage = "gb-playback:paused";

    /// <summary>页面报来的播放状态消息：是两种之一时返回 true，<paramref name="playing"/> 为是否在播放。</summary>
    internal static bool TryParsePlaybackStateMessage(string? message, out bool playing)
    {
        playing = string.Equals(message, PlaybackStatePlayingMessage, StringComparison.Ordinal);
        return playing || string.Equals(message, PlaybackStatePausedMessage, StringComparison.Ordinal);
    }

    public bool IsVideoPlaying => _isVideoPlaying;

    /// <summary>
    /// 记下页面视频是否在播放，播放键显示点下去会做的事：播放中显示暂停，暂停 / 没有视频显示播放。
    /// 标题栏的在这里改，控制台工具栏的随 <see cref="BrowserStateChangeKind.Playback"/> 刷新。
    /// </summary>
    private void SetVideoPlaying(bool playing)
    {
        TitleBarPlaybackIcon.Text = playing ? OsdGlyphPause : OsdGlyphPlay;
        if (_isVideoPlaying != playing)
        {
            _isVideoPlaying = playing;
            NotifyBrowserState(BrowserStateChangeKind.Playback);
        }
    }

    private void BrowserView_OnWebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        if (!IsCurrentBrowserEventSender(sender))
        {
            return;
        }

        string? message;
        try
        {
            message = e.TryGetWebMessageAsString();
        }
        catch (ArgumentException)
        {
            // 网页发的不是字符串（postMessage 对象等）：不是我们的消息
            return;
        }

        if (TryParsePlaybackStateMessage(message, out var playing))
        {
            SetVideoPlaying(playing);
        }
        else if (message == LocalVideoEndedMessage && LocalVideo.IsPlayerPage(e.Source))
        {
            PlayNextInGroup(e.Source);
        }
    }

    /// <summary>
    /// 同一文档里换地址（B 站点相关推荐等）时补读一次播放状态：视频元素可能被直接移除、不发任何事件，图标会停在「暂停」。
    /// 页面换片要一会儿，停手 <see cref="PlaybackIconRefreshDelay"/> 后再读；不带用户手势（后台行为）。
    /// </summary>
    private void SchedulePlaybackIconRefresh()
    {
        if (_playbackIconRefreshTimer is null)
        {
            _playbackIconRefreshTimer = new DispatcherTimer { Interval = PlaybackIconRefreshDelay };
            _playbackIconRefreshTimer.Tick += PlaybackIconRefreshTimer_OnTick;
        }

        _playbackIconRefreshTimer.Stop();
        _playbackIconRefreshTimer.Start();
    }

    private async void PlaybackIconRefreshTimer_OnTick(object? sender, EventArgs e)
    {
        _playbackIconRefreshTimer?.Stop();
        CoreWebView2? core;
        try
        {
            core = BrowserView.CoreWebView2;
        }
        catch
        {
            return;
        }

        if (_isShuttingDown || !_browserReady || core is null)
        {
            return;
        }

        try
        {
            var result = await EvaluatePageScriptAsync(core, PlaybackStateScript, userGesture: false).ConfigureAwait(true);
            if (!_isShuttingDown && result is not null && ReferenceEquals(core, _browserEventCore))
            {
                SetVideoPlaying(result == "playing");
            }
        }
        catch
        {
            // 页面正在跳转、浏览器进程退出等：这次不改，之后的播放事件会再报
        }
    }

    /// <summary>读目标视频是否在播放：'playing' / 'paused'，没有视频为 'no-video'。只读不改，补读播放图标用。</summary>
    private const string PlaybackStateScript = "(() => {\n" + FindVideoScript + "\n" + """
  return video.paused ? 'paused' : 'playing';
})()
""";

    /// <summary>标题栏当前该怎么显示（常驻 / 换成控制按钮 / 要不要点击层），按模式与设置算出。</summary>
    private TitleBarLayout CurrentTitleBarLayout => TitleBarLayout.For(
        _settings.WindowMode,
        _settings.FloatingClickThrough,
        _settings.FloatingTitleBarControls,
        _settings.FloatingAutoHideTitleBar,
        _settings.TouchMode);

    /// <summary>
    /// 按模式与设置应用标题栏：常驻（浏览模式、浮窗设为常驻、触屏模式）或浮窗自动隐藏，
    /// 并同步标题 / 控制按钮的切换与点击层。
    /// </summary>
    private void ApplyTitleBarForCurrentMode(bool forceHideInFixed)
    {
        var layout = CurrentTitleBarLayout;
        ShowTitleBarControls(layout.ShowControls);

        if (layout.Pinned)
        {
            _titleBarHideTimer?.Stop();
            SetTitleBarVisible(true);
        }
        // 浮窗自动隐藏：默认收起；若鼠标已在顶部带内则保持显示
        else if (forceHideInFixed && !IsMouseOnTitleBar())
        {
            _titleBarHideTimer?.Stop();
            SetTitleBarVisible(false);
        }
        else if (!IsMouseOnTitleBar())
        {
            ScheduleTitleBarAutoHide();
        }

        UpdateTitleBarClickLayer();
    }

    /// <summary>标题文字与三个视频控制按钮二选一显示。</summary>
    private void ShowTitleBarControls(bool show)
    {
        TitleBarControls.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        TitleBarTitleText.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>
    /// 浮窗整窗穿透、标题栏常驻又换成控制按钮时（触屏模式，或键鼠开了穿透 + 控制按钮、关了隐藏标题栏）
    /// 显示盖在标题栏上的点击层（标题栏本身收不到点击）；其余情况、最小化（含 F7 隐藏）或窗口还没出现时隐藏。
    /// </summary>
    private void UpdateTitleBarClickLayer()
    {
        if (_isShuttingDown)
        {
            return;
        }

        var needed = CurrentTitleBarLayout.NeedsClickLayer && _isTitleBarVisible &&
                     IsVisible && WindowState != WindowState.Minimized;
        if (!needed)
        {
            _titleBarClickLayer?.Hide();
            return;
        }

        if (_titleBarClickLayer is null)
        {
            _titleBarClickLayer = new TitleBarClickLayer(this, DragBar, ToggleMaximize, () => !_isMaximized);
            _titleBarClickLayer.Closed += (_, _) => _titleBarClickLayer = null;
            // 穿透的浮窗只有标题栏（点击层）收得到鼠标和触摸：触屏模式下用鼠标点它算键鼠操作，键鼠模式下用手指点它算触屏操作
            _ = new PointerInputWatcher(_titleBarClickLayer, OnTouchInputDetected, OnKeyMouseInputDetected);
        }

        _titleBarClickLayer.ShowOverTitleBar();
    }

    private void TitleBarSeekBackwardButton_OnClick(object sender, RoutedEventArgs e) => _ = SeekVideoAsync(-5);

    private void TitleBarPlaybackButton_OnClick(object sender, RoutedEventArgs e) => _ = ToggleVideoPlaybackAsync();

    private void TitleBarSeekForwardButton_OnClick(object sender, RoutedEventArgs e) => _ = SeekVideoAsync(5);

    private void TitleBarArea_OnMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        // 进入感应区或标题栏：取消隐藏并显示
        _titleBarHideTimer?.Stop();
        SetTitleBarVisible(true);
    }

    private void TitleBarArea_OnMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        // 仅标题栏（DragBar）绑定 Leave。感应区不绑 Leave：
        // 显示时关掉感应区命中会伪触发 Leave，否则会立刻开隐藏计时导致抖动。
        if (DragBar.IsMouseOver)
        {
            return;
        }

        // 标题栏常驻（浏览模式、浮窗设为常驻等）：离开也不收回
        if (CurrentTitleBarLayout.Pinned)
        {
            _titleBarHideTimer?.Stop();
            return;
        }

        ScheduleTitleBarAutoHide();
    }

    private void ScheduleTitleBarAutoHide()
    {
        if (CurrentTitleBarLayout.Pinned)
        {
            return;
        }

        // 离开后 1 秒再收回：窗口高度减回，内容区尺寸不变
        if (_titleBarHideTimer is null)
        {
            _titleBarHideTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromSeconds(1),
            };
            _titleBarHideTimer.Tick += TitleBarHideTimer_OnTick;
        }
        _titleBarHideTimer.Stop();
        _titleBarHideTimer.Start();
    }

    private void TitleBarHideTimer_OnTick(object? sender, EventArgs e)
    {
        _titleBarHideTimer?.Stop();

        // 计时期间切成了常驻（如切回浏览模式）：保持显示
        if (CurrentTitleBarLayout.Pinned)
        {
            SetTitleBarVisible(true);
            return;
        }

        // 仍在标题栏，或仍停在顶部感应高度内，则保持显示
        if (IsMouseOnTitleBar())
        {
            return;
        }

        SetTitleBarVisible(false);
    }

    /// <summary>
    /// 鼠标是否停在标题栏或顶部感应带内。鼠标穿透时窗口收不到鼠标、标题栏也点不到，一律视为不在。
    /// </summary>
    private bool IsMouseOnTitleBar() =>
        !IsClickThroughActive && (DragBar.IsMouseOver || IsMouseInTitleBarBand());

    /// <summary>
    /// 鼠标是否仍在窗口顶部标题栏高度带内（与感应区同高）。
    /// </summary>
    private bool IsMouseInTitleBarBand()
    {
        try
        {
            var pos = System.Windows.Input.Mouse.GetPosition(this);
            return pos.Y >= 0 && pos.Y < TitleBarExpandedHeight
                   && pos.X >= 0 && pos.X <= ActualWidth;
        }
        catch
        {
            return false;
        }
    }

    private void SetTitleBarVisible(bool visible)
    {
        if (_isTitleBarVisible == visible)
        {
            // 常驻时感应区必须关闭；隐藏态必须打开，避免状态被外部改坏
            TitleBarHitZone.IsHitTestVisible = !visible;
            return;
        }

        var wasVisible = _isTitleBarVisible;
        _isTitleBarVisible = visible;
        // 显示时关掉感应区，避免挡住标题栏；隐藏后重新开启
        TitleBarHitZone.IsHitTestVisible = !visible;

        // 用行高占位显示标题栏；同时窗口 Height ±30，使 WebView 内容区高度不变
        TitleBarRow.Height = new GridLength(visible ? TitleBarExpandedHeight : 0);
        AdjustWindowHeightForTitleBar(visible, wasVisible);
    }

    /// <summary>
    /// 标题栏显示时窗口向下加高 30；隐藏时减回。不改 Top，因此是向下延长。
    /// 以内容区高度真源做绝对赋值：Height = content [+ 30]，禁止 ActualHeight ± 30 累加。
    /// 最大化时不改窗口外框（内容区已铺满工作区）。
    /// </summary>
    private void AdjustWindowHeightForTitleBar(bool nowVisible, bool wasVisible)
    {
        if (nowVisible == wasVisible || _isMaximized || WindowState != WindowState.Normal)
        {
            return;
        }

        if (_contentAreaHeight <= 0)
        {
            CaptureContentAreaHeightFromWindow();
        }

        var contentHeight = Math.Max(MinHeight, _contentAreaHeight);
        _contentAreaHeight = contentHeight;
        var targetHeight = contentHeight + (nowVisible ? TitleBarExpandedHeight : 0);

        // 向下延长时避免超出工作区底部：必要时略微上移，优先保证内容完整
        var workArea = WindowBoundsHelper.GetWorkArea(this);
        var maxBottom = workArea.Bottom;
        var newBottom = Top + targetHeight;
        var newTop = Top;
        if (newBottom > maxBottom)
        {
            newTop = Math.Max(workArea.Top, maxBottom - targetHeight);
            // 工作区不够高时，只压缩窗口外框，不改写内容区真源（避免来回漂移）
            targetHeight = Math.Min(targetHeight, Math.Max(MinHeight, maxBottom - newTop));
        }

        _adjustingTitleBarBounds = true;
        try
        {
            if (Math.Abs(newTop - Top) > 0.1)
            {
                Top = newTop;
            }

            // 与当前 Height 相同则跳过，减少无意义布局与 SizeChanged
            if (Math.Abs(Height - targetHeight) > 0.1)
            {
                Height = targetHeight;
            }
        }
        finally
        {
            _adjustingTitleBarBounds = false;
        }
    }

    private void ApplyWindowOpacity(double opacity)
    {
        // WebView2CompositionControl 将浏览器内容渲染进 WPF 视觉树（Image），
        // 因此直接设置其 Opacity 即可让透明度对网页内容生效，无需操作 Win32 分层窗口。
        // 该控件的 Opacity 被声明为隐藏的 get-only 属性，需转型到 FrameworkElement 设置。
        var clamped = Math.Clamp(opacity, 0.1, 1.0);
        ((FrameworkElement)BrowserView).Opacity = clamped;
        // 不再写 LogDebug：滑块拖动会高频触发，原本会让单日日志膨胀。
    }

    internal static bool ShouldEnableBrowserAcceleratorKeys(WindowMode mode) => mode == WindowMode.Free;

    private void UpdateBrowserAcceleratorKeys(CoreWebView2? core = null)
    {
        try
        {
            core ??= BrowserView.CoreWebView2;
            if (core is not null)
            {
                core.Settings.AreBrowserAcceleratorKeysEnabled = ShouldEnableBrowserAcceleratorKeys(_settings.WindowMode);
            }
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Update browser accelerator keys");
        }
    }

    private void ApplyStoredZoom(WebView2CompositionControl browser)
    {
        var zoom = Math.Clamp(_settings.ZoomFactor, 0.25, 5.0);
        _settings.ZoomFactor = zoom;
        _isApplyingZoom = true;
        try
        {
            browser.ZoomFactor = zoom;
        }
        finally
        {
            _isApplyingZoom = false;
        }
    }

    private void StoreZoomFactor(double factor)
    {
        var clamped = Math.Clamp(factor, 0.25, 5.0);
        if (Math.Abs(_settings.ZoomFactor - clamped) <= 0.0001)
        {
            return;
        }

        _settings.ZoomFactor = clamped;
        QueueSettingsSave();
    }

    private void CaptureCurrentZoomToSettings()
    {
        try
        {
            if (BrowserView.CoreWebView2 is not null)
            {
                _settings.ZoomFactor = Math.Clamp(BrowserView.ZoomFactor, 0.25, 5.0);
            }
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Capture zoom before close");
        }
    }

    private void SetZoom(double factor)
    {
        var clamped = Math.Clamp(factor, 0.25, 5.0);
        var browserChanged = false;
        try
        {
            if (BrowserView.CoreWebView2 is not null && Math.Abs(BrowserView.ZoomFactor - clamped) > 0.0001)
            {
                _isApplyingZoom = true;
                try
                {
                    BrowserView.ZoomFactor = clamped;
                    browserChanged = true;
                }
                finally
                {
                    _isApplyingZoom = false;
                }
            }
        }
        catch (Exception ex)
        {
            FileLogger.LogException(ex, "Set WebView2 zoom factor");
        }

        var storedChanged = Math.Abs(_settings.ZoomFactor - clamped) > 0.0001;
        StoreZoomFactor(clamped);
        if (browserChanged || storedChanged)
        {
            ZoomChanged?.Invoke(this, EventArgs.Empty);
        }
        // ZoomChanged 已更新百分比；状态走 Status 切片即可
        SetStatusMessage(LocalizationService.Format("Status.Zoom", Math.Round(clamped * 100)), StatusLevel.Info);
    }

    private void ZoomBy(double delta)
    {
        // 勿裸读 BrowserView.ZoomFactor：WebView 未就绪时会抛；与 ZoomFactor getter 一致回退到 settings。
        double current;
        try
        {
            current = BrowserView.CoreWebView2 is null ? _settings.ZoomFactor : BrowserView.ZoomFactor;
        }
        catch
        {
            current = _settings.ZoomFactor;
        }

        SetZoom(current + delta);
    }

    private sealed record PendingDownloadRetry(
        DownloadItem Item,
        string SourceUri,
        DateTime ExpiresAtUtc);
}
