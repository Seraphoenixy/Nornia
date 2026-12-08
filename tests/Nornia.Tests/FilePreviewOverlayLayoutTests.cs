using System.Windows;
using Nornia.Desktop.Code;
using Nornia.Desktop.Services;
using Nornia.Desktop.ViewModels;
using Nornia.Desktop.Views;

namespace Nornia.Tests;

/// <summary>回归:查找浮层必须留在源阅读区内(此前固定单行布局在源列约 120–240px
/// 时把输入框与按钮画到右侧大纲面板上);转到行工具条在窄编辑器下不得把“定位”按钮裁掉。</summary>
[Collection("WpfStaSequential")]
public sealed class FilePreviewOverlayLayoutTests
{
    [Theory]
    [InlineData(400)]
    [InlineData(520)]
    [InlineData(1000)]
    public async Task FindWidget_StaysInsideTheSourceColumn(double width)
    {
        await RunWithViewAsync(width, (view, tab, window) =>
        {
            tab.IsFindBarOpen = true;
            window.UpdateLayout();
            WpfStaContext.PumpQueue();

            var source = (FrameworkElement)view.FindName("SourceSurface");
            var find = (FrameworkElement)view.FindName("FindWidget");
            var box = (FrameworkElement)view.FindName("FindBox");
            var sourceRect = BoundsIn(view, source);
            var findRect = BoundsIn(view, find);
            var boxRect = BoundsIn(view, box);

            Assert.True(findRect.Left >= sourceRect.Left - 0.5
                        && findRect.Right <= sourceRect.Right + 0.5,
                $"查找浮层超出源阅读区: find={findRect}, source={sourceRect}");
            Assert.True(boxRect.Right <= findRect.Right + 0.5,
                $"查找输入框超出浮层: box={boxRect}, find={findRect}");
            Assert.True(boxRect.Width >= 60,
                $"窄列下输入框不可用: width={boxRect.Width}");

            if (width >= 1000)
            {
                Assert.Equal(360, find.ActualWidth, 0.5);
            }
        });
    }

    [Theory]
    [InlineData(400)]
    [InlineData(520)]
    [InlineData(1000)]
    public async Task GoToLineBar_StaysInsideTheEditorPane(double width)
    {
        await RunWithViewAsync(width, (view, tab, window) =>
        {
            tab.IsGoToLineBarOpen = true;
            window.UpdateLayout();
            WpfStaContext.PumpQueue();

            var bar = (FrameworkElement)view.FindName("GoToLinePanel");
            var barRect = BoundsIn(view, bar);

            Assert.True(barRect.Left >= -0.5 && barRect.Right <= view.ActualWidth + 0.5,
                $"转到行工具条超出编辑区: bar={barRect}, view={view.ActualWidth}");
            if (width >= 1000)
            {
                Assert.Equal(420, bar.ActualWidth, 0.5);
            }
        });
    }

    private static async Task RunWithViewAsync(double width, Action<FilePreviewView, FilePreviewTab, Window> assert)
    {
        var directory = Path.Combine(Path.GetTempPath(), $"nornia-overlay-layout-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "Demo.cs");
            await File.WriteAllTextAsync(path, "class Demo\n{\n}\n");
            var tab = new FilePreviewTab(path, TextDocumentDecoder.Instance, CodeFileTypeRegistry.Instance);
            await tab.LoadAsync();

            WpfStaContext.Run(() =>
            {
                var view = new FilePreviewView { DataContext = tab };
                var window = new Window
                {
                    Content = view,
                    Width = width,
                    Height = 600,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                };
                try
                {
                    window.Show();
                    window.UpdateLayout();
                    WpfStaContext.PumpQueue();
                    assert(view, tab, window);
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
