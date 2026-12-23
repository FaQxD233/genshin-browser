using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using GenshinBrowser.Constants;
using GenshinBrowser.Services;
using GenshinBrowser.ViewModels;

namespace GenshinBrowser.Windows;

/// <summary>收藏 / 历史 / 打开的分组共用的列表：双击或回车打开，右键菜单，Delete 移除，Ctrl / Shift 多选后一起操作，滚轮平滑滚动。</summary>
public partial class EntryListPage : UserControl
{
    // 滚轮平滑滚动的缓动函数可复用（无状态）；DoubleAnimation 必须每次实例化：
    // WPF 动画时钟会跟随未冻结 Timeline 的属性变更，共享实例会让一个列表仍在
    // 进行的滚动动画被另一个列表的目标位置劫持。
    private static readonly System.Windows.Media.Animation.EasingFunctionBase SmoothScrollEasing =
        new System.Windows.Media.Animation.CubicEase
        {
            EasingMode = System.Windows.Media.Animation.EasingMode.EaseOut
        };

    public EntryListPage()
    {
        InitializeComponent();
        EntryList.Loaded += (_, _) => TryAttachSmoothScroll(EntryList);
        EntryList.IsVisibleChanged += (_, _) => TryAttachSmoothScroll(EntryList);
    }

    /// <summary>要不要自带的标题行；分组页有自己的标题。</summary>
    public bool ShowTitle
    {
        get => Header.Visibility == Visibility.Visible;
        set => Header.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    private ControlWindow Host => (ControlWindow)Window.GetWindow(this)!;

    /// <summary>选中的条目，按列表里的先后（SelectedItems 是按点选的先后）。</summary>
    private List<ControlItemViewModel> SelectedItems
    {
        get
        {
            var selected = EntryList.SelectedItems.Cast<ControlItemViewModel>().ToHashSet();
            return ViewModel.Items.Where(selected.Contains).ToList();
        }
    }

    private EntryListViewModel ViewModel => (EntryListViewModel)DataContext;

    private void TryAttachSmoothScroll(ListBox listBox)
    {
        if (!listBox.IsVisible || VisualTreeHelper.GetChildrenCount(listBox) == 0)
        {
            return;
        }

        if (VisualTreeHelper.GetChild(listBox, 0) is Border loadedBorder &&
            loadedBorder.Child is ScrollViewer scrollViewer)
        {
            scrollViewer.PreviewMouseWheel -= SmoothScrollViewer_PreviewMouseWheel;
            scrollViewer.PreviewMouseWheel += SmoothScrollViewer_PreviewMouseWheel;
        }
    }

    private void SmoothScrollViewer_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var scrollViewer = (ScrollViewer)sender;
        var currentOffset = scrollViewer.VerticalOffset;
        var delta = e.Delta * AppConfig.Ui.SmoothScrollFactor;
        var targetOffset = currentOffset - delta;
        var maxScroll = scrollViewer.ExtentHeight - scrollViewer.ViewportHeight;
        targetOffset = Math.Max(0, Math.Min(maxScroll, targetOffset));

        if ((currentOffset <= 0 && e.Delta > 0) ||
            (currentOffset >= maxScroll && e.Delta < 0))
        {
            e.Handled = false;
            return;
        }

        scrollViewer.BeginAnimation(ScrollViewerBehavior.VerticalOffsetProperty, null);
        var animation = new System.Windows.Media.Animation.DoubleAnimation(
            currentOffset,
            targetOffset,
            TimeSpan.FromMilliseconds(AppConfig.Ui.SmoothScrollDurationMs))
        {
            EasingFunction = SmoothScrollEasing,
        };
        scrollViewer.BeginAnimation(ScrollViewerBehavior.VerticalOffsetProperty, animation);
        e.Handled = true;
    }

