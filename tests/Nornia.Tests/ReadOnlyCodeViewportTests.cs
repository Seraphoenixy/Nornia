using Nornia.Desktop.Code;
using Nornia.Desktop.Views;
using Nornia.Desktop.Views.Controls;

namespace Nornia.Tests;

public sealed class ReadOnlyCodeViewportTests
{
    [Fact]
    public void CodeTextBuffer_LineIndexAndOffsetMapping_HandlesCrLfAndLf()
    {
        var buffer = new CodeTextBuffer("alpha\r\nbeta\ngamma");
        Assert.Equal(3, buffer.LineCount);
        Assert.Equal("alpha", buffer.GetLineString(1));
        Assert.Equal("beta", buffer.GetLineString(2));
        Assert.Equal("gamma", buffer.GetLineString(3));

        Assert.Equal(new CodeTextPosition(1, 1), buffer.GetPositionFromOffset(0));
        Assert.Equal(new CodeTextPosition(2, 1), buffer.GetPositionFromOffset(7));
        Assert.Equal(new CodeTextPosition(3, 3), buffer.GetPositionFromOffset(14));
        // Copying preserves the document's own line terminator (line 2 ends with LF here),
        // not the platform's Environment.NewLine.
        Assert.Equal("beta\ngam", buffer.GetTextRange(new CodeTextPosition(2, 1), new CodeTextPosition(3, 4)));
        Assert.Equal("alpha\r\nbeta", buffer.GetTextRange(new CodeTextPosition(1, 1), new CodeTextPosition(2, 5)));
    }

    [Fact]
    public void CodeTextBuffer_GetWordRangeAt_SelectsIdentifier()
    {
        var buffer = new CodeTextBuffer("var hello_world = 42;");
        var (start, end) = buffer.GetWordRangeAt(1, 7);
        Assert.Equal((5, 16), (start, end));
        Assert.Equal("hello_world", buffer.GetTextRange(new CodeTextPosition(1, start), new CodeTextPosition(1, end)));
    }

    [Fact]
    public void FoldVisibilityMap_MapsBidirectionallyWithCollapsedRegions()
    {
        var regions = FoldingRegions.Build(
        [
            (2, 5, true),  // hides lines 3, 4, 5
            (7, 8, false), // expanded
        ]);
        var map = new FoldVisibilityMap(10, regions);

        Assert.Equal(7, map.VisibleLineCount);
        Assert.Equal(1, map.VisualToDocumentLine(0));
        Assert.Equal(2, map.VisualToDocumentLine(1));
        Assert.Equal(6, map.VisualToDocumentLine(2));
        Assert.Equal(10, map.VisualToDocumentLine(6));

        Assert.Equal(2, map.DocumentToVisualLine(6, out var hidden6));
        Assert.False(hidden6);

        Assert.Equal(1, map.DocumentToVisualLine(4, out var hidden4));
        Assert.True(hidden4);
    }

    [Fact]
    public void CodeScopePalette_ResolvesRichVsCodeScopes()
    {
        Assert.Equal("CodeTokenControlKeywordBrush", CodeScopePalette.Resolve(["keyword.control.flow.cs"])?.BrushResourceKey);
        Assert.Equal("CodeTokenVariableBrush", CodeScopePalette.Resolve(["variable.other.readwrite.cs"])?.BrushResourceKey);
        Assert.Equal("CodeTokenPreprocessorBrush", CodeScopePalette.Resolve(["meta.preprocessor.cs"])?.BrushResourceKey);
        Assert.Equal("CodeTokenCommentBrush", CodeScopePalette.Resolve(["comment.line.double-slash.cs"])?.BrushResourceKey);
        Assert.True(CodeScopePalette.Resolve(["comment.line.double-slash.cs"])?.Italic);
    }

    [Fact]
    public async Task ViewportTextMateTokenizer_TokenizesFirstViewportAndSkipsLongLines()
    {
        var longLine = new string('a', ViewportTextMateTokenizer.MaxTokenizedLineLength + 100);
        var text = $"public class Demo {{\n    int x = 42;\n}}\n{longLine}\nreturn;";
        var buffer = new CodeTextBuffer(text);
        var tokenizer = new ViewportTextMateTokenizer();
        tokenizer.SetDocument(buffer, CodeFileTypeRegistry.Instance.FromExtension(".cs"));

        await tokenizer.CatchUpAsync(5, 1, 5, CancellationToken.None);
        var exact = tokenizer.EnsureRangeTokenized(1, 5, TimeSpan.FromMilliseconds(200));
        Assert.True(exact);
        Assert.Empty(tokenizer.GetLineTokens(4));
    }

