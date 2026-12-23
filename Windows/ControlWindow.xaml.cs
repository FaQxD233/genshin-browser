using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using GenshinBrowser.Constants;
using GenshinBrowser.Models;
using GenshinBrowser.Services;
using GenshinBrowser.Utils;
using GenshinBrowser.ViewModels;

namespace GenshinBrowser.Windows;

public partial class ControlWindow : Window
{
    private readonly IControlBrowser _browser;
    private readonly Window _browserOwner;
    private readonly ControlWindowViewModel _viewModel;
    private bool _hasUserMovedWindow;
    private bool _isRestoringBounds;
    // 最近一次正常状态下的位置：从最小化还原回到这里时不算用户拖动
    private Point _lastNormalPosition = new(double.NaN, double.NaN);
    private System.Windows.Threading.DispatcherTimer? _boundsDebounceTimer;
    public ControlWindow(IControlBrowser browser)
    {
        InitializeComponent();
        _browser = browser;
        _browserOwner = browser as Window ?? throw new ArgumentException("Control browser must also be a WPF window.", nameof(browser));
        _viewModel = new ControlWindowViewModel(browser);
        DataContext = _viewModel;
        Owner = _browserOwner;

        // 地址栏不走双向绑定（避免与用户输入打架），跟随 ViewModel.CurrentAddress 推送；
        // 用户正在编辑时跳过，行为与常见浏览器一致。
        _viewModel.PropertyChanged += ViewModel_OnPropertyChanged;
        SyncAddressBarFromViewModel(force: true);

        Loaded += ControlWindow_OnLoaded;
        SourceInitialized += ControlWindow_OnSourceInitialized;
        LocationChanged += ControlWindow_OnLocationOrSizeChanged;
        SizeChanged += ControlWindow_OnLocationOrSizeChanged;
        StateChanged += ControlWindow_OnStateChanged;
        // 点击空白区域时让输入框失焦（WPF 默认点到 Panel/Border 不会挪走键盘焦点）
        PreviewMouseDown += ControlWindow_OnPreviewMouseDown;
        ThemeService.ThemeChanged += ThemeService_OnThemeChanged;
    }

    public bool AllowClose { get; set; }

    /// <summary>在控制台弹一条提示（主窗用：浏览模式收到触摸时提示可以切触屏模式、任务栏菜单切触屏模式）；不给时长时用默认时长。</summary>
    public void ShowNotice(string message, StatusLevel level, TimeSpan? duration = null) => _viewModel.ShowNotice(message, level, duration);

    /// <summary>
    /// 取消进行中的热键录制并恢复钩子。程序化隐藏控制窗前调用——
    /// Hide() 不经过 OnClosing 的取消逻辑，否则 SuspendBuiltInHotkeys 会残留。
    /// </summary>
    public void CancelHotkeyRecordingIfActive()
    {
        _viewModel.CancelActiveRecording();
    }

    private void ControlWindow_OnSourceInitialized(object? sender, EventArgs e)
    {
        ApplyNativeTitleBarTheme();
    }