    private void EntryList_OnRightClick(object sender, MouseButtonEventArgs e)
    {
        if (FindListItem(EntryList, e.OriginalSource) is not { DataContext: ControlItemViewModel item } listItem)
        {
            return;
        }

        // 右键点在多选的其中一条上：选中的不变，菜单对它们一起生效；点在别处则只选那一条（ListBox 自己处理）
        listItem.IsSelected = true;
        e.Handled = true;
        CreateMenu(item, SelectedItems).IsOpen = true;
    }

    /// <summary>右键菜单。选了好几条时每项后面标出是几条；「打开」只有选一条时有。</summary>
    internal ContextMenu CreateMenu(ControlItemViewModel item, IReadOnlyList<ControlItemViewModel> selected)
    {
        var menu = new ContextMenu();
        void Add(string text, int count, Action action)
        {
            var menuItem = new MenuItem { Header = selected.Count > 1 ? LocalizationService.Format("Context.WithCount", text, count) : text };
            menuItem.Click += (_, _) => action();
            menu.Items.Add(menuItem);
        }

        if (selected.Count == 1)
        {
            Add(LocalizationService.Get("Context.Open"), 1, () => ViewModel.OpenCommand.Execute(item));
        }

        var copyKey = selected.Count > 1 ? "Nav.CopyAddress" : item.IsLocalVideo ? "Context.CopyPath" : "Context.CopyLink";
        Add(LocalizationService.Get(copyKey), selected.Count, () => CopyText(string.Join(Environment.NewLine, selected.Select(entry => entry.Address))));
        Add(LocalizationService.Get("Context.AddToGroup"), selected.Count, () => Host.ShowAddToGroupMenu(ToEntries(selected)));

        // 本地视频不用下载
        var downloadable = selected.Where(entry => !entry.IsLocalVideo).ToList();
        if (downloadable.Count > 0)
        {
            Add(LocalizationService.Get("Nav.DownloadVideo"), downloadable.Count, () => Host.DownloadVideos(ToEntries(downloadable)));
        }

        menu.Items.Add(new Separator());
        Add(ViewModel.RemoveHeader, selected.Count, () => RemoveItems(selected));
        return menu;
    }

    private static List<(string Url, string Title)> ToEntries(IEnumerable<ControlItemViewModel> items) =>
        items.Select(item => (item.Url, item.Title)).ToList();

    /// <summary>移除条目；一次好几条时先问一下。</summary>
    private async void RemoveItems(IReadOnlyList<ControlItemViewModel> items)
    {
        if (items.Count == 1 || (items.Count > 1 && await Host.ConfirmRemoveAsync(items.Count)))
        {
            ViewModel.RemoveCommand.Execute(items);
        }
    }

    private static void CopyText(string text)
    {
        try
        {
            Clipboard.SetText(text);
        }
        catch (Exception ex)
        {
            // 剪贴板可能被其它进程短暂锁定；失败仅记日志，不让异常走到全局未处理弹框
            FileLogger.LogException(ex, "Copy link to clipboard");
        }
    }

    private void EntryList_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && SelectedItems is [var item])
        {
            ViewModel.OpenCommand.Execute(item);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete)
        {
            RemoveItems(SelectedItems);
            e.Handled = true;
        }
    }

    private void EntryList_OnMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        // 按着 Ctrl / Shift 连点是在多选
        if (Keyboard.Modifiers == ModifierKeys.None && FindListItem(EntryList, e.OriginalSource) is { DataContext: ControlItemViewModel item })
        {
            ViewModel.OpenCommand.Execute(item);
        }
    }

    /// <summary>
    /// 点中的是列表里哪一项。点在标题文字上时，事件来源是 <see cref="HighlightText"/> 拼出来的 Run，不在可视树里，
    /// 不能用 VisualTreeHelper 一层层往上找（会抛异常）。
    /// </summary>
    internal static ListBoxItem? FindListItem(ListBox listBox, object originalSource)
    {
        return originalSource is DependencyObject element ? ItemsControl.ContainerFromElement(listBox, element) as ListBoxItem : null;
    }
}