    [Fact]
    public async Task ViewportTextMateTokenizer_HighlightsJsonEvenWhenHighlightingNameIsEmpty()
    {
        var json = "{\n  \"name\": \"nornia\",\n  \"count\": 42,\n  \"enabled\": true\n}";
        var fileType = CodeFileTypeRegistry.Instance.FromExtension("json");
        Assert.Equal(string.Empty, fileType.HighlightingName);
        Assert.Equal("json", fileType.LanguageId);

        var tokenizer = new ViewportTextMateTokenizer();
        tokenizer.SetDocument(new CodeTextBuffer(json), fileType);
        await tokenizer.CatchUpAsync(5, 1, 5, CancellationToken.None);

        var line2Tokens = tokenizer.GetLineTokens(2);
        Assert.NotEmpty(line2Tokens);
    }

    [Fact]
    public void ReadOnlyCodeViewport_SelectionAndCopyWorkInSta()
    {
        string selected = string.Empty;
        bool hasSelection = false;

        WpfStaContext.Run(() =>
        {
            var view = new CodeDocumentView();
            view.SourceText = "first line\nsecond line";
            view.ViewportControl.SelectAll();
            hasSelection = view.HasSelection;
            selected = view.SelectedText;
        });

        Assert.True(hasSelection);
        Assert.Contains("first line", selected);
        Assert.Contains("second line", selected);
    }

