using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Nornia.Desktop.Views;

namespace Nornia.Tests;

/// <summary>回归:标签多到横向溢出时,标签条底部不能被横向滚动条裁掉;滚轮负责横向移动标签。</summary>
[Collection("WpfStaSequential")]
public sealed class EditorTabStripLayoutTests
{
    [Fact]
    public void OverflowingTabStrip_KeepsFullTabHeight_AndWheelScrollsHorizontally()
    {
        WpfStaContext.Run(() =>
        {
            var host = new Host();
            var view = new EditorGroupsView { DataContext = host };
            var window = new Window { Content = view, Width = 520, Height = 300, ShowInTaskbar = false };
            window.Show();
            try
            {
                window.UpdateLayout();
                WpfStaContext.PumpQueue();
                window.UpdateLayout();

                var list = view.EditorTabList;
                var baseline = TallestContainer(list);
                Assert.True(baseline > 30, $"标签行未完成布局: height={baseline:F1}");

                // 溢出前 3 个标签,加入 21 个后标签条必须保持同样的可用高度:
                // 横向滚动条若占用 8px,容器会从 33 缩到 25,标签底部被裁掉。
                host.AddTabs(3, 24);
                window.UpdateLayout();
                WpfStaContext.PumpQueue();
                window.UpdateLayout();

                Assert.Equal(24, list.Items.Count);
                Assert.InRange(TallestContainer(list), baseline - 0.5, baseline + 0.5);

                var scroller = FindChild<ScrollViewer>(list)
                    ?? throw new InvalidOperationException("标签 ListBox 缺少 ScrollViewer。");
                Assert.True(scroller.ScrollableWidth > 0.5,
                    $"标签条应横向溢出: scrollable={scroller.ScrollableWidth:F1}");

                var wheel = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, -120)
                {
                    RoutedEvent = UIElement.PreviewMouseWheelEvent,
                    Source = list,
                };
                list.RaiseEvent(wheel);
                window.UpdateLayout();

                Assert.True(scroller.HorizontalOffset > 0.5,
                    $"滚轮应横向移动标签: offset={scroller.HorizontalOffset:F1}");
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void SelectingAnOffscreenTab_ScrollsItIntoView()
    {
        WpfStaContext.Run(() =>
        {
            var host = new Host();
            host.AddTabs(3, 24);
            var view = new EditorGroupsView { DataContext = host };
            var window = new Window { Content = view, Width = 520, Height = 300, ShowInTaskbar = false };
            window.Show();
            try
            {
                window.UpdateLayout();
                WpfStaContext.PumpQueue();
                window.UpdateLayout();

                var list = view.EditorTabList;
                var last = list.Items[^1];
                list.SelectedItem = last;
                window.UpdateLayout();
                WpfStaContext.PumpQueue();
                window.UpdateLayout();

                var scroller = FindChild<ScrollViewer>(list)
                    ?? throw new InvalidOperationException("标签 ListBox 缺少 ScrollViewer。");
                Assert.True(scroller.ScrollableWidth > 0.5, "标签条应横向溢出");
                Assert.True(scroller.HorizontalOffset > 0.5,
                    $"选中溢出区标签后应滚动到其位置: offset={scroller.HorizontalOffset:F1}");

                var container = (ListBoxItem)list.ItemContainerGenerator.ContainerFromItem(last);
                Assert.NotNull(container);
                var left = container.TransformToVisual(scroller).Transform(new Point(0, 0)).X;
                var right = left + container.ActualWidth;
                // CanContentScroll=True 时 ViewportWidth 以条目为单位;像素边界用控件宽度。
                Assert.InRange(left, -0.5, Math.Max(0, scroller.ActualWidth));
                Assert.InRange(right, -0.5, scroller.ActualWidth + 0.5);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static double TallestContainer(ListBox list)
    {
        var height = 0.0;
        for (var i = 0; i < list.Items.Count; i++)
        {
            if (list.ItemContainerGenerator.ContainerFromIndex(i) is ListBoxItem container)
            {
                height = Math.Max(height, container.ActualHeight);
            }
        }

        return height;
    }

    private static T? FindChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
            {
                return match;
            }

            if (FindChild<T>(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }

    private sealed class Host
    {
        public ObservableCollection<StubTab> Tabs { get; } = [];

        public object? SelectedTab { get; set; }
        public bool HasTabs => true;
        public bool IsPageTabSelected => false;
        public object? SelectedPageContent => null;

        public Host() => AddTabs(0, 3);

        public void AddTabs(int start, int end)
        {
            for (var i = start; i < end; i++)
            {
                Tabs.Add(new StubTab(i));
            }
        }
    }

    private sealed class StubTab(int index)
    {
        public string Title => $"file{index:D2}.cs";
    }
}
