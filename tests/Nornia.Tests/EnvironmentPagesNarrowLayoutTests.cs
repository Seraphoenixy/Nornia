using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Nornia.Desktop.ViewModels;
using Nornia.Desktop.Views;
using Nornia.Tests.Fakes;

namespace Nornia.Tests;

/// <summary>回归:环境管理各页在最小编辑器宽度(页面内容约 473px)下,
/// 工具栏筛选框与右侧批量操作都必须完整位于可视区。</summary>
[Collection("WpfStaSequential")]
public sealed class EnvironmentPagesNarrowLayoutTests
{
    [Fact]
    public void PackagesToolbars_StayInsideThePageInEveryMode()
    {
        WpfStaContext.Run(() =>
        {
            var viewModel = new PackagesViewModel(
                new FakePackageProvider(),
                new FakePackageInventory([]),
                new FakeConfirmationService(),
                new FakeUiLogService());
            var view = new PackagesView { DataContext = viewModel };
            var window = new Window { Content = view, Width = 488, Height = 700, ShowInTaskbar = false };
            window.Show();
            try
            {
                window.UpdateLayout();
                WpfStaContext.PumpQueue();
                window.UpdateLayout();
                AssertToolbarInside(view, "已安装", "卸载所选", "升级所选", "重新扫描");

                viewModel.SetSearchModeCommand.Execute(null);
                window.UpdateLayout();
                WpfStaContext.PumpQueue();
                window.UpdateLayout();
                AssertToolbarInside(view, "搜索", "安装所选", "卸载所选");
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void RuntimeToolbar_StaysInsideThePage()
    {
        WpfStaContext.Run(() =>
        {
            var viewModel = new RuntimeViewModel(
                new FakeRuntimeInventory([]),
                new FakePackageProvider(),
                new FakePackageInventory([]),
                new FakePackageResolver(),
                new FakeConfirmationService(),
                new FakeUiLogService());
            var view = new RuntimeView { DataContext = viewModel };
            var window = new Window { Content = view, Width = 488, Height = 700, ShowInTaskbar = false };
            window.Show();
            try
            {
                window.UpdateLayout();
                WpfStaContext.PumpQueue();
                window.UpdateLayout();
                AssertToolbarInside(view, "筛选", "移除所选", "升级所选");
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static void AssertToolbarInside(FrameworkElement view, params string[] labels)
    {
        foreach (var label in labels)
        {
            var element = FindDescendants<FrameworkElement>(view)
                .FirstOrDefault(item => item is Button button && Equals(button.Content, label)
                    || item is TextBlock text && text.Text == label);
            Assert.True(element is not null, $"未找到工具栏元素：{label}");
            var origin = element!.TransformToVisual(view).Transform(new Point(0, 0));
            var right = origin.X + element.ActualWidth;
            Assert.True(origin.X >= -0.5 && right <= view.ActualWidth + 0.5,
                $"{label} 超出页面：left={origin.X:F1}, right={right:F1}, view={view.ActualWidth:F1}");
        }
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
