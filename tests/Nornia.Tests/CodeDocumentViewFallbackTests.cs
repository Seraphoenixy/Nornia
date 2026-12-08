using Nornia.Desktop.Code;
using Nornia.Desktop.Views;
using Nornia.Desktop.Views.Controls;

namespace Nornia.Tests;

/// <summary>CodeDocumentView 使用自研 ReadOnlyCodeViewport 渲染,不挂载 AvalonEdit 控件与内置高亮定义。</summary>
public sealed class CodeDocumentViewFallbackTests
{
    [Fact]
    public void EditorUsesReadOnlyCodeViewportAndAcceptsSnapshots()
    {
        ReadOnlyCodeViewport? viewport = null;
        int lineCount = 0;

        WpfStaContext.Run(() =>
        {
            var view = new CodeDocumentView();
            view.HighlightingName = "C#";
            view.SourceText = "public class A { }";
            viewport = view.ViewportControl;
            lineCount = view.LineCount;

            var partial = new CodePresentationSnapshot(
                1,
                [new CodeTokenSpan(1, 0, 6, CodeTokenKind.Keyword, ["keyword", "other", "storage", "type", "modifier"])],
                [],
                [],
                [18],
                null,
                null)
            { IsComplete = false };
            view.PresentationSnapshot = partial;

            var complete = partial with { DocumentVersion = 2, IsComplete = true };
            view.PresentationSnapshot = complete;
        });

        Assert.NotNull(viewport);
        Assert.Equal(1, lineCount);
    }

    [Fact]
    public void EmptySnapshotHandlesGracefully()
    {
        int textLength = -1;

        WpfStaContext.Run(() =>
        {
            var view = new CodeDocumentView();
            view.HighlightingName = "C#";
            view.PresentationSnapshot = CodePresentationSnapshot.Empty(1);
            textLength = view.TextLength;
        });

        Assert.Equal(0, textLength);
    }
}