    private void ThemeService_OnThemeChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess())
        {
            _ = Dispatcher.InvokeAsync(ApplyNativeTitleBarTheme);
            return;
        }

        ApplyNativeTitleBarTheme();
    }

    private void ApplyNativeTitleBarTheme()
    {
        NativeTitleBarService.Apply(
            this,
            string.Equals(ThemeService.Current, ThemeService.Dark, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 用主窗当前尺寸更新设置页的宽高显示；用户正在编辑输入框时跳过。
    /// </summary>
    public void RefreshWindowSizeDisplay()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.Invoke(RefreshWindowSizeDisplay);
            return;
        }

        if (SettingsPage.IsEditingWindowSize)
        {
            return;
        }

        _viewModel.SyncWindowSizeTexts();
    }

    /// <summary>「管理配置 → 导出配置」。</summary>
    internal async void ExportConfig()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = LocalizationService.Get("Config.ExportDialogTitle"),
            Filter = LocalizationService.Get("Config.FileFilter"),
            FileName = ConfigBackupService.SuggestFileName(DateTime.Now),
            DefaultExt = ".json",
            AddExtension = true,
        };
        if (dialog.ShowDialog(this) == true)
        {
            await _viewModel.ExportConfigAsync(dialog.FileName);
        }
    }

    /// <summary>
    /// 导入配置：选文件 → 校验 → 有冲突时依次在窗内询问（任一步取消则什么都不改）：
    /// 现有收藏 / 浏览记录里有文件里没有的网址时问合并还是替换；窗口大小 / 位置与现在不同时问是否恢复 → 导入。
    /// </summary>
    internal async void ImportConfig()
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = LocalizationService.Get("Config.ImportDialogTitle"),
            Filter = LocalizationService.Get("Config.FileFilter"),
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var bundle = await _viewModel.ReadConfigAsync(dialog.FileName);
        if (bundle is null)
        {
            return;
        }

        var mergeLists = true;
        if (_viewModel.ConfigWouldReplaceEntries(bundle))
        {
            var choice = await AskAsync(
                LocalizationService.Get("ImportLists.Title"),
                LocalizationService.Get("ImportLists.Body"),
                [LocalizationService.Get("ImportLists.Merge"), LocalizationService.Get("ImportLists.Replace")]);
            if (choice is null)
            {
                return;
            }

            mergeLists = choice == 0;
        }

        var applyWindowBounds = true;
        if (_viewModel.CompareImportedWindowBounds(bundle) is { HasDifference: true } windows)
        {
            var offScreen = windows.Main.ImportedPositionOffScreen || windows.Control.ImportedPositionOffScreen;
            var choice = await AskAsync(
                LocalizationService.Get("ImportWindows.Title"),
                LocalizationService.Get(offScreen ? "ImportWindows.BodyOffScreen" : "ImportWindows.Body"),
                [LocalizationService.Get("ImportWindows.Restore"), LocalizationService.Get("ImportWindows.KeepCurrent")]);
            if (choice is null)
            {
                return;
            }

            applyWindowBounds = choice == 0;
        }

        await _viewModel.ImportConfigAsync(bundle, mergeLists, applyWindowBounds);
    }

    /// <summary>
    /// 「管理配置 → 数据目录」：卡片显示当前位置，可打开文件夹或更改位置。新位置已有本程序数据则切换过去，没有则可选搬过去
    /// 或从空白开始；确认后记下设置（下次启动生效），再问是否立即重启——浏览器数据目录在运行中被占用，只能重启后切换。
    /// </summary>
    internal async void ChangeDataDirectory()
    {
        var current = AppPaths.DataRoot;
        var action = await AskAsync(
            LocalizationService.Get("DataDir.Title"),
            AppPaths.IsDefault(current) ? LocalizationService.Format("DataDir.BodyDefault", current) : current,
            [LocalizationService.Get("DataDir.Change"), LocalizationService.Get("DataDir.Open")],
            LocalizationService.Get("DataDir.Close"));
        if (action == 1)
        {
            OpenFolder(current);
            return;
        }

        if (action != 0)
        {
            return;
        }

        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = LocalizationService.Get("DataDir.PickTitle"),
            InitialDirectory = System.IO.Path.GetDirectoryName(current) ?? current,
        };
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        var target = dialog.FolderName;
        var problem = AppPaths.SamePath(target, current) ? "Status.DataDirSame"
            : AppPaths.AreNested(target, current) ? "Status.DataDirNested"
            : !AppPaths.IsUsable(target) ? "Status.DataDirNotWritable"
            : null;
        if (problem is not null)
        {
            _viewModel.ShowNotice(LocalizationService.Get(problem), StatusLevel.Warning);
            return;
        }

        string? moveFrom = null;
        if (AppPaths.HasAppData(target))
        {
            var confirmed = await AskAsync(
                LocalizationService.Get("DataDir.SwitchTitle"),
                LocalizationService.Get("DataDir.SwitchBody"),
                [LocalizationService.Get("DataDir.Switch")]);
            if (confirmed is null)
            {
                return;
            }
        }
        else
        {
            var move = await AskAsync(
                LocalizationService.Get("DataDir.MoveTitle"),
                LocalizationService.Get("DataDir.MoveBody"),
                [LocalizationService.Get("DataDir.Move"), LocalizationService.Get("DataDir.StartFresh")]);
            if (move is null)
            {
                return;
            }

            moveFrom = move == 0 ? current : null;
        }

        try
        {
            AppPaths.SaveDataDirectory(target, moveFrom);
        }
        catch (Exception ex) when (ex is System.IO.IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            FileLogger.LogException(ex, "Save data directory");
            _viewModel.ShowNotice(LocalizationService.Format("Status.DataDirSaveFailed", ex.Message), StatusLevel.Error);
            return;
        }

        var restart = await AskAsync(
            LocalizationService.Get("DataDir.RestartTitle"),
            LocalizationService.Format("DataDir.RestartBody", target),
            [LocalizationService.Get("DataDir.RestartNow")],
            LocalizationService.Get("DataDir.Later"));
        if (restart == 0)
        {
            _browser.RestartApplication();
        }
    }

    /// <summary>在资源管理器里打开文件夹。</summary>
    internal static void OpenFolder(string path)
    {
        try
        {
            using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = path,
                UseShellExecute = true,
            });
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            FileLogger.LogException(ex, "Open folder");
        }
    }

    private TaskCompletionSource<int?>? _modalChoice;

    /// <summary>
    /// 窗内模态询问：标题 + 一句说明 + 底栏等宽按钮。<paramref name="choices"/> 第一项为主按钮并获得焦点（回车即选），
    /// 末尾自动加取消按钮（文字默认「取消」，可用 <paramref name="cancelLabel"/> 换成「关闭」「稍后」等）；
    /// 选它或按 Esc 返回 null，否则返回所选项的序号。
    /// </summary>
    private Task<int?> AskAsync(string title, string body, IReadOnlyList<string> choices, string? cancelLabel = null)
    {
        CloseModal(null);
        _modalChoice = new TaskCompletionSource<int?>();
        ModalTitle.Text = title;
        ModalBody.Text = body;
        ModalBody.Visibility = body.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        ModalInput.Visibility = Visibility.Collapsed;
        for (var i = 0; i <= choices.Count; i++)
        {
            var index = i;
            var isCancel = i == choices.Count;
            var button = new Button
            {
                Content = isCancel ? cancelLabel ?? LocalizationService.Get("Dialog.Cancel") : choices[i],
                Style = (Style)FindResource(i == 0 ? "PrimaryButton" : "ModernButton"),
                Height = 30,
                FontSize = 12,
                Padding = new Thickness(10, 0, 10, 0),
                Margin = new Thickness(4, 0, 4, 0),
            };
            button.Click += (_, _) => CloseModal(isCancel ? null : index);
            ModalButtons.Children.Add(button);
        }

        ModalLayer.Visibility = Visibility.Visible;
        // 布局完成后再给主按钮焦点：回车直接选它，Tab 只在卡片的按钮间循环
        _ = Dispatcher.InvokeAsync(() => ModalButtons.Children[0].Focus(), System.Windows.Threading.DispatcherPriority.Input);
        return _modalChoice.Task;
    }

    /// <summary>窗内询问一行文字；取消返回 null。</summary>
    private async Task<string?> AskTextAsync(string title, string text, string acceptLabel)
    {
        var choice = AskAsync(title, string.Empty, [acceptLabel]);
        ModalInput.Text = text;
        ModalInput.Visibility = Visibility.Visible;
        // 排在 AskAsync 给主按钮焦点之后：直接打字就行
        _ = Dispatcher.InvokeAsync(
            () =>
            {
                ModalInput.Focus();
                ModalInput.SelectAll();
            },
            System.Windows.Threading.DispatcherPriority.Input);
        return await choice.ConfigureAwait(true) is null ? null : ModalInput.Text.Trim();
    }

    private void CloseModal(int? choice)
    {
        ModalLayer.Visibility = Visibility.Collapsed;
        ModalButtons.Children.Clear();
        var pending = _modalChoice;
        _modalChoice = null;
        pending?.TrySetResult(choice);
    }

    private void ModalLayer_OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseModal(null);
        }
        else if (e.Key == Key.Enter && ModalInput.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            CloseModal(0);
        }
    }

    /// <summary>新建分组：起名字 → 建好返回；取消、重名、满了返回 null（原因已提示）。</summary>
    internal async Task<VideoGroup?> CreateGroupAsync()
    {
        var name = await AskTextAsync(
            LocalizationService.Get("Groups.New"), string.Empty, LocalizationService.Get("Groups.Create"));
        return name is not null && _viewModel.Groups.CheckName(name, renaming: null) ? _viewModel.Groups.Create(name) : null;
    }

    internal async void RenameGroup(VideoGroup group)
    {
        var name = await AskTextAsync(
            LocalizationService.Get("Groups.Rename"), group.Name, LocalizationService.Get("Groups.RenameConfirm"));
        if (name is not null && _viewModel.Groups.CheckName(name, group))
        {
            _viewModel.Groups.Rename(group, name);
        }
    }

    internal async void DeleteGroup(VideoGroup group)
    {
        var choice = await AskAsync(
            LocalizationService.Format("Groups.DeleteTitle", group.Name),
            LocalizationService.Get("Groups.DeleteBody"),
            [LocalizationService.Get("Groups.DeleteConfirm")]);
        if (choice == 0)
        {
            _viewModel.Groups.Delete(group);
        }
    }

    /// <summary>从列表里移除好几条之前问一下。</summary>
    internal async Task<bool> ConfirmRemoveAsync(int count) => await AskAsync(
        LocalizationService.Format("Remove.ManyTitle", count),
        LocalizationService.Get("Remove.ManyBody"),
        [LocalizationService.Get("Remove.Confirm")]) == 0;

    internal async void CancelAllDownloads()
    {
        var choice = await AskAsync(
            LocalizationService.Format("Downloads.CancelAllTitle", _viewModel.Downloads.Count(item => item.CanCancel)),
            LocalizationService.Get("Downloads.CancelAllBody"),
            [LocalizationService.Get("Downloads.CancelAll")],
            LocalizationService.Get("Downloads.KeepDownloading"));
        if (choice == 0)
        {
            _viewModel.CancelAllDownloads();
        }
    }

    internal void DownloadVideos(IReadOnlyList<(string Url, string Title)> videos) => _viewModel.DownloadVideos(videos);

    /// <summary>选一个文件夹和分组关联。</summary>
    internal void LinkGroupFolder(VideoGroup group)
    {
        if (PickFolder(LocalizationService.Get("Groups.PickFolderTitle"), group.Folder) is { } folder)
        {
            _ = _viewModel.Groups.SetFolderAsync(group, folder);
        }
    }

    /// <summary>「加入分组」的菜单：列出各分组（都已经在里面的打勾），最后一项新建。<paramref name="target"/> 为 null 时在鼠标位置弹出。</summary>
    internal void ShowAddToGroupMenu(IReadOnlyList<(string Url, string Title)> entries, UIElement? target = null)
    {
        var urls = entries.Select(entry => EntryText.TryNormalizeEntryUrl(entry.Url, out var url) ? url : string.Empty).ToList();
        var menu = new ContextMenu();
        foreach (var group in _browser.Groups.Groups)
        {
            var isIn = urls.TrueForAll(url => GroupsService.Contains(group, url));
            menu.Items.Add(CreateMenuItem(group.Name, isIn, () => _viewModel.Groups.Add(group, entries)));
        }

        if (menu.Items.Count > 0)
        {
            menu.Items.Add(new Separator());
        }

        menu.Items.Add(CreateMenuItem(LocalizationService.Get("Groups.NewMenu"), isChecked: false, AddToNewGroup));
        if (target is not null)
        {
            menu.PlacementTarget = target;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.VerticalOffset = 4;
        }

        menu.IsOpen = true;

        async void AddToNewGroup()
        {
            if (await CreateGroupAsync() is { } group)
            {
                _viewModel.Groups.Add(group, entries);
            }
        }
    }

    internal IReadOnlyList<VideoGroup> Groups => _browser.Groups.Groups;

    /// <summary>菜单里的一项；同一个菜单里有打勾的项时，没勾的也留出勾的位置。</summary>
    internal static MenuItem CreateMenuItem(string text, bool isChecked, Action action)
    {
        var item = new MenuItem
        {
            Header = new TextBlock { Text = text, MaxWidth = 240, TextTrimming = TextTrimming.CharacterEllipsis },
            Icon = new TextBlock
            {
                Style = (Style)Application.Current.FindResource("Mdl2IconText"),
                Text = isChecked ? "\uE73E" : string.Empty,
                FontSize = 12,
            },
        };
        item.Click += (_, _) => action();
        return item;
    }

    /// <summary>选一个已有 yt-dlp 和 ffmpeg 的文件夹（比如 ytdlp-interface 的）。</summary>
    internal void ChooseVideoToolsFolder()
    {
        if (PickFolder(LocalizationService.Get("VideoTools.PickFolderTitle"), _browser.VideoDownloadSettings.ToolsFolder) is { } folder)
        {
            _viewModel.Video.UseToolsFolder(folder);
        }
    }

    internal string? PickFolder(string title, string initialFolder)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = title };
        if (System.IO.Directory.Exists(initialFolder))
        {
            dialog.InitialDirectory = initialFolder;
        }

        return dialog.ShowDialog(this) == true ? dialog.FolderName : null;
    }

    public void ShowNearBrowserWindow()
    {
        // 最小化时不挪：此时宽高是最小化标题条的尺寸，给最小化的窗口设位置还可能把标题条挪到屏幕上；还原后再跟随（见 ControlWindow_OnStateChanged）
        if (_hasUserMovedWindow || WindowState == WindowState.Minimized)
        {
            return;
        }

        var workArea = WindowBoundsHelper.GetWorkArea(_browserOwner);
        var preferredLeft = _browserOwner.Left + _browserOwner.Width + 12;
        var preferredTop = _browserOwner.Top;

        if (preferredLeft + Width > workArea.Right - 8)
        {
            preferredLeft = _browserOwner.Left - Width - 12;
        }

        if (preferredLeft < workArea.Left + 8)
        {
            preferredLeft = workArea.Left + 8;
        }

        var maxTop = Math.Max(workArea.Top + 8, workArea.Bottom - Height - 8);
        if (preferredTop > maxTop)
        {
            preferredTop = maxTop;
        }

        if (preferredTop < workArea.Top + 8)
        {
            preferredTop = workArea.Top + 8;
        }

        _isRestoringBounds = true;
        try
        {
            Left = preferredLeft;
            Top = preferredTop;
            WindowBoundsHelper.ClampToWorkArea(this, workArea);
        }
        finally
        {
            _isRestoringBounds = false;
        }
    }

    /// <summary>切回浏览模式时调用：控制台被关成最小化了就还原（切回浏览就是要用控制台）。</summary>
    public void RestoreIfMinimized()
    {
        if (IsVisible && WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
    }

    /// <summary>
    /// 从最小化还原（任务栏、切回浏览模式）后按主窗位置跟随一次：最小化期间主窗挪过的话，<see cref="ShowNearBrowserWindow"/> 那时跳过了。
    /// </summary>
    private void ControlWindow_OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Normal)
        {
            ShowNearBrowserWindow();
        }
    }

    public void SaveWindowBounds()
    {
        if (WindowState != WindowState.Normal)
        {
            return;
        }

        _browser.SaveControlWindowBounds(Left, Top, Width, Height);
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!AllowClose)
        {
            // 关掉控制台 = 最小化到任务栏：它有自己的任务栏按钮（ShowInTaskbar 默认开，WPF 给有 Owner 的窗口也加 WS_EX_APPWINDOW），
            // 点任务栏就能找回；原来 Hide() 后只能切两次模式才显示。切回浏览模式时自动还原（见 RestoreIfMinimized）。
            // 若正在录制热键，先取消录制并恢复全局钩子，避免一直 Suspend。
            if (_viewModel.IsRecordingAnyKey)
            {
                _viewModel.FinishRecordingKey(Key.Escape, ModifierKeys.None);
            }

            SaveWindowBounds();
            e.Cancel = true;
            WindowState = WindowState.Minimized;
            return;
        }

        LocationChanged -= ControlWindow_OnLocationOrSizeChanged;
        SizeChanged -= ControlWindow_OnLocationOrSizeChanged;
        StateChanged -= ControlWindow_OnStateChanged;
        SourceInitialized -= ControlWindow_OnSourceInitialized;
        ThemeService.ThemeChanged -= ThemeService_OnThemeChanged;
        _boundsDebounceTimer?.Stop();
        if (_boundsDebounceTimer is not null)
        {
            _boundsDebounceTimer.Tick -= BoundsDebounceTimer_OnTick;
        }
        PreviewMouseDown -= ControlWindow_OnPreviewMouseDown;
        _viewModel.PropertyChanged -= ViewModel_OnPropertyChanged;
        _viewModel.Dispose();

        base.OnClosing(e);
    }

    private void ControlWindow_OnLoaded(object sender, RoutedEventArgs e)
    {
        // try/finally：恢复边界抛异常（持久化数据损坏等）时标志不能卡在 true，
        // 否则 OnLocationOrSizeChanged 从此直接 return，窗口边界防抖保存永久失效。
        _isRestoringBounds = true;
        try
        {
            var restoredPosition = _browser.RestoreControlWindowBounds(this);
            _hasUserMovedWindow = restoredPosition;

            if (!restoredPosition)
            {
                ShowNearBrowserWindow();
            }
        }
        finally
        {
            _isRestoringBounds = false;
        }
    }

    private void ControlWindow_OnLocationOrSizeChanged(object? sender, EventArgs e)
    {
        // Popup 不跟随窗口移动
        AddressActionsPopup.IsOpen = false;

        if (!IsLoaded || WindowState != WindowState.Normal)
        {
            return;
        }

        var position = new Point(Left, Top);
        if (_isRestoringBounds)
        {
            _lastNormalPosition = position;
            return;
        }

        // 只有位置变了才算用户拖动。从最小化还原（关控制台即最小化）时会在原位置报一次移动，此时宽高还是最小化标题条的尺寸，
        // 不能算拖动，否则之后控制台不再跟随主窗；只改大小照常记下（下面的防抖保存）
        if (!IsSamePosition(position, _lastNormalPosition))
        {
            _lastNormalPosition = position;
            _hasUserMovedWindow = true;
        }

        _boundsDebounceTimer ??= CreateBoundsDebounceTimer();
        _boundsDebounceTimer.Stop();
        _boundsDebounceTimer.Start();
    }

    // DPI 换算会有零点几的出入；还没记过位置（NaN）时一律算不同
    private static bool IsSamePosition(Point a, Point b) =>
        Math.Abs(a.X - b.X) < 0.5 && Math.Abs(a.Y - b.Y) < 0.5;

    private System.Windows.Threading.DispatcherTimer CreateBoundsDebounceTimer()
    {
        var timer = new System.Windows.Threading.DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        timer.Tick += BoundsDebounceTimer_OnTick;
        return timer;
    }

    private void BoundsDebounceTimer_OnTick(object? sender, EventArgs e)
    {
        _boundsDebounceTimer?.Stop();
        SaveWindowBounds();
    }

    private void ControlWindow_OnPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // 仅当键盘焦点在可编辑输入上时才处理
        if (Keyboard.FocusedElement is not DependencyObject focused || !IsEditableInput(focused))
        {
            return;
        }

        if (e.OriginalSource is not DependencyObject clicked)
        {
            return;
        }

        // 点在当前输入控件内部：保持焦点
        if (IsDescendantOf(clicked, focused))
        {
            return;
        }

        // 点在地址栏下面那排按钮上：Popup 内容的路由事件也会经过窗口，这里清焦点会先收起它、吞掉这次点击
        if (AddressActionsPopup.IsOpen && IsDescendantOf(clicked, AddressActionsPopup.Child))
        {
            return;
        }

        // 点在另一个可编辑输入上：交给系统自然切换
        if (FindEditableInputAncestor(clicked) is not null)
        {
            return;
        }

        // 点空白 / 标签 / 面板等非编辑区域：清除键盘焦点。
        // 在 Preview 阶段先失焦，便于设置框 LostKeyboardFocus 提交数值后再响应按钮 Click。
        ClearInputFocus();
    }

    /// <summary>
    /// 将键盘焦点从输入框移到窗口本身，触发 LostKeyboardFocus（提交设置数值、恢复地址栏同步等）。
    /// </summary>
    private void ClearInputFocus()
    {
        try
        {
            FocusManager.SetFocusedElement(this, this);
            Keyboard.Focus(this);
        }
        catch
        {
            // 焦点操作失败时仍尝试清空，避免输入框“粘住”
            Keyboard.ClearFocus();
        }
    }

    private static bool IsEditableInput(DependencyObject element)
    {
        return element is System.Windows.Controls.Primitives.TextBoxBase
            or System.Windows.Controls.PasswordBox
            or System.Windows.Controls.ComboBox;
    }

    private static DependencyObject? FindEditableInputAncestor(DependencyObject? node)
    {
        while (node is not null)
        {
            if (IsEditableInput(node))
            {
                return node;
            }

            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }

        return null;
    }

    private static bool IsDescendantOf(DependencyObject? node, DependencyObject ancestor)
    {
        while (node is not null)
        {
            if (ReferenceEquals(node, ancestor))
            {
                return true;
            }

            node = node is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(node)
                : LogicalTreeHelper.GetParent(node);
        }

        return false;
    }

    private void ViewModel_OnPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(ControlWindowViewModel.CurrentAddress))
        {
            SyncAddressBarFromViewModel();
        }
    }

    /// <summary>
    /// 将 ViewModel 中的当前页 URL 推到地址栏，模拟普通浏览器地址栏随导航更新；地址栏里的关键词没了，列表也恢复完整。
    /// 用户正在地址栏输入时不覆盖（除非 <paramref name="force"/>）。
    /// </summary>
    private void SyncAddressBarFromViewModel(bool force = false)
    {
        if (!force && AddressBarTextBox.IsKeyboardFocusWithin)
        {
            return;
        }

        SetAddressText(_viewModel.CurrentAddress);
        _viewModel.ClearSearch();
    }

    /// <summary>
    /// 仅设置地址栏文本，占位符由 <see cref="Services.Placeholder"/> 附加属性通过 Adorner 渲染。
    /// 当地址为空时，文本被清空，Adorner 会自动显示提示文字。
    /// </summary>
    private void SetAddressText(string address)
    {
        var text = string.IsNullOrWhiteSpace(address) ? string.Empty : address;
        if (string.Equals(AddressBarTextBox.Text, text, StringComparison.Ordinal))
        {
            return;
        }

        AddressBarTextBox.Text = text;
    }

    private void AddressBarTextBox_OnTextChanged(object sender, TextChangedEventArgs e)
    {
        // 只响应用户输入，导航时的程序回填不筛选
        if (AddressBarTextBox.IsKeyboardFocusWithin)
        {
            AddressActionsPopup.IsOpen = false;
            _viewModel.SearchFromAddressBar(AddressBarTextBox.Text);
        }
    }

    /// <summary>点地址栏时在下面显示一排按钮；正在用它筛选列表时不显示，免得挡住结果。</summary>
    private void AddressBarTextBox_OnClick(object sender, MouseButtonEventArgs e) => ShowAddressActions();

    private void ShowAddressActions()
    {
        if (_viewModel.SearchText.Length == 0)
        {
            AddressActionsPopup.IsOpen = true;
        }
    }

    private void AddressBarTextBox_OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) =>
        AddressActionsPopup.IsOpen = false;

    private void OpenVideoButton_OnClick(object sender, RoutedEventArgs e)
    {
        ClearInputFocus();
        var patterns = string.Join(";", LocalVideo.Extensions.Select(extension => "*" + extension));
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = LocalizationService.Get("LocalVideo.OpenDialogTitle"),
            Filter = $"{LocalizationService.Get("LocalVideo.FileFilter")} ({patterns})|{patterns}",
            CheckFileExists = true,
        };

        // 正开着一个分组：选中的（可多选）加进分组，不打开
        var group = _viewModel.IsGroupsPage ? _viewModel.Groups.Current : null;
        dialog.Multiselect = group is not null;
        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        if (group is not null)
        {
            _viewModel.Groups.Add(group, dialog.FileNames.Select(path => (path, string.Empty)));
        }
        else
        {
            _viewModel.NavigateCommand.Execute(dialog.FileName);
        }
    }

    private void OpenFolderButton_OnClick(object sender, RoutedEventArgs e)
    {
        ClearInputFocus();
        if (PickFolder(LocalizationService.Get("Groups.OpenFolderTitle"), string.Empty) is { } folder)
        {
            _ = _viewModel.OpenFolderAsync(folder);
        }
    }

    private void AddToGroupButton_OnClick(object sender, RoutedEventArgs e)
    {
        ClearInputFocus();
        if (_viewModel.CurrentAddress.Length > 0)
        {
            ShowAddToGroupMenu([(_viewModel.CurrentAddress, _browser.CurrentTitle)], AddressBarTextBox);
        }
    }

    private void DownloadVideoButton_OnClick(object sender, RoutedEventArgs e)
    {
        ClearInputFocus();
        _viewModel.DownloadCurrentVideo();
    }

    private void CopyAddressButton_OnClick(object sender, RoutedEventArgs e)
    {
        ClearInputFocus();
        if (_viewModel.CurrentAddress.Length == 0)
        {
            return;
        }

        try
        {
            Clipboard.SetText(_viewModel.CurrentAddress);
            _viewModel.ShowNotice(LocalizationService.Get("Toast.AddressCopied"), StatusLevel.Success);
        }
        catch (Exception ex)
        {
            // 剪贴板可能被其它进程短暂锁定
            FileLogger.LogException(ex, "Copy address to clipboard");
        }
    }

    protected override void OnPreviewKeyDown(System.Windows.Input.KeyEventArgs e)
    {
        if (_viewModel.IsRecordingAnyKey)
        {
            e.Handled = true;
            var key = ControlWindowViewModel.ResolveRecordedKey(e.Key, e.SystemKey, e.ImeProcessedKey, e.DeadCharProcessedKey);

            if (key == Key.LeftCtrl || key == Key.RightCtrl ||
                key == Key.LeftAlt || key == Key.RightAlt ||
                key == Key.LeftShift || key == Key.RightShift ||
                key == Key.LWin || key == Key.RWin)
            {
                var modifiers = Keyboard.Modifiers;
                _viewModel.UpdateRecordingModifiers(modifiers);
                return;
            }

            var finalModifiers = Keyboard.Modifiers;
            _viewModel.FinishRecordingKey(key, finalModifiers);
            return;
        }

        // Ctrl+L 聚焦地址栏并全选
        if (e.Key == Key.L && Keyboard.Modifiers == ModifierKeys.Control)
        {
            e.Handled = true;
            AddressBarTextBox.Focus();
            AddressBarTextBox.SelectAll();
            ShowAddressActions();
            return;
        }

        // 地址栏回车：打开网址或去 B 站搜索；先离开输入框，地址才会随导航更新（输入法组字时的回车是 ImeProcessed，不会走到这里）
        if (e.Key == Key.Enter && AddressBarTextBox.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            var input = AddressBarTextBox.Text;
            ClearInputFocus();
            _viewModel.ClearSearch();
            _viewModel.NavigateFromAddressBarCommand.Execute(input);
            return;
        }

        // 地址栏按 Esc：放弃编辑，恢复当前页网址和完整列表（浏览器惯例）
        if (e.Key == Key.Escape && AddressBarTextBox.IsKeyboardFocusWithin)
        {
            e.Handled = true;
            AddressActionsPopup.IsOpen = false;
            SyncAddressBarFromViewModel(force: true);
            AddressBarTextBox.SelectAll();
            return;
        }

        base.OnPreviewKeyDown(e);
    }

    protected override void OnPreviewKeyUp(System.Windows.Input.KeyEventArgs e)
    {
        if (_viewModel.IsRecordingAnyKey)
        {
            e.Handled = true;
            var key = ControlWindowViewModel.ResolveRecordedKey(e.Key, e.SystemKey, e.ImeProcessedKey, e.DeadCharProcessedKey);
            if (key == Key.LeftCtrl || key == Key.RightCtrl ||
                key == Key.LeftAlt || key == Key.RightAlt ||
                key == Key.LeftShift || key == Key.RightShift ||
                key == Key.LWin || key == Key.RWin)
            {
                var modifiers = Keyboard.Modifiers;
                _viewModel.UpdateRecordingModifiers(modifiers);
            }
        }
        else
        {
            base.OnPreviewKeyUp(e);
        }
    }
}
