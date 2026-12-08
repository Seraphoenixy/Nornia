using System.Windows;
using Nornia.Core.Models;
using Nornia.Desktop.ViewModels;
using Nornia.Desktop.Views;
using Nornia.Tests.Fakes;

namespace Nornia.Tests;

/// <summary>回归:diff 内查找必须扫描当前可见的 pane。改造前的并排实现无条件搜索
/// InlineEditor 的缓冲区(并排时为空),查找框始终显示 0 个匹配,F3 也不生效。</summary>
[Collection("WpfStaSequential")]
public sealed class DiffDocumentViewFindTests
{
    private static GitFileDiff BuildDiff() => new(
        "a.cs", null, false, false, false,
    [
        new GitDiffHunk(1, 6, 1, 6, "@@ -1,3 +1,3 @@",
        [
            new GitDiffLine(GitDiffLineKind.HunkHeader, null, null, "@@ -1,3 +1,3 @@"),
            new GitDiffLine(GitDiffLineKind.Context, 1, 1, "context first"),
            new GitDiffLine(GitDiffLineKind.Removed, 2, null, "needle old"),
            new GitDiffLine(GitDiffLineKind.Added, null, 2, "needle new"),
            new GitDiffLine(GitDiffLineKind.Context, 3, 3, "context last"),
        ]),
    ]);

    private static void PumpUntil(Func<bool> condition)
    {
        // 全量套件并行运行时 STA 泵与异步搜索会被挤占;这里只等状态,不度量耗时。
        var deadline = Environment.TickCount64 + 30_000;
        while (!condition())
        {
            Assert.True(Environment.TickCount64 < deadline, "Diff view did not reach the expected state in time.");
            WpfStaContext.PumpQueue();
            Thread.Sleep(10);
        }
    }

    private static (DiffTab Tab, DiffDocumentView View, Window Window) ShowDiff(GitDiffMode mode)
    {
        var git = new FakeGitService { DiffResult = BuildDiff() };
        var tab = new DiffTab(git, new GitDiffRequest(@"C:\repo", "a.cs", IsStaged: false, IsUntracked: false),
            new FakeUiLogService(), new FakeClipboardService())
        {
            DiffMode = mode,
            IsContextCollapsed = false,
        };
        var view = new DiffDocumentView { DataContext = tab };
        var window = new Window
        {
            Content = view,
            Width = 900,
            Height = 500,
            ShowInTaskbar = false,
            ShowActivated = false,
        };
        window.Show();
        window.UpdateLayout();
        var editor = mode == GitDiffMode.Inline ? view.InlineEditor : view.NewEditor;
        PumpUntil(() => tab.IsLoaded && editor.LineCount > 1);
        window.UpdateLayout();
        WpfStaContext.PumpQueue();
        return (tab, view, window);
    }

    [Fact]
    public void SideBySideFind_ScansBothPanes_AndStepJumpsToTheOtherPane()
    {
        WpfStaContext.Run(() =>
        {
            var (tab, view, window) = ShowDiff(GitDiffMode.SideBySide);
            try
            {
                tab.IsFindBarOpen = true;
                tab.FindText = "needle";
                PumpUntil(() => tab.FindCount > 0);

                // One hit on the removed (old) row and one on the added (new) row.
                Assert.Equal(2, tab.FindCount);
                Assert.Equal(0, tab.FindIndex);

                tab.FindNextCommand.Execute(null);
                Assert.Equal(1, tab.FindIndex);
                Assert.True(view.NewEditor.CaretLine >= 1);
                Assert.Contains("needle", view.NewEditor.Buffer.GetLineString(view.NewEditor.CaretLine));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void InlineFind_FindsMatchesAndStepMovesTheCaret()
    {
        WpfStaContext.Run(() =>
        {
            var (tab, view, window) = ShowDiff(GitDiffMode.Inline);
            try
            {
                tab.IsFindBarOpen = true;
                tab.FindText = "needle";
                PumpUntil(() => tab.FindCount > 0);

                Assert.Equal(2, tab.FindCount);
                tab.FindNextCommand.Execute(null);
                Assert.Equal(1, tab.FindIndex);
                Assert.Contains("needle", view.InlineEditor.Buffer.GetLineString(view.InlineEditor.CaretLine));
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void InvalidRegex_IsReportedInTheFindBar()
    {
        WpfStaContext.Run(() =>
        {
            var (tab, _, window) = ShowDiff(GitDiffMode.Inline);
            try
            {
                tab.IsFindBarOpen = true;
                tab.FindUseRegex = true;
                tab.FindText = "(";
                PumpUntil(() => !string.IsNullOrEmpty(tab.FindErrorMessage));
                Assert.Equal(0, tab.FindCount);
            }
            finally
            {
                window.Close();
            }
        });
    }
}