    [Fact]
    public async Task RealWindowAcceptance_LargeJsonOpensRendersAndScrollsWithoutCrash()
    {
        // Always build the fixture in a temp directory: the test must not depend on a developer's
        // machine layout, and a committed personal path would leak it to every other checkout.
        var tempDir = Path.Combine(Path.GetTempPath(), $"nornia-json-accept-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var path = Path.Combine(tempDir, "large_test.json");
        var items = Enumerable.Range(1, 500).Select(i =>
            $"  {{\n    \"id\": {i},\n    \"title\": \"岗位 {i}\",\n    \"salary\": \"30k-50k\",\n    \"tags\": [\"C#\", \"WPF\", \"JSON\"]\n  }}");
        await File.WriteAllTextAsync(path, "[\n" + string.Join(",\n", items) + "\n]");

        try
        {
            var tab = new Nornia.Desktop.ViewModels.FilePreviewTab(path);
            await tab.LoadAsync();
            Assert.True(tab.IsLoadFinished);
            Assert.True(tab.LineCount > 1000);

            Exception? uiException = null;
            int renderedLines = 0;

            WpfStaContext.Run(() =>
            {
                var view = new FilePreviewView { DataContext = tab };
                var window = new System.Windows.Window
                {
                    Content = view,
                    Width = 1024,
                    Height = 720,
                    ShowInTaskbar = false,
                    ShowActivated = false,
                };
                try
                {
                    window.Show();
                    window.UpdateLayout();
                    WpfStaContext.PumpQueue();

                    var viewport = view.CodeViewControl.ViewportControl;
                    renderedLines = viewport.LineCount;

                    // Scroll through top, middle, and bottom and force layout/render
                    viewport.ScrollToVerticalOffset(viewport.ExtentHeight * 0.5);
                    window.UpdateLayout();
                    WpfStaContext.PumpQueue();

                    viewport.ScrollToVerticalOffset(viewport.ExtentHeight);
                    window.UpdateLayout();
                    WpfStaContext.PumpQueue();

                    viewport.SelectAll();
                    Assert.True(viewport.HasSelection);
                }
                catch (Exception ex)
                {
                    uiException = ex;
                }
                finally
                {
                    window.Close();
                }
            });

            Assert.Null(uiException);
            Assert.True(renderedLines >= tab.LineCount);
        }
        finally
        {
            if (tempDir is not null)
            {
                try { Directory.Delete(tempDir, recursive: true); } catch (IOException) { }
            }
        }
    }

    [Fact]
    public void WrappedSelectionRender_DoesNotThrow_WhenSelectionSpansSoftWrappedRows()
    {
        WpfStaContext.Run(() =>
        {
            var view = new CodeDocumentView();
            view.SourceText = new string('w', 600) + "\nsecond line\nthird line";
            view.WordWrap = true;
            var window = new System.Windows.Window
            {
                Content = view,
                Width = 380,
                Height = 320,
                ShowInTaskbar = false,
                ShowActivated = false,
            };
            try
            {
                window.Show();
                window.UpdateLayout();
                WpfStaContext.PumpQueue();

                // Select from the first wrapped row through the next document lines. Rendering the
                // selection used to pass line-relative character hits to TextLine, which throws
                // ArgumentOutOfRangeException once the line was formatted from a non-zero cpFirst.
                var viewport = view.ViewportControl;
                viewport.SelectLineRange(1, 3);
                viewport.InvalidateViewport();
                window.UpdateLayout();
                WpfStaContext.PumpQueue();

                Assert.True(viewport.HasSelection);
                Assert.Contains("second line", viewport.SelectedText);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void CodeDocumentView_SelectRange_SelectsTheMatchText()
    {
        WpfStaContext.Run(() =>
        {
            var view = new CodeDocumentView();
            view.SourceText = "first\nsecond 国科 match\nthird";

            view.SelectRange(2, 8, 2);

            Assert.True(view.HasSelection);
            Assert.Equal("国科", view.SelectedText);
            Assert.Equal((13, 15), view.GetSelectionOffsets());
            Assert.Equal(2, view.CaretLine);
        });
    }

    [Fact]
    public void ReadOnlyCodeViewport_SelectionOffsetsMatchBufferText()
    {
        WpfStaContext.Run(() =>
        {
            var view = new CodeDocumentView();
            view.SourceText = "alpha\nbeta\ngamma";
            var viewport = view.ViewportControl;

            viewport.SelectLineRange(2, 2);
            Assert.Equal((6, 10), viewport.GetSelectionOffsets());
            Assert.Equal("beta", viewport.SelectedText);

            viewport.SelectAll();
            Assert.Equal((0, 16), viewport.GetSelectionOffsets());
            Assert.Equal("alpha\nbeta\ngamma", viewport.SelectedText);
        });
    }

    [Fact]
    public void ReadOnlyCodeViewport_WrappedRowMappingFollowsVisualRows()
    {
        WpfStaContext.Run(() =>
        {
            var view = new CodeDocumentView();
            view.SourceText = new string('w', 1000) + "\nsecond line\nthird line";
            view.WordWrap = true;
            view.Measure(new System.Windows.Size(400, 300));
            view.Arrange(new System.Windows.Rect(0, 0, 400, 300));

            var viewport = view.ViewportControl;
            Assert.Equal(1, viewport.GetLineAtViewportY(0));

            // Scrolled to the end: the bottom row belongs to the last document line even though
            // the first wrapped line spans many visual rows.
            viewport.ScrollToVerticalOffset(viewport.ExtentHeight);
            Assert.Equal(3, viewport.GetLineAtViewportY(Math.Max(0, viewport.ViewportHeight - 1)));
        });
    }

    [Fact]
    public void ReadOnlyCodeViewport_WordWrapWrapsLongLineIntoMultipleVisualRows()
    {
        double unwrappedExtent = 0;
        double wrappedExtent = 0;

        WpfStaContext.Run(() =>
        {
            var view = new CodeDocumentView();
            view.SourceText = new string('w', 1000) + "\nsecond line";
            view.Measure(new System.Windows.Size(400, 300));
            view.Arrange(new System.Windows.Rect(0, 0, 400, 300));
            unwrappedExtent = view.ViewportControl.ExtentHeight;

            view.WordWrap = true;
            view.Measure(new System.Windows.Size(400, 300));
            view.Arrange(new System.Windows.Rect(0, 0, 400, 300));
            wrappedExtent = view.ViewportControl.ExtentHeight;
        });

        Assert.True(wrappedExtent > unwrappedExtent);
    }

    [Fact]
    public void ReadOnlyCodeViewport_ExternalSnapshotWithPlainTextFileType_AppliesTokensWithoutThrowing()
    {
        WpfStaContext.Run(() =>
        {
            var viewport = new Nornia.Desktop.Views.Controls.ReadOnlyCodeViewport();
            viewport.SetDocument("@@ -1,1 +1,1 @@\nvar x = 1;", CodeFileType.PlainText());
            var snapshot = new CodePresentationSnapshot(
                1,
                [],
                [],
                [],
                [],
                new Dictionary<int, IReadOnlyList<CodeTokenSpan>>
                {
                    [2] =
                    [
                        new CodeTokenSpan(2, 0, 3, CodeTokenKind.Keyword, ["source.cs", "keyword.other.var.cs"]),
                        new CodeTokenSpan(2, 3, 1, CodeTokenKind.Plain, ["source.cs"]),
                        new CodeTokenSpan(2, 4, 1, CodeTokenKind.Plain, ["source.cs", "variable.other.local.cs"]),
                        new CodeTokenSpan(2, 8, 1, CodeTokenKind.Number, ["source.cs", "constant.numeric.decimal.cs"]),
                    ],
                },
                null);
            viewport.SetPresentationSnapshot(snapshot);
            viewport.Measure(new System.Windows.Size(400, 200));
            viewport.Arrange(new System.Windows.Rect(0, 0, 400, 200));

            Assert.Equal(2, viewport.LineCount);
        });
    }

    [Fact]
    public void ReadOnlyCodeViewport_LongLineBelowInitialViewport_PopulatesExtentWidthImmediately()
    {
        double extentWidth = 0;
        WpfStaContext.Run(() =>
        {
            var lines = new string[300];
            for (var i = 0; i < lines.Length; i++)
            {
                lines[i] = i == 250 ? new string('x', 300) : "short";
            }

            var viewport = new Nornia.Desktop.Views.Controls.ReadOnlyCodeViewport();
            viewport.Measure(new System.Windows.Size(400, 200));
            viewport.Arrange(new System.Windows.Rect(0, 0, 400, 200));
            viewport.SetDocument(string.Join('\n', lines), CodeFileType.PlainText());
            extentWidth = viewport.ExtentWidth;
        });

        Assert.True(extentWidth > 1000, $"Expected ExtentWidth > 1000 immediately after SetDocument, got {extentWidth}");
    }
}
