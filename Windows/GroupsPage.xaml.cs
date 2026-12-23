using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using GenshinBrowser.Models;
using GenshinBrowser.Services;
using GenshinBrowser.ViewModels;

namespace GenshinBrowser.Windows;

/// <summary>控制台「分组」页。起名字、删除确认要用窗口的询问卡片，由 <see cref="ControlWindow"/> 处理。</summary>
public partial class GroupsPage : UserControl
{
    public GroupsPage()
    {
        InitializeComponent();
        // 窗口窄的时候「连续播放」只留图标，给分组名让位置
        SizeChanged += (_, _) => PlayLabel.Visibility = ActualWidth < NarrowWidth ? Visibility.Collapsed : Visibility.Visible;
    }

    private const double NarrowWidth = 400;

    private GroupsViewModel ViewModel => (GroupsViewModel)DataContext;

    private ControlWindow Host => (ControlWindow)Window.GetWindow(this)!;

    private async void NewGroupButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (await Host.CreateGroupAsync() is { } group)
        {
            ViewModel.Open(group);
        }
    }

    private void GroupList_OnClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(GroupList, (DependencyObject)e.OriginalSource) is ListBoxItem { DataContext: GroupRowViewModel row })
        {
            ViewModel.Open(row.Group);
        }
    }

    private void GroupList_OnRightClick(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(GroupList, (DependencyObject)e.OriginalSource) is ListBoxItem { DataContext: GroupRowViewModel row } item)
        {
            item.IsSelected = true;
            e.Handled = true;
            ShowMenu(row.Group, placementTarget: null);
        }
    }

    private void GroupList_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (GroupList.SelectedItem is not GroupRowViewModel row)
        {
            return;
        }

        if (e.Key == Key.Enter)
        {
            ViewModel.Open(row.Group);
            e.Handled = true;
        }
        else if (e.Key == Key.Delete)
        {
            Host.DeleteGroup(row.Group);
            e.Handled = true;
        }
    }

    private void MoreButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Current is { } group)
        {
            ShowMenu(group, MoreButton);
        }
    }

    private void FolderButton_OnClick(object sender, RoutedEventArgs e) => ControlWindow.OpenFolder(ViewModel.Folder);

    /// <summary>一个分组的菜单；<paramref name="placementTarget"/> 为 null 时在鼠标位置弹出。</summary>
    private void ShowMenu(VideoGroup group, UIElement? placementTarget)
    {
        var menu = new ContextMenu();
        void Add(string key, Action action)
        {
            var item = new MenuItem { Header = LocalizationService.Get(key) };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        if (placementTarget is null)
        {
            Add("Context.Open", () => ViewModel.Open(group));
        }

        Add("Groups.Rename", () => Host.RenameGroup(group));
        Add(group.Folder.Length == 0 ? "Groups.LinkFolder" : "Groups.ChangeFolder", () => Host.LinkGroupFolder(group));
        if (group.Folder.Length > 0)
        {
            Add("Groups.UnlinkFolder", () => _ = ViewModel.SetFolderAsync(group, string.Empty));
        }

        menu.Items.Add(new Separator());
        Add("Groups.Delete", () => Host.DeleteGroup(group));
        if (placementTarget is not null)
        {
            menu.PlacementTarget = placementTarget;
            menu.Placement = PlacementMode.Bottom;
            menu.VerticalOffset = 4;
        }

        menu.IsOpen = true;
    }
}
