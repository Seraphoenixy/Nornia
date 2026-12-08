using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Nornia.Core.Models;
using Nornia.Desktop.ViewModels;
using Nornia.Desktop.Views;
using Nornia.Tests.Fakes;

namespace Nornia.Tests;

/// <summary>Diff 顶栏与代码阅读面包屑同类:窄编辑区下深路径必须保留文件名。</summary>
[Collection("WpfStaSequential")]
public sealed class DiffHeaderLayoutTests
{
    [Fact]
    public void DeepPathDiffHeader_KeepsFileNameVisibleAtNarrowWidth()
    {
        WpfStaContext.Run(() =>
        {
            var tab = new DiffTab(
                new FakeGitService(),
                new GitDiffRequest(
                    @"C:\repo",
                    "src/VeryLongDirectoryName/AnotherLongNestedDirectory/ThirdLevelDirectory/file.cs",
                    IsStaged: false,
                    IsUntracked: false),
                new FakeUiLogService(),
                new FakeClipboardService());
            var view = new DiffDocumentView { DataContext = tab };
            var window = new Window { Content = view, Width = 488, Height = 500, ShowInTaskbar = false };
            window.Show();
            try
            {
                window.UpdateLayout();
                WpfStaContext.PumpQueue();
                window.UpdateLayout();

                var segments = FindDescendants<Button>(view)
                    .Where(button => button.DataContext is BreadcrumbSegment)
                    .ToList();
                Assert.True(segments.Count >= 4, $"diff 路径段未渲染: count={segments.Count}");
                var narrowHeight = view.DiffHeaderScroller.ActualHeight;

                var fileSegment = segments
                    .OrderBy(button => button.TransformToVisual(view).Transform(new Point(0, 0)).X)
                    .Last();
                var left = fileSegment.TransformToVisual(view).Transform(new Point(0, 0)).X;
                var right = left + fileSegment.ActualWidth;
                Assert.True(right <= view.ActualWidth + 0.5,
                    $"文件名路径段超出编辑区: right={right:F1}, view={view.ActualWidth:F1}");
                Assert.True(left >= -0.5 && right > 0,
                    $"文件名路径段不可见: left={left:F1}, right={right:F1}");

                // 视图变宽、内容重新放得下时回到左端。
                window.Width = 1200;
                window.UpdateLayout();
                WpfStaContext.PumpQueue();
                window.UpdateLayout();
                var scroller = view.DiffHeaderScroller;
                Assert.InRange(scroller.HorizontalOffset, -0.5, 0.5);
                Assert.InRange(scroller.ActualHeight, narrowHeight - 0.5, narrowHeight + 0.5);
                var firstLeft = segments
                    .Select(button => button.TransformToVisual(view).Transform(new Point(0, 0)).X)
                    .Min();
                Assert.True(firstLeft >= -0.5, $"内容放得下时顶栏应回到左端: firstLeft={firstLeft:F1}");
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
