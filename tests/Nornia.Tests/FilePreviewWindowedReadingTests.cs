using System.IO;
using System.Text;
using System.Windows;
using Nornia.Desktop.Code;
using Nornia.Desktop.ViewModels;
using Nornia.Desktop.Views;

namespace Nornia.Tests;

/// <summary>回归:窗口化大文件曾把整面空态提示盖在正文上(内容与滚动条全部不可见)。
/// 有正文时提示必须改为顶部提示条;没有正文(二进制/摘要/失败)时才允许整面提示。
/// 顶部提示条同时提供上一/下一窗口导航(此前窗口化阅读超出首个窗口后无法继续)。</summary>
[Collection("WpfStaSequential")]
public sealed class FilePreviewWindowedReadingTests
{
    [Fact]
    public async Task WindowedReading_KeepsContentVisible_AndNavigatesAdjacentWindows()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"nornia-windowed-read-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Combine(directory, "big.txt");
            var body = new StringBuilder();
            for (var i = 0; i < 8000; i++)
            {
                body.AppendLine($"line {i} payload payload payload");
            }

            await File.WriteAllTextAsync(path, body.ToString());
            var tab = new FilePreviewTab(path, TextDocumentDecoder.Instance, CodeFileTypeRegistry.Instance)
            {
                ContentLimits = new ReadOnlyContentLimits(1_000, 10_000_000, 100_000, 500_000),
            };
            await tab.LoadAsync();

            Assert.Equal(ReadOnlyContentTier.Windowed, tab.CapacityTier);
            Assert.True(tab.Content.Length > 0);
            Assert.False(tab.ShowsNoticeOverlay);
            Assert.True(tab.ShowsReadingBanner);
            Assert.False(tab.CanLoadPreviousWindow);
            Assert.True(tab.CanLoadNextWindow);
            Assert.True(tab.NextWindowCommand.CanExecute(null), "next window command should be enabled");

            WpfStaContext.Run(() =>
            {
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

                    Assert.Equal(Visibility.Collapsed, view.NoticeOverlay.Visibility);
                    Assert.Equal(Visibility.Visible, view.ReadingBanner.Visibility);
                    Assert.True(view.CodeViewControl.LineCount > 1);

                    tab.NextWindowCommand.Execute(null);
                    var deadline = Environment.TickCount64 + 15_000;
                    while (tab.WindowStartLine <= 1)
                    {
                        Assert.True(Environment.TickCount64 < deadline, "下一窗口未装载");
                        WpfStaContext.PumpQueue();
                        Thread.Sleep(10);
                    }

                    Assert.Contains("窗口分析", tab.Notice);
                    Assert.True(tab.CanLoadPreviousWindow);
                    Assert.Equal(Visibility.Collapsed, view.NoticeOverlay.Visibility);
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
}
