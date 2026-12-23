using System.Windows;
using System.Windows.Controls;
using GenshinBrowser.Services;

namespace GenshinBrowser.Windows;

/// <summary>日志框（下载任务、解析、组件升级共用）。</summary>
public partial class LogView : UserControl
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.Register(
        nameof(Text), typeof(string), typeof(LogView), new PropertyMetadata(string.Empty, OnTextChanged));

    public LogView()
    {
        InitializeComponent();
    }

    public string Text
    {
        get => (string)GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    private static void OnTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var box = ((LogView)d).LogTextBox;
        var text = (string?)e.NewValue ?? string.Empty;
        var isAtEnd = box.VerticalOffset + box.ViewportHeight >= box.ExtentHeight - 4;
        // 只把多出来的接上去：整段换掉的话，正在选的字会丢
        if (box.Text.Length > 0 && text.StartsWith(box.Text, StringComparison.Ordinal))
        {
            box.AppendText(text[box.Text.Length..]);
        }
        else
        {
            box.Text = text;
        }

        if (isAtEnd)
        {
            box.ScrollToEnd();
        }
    }

    private void CopyButton_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(LogTextBox.Text);
        }
        catch (Exception ex)
        {
            // 剪贴板可能被其它进程短暂锁定
            FileLogger.LogException(ex, "Copy log to clipboard");
        }
    }
}
