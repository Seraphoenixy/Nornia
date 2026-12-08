using System.Text;
using System.Windows;
using System.Windows.Controls;
using Nornia.Desktop.Code;
using Nornia.Desktop.ViewModels;
using Nornia.Desktop.Views;

namespace Nornia.Tests;

/// <summary>回归:阅读视图的吸顶段头横向拉伸到最右缘,会把竖轴滚动条顶部的轨道与滑块
/// 盖住(该区间无法点击/拖动)。右缘从内到外必须是 文本区 | 概览标尺 6px | 间距 4px |
/// 滚动条,段头止于标尺左缘。</summary>
[Collection("WpfStaSequential")]
public sealed class FilePreviewScrollbarLayoutTests
{
    [Fact]
    public async Task StickyHeader_DoesNotCoverScrollBarOrOverviewRuler()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"nornia-scrollbar-layout-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "Demo.cs");
            var body = new StringBuilder();
            body.AppendLine("namespace Demo");
            body.AppendLine("{");
            body.AppendLine("    public class Widget");
            body.AppendLine("    {");
            body.AppendLine("        public void Run()");
            body.AppendLine("        {");
            for (var i = 0; i < 300; i++)
            {
                body.AppendLine($"            var value{i} = {i};");
            }

            body.AppendLine("        }");
            body.AppendLine("    }");
            body.AppendLine("}");
            await File.WriteAllTextAsync(path, body.ToString());

            var tab = new FilePreviewTab(path, TextDocumentDecoder.Instance, CodeFileTypeRegistry.Instance);
            await tab.LoadAsync();

            WpfStaContext.Run(() =>
            {
                tab.ShowStickyScroll = true;
                var view = new FilePreviewView { DataContext = tab };
                var window = new Window
                {
                    Content = view,
                    Width = 900,
                    Height = 600,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                };
                try
                {
                    window.Show();
                    window.UpdateLayout();
                    WpfStaContext.PumpQueue();

                    view.CodeViewControl.JumpToPosition(200, 1);
                    window.UpdateLayout();
                    WpfStaContext.PumpQueue();

                    var codeView = view.CodeViewControl;
                    var bar = codeView.ViewportControl.VerticalScrollBarControl;
                    var sticky = (FrameworkElement)codeView.FindName("StickyHost");
                    var overview = (FrameworkElement)codeView.FindName("CodeOverviewCanvas");
                    Assert.Equal(Visibility.Visible, bar.Visibility);
                    Assert.Equal(Visibility.Visible, sticky.Visibility);
                    Assert.Equal(Visibility.Visible, overview.Visibility);

                    var barRect = BoundsIn(codeView, bar);
                    var stickyRect = BoundsIn(codeView, sticky);
                    var overviewRect = BoundsIn(codeView, overview);

                    Assert.True(Rect.Intersect(barRect, stickyRect).IsEmpty,
                        $"吸顶段头覆盖了滚动条: sticky={stickyRect}, bar={barRect}");
                    Assert.True(Rect.Intersect(barRect, overviewRect).IsEmpty,
                        $"概览标尺覆盖了滚动条: ruler={overviewRect}, bar={barRect}");
                    Assert.True(stickyRect.Right <= overviewRect.Left + 0.5,
                        $"吸顶段头应止于概览标尺左缘: sticky={stickyRect}, ruler={overviewRect}");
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

    private static Rect BoundsIn(UIElement ancestor, FrameworkElement element)
    {
        var rect = new Rect(new Point(0, 0), element.RenderSize);
        return element.TransformToAncestor(ancestor).TransformBounds(rect);
    }
}
