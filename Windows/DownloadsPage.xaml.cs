using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using GenshinBrowser.Services;
using GenshinBrowser.ViewModels;

namespace GenshinBrowser.Windows;

/// <summary>控制台「下载」页：上面是「下载视频」面板，下面是所有下载任务。</summary>
public partial class DownloadsPage : UserControl
{
    public DownloadsPage()
    {
        InitializeComponent();
    }

    private ControlWindow Host => (ControlWindow)Window.GetWindow(this)!;

    private VideoDownloadViewModel Video => ((ControlWindowViewModel)DataContext).Video;

    private void UseToolsFolderButton_OnClick(object sender, RoutedEventArgs e) => Host.ChooseVideoToolsFolder();

    // 挑分 P 时上一次点的那一项，按着 Shift 再点就从它选到新点的
    private int _partAnchor = -1;

    private void PartList_OnClick(object sender, MouseButtonEventArgs e)
    {
        if (EntryListPage.FindListItem(PartList, e.OriginalSource) is not { DataContext: VideoPartViewModel part })
        {
            return;
        }

        var parts = Video.Parts;
        var index = parts.ToList().IndexOf(part);
        if (Keyboard.Modifiers.HasFlag(ModifierKeys.Shift) && _partAnchor >= 0 && _partAnchor < parts.Count)
        {
            // 这一段都变成和起点一样：起点选中就都选中，起点刚取消就都取消
            for (var i = Math.Min(_partAnchor, index); i <= Math.Max(_partAnchor, index); i++)
            {
                parts[i].IsSelected = parts[_partAnchor].IsSelected;
            }

            e.Handled = true;
        }

        _partAnchor = index;
    }

    /// <summary>列表滚到头了，滚轮接着滚整页：「开始下载」在列表下面。</summary>
    private void PartList_OnMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (VisualTreeHelper.GetChild(PartList, 0) is not Border { Child: ScrollViewer inner } ||
            (e.Delta > 0 ? inner.VerticalOffset > 0 : inner.VerticalOffset < inner.ScrollableHeight))
        {
            return;
        }

        e.Handled = true;
        PartList.RaiseEvent(new MouseWheelEventArgs(e.MouseDevice, e.Timestamp, e.Delta) { RoutedEvent = MouseWheelEvent });
    }

    private void CancelAllButton_OnClick(object sender, RoutedEventArgs e) => Host.CancelAllDownloads();

    /// <summary>「下载到」的菜单：用大标题当分组名（分 P 视频、批量时）、各分组、新建分组、只存到文件夹、换位置；现在选的打勾。</summary>
    private void TargetButton_OnClick(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu();
        var byTitle = Video.IsGroupingByTitle;
        var current = Video.TargetGroup;
        if (Video.CanGroupByTitle)
        {
            menu.Items.Add(ControlWindow.CreateMenuItem(Video.GroupByTitleText, isChecked: byTitle, Video.SelectGroupByTitle));
            menu.Items.Add(new Separator());
        }

        // 以大标题命名的分组已经列在最上面了
        foreach (var group in Host.Groups.Where(group => group != Video.SeriesGroup))
        {
            menu.Items.Add(ControlWindow.CreateMenuItem(group.Name, isChecked: !byTitle && group == current, () => Video.SelectTarget(group)));
        }

        menu.Items.Add(ControlWindow.CreateMenuItem(
            LocalizationService.Get("VideoDownload.ToFolder"), isChecked: !byTitle && current is null, () => Video.SelectTarget(null)));
        menu.Items.Add(new Separator());
        menu.Items.Add(ControlWindow.CreateMenuItem(LocalizationService.Get("Groups.NewMenu"), isChecked: false, CreateGroup));
        menu.Items.Add(ControlWindow.CreateMenuItem(LocalizationService.Get("VideoDownload.ChangeFolder"), isChecked: false, ChangeFolder));
        menu.PlacementTarget = TargetButton;
        menu.Placement = PlacementMode.Bottom;
        menu.VerticalOffset = 4;
        menu.IsOpen = true;

        async void CreateGroup()
        {
            if (await Host.CreateGroupAsync() is { } group)
            {
                Video.SelectTarget(group);
            }
        }

        void ChangeFolder()
        {
            if (Host.PickFolder(LocalizationService.Get("VideoDownload.PickFolderTitle"), Video.TargetFolder) is { } folder)
            {
                Video.ChangeTargetFolder(folder);
            }
        }
    }
}
