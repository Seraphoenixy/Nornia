using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Nornia.Desktop.ViewModels;
using Nornia.Desktop.Views;

namespace Nornia.Tests;

/// <summary>回归:窄阅读区中的深路径面包屑必须保留最深的路径段与文件名。
/// 横向内容超过可用宽度时,若仍左对齐,文件名会落在裁剪区外侧而不可见。</summary>
[Collection("WpfStaSequential")]
public sealed class FilePreviewBreadcrumbLayoutTests
{
    [Fact]
    public void DeepPathBreadcrumb_KeepsTheDeepestSegmentsVisibleAtNarrowWidth()
    {
        WpfStaContext.Run(() =>
        {
            var tab = new FilePreviewTab(
                @"D:\Projects\VeryLongDirectoryName\AnotherLongNestedDirectory\ThirdLevelDirectory\file.cs");
            var view = new FilePreviewView { DataContext = tab };
            var window = new Window { Content = view, Width = 520, Height = 400, ShowInTaskbar = false };
            window.Show();
            try
            {
                window.UpdateLayout();
                WpfStaContext.PumpQueue();
                window.UpdateLayout();

                var host = view.BreadcrumbHost;
                var bar = view.BreadcrumbBar;
                var narrowHeight = host.ActualHeight;
                var segments = FindDescendants<Button>(bar)
                    .Where(button => button.DataContext is BreadcrumbSegment)
                    .ToList();
                Assert.True(segments.Count >= 4, $"面包屑段未渲染: count={segments.Count}");

                var rightmost = segments
                    .OrderBy(button => button.TransformToVisual(host).Transform(new Point(0, 0)).X)
                    .Last();
                var right = rightmost.TransformToVisual(host).Transform(new Point(rightmost.ActualWidth, 0)).X;
                Assert.True(right <= host.ActualWidth + 0.5,
                    $"最深路径段被裁掉: right={right:F1}, host={host.ActualWidth:F1}");
                Assert.True(right > host.ActualWidth - 240,
                    $"最深路径段远离可视区右缘: right={right:F1}, host={host.ActualWidth:F1}");

                // 视图变宽、内容重新放得下时回到左端,第一段重新可见。
                window.Width = 1100;
                window.UpdateLayout();
                WpfStaContext.PumpQueue();
                window.UpdateLayout();
                var first = segments
                    .OrderBy(button => button.TransformToVisual(host).Transform(new Point(0, 0)).X)
                    .First();
                var firstLeft = first.TransformToVisual(host).Transform(new Point(0, 0)).X;
                Assert.True(firstLeft >= -0.5,
                    $"内容放得下时面包屑应回到左端: firstLeft={firstLeft:F1}");
                Assert.InRange(host.ActualHeight, narrowHeight - 0.5, narrowHeight + 0.5);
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
