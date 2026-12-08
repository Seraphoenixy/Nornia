using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Nornia.Desktop.Code;
using Nornia.Desktop.Services;
using Nornia.Desktop.ViewModels;
using Nornia.Desktop.Views;

namespace Nornia.Tests;

/// <summary>回归:大纲面板不得横向滚动。长符号名与深层缩进曾把树内容撑得比面板宽,
/// 点击/聚焦节点时 ScrollViewer 横向对齐,表现为大纲页左右跳动;文本应改为省略号截断。</summary>
[Collection("WpfStaSequential")]
public sealed class OutlinePanelLayoutTests
{
    [Fact]
    public async Task LongSymbolNames_DoNotMakeTheOutlinePanelScrollHorizontally()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"nornia-outline-layout-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "Outline.cs");
            await File.WriteAllTextAsync(path, """
                namespace Demo;

                public class ThisIsAnExtremelyLongTypeNameThatWouldNormallyExceedTheOutlinePanelWidth
                {
                    public void AMethodWithAnEvenLongerNameThatKeepsGoingAndGoingAndGoing()
                    {
                    }
                }
                """);

            var tab = new FilePreviewTab(path, TextDocumentDecoder.Instance, CodeFileTypeRegistry.Instance);
            await tab.LoadAsync();

            WpfStaContext.Run(() =>
            {
                var view = new FilePreviewView { DataContext = tab };
                var window = new Window
                {
                    Content = view,
                    Width = 1000,
                    Height = 600,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                };
                try
                {
                    window.Show();
                    window.UpdateLayout();
                    WpfStaContext.PumpQueue();

                    var tree = (TreeView?)view.FindName("OutlineTree");
                    Assert.Equal(ScrollBarVisibility.Disabled, ScrollViewer.GetHorizontalScrollBarVisibility(tree));
                    Assert.NotNull(tree);

                    var scroller = FindVisualChild<ScrollViewer>(tree);
                    Assert.NotNull(scroller);
                    Assert.True(scroller.ScrollableWidth <= 0.5,
                        $"大纲内容宽度超过面板: extent={scroller.ExtentWidth}, viewport={scroller.ViewportWidth}");

                    // Activating a deep symbol also reveals it in the tree; that reveal must stay vertical.
                    var node = tab.SymbolDocument.All.Last(candidate => candidate.ShowInOutline);
                    tab.JumpToSymbolCommand.Execute(node);
                    window.UpdateLayout();
                    WpfStaContext.PumpQueue();

                    Assert.InRange(scroller.HorizontalOffset, 0, 0.5);
                    Assert.True(scroller.ScrollableWidth <= 0.5,
                        $"点击后大纲出现横向滚动: extent={scroller.ExtentWidth}, viewport={scroller.ViewportWidth}");
                }
                finally
                {
                    window.Close();
                }
            });
        }
        finally
        {
            try { Directory.Delete(directory, recursive: true); } catch (IOException) { }
        }
    }

    private static T? FindVisualChild<T>(DependencyObject parent) where T : DependencyObject
    {
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(parent); index++)
        {
            var child = VisualTreeHelper.GetChild(parent, index);
            if (child is T match)
            {
                return match;
            }

            if (FindVisualChild<T>(child) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }
}
