using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Media;
using Nornia.Desktop.Views;

namespace Nornia.Tests;

/// <summary>回归:设置页工具条在窄页面(窗口最小宽度 + 展开的侧栏)下必须换行,
/// 固定列布局会把右侧的语言覆盖挤出可视区;冲突提示条的长文案必须换行而不是被裁剪。</summary>
[Collection("WpfStaSequential")]
public sealed class SettingsLayoutTests
{
    [Theory]
    [InlineData(500)]
    [InlineData(560)]
    [InlineData(660)]
    [InlineData(800)]
    public void FilterBar_WrapsInsteadOfClippingAtNarrowWidths(double width)
    {
        RunView(width, view =>
        {
            var bar = (WrapPanel)view.FindName("SettingsFilterBar");
            var language = (FrameworkElement)view.FindName("LanguageOverridePanel");

            Assert.True(bar.ActualHeight > 40, $"窄布局应换行: barHeight={bar.ActualHeight}");
            Assert.True(BoundsIn(view, language).Right <= view.ActualWidth + 0.5,
                $"语言覆盖超出页面: right={BoundsIn(view, language).Right}, page={view.ActualWidth}");
            AssertChildrenWithin(view, bar);
        });
    }

    [Fact]
    public void FilterBar_StaysSingleRowWhenWide()
    {
        RunView(1200, view =>
        {
            var bar = (WrapPanel)view.FindName("SettingsFilterBar");
            Assert.True(bar.ActualHeight <= 40, $"宽布局不应换行: barHeight={bar.ActualHeight}");
            AssertChildrenWithin(view, bar);
        });
    }

    [Fact]
    public void ConflictBanner_MessageWrapsInsteadOfBeingClipped()
    {
        RunView(560, view =>
        {
            var banner = (Border)view.FindName("ConflictBanner");
            Assert.Equal(Visibility.Visible, banner.Visibility);

            var content = Assert.IsType<Grid>(banner.Child);
            var message = Assert.IsType<TextBlock>(content.Children[0]);
            Assert.Equal(TextWrapping.Wrap, message.TextWrapping);
            Assert.True(message.ActualWidth > 0);
            Assert.True(message.ActualHeight > 24,
                $"冲突提示应折行显示: width={message.ActualWidth}, height={message.ActualHeight}");
            Assert.True(BoundsIn(view, banner).Right <= view.ActualWidth + 0.5,
                $"冲突提示条超出页面: right={BoundsIn(view, banner).Right}, page={view.ActualWidth}");

            // 提示条占据独立行,设置列表从它下方开始;覆盖在首行上会挡住该行控件与点击。
            var list = Descendants<ListBox>(view)
                .Single(item => AutomationProperties.GetName(item) == "设置结果");
            Assert.True(BoundsIn(view, list).Top >= BoundsIn(view, banner).Bottom - 0.5,
                $"设置列表与冲突提示重叠: listTop={BoundsIn(view, list).Top:F1}, bannerBottom={BoundsIn(view, banner).Bottom:F1}");
        }, new FakeSettingsPage());
    }

    private static void RunView(double width, Action<SettingsView> assert, object? dataContext = null)
    {
        WpfStaContext.Run(() =>
        {
            var view = new SettingsView { DataContext = dataContext };
            var window = new Window
            {
                Content = view,
                Width = width,
                Height = 700,
                ShowInTaskbar = false,
                ShowActivated = false,
            };
            try
            {
                window.Show();
                window.UpdateLayout();
                WpfStaContext.PumpQueue();
                assert(view);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static void AssertChildrenWithin(UIElement view, Panel panel)
    {
        foreach (var child in panel.Children.OfType<FrameworkElement>()
                     .Where(element => element.Visibility == Visibility.Visible))
        {
            var right = BoundsIn(view, child).Right;
            Assert.True(right <= view.RenderSize.Width + 0.5,
                $"{child.GetType().Name} 超出页面: right={right}, page={view.RenderSize.Width}");
        }
    }

    private static Rect BoundsIn(UIElement ancestor, FrameworkElement element)
    {
        var rect = new Rect(new Point(0, 0), element.RenderSize);
        return element.TransformToAncestor(ancestor).TransformBounds(rect);
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }

    private sealed class FakeSettingsPage
    {
        public FakeSettingsEditor Editor { get; } = new();
    }

    private sealed class FakeSettingsEditor
    {
        public bool HasConflicts => true;
        public bool ShowShortcuts => false;
        public bool ShowSettings => true;
        public bool HasWorkspace => true;
        public string SaveStatus => string.Empty;
        public string ScopeDescription => string.Empty;
        public string SearchText { get; set; } = string.Empty;
        public IReadOnlyList<string> Languages => [];
        public IReadOnlyList<object> View => [];
        public IReadOnlyList<object> ShortcutView => [];
    }
}
