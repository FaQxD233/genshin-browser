using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using GenshinBrowser.Services;
using GenshinBrowser.ViewModels;

namespace GenshinBrowser.Windows;

/// <summary>控制台「设置」页。导入 / 导出配置、数据目录要用窗口的询问卡片和文件对话框，由 <see cref="ControlWindow"/> 处理。</summary>
public partial class SettingsPage : UserControl
{
    public SettingsPage()
    {
        InitializeComponent();
    }

    /// <summary>用户正在改窗口宽高：这时不用主窗的当前尺寸覆盖输入框。</summary>
    public bool IsEditingWindowSize => BrowserWindowWidthBox.IsKeyboardFocusWithin || BrowserWindowHeightBox.IsKeyboardFocusWithin;

    private ControlWindowViewModel ViewModel => (ControlWindowViewModel)DataContext;

    private ControlWindow Host => (ControlWindow)Window.GetWindow(this)!;

    private void WindowSizeBox_OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        // 在宽、高两个框之间切换时还没改完
        if (!ReferenceEquals(e.NewFocus, BrowserWindowWidthBox) && !ReferenceEquals(e.NewFocus, BrowserWindowHeightBox))
        {
            ViewModel.ApplyWindowSizeCommand.Execute(null);
        }
    }

    private void PercentBox_OnGotKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e) => UpdatePercentInputFocus();

    private void OpacityPercentBox_OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        UpdatePercentInputFocus();
        ViewModel.ApplyOpacityCommand.Execute(null);
    }

    private void ZoomPercentBox_OnLostKeyboardFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        UpdatePercentInputFocus();
        ViewModel.ApplyZoomCommand.Execute(null);
    }

    private void UpdatePercentInputFocus() =>
        ViewModel.UpdatePercentInputFocus(OpacityPercentBox.IsKeyboardFocusWithin, ZoomPercentBox.IsKeyboardFocusWithin);

    /// <summary>「管理配置」：在按钮下方弹出菜单（导入、导出配置、数据目录、恢复默认）；下面放不下时系统会翻到上面。</summary>
    private void ManageConfigButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (ManageConfigButton.ContextMenu is not { } menu)
        {
            return;
        }

        menu.PlacementTarget = ManageConfigButton;
        menu.Placement = PlacementMode.Bottom;
        menu.VerticalOffset = 4;
        menu.IsOpen = true;
    }

    /// <summary>「下载组件」的菜单：换用已有的文件夹、更新 ffmpeg、打开文件夹、看日志。</summary>
    private void VideoToolsButton_OnClick(object sender, RoutedEventArgs e)
    {
        var video = ViewModel.Video;
        var menu = new ContextMenu();
        void Add(string key, Action action, bool isEnabled = true)
        {
            var item = new MenuItem { Header = LocalizationService.Get(key), IsEnabled = isEnabled };
            item.Click += (_, _) => action();
            menu.Items.Add(item);
        }

        Add("VideoTools.UseFolder", Host.ChooseVideoToolsFolder);
        if (video.HasExternalFolder)
        {
            Add("VideoTools.UseOwn", () => video.UseToolsFolder(string.Empty));
        }

        Add("VideoTools.UpdateFfmpeg", () => _ = video.UpdateFfmpegAsync(), video.CanUpdateFfmpeg);
        Add(video.IsToolLogOpen ? "Downloads.HideLog" : "VideoTools.ShowLog", () => video.ToggleToolLogCommand.Execute(null));
        menu.PlacementTarget = VideoToolsButton;
        menu.Placement = PlacementMode.Bottom;
        menu.VerticalOffset = 4;
        menu.IsOpen = true;
    }

    private void ImportConfigMenuItem_OnClick(object sender, RoutedEventArgs e) => Host.ImportConfig();

    private void ExportConfigMenuItem_OnClick(object sender, RoutedEventArgs e) => Host.ExportConfig();

    private void DataDirectoryMenuItem_OnClick(object sender, RoutedEventArgs e) => Host.ChangeDataDirectory();

    private void RestoreDefaultsMenuItem_OnClick(object sender, RoutedEventArgs e) =>
        ViewModel.RestoreDefaultSettingsCommand.Execute(null);
}
