using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Nornia.Desktop.ViewModels;
using Nornia.Desktop.Views;
using Nornia.Package.Services;
using Nornia.Tests.Fakes;

namespace Nornia.Tests;

/// <summary>回归:缓存管理页在最小编辑器宽度(页面内容约 488px)下,筛选条件与批量操作
/// 不能超出可视区,清理摘要不能被操作按钮挤出。</summary>
[Collection("WpfStaSequential")]
public sealed class CacheViewLayoutTests
{
    [Fact]
    public void FilterAndActionRows_StayInsideThePageAtMinimumEditorWidth()
    {
        WpfStaContext.Run(() =>
        {
            var viewModel = new CacheViewModel(
                new FakeCacheInventory([]),
                new FakeCacheCleanup(),
                new CacheClassificationService(),
                new FakeConfirmationService(),
                new FakeUiLogService(),
                new FakeUiDispatcher());
            var view = new CacheView { DataContext = viewModel };
            var window = new Window { Content = view, Width = 488, Height = 700, ShowInTaskbar = false };
            window.Show();
            try
            {
                window.UpdateLayout();
                WpfStaContext.PumpQueue();
                window.UpdateLayout();

                var combos = FindDescendants<ComboBox>(view).ToList();
                Assert.True(combos.Count >= 3);
                foreach (var combo in combos)
                {
                    var right = combo.TransformToVisual(view).Transform(new Point(combo.ActualWidth, 0)).X;
                    Assert.True(right <= view.ActualWidth + 0.5,
                        $"筛选下拉超出页面: right={right:F1}, view={view.ActualWidth:F1}");
                }

                var buttons = FindDescendants<Button>(view)
                    .Where(button => button.Content is string text && text is "清理所选" or "打开目录" or "全选" or "全不选" or "选择高置信")
                    .ToList();
                Assert.Equal(5, buttons.Count);
                foreach (var button in buttons)
                {
                    var origin = button.TransformToVisual(view).Transform(new Point(0, 0));
                    var right = origin.X + button.ActualWidth;
                    Assert.True(origin.X >= -0.5 && right <= view.ActualWidth + 0.5,
                        $"操作按钮超出页面: content={button.Content}, left={origin.X:F1}, right={right:F1}, view={view.ActualWidth:F1}");
                    Assert.True(button.ActualWidth >= 36, $"操作按钮被压缩: {button.Content} width={button.ActualWidth:F1}");
                }

                // 汇总区(总计/已选)位于同一行左侧,必须完整可见而不是被右侧按钮挤掉。
                var summary = FindDescendants<TextBlock>(view)
                    .First(text => text.Text.Contains("已选", StringComparison.Ordinal) || text.Text.Contains("总计", StringComparison.Ordinal));
                var summaryOrigin = summary.TransformToVisual(view).Transform(new Point(0, 0));
                var summaryRight = summaryOrigin.X + summary.ActualWidth;
                Assert.True(summaryOrigin.X >= -0.5 && summaryRight <= view.ActualWidth + 0.5,
                    $"清理摘要被挤出页面: left={summaryOrigin.X:F1}, right={summaryRight:F1}, view={view.ActualWidth:F1}");
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static IEnumerable<T> FindDescendants<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
            {
                yield return match;
            }

            foreach (var nested in FindDescendants<T>(child))
            {
                yield return nested;
            }
        }
    }
}
