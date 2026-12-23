using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

namespace GenshinBrowser.Services;

/// <summary>
/// 给 <see cref="TextBlock"/> 设文字并把与关键词相同的部分标成强调色（忽略大小写）。关键词为空时就是普通文字。
/// 用它代替 TextBlock.Text：两者都写会互相覆盖。
/// </summary>
public static class HighlightText
{
    public static readonly DependencyProperty TextProperty = DependencyProperty.RegisterAttached(
        "Text", typeof(string), typeof(HighlightText), new PropertyMetadata(string.Empty, OnChanged));

    public static readonly DependencyProperty QueryProperty = DependencyProperty.RegisterAttached(
        "Query", typeof(string), typeof(HighlightText), new PropertyMetadata(string.Empty, OnChanged));

    public static string GetText(DependencyObject d) => (string)d.GetValue(TextProperty);

    public static void SetText(DependencyObject d, string value) => d.SetValue(TextProperty, value);

    public static string GetQuery(DependencyObject d) => (string)d.GetValue(QueryProperty);

    public static void SetQuery(DependencyObject d, string value) => d.SetValue(QueryProperty, value);

    /// <summary>按关键词切开：依次是各段文字和它是否匹配。</summary>
    internal static IEnumerable<(string Text, bool IsMatch)> Split(string text, string query)
    {
        var start = 0;
        while (query.Length > 0 && text.IndexOf(query, start, StringComparison.OrdinalIgnoreCase) is var index and >= 0)
        {
            if (index > start)
            {
                yield return (text[start..index], false);
            }

            yield return (text.Substring(index, query.Length), true);
            start = index + query.Length;
        }

        if (start < text.Length)
        {
            yield return (text[start..], false);
        }
    }

    private static void OnChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock block)
        {
            return;
        }

        block.Inlines.Clear();
        foreach (var (text, isMatch) in Split(GetText(d) ?? string.Empty, GetQuery(d) ?? string.Empty))
        {
            var run = new Run(text);
            if (isMatch)
            {
                run.FontWeight = FontWeights.SemiBold;
                run.SetResourceReference(TextElement.ForegroundProperty, "AccentPrimary");
            }

            block.Inlines.Add(run);
        }
    }
}
