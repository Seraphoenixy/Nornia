using System.Windows;
using Nornia.Desktop.Code;
using Nornia.Desktop.Views.Controls;

namespace Nornia.Tests;

/// <summary>回归:切换自动换行或调整字号/字体会改变行高与折行行数;
/// 视口顶端所在的文档行必须停在原位置,不能把上方文字整体推走。</summary>
[Collection("WpfStaSequential")]
public sealed class CodeViewportReadingAnchorTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TogglingWordWrapKeepsTheTopLineAnchored(bool startWrapped)
    {
        WpfStaContext.Run(() =>
        {
            var viewport = new ReadOnlyCodeViewport { WordWrap = startWrapped };
            var window = new Window { Content = viewport, Width = 700, Height = 320, ShowInTaskbar = false };
            window.Show();
            try
            {
                var text = string.Join('\n', Enumerable.Range(1, 80).Select(i =>
                    i is 20 or 40 or 60 ? $"line {i} {new string('x', 160)}" : $"line {i}"));
                viewport.SetDocument(text, CodeFileType.PlainText());
                window.UpdateLayout();
                WpfStaContext.PumpQueue();

                viewport.JumpToPosition(30, 1, centerVertically: false);
                window.UpdateLayout();
                WpfStaContext.PumpQueue();
                var (topLine, before) = TopVisibleLine(viewport);

                viewport.WordWrap = !startWrapped;
                var after = StableBounds(window, viewport, topLine);
                // 关闭换行时顶端可能是某条折行子行,子行合并后只能保留到该文档行;
                // 允许一个行高内的位移,开启换行则必须停在原位。
                var tolerance = startWrapped ? viewport.LineHeight + 1.5 : 1.5;
                Assert.InRange(after.Top, before.Top - tolerance, before.Top + tolerance);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ChangingFontSizeKeepsTheTopLineAnchored(bool wordWrap)
    {
        WpfStaContext.Run(() =>
        {
            var viewport = new ReadOnlyCodeViewport { WordWrap = wordWrap };
            var window = new Window { Content = viewport, Width = 700, Height = 320, ShowInTaskbar = false };
            window.Show();
            try
            {
                var text = string.Join('\n', Enumerable.Range(1, 80).Select(i =>
                    i is 25 or 45 or 65 ? $"line {i} {new string('x', 160)}" : $"line {i}"));
                viewport.SetDocument(text, CodeFileType.PlainText());
                window.UpdateLayout();
                WpfStaContext.PumpQueue();

                viewport.JumpToPosition(30, 1, centerVertically: false);
                window.UpdateLayout();
                WpfStaContext.PumpQueue();
                var (topLine, before) = TopVisibleLine(viewport);

                viewport.EditorFontSize = 20;
                var after = StableBounds(window, viewport, topLine);
                Assert.InRange(after.Top, before.Top - 1.5, before.Top + 1.5);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void ResizingWithWordWrapKeepsTheTopLineAnchored()
    {
        WpfStaContext.Run(() =>
        {
            var viewport = new ReadOnlyCodeViewport { WordWrap = true };
            var window = new Window { Content = viewport, Width = 700, Height = 320, ShowInTaskbar = false };
            window.Show();
            try
            {
                var text = string.Join('\n', Enumerable.Range(1, 80).Select(i =>
                    i % 4 == 0 ? $"line {i} {new string('x', 160)}" : $"line {i} {new string('y', 40)}"));
                viewport.SetDocument(text, CodeFileType.PlainText());
                window.UpdateLayout();
                WpfStaContext.PumpQueue();

                viewport.JumpToPosition(30, 1, centerVertically: false);
                window.UpdateLayout();
                WpfStaContext.PumpQueue();
                var (topLine, before) = TopVisibleLine(viewport);

                window.Width = 460;
                var after = StableBounds(window, viewport, topLine);
                Assert.InRange(after.Top, before.Top - 1.5, before.Top + 1.5);
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>等待布局与折行实测稳定后再取锚点行;全量套件并行时单次 UpdateLayout
    /// 可能尚未反映本帧测得的折行数。</summary>
    private static (double Top, double Bottom) StableBounds(
        Window window, ReadOnlyCodeViewport viewport, int line)
    {
        var deadline = Environment.TickCount64 + 10_000;
        var last = double.NaN;
        var stable = 0;
        while (Environment.TickCount64 < deadline)
        {
            window.UpdateLayout();
            WpfStaContext.PumpQueue();
            if (viewport.GetLineRangeViewportBounds(line, line) is { } bounds)
            {
                if (!double.IsNaN(last) && Math.Abs(bounds.Top - last) < 0.01)
                {
                    if (++stable >= 3) return bounds;
                }
                else
                {
                    last = bounds.Top;
                    stable = 0;
                }
            }
            else
            {
                stable = 0;
            }

            Thread.Sleep(10);
        }

        var visible = VisibleLines(viewport);
        Assert.Fail($"第 {line} 行布局未稳定。offset={viewport.VerticalOffset:F1}, lineHeight={viewport.LineHeight:F1}, visible={visible}");
        return default;
    }

    private static (int Line, (double Top, double Bottom) Bounds) TopVisibleLine(ReadOnlyCodeViewport viewport)
    {
        for (var line = 1; line <= 80; line++)
        {
            if (viewport.GetLineRangeViewportBounds(line, line) is { } bounds && bounds.Bottom > 0)
            {
                return (line, bounds);
            }
        }

        throw new InvalidOperationException("视口内没有可见行。");
    }

    private static string VisibleLines(ReadOnlyCodeViewport viewport)
    {
        var visible = new List<string>();
        for (var line = 1; line <= 80; line++)
        {
            if (viewport.GetLineRangeViewportBounds(line, line) is { } bounds)
            {
                visible.Add($"{line}@{bounds.Top:F0}");
            }
        }
        return string.Join(",", visible);
    }
}
