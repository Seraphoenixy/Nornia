using Nornia.Core.Models;
using Nornia.Git.Parsing;

namespace Nornia.Tests;

public sealed class GitDiffParserTests
{
    [Fact]
    public void Parse_SimpleHunkWithLineNumbers()
    {
        const string output = """
            diff --git a/src/A.cs b/src/A.cs
            index 123..456 100644
            --- a/src/A.cs
            +++ b/src/A.cs
            @@ -10,4 +10,5 @@
             context-one
            -removed-line
            +added-line
            +another-added
             context-two
            """;

        var diff = GitDiffParser.Parse(output, "src/A.cs");

        Assert.False(diff.IsBinary);
        Assert.False(diff.IsNewFile);
        Assert.Equal("src/A.cs", diff.OldPath);
        var hunk = Assert.Single(diff.Hunks);
        Assert.Equal(10, hunk.OldStart);
        Assert.Equal(10, hunk.NewStart);
        Assert.Contains(hunk.Lines, line => line.Kind == GitDiffLineKind.Removed && line.Text == "removed-line" && line.OldLineNumber == 11);
        Assert.Contains(hunk.Lines, line => line.Kind == GitDiffLineKind.Added && line.Text == "added-line" && line.NewLineNumber == 11);
        Assert.Contains(hunk.Lines, line => line.Kind == GitDiffLineKind.Context && line.Text == "context-two" && line.OldLineNumber == 12 && line.NewLineNumber == 13);
    }

    [Fact]
    public void Parse_NewFileFromDevNull()
    {
        const string output = """
            diff --git a/src/New.cs b/src/New.cs
            new file mode 100644
            index 000..abc
            --- /dev/null
            +++ b/src/New.cs
            @@ -0,0 +1,2 @@
            +line-1
            +line-2
            """;

        var diff = GitDiffParser.Parse(output, "src/New.cs");

        Assert.True(diff.IsNewFile);
        Assert.Null(diff.OldPath);
        var hunk = Assert.Single(diff.Hunks);
        Assert.Equal(0, hunk.OldStart);
        Assert.Equal(1, hunk.NewStart);
        Assert.All(hunk.Lines.Where(line => line.Kind == GitDiffLineKind.Added), line => Assert.NotNull(line.NewLineNumber));
    }

    [Fact]
    public void Parse_BinaryDiffIsFlagged()
    {
        const string output = """
            diff --git a/img.png b/img.png
            index 123..456 100644
            Binary files a/img.png and b/img.png differ
            """;

        var diff = GitDiffParser.Parse(output, "img.png");

        Assert.True(diff.IsBinary);
        Assert.Empty(diff.Hunks);
    }

    [Fact]
    public void Parse_NoNewlineAtEndOfFileNotice()
    {
        const string output = """
            diff --git a/x.txt b/x.txt
            --- a/x.txt
            +++ b/x.txt
            @@ -1 +1 @@
            -old
            \ No newline at end of file
            +new
            \ No newline at end of file
            """;

        var diff = GitDiffParser.Parse(output, "x.txt");

        var notices = Assert.Single(diff.Hunks).Lines.Where(line => line.Kind == GitDiffLineKind.Notice).ToArray();
        Assert.Equal(2, notices.Length);
    }

    [Fact]
    public void Parse_MultipleHunksAreCollected()
    {
        const string output = """
            --- a/multi.txt
            +++ b/multi.txt
            @@ -1,2 +1,2 @@
             a
             b
            @@ -10,1 +10,1 @@
            -x
            +y
            """;

        var diff = GitDiffParser.Parse(output, "multi.txt");

        Assert.Equal(2, diff.Hunks.Count);
        Assert.Equal(1, diff.Hunks[0].OldStart);
        Assert.Equal(10, diff.Hunks[1].OldStart);
    }

    [Fact]
    public void SideBySideRows_AlignContextAndPairRemovedAdded()
    {
        const string output = """
            --- a/side.txt
            +++ b/side.txt
            @@ -1,5 +1,5 @@
             keep
            -old-one
            -old-two
            +new-one
            +new-two
            +extra
             keep-end
            """;

        var diff = GitDiffParser.Parse(output, "side.txt");
        var rows = diff.ToSideBySideRows();

        // hunk header + spacer rows first
        var content = rows.Where(row => row.HasOldContent || row.HasNewContent).ToArray();
        Assert.Equal(5, content.Length); // keep, old1/new1, old2/new2, extra(padded), keep-end
        Assert.Contains(content, row => row.OldText == "old-one" && row.NewText == "new-one");
        Assert.Contains(content, row => row.OldText == "old-two" && row.NewText == "new-two");
        Assert.Contains(content, row => row.OldText == string.Empty && row.NewText == "extra");
        Assert.Equal(4, content.Count(row => row.HasOldContent)); // keep, old-one, old-two, keep-end
    }

