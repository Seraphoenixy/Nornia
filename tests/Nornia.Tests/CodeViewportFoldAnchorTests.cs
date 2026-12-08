using System.Windows;
using System.Windows.Input;
using Nornia.Desktop.Code;
using Nornia.Desktop.Views.Controls;

namespace Nornia.Tests;

/// <summary>回归:阅读页点击折叠按钮时,被点击行及其上方文字必须停在原视口位置。
/// 文档接近末尾时折叠会缩短内容总高,滚动条最大值随之减小;若直接夹取偏移,
/// 整页会被向上推(折叠 15 行实测位移 110px)。</summary>
[Collection("WpfStaSequential")]
public sealed class CodeViewportFoldAnchorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TogglingAFoldKeepsTheClickedLineAtItsViewportPosition(bool wordWrap)
    {
        WpfStaContext.Run(() =>
        {
            var viewport = new ReadOnlyCodeViewport { WordWrap = wordWrap };
            var window = new Window { Content = viewport, Width = 700, Height = 320, ShowInTaskbar = false };
            window.Show();
            try
            {
                var text = string.Join('\n', Enumerable.Range(1, 60).Select(i =>
                    wordWrap && i % 3 == 0 ? $"line {i} {new string('x', 120)}" : $"line {i}"));
                viewport.SetDocument(text, CodeFileType.PlainText());
                viewport.SetFoldingSections([new CodeFoldSection(40, 55)], foldedOffsets: null);
                window.UpdateLayout();
                WpfStaContext.PumpQueue();

                // 滚到文档末尾附近,折叠起始行仍可见:此时折叠会触发滚动条最大值下移。
                viewport.JumpToPosition(44, 1, centerVertically: true);
                window.UpdateLayout();
                WpfStaContext.PumpQueue();

                var offsetBefore = viewport.VerticalOffset;
                var line39Before = RequireBounds(viewport, 39);
                var line40Before = RequireBounds(viewport, 40);

                viewport.ToggleFoldAtLine(40);
                var afterToggle = viewport.VerticalOffset;
                window.UpdateLayout();
                WpfStaContext.PumpQueue();

                Assert.True(Math.Abs(viewport.VerticalOffset - offsetBefore) <= 0.5,
                    $"折叠后偏移变化: offset={viewport.VerticalOffset:F1}, afterToggle={afterToggle:F1}, " +
                    $"before={offsetBefore:F1}, barMax={viewport.VerticalScrollBarControl.Maximum:F1}, " +
                    $"wrap={wordWrap}, line40Before={line40Before.Top:F1}");
                Assert.InRange(RequireBounds(viewport, 39).Top, line39Before.Top - 0.5, line39Before.Top + 0.5);
                Assert.InRange(RequireBounds(viewport, 40).Top, line40Before.Top - 0.5, line40Before.Top + 0.5);

                // 越界偏移上的第一次滚轮必须平滑回落,不能瞬间跳回新的滚动条最大值。
                var wheelUp = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, 120)
                {
                    RoutedEvent = UIElement.MouseWheelEvent,
                    Source = viewport,
                };
                viewport.RaiseEvent(wheelUp);
                window.UpdateLayout();
                var expected = offsetBefore - 3 * viewport.LineHeight;
                Assert.True(Math.Abs(viewport.VerticalOffset - expected) <= 1,
                    $"滚轮回落异常: offset={viewport.VerticalOffset:F1}, expected={expected:F1}, before={offsetBefore:F1}, " +
                    $"bar={viewport.VerticalScrollBarControl.Value:F1}/{viewport.VerticalScrollBarControl.Maximum:F1}, " +
                    $"wrap={wordWrap}");
                var line40AfterWheel = RequireBounds(viewport, 40);

                // 再次点击(展开)同样保持点击行原位。
                viewport.ToggleFoldAtLine(40);
                window.UpdateLayout();
                WpfStaContext.PumpQueue();

                Assert.InRange(RequireBounds(viewport, 40).Top, line40AfterWheel.Top - 0.5, line40AfterWheel.Top + 0.5);
            }
            finally
            {
                window.Close();
            }
        });
    }

    private static (double Top, double Bottom) RequireBounds(ReadOnlyCodeViewport viewport, int line) =>
        viewport.GetLineRangeViewportBounds(line, line)
        ?? throw new InvalidOperationException($"第 {line} 行不在视口内。");
}
