using System.Windows;
using System.Windows.Controls;

namespace GenshinBrowser.Windows;

/// <summary>控制台侧栏的一项：上图标下文字，右上角可带数字角标。样式见 Theme.xaml 的 SideNavButton。</summary>
public sealed class SideNavButton : RadioButton
{
    public static readonly DependencyProperty GlyphProperty = DependencyProperty.Register(
        nameof(Glyph), typeof(string), typeof(SideNavButton), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty BadgeProperty = DependencyProperty.Register(
        nameof(Badge), typeof(string), typeof(SideNavButton), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty IsBadgeAlertProperty = DependencyProperty.Register(
        nameof(IsBadgeAlert), typeof(bool), typeof(SideNavButton), new PropertyMetadata(false));

    /// <summary>图标字体（Segoe Fluent Icons / MDL2）里的字形。</summary>
    public string Glyph
    {
        get => (string)GetValue(GlyphProperty);
        set => SetValue(GlyphProperty, value);
    }

    /// <summary>角标文字，空则不显示。</summary>
    public string Badge
    {
        get => (string)GetValue(BadgeProperty);
        set => SetValue(BadgeProperty, value);
    }

    /// <summary>角标用危险色（有中断的下载）。</summary>
    public bool IsBadgeAlert
    {
        get => (bool)GetValue(IsBadgeAlertProperty);
        set => SetValue(IsBadgeAlertProperty, value);
    }
}
