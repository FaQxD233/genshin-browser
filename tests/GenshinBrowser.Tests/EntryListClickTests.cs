using System.Runtime.ExceptionServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using GenshinBrowser.Services;
using GenshinBrowser.Windows;

namespace GenshinBrowser.Tests;

/// <summary>在列表里点右键时找到点中的那一项。</summary>
public sealed class EntryListClickTests
{
    /// <summary>标题是一段段 Run 拼的（好把搜索词标出来），点在字上时事件来源就是 Run，曾经直接抛异常。</summary>
    [Fact]
    public void FindListItem_WorksWhenTitleTextIsClicked() => RunOnSta(() =>
    {
        var title = new TextBlock();
        HighlightText.SetText(title, "枫丹全宝箱收集路线");
        HighlightText.SetQuery(title, "宝箱");
        var item = new ListBoxItem { Content = new StackPanel { Children = { title } } };
        var listBox = new ListBox { Items = { new ListBoxItem { Content = "别的" }, item } };
        listBox.Measure(new Size(300, 300));
        listBox.Arrange(new Rect(0, 0, 300, 300));

        var runs = title.Inlines.OfType<Run>().ToList();
        Assert.Equal(["枫丹全", "宝箱", "收集路线"], runs.Select(run => run.Text));
        Assert.All(runs, run => Assert.Same(item, EntryListPage.FindListItem(listBox, run)));
        Assert.Same(item, EntryListPage.FindListItem(listBox, title));
        // 点在列表空白处：没有点中任何一项
        Assert.Null(EntryListPage.FindListItem(listBox, VisualTreeHelper.GetChild(listBox, 0)));
    });

    private static void RunOnSta(Action action)
    {
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            {
                action();
            }
            catch (Exception ex)
            {
                failure = ExceptionDispatchInfo.Capture(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
        failure?.Throw();
    }
}