    [Fact]
    public void Parse_RemovedDoubleDashContentLine_DoesNotOverwriteHeaderMetadata()
    {
        // 被删除的 SQL/Lua 注释行 "-- old" 在 diff 里就是 "--- old":它是内容,不是旧路径头。
        var output = string.Join('\n',
            "diff --git a/q.sql b/q.sql",
            "--- a/q.sql",
            "+++ b/q.sql",
            "@@ -1,2 +1,1 @@",
            "--- old comment",
            " select 1");

        var diff = GitDiffParser.Parse(output, "q.sql");

        Assert.Equal("q.sql", diff.OldPath);
        Assert.False(diff.IsNewFile);
        var hunk = Assert.Single(diff.Hunks);
        Assert.Contains(hunk.Lines, line => line.Kind == GitDiffLineKind.Removed && line.Text == "-- old comment" && line.OldLineNumber == 1);

        // 流式解析路径同样不得被内容行改写元数据。
        var parser = new GitDiffStreamParser("q.sql", false);
        foreach (var line in output.Split('\n')) parser.Accept(line);
        Assert.Equal("q.sql", parser.Metadata.OldPath);
        Assert.False(parser.Metadata.IsNewFile);
    }

    [Fact]
    public void Parse_BareCarriageReturnInsideLine_IsContent_NotALineBreak()
    {
        // 行内的裸 \r(如日志里的进度回显)属于内容;只有行尾 \r\n 的 \r 是终止符。
        var output = "@@ -1,2 +1,2 @@\r\n keep\r\n-prog\r50%\r\n+prog\r100%\r\n";

        var hunk = Assert.Single(GitDiffParser.Parse(output, "f.log").Hunks);

        Assert.Contains(hunk.Lines, line => line.Kind == GitDiffLineKind.Removed && line.Text == "prog\r50%" && line.OldLineNumber == 2);
        Assert.Contains(hunk.Lines, line => line.Kind == GitDiffLineKind.Added && line.Text == "prog\r100%" && line.NewLineNumber == 2);
        Assert.Equal(4, hunk.Lines.Count); // hunk 头 + 上下文 + 删 + 增:裸 \r 没有多切出任何行
    }

    [Fact]
    public void ToSideBySideRows_NoNewlineNotice_FollowsPairedRows_NotPrecedesThem()
    {
        var output = string.Join('\n',
            "@@ -1,2 +1,2 @@",
            " a",
            "-b",
            "\\ No newline at end of file",
            "+c",
            "\\ No newline at end of file");

        var rows = GitDiffParser.Parse(output, "f.txt").ToSideBySideRows();

        // 旧实现:提示行先于 b/c 输出,替换被拆成 (b|) 与 (|c) 两行并夹着提示。
        var pairIndex = rows.ToList().FindIndex(row => row.OldText == "b" && row.NewText == "c");
        Assert.True(pairIndex >= 0, "b→c 必须是同一行的并排替换");
        Assert.All(rows.Skip(pairIndex + 1), row => Assert.Equal(GitDiffLineKind.Notice, row.OldKind));
        Assert.Equal(2, rows.Count(row => row.OldKind == GitDiffLineKind.Notice));
        Assert.DoesNotContain(rows.Take(pairIndex), row => row.OldKind == GitDiffLineKind.Notice);
    }

    [Fact]
    public void SuppressBlankEmpty_BlankContextLine_KeepsLineNumbersAligned()
    {
        // diff.suppressBlankEmpty=true 时,空上下文行是完全空行(无前导空格)。
        var output = string.Join('\n',
            "@@ -1,4 +1,4 @@",
            " a",
            "",
            "-b",
            "+B",
            " c");

        var diff = GitDiffParser.Parse(output, "f.txt");
        var hunk = Assert.Single(diff.Hunks);
        Assert.Contains(hunk.Lines, line => line.Kind == GitDiffLineKind.Context && line.Text.Length == 0 && line.OldLineNumber == 2 && line.NewLineNumber == 2);
        Assert.Contains(hunk.Lines, line => line.Kind == GitDiffLineKind.Removed && line.Text == "b" && line.OldLineNumber == 3);
        Assert.Contains(hunk.Lines, line => line.Kind == GitDiffLineKind.Context && line.Text == "c" && line.OldLineNumber == 4 && line.NewLineNumber == 4);

        var parser = new GitDiffStreamParser("f.txt", false);
        var lines = output.Split('\n').SelectMany(parser.Accept).OfType<GitDiffLineEvent>().Select(e => e.Line).ToList();
        Assert.Equal(5, lines.Count);
        Assert.Equal(4, lines[^1].OldLineNumber);
        Assert.Equal(4, lines[^1].NewLineNumber);
    }}
