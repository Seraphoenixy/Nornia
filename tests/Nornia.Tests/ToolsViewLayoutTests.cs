using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Nornia.Core.Models;
using Nornia.Desktop.ViewModels;
using Nornia.Desktop.Views;
using Nornia.Tests.Fakes;

namespace Nornia.Tests;

/// <summary>回归:扩展依赖面板的子工具条在最小编辑器宽度下,右侧批量操作不能被固定宽度
/// 的筛选/安装输入框挤出可视区或压缩到不可点击。</summary>
[Collection("WpfStaSequential")]
public sealed class ToolsViewLayoutTests
{
    [Fact]
    public void ExtensionToolbarActions_StayReachableAtNarrowEditorWidth()
    {
        WpfStaContext.Run(() =>
        {
            var provider = new FakeToolExtensionProvider(ToolExtensionEcosystem.Pip, "pip");
            var service = new FakeToolExtensionInventoryService(provider)
            {
                RefreshResult = [new ToolExtension(ToolExtensionEcosystem.Pip, "requests", "2.32.3", null)],
            };
            var viewModel = new ToolsViewModel(
                new FakeRuntimeInventory([]),
                new FakePackageProvider(),
                new FakePackageInventory([]),
                new FakePackageResolver(),
                new FakeConfirmationService(),
                new FakeUiLogService(),
                service);
            viewModel.SelectedTool = new ManagedComponentItem(FakeRuntimes.Runtime("Python", "3.13.2"), null);

            var view = new ToolsView { DataContext = viewModel };
            var window = new Window { Content = view, Width = 640, Height = 720, ShowInTaskbar = false };
            window.Show();
            try
            {
                window.UpdateLayout();
                WpfStaContext.PumpQueue();
                window.UpdateLayout();

                Assert.True(viewModel.ExtensionPanelVisible);
                foreach (var label in new[] { "卸载所选", "升级所选", "全部升级" })
                {
                    var button = FindButton(view, label);
                    Assert.True(button is not null, $"未找到扩展操作按钮：{label}");
                    var origin = button!.TransformToVisual(view).Transform(new Point(0, 0));
                    var right = origin.X + button.ActualWidth;
                    Assert.True(button.ActualWidth >= 40,
                        $"{label} 被压缩到不可点击：width={button.ActualWidth:F1}");
                    Assert.True(origin.X >= -0.5 && right <= view.ActualWidth + 0.5,
                        $"{label} 超出编辑器可视区：left={origin.X:F1}, right={right:F1}, view={view.ActualWidth:F1}");
                }
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static Button? FindButton(DependencyObject parent, string content)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is Button button && Equals(button.Content, content))
            {
                return button;
            }

            if (FindButton(child, content) is { } nested)
            {
                return nested;
            }
        }

        return null;
    }
}
