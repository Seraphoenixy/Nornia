using Nornia.Core.Interfaces;
using Nornia.Core.Models;
using Nornia.Core.Services;
using Nornia.Git.Parsing;
using System.Collections.Concurrent;
using System.Text;
using System.Text.RegularExpressions;
using System.Runtime.CompilerServices;

namespace Nornia.Git;

/// <summary>Git operations over the git CLI via <see cref="IProcessRunner"/>. Every command is
/// prefixed with <c>-C &lt;repositoryPath&gt;</c> so the caller never needs to change the process
/// working directory.</summary>
public sealed partial class GitService(IProcessRunner processRunner) : IGitService
{
    private const string GitExecutable = "git";

    // The diff viewer folds unchanged runs down to a small visible window. Git must therefore
    // return more than its default three context lines; otherwise the projection has nothing
    // foldable to work with. Keep this value in sync for display and hunk-application reads so
    // the hunk header/counts passed back by the viewer identify the same patch.
    private const int DiffReviewContextLines = 20;

    /// <summary>NUL-byte probe window for classifying an untracked worktree file as binary — the
    /// same head size the read-only preview decoder uses (BOM-less files with a NUL in the head
    /// are binary; UTF-16/32 text is caught by its NULs before any BOM logic applies).</summary>
    private const int BinaryProbeLength = 4096;

    /// <summary>Upper bound for a single <c>git status</c> stdout capture. The cap bounds memory and
    /// the truncation flag lets the caller degrade instead of buffering unbounded output. Sized so a
    /// full <see cref="StatusMaximumEntries"/> read always fits (a generous ~1.6 KB per record), while
    /// a pathological working tree (hundreds of thousands of untracked files) is cut off and its
    /// <c>git status</c> terminated instead of drained.</summary>
    internal const int StatusMaximumOutputBytes = 16 * 1024 * 1024;

    /// <summary>Entry cap for one status parse (VS Code's statusLimit). Beyond it
    /// <see cref="GitRepositoryStatus.Truncated"/> is set and the UI degrades gracefully.</summary>
    public const int StatusMaximumEntries = GitStatusParser.DefaultMaxEntries;

    /// <summary>Disables git's optional index-lock side effects for read-only commands (VS Code sets
    /// the same environment for <c>git status</c>): without it a read pass writes the index stat
    /// cache back to disk, causing I/O and self-triggering the file watcher.</summary>
    internal static readonly IReadOnlyDictionary<string, string> OptionalLocksDisabled =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["GIT_OPTIONAL_LOCKS"] = "0" };

    /// <summary>Index-resident caches (untracked cache) that a status read may maintain. Passed only
    /// together with an index write-back: without the write-back git cannot persist what it
    /// computed, so requesting the cache would be a no-op. No daemon is involved — the untracked
    /// cache lives inside <c>.git/index</c>.</summary>
    internal static readonly string[] IndexCacheArguments = ["-c", "core.untrackedCache=true"];

    /// <summary>Opt-in file-system monitor (<c>git.fsmonitor</c> setting). Git starts a background
    /// monitor daemon per repository, which is why it is never enabled implicitly.</summary>
    internal static readonly string[] FileSystemMonitorArguments = ["-c", "core.fsmonitor=true"];

    // Read-only Git commands use a small shared pool per repository. Writes remain exclusive and
    // wait for every read to finish, so the safety invariant is preserved without making the full
    // Git page pay the sum of status + branch + log + stash command durations.
    private readonly ConcurrentDictionary<string, RepositoryExecutionGate> _repositoryGates = new(StringComparer.OrdinalIgnoreCase);

    private RepositoryExecutionGate RepositoryGate(string repositoryPath) =>
        _repositoryGates.GetOrAdd(Path.GetFullPath(repositoryPath), _ => new RepositoryExecutionGate());

    public Task<GitRepositoryStatus> GetStatusAsync(
        string repositoryPath,
        CancellationToken cancellationToken = default,
        bool includeAllUntracked = true) =>
        GetStatusCoreAsync(
            repositoryPath,
            cancellationToken,
            new GitStatusReadOptions(StatusMaximumEntries, includeAllUntracked));

    /// <summary>Status read with an explicit entry cap (the Desktop workbench feeds this from the
    /// <c>git.statusLimit</c> setting). The cap is clamped to <see cref="StatusMaximumEntries"/>: a
    /// smaller value degrades earlier, a larger one never exceeds the bound the UI is designed for.</summary>
    public Task<GitRepositoryStatus> GetStatusAsync(
        string repositoryPath,
        int maximumEntries,
        CancellationToken cancellationToken = default) =>
        GetStatusCoreAsync(
            repositoryPath,
            cancellationToken,
            new GitStatusReadOptions(maximumEntries, IncludeAllUntracked: true));

    /// <summary>Full status read: entry cap, untracked mode and the index write-back / fsmonitor
    /// policy all come from <paramref name="options"/>. The cap never bounds git's own work (the
    /// index refresh is O(tracked files) either way) — only the retained entries.</summary>
    public Task<GitRepositoryStatus> GetStatusAsync(
        string repositoryPath,
        GitStatusReadOptions options,
        CancellationToken cancellationToken = default) =>
        GetStatusCoreAsync(repositoryPath, cancellationToken, options);

    private async Task<GitRepositoryStatus> GetStatusCoreAsync(
        string repositoryPath,
        CancellationToken cancellationToken,
        GitStatusReadOptions options)
    {
        var untrackedMode = options.IncludeAllUntracked ? "all" : "normal";
        var maxEntries = Math.Clamp(options.MaximumEntries, 1, StatusMaximumEntries);
        var arguments = new List<string>();
        if (options.AllowIndexWriteBack)
        {
            arguments.AddRange(IndexCacheArguments);
        }

        if (options.EnableFileSystemMonitor)
        {
            arguments.AddRange(FileSystemMonitorArguments);
        }

        arguments.AddRange(["status", "--porcelain=v2", "--branch", "-z", $"--untracked-files={untrackedMode}"]);
        // G11: 有界读取 —— 保留前缀达到上限就终止 git status,不再排空整段输出;
        // 解析与建模在 ConfigureAwait(false) 之后回到线程池,不占用调用方(dispatcher)线程。
        var result = await RunGitBoundedAsync(
            repositoryPath,
            arguments,
            cancellationToken,
            allowFailure: true,
            maximumOutputBytes: StatusMaximumOutputBytes,
            allowIndexWriteBack: options.AllowIndexWriteBack).ConfigureAwait(false);
        // A stopped-at-limit run reports the kill's exit code, not 0: the retained prefix is the
        // agreed partial result, so truncation is treated as success here by design.
        return result.IsSuccess || result.OutputTruncated
            ? GitStatusParser.Parse(result.StandardOutput, maxEntries)
            : GitRepositoryStatus.NotARepository;
    }

    /// <summary>Creates local Git metadata only. Branch naming remains controlled by the user's
    /// Git configuration; no files are staged and no remote is added.</summary>
    public async Task InitializeRepositoryAsync(string repositoryPath, CancellationToken cancellationToken = default)
    {
        await RunGitAsync(repositoryPath, ["init"], cancellationToken);
    }

    public async Task<GitFileDiff?> GetDiffAsync(
        string repositoryPath,
        string path,
        bool staged,
        bool isUntracked = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        return await CollectDiffAsync(StreamDiffAsync(repositoryPath, path, staged, cancellationToken: cancellationToken), cancellationToken);
    }

    public async Task<string> GetDiffRevisionAsync(
        string repositoryPath,
        string path,
        bool staged,
        bool isUntracked = false,
        CancellationToken cancellationToken = default) =>
        await GetDiffRevisionWithBlobsAsync(repositoryPath, path, staged, isUntracked, null, null, cancellationToken);

    /// <summary>Diff-revision identity that reuses the porcelain v2 blob ids captured by the status
    /// parser (G6): a staged change needs 0 git processes (HEAD blob + index blob are in the record),
    /// an unstaged change keeps the single worktree <c>hash-object</c>, and untracked the same —
    /// instead of the previous 3 processes (<c>hash-object</c> + <c>rev-parse</c> + <c>ls-files</c>).
    /// When <paramref name="headBlobId"/>/<paramref name="indexBlobId"/> are absent (e.g. record kinds
    /// without them, or callers without a status record) the missing pieces fall back to the
    /// corresponding git query.</summary>
    public async Task<string> GetDiffRevisionWithBlobsAsync(
        string repositoryPath,
        string path,
        bool staged,
        bool isUntracked,
        string? headBlobId,
        string? indexBlobId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        var worktree = isUntracked || !staged
            ? await ReadWorkingTreeObjectAsync(repositoryPath, path, cancellationToken)
            : "<not-used>";
        if (isUntracked)
        {
            return $"untracked|{worktree}";
        }

        if (staged)
        {
            // Staged identity: HEAD blob + index blob. Both are carried by the status record for
            // ordinary ('1') changes — reused here with zero extra processes.
            var head = headBlobId is { Length: > 0 }
                ? headBlobId
                : await ReadGitObjectAsync(repositoryPath, ["rev-parse", "--verify", $"HEAD:{path}"], cancellationToken);
            var index = indexBlobId is { Length: > 0 }
                ? indexBlobId
                : await ReadGitObjectAsync(repositoryPath, ["ls-files", "-s", "--", path], cancellationToken);
            return $"staged|{head}|{index}";
        }

        // Unstaged identity: index blob (reused from the status record when present) + worktree
        // hash — the HEAD blob is not part of the identity, so it is never queried here.
        var unstagedIndex = indexBlobId is { Length: > 0 }
            ? indexBlobId
            : await ReadGitObjectAsync(repositoryPath, ["ls-files", "-s", "--", path], cancellationToken);
        return $"worktree|{unstagedIndex}|{worktree}";
    }

    /// <summary>所有读 diff 的命令共用的稳定选项:用户的 git 配置不得改变输出格式。
    /// <c>color.ui=always</c> 会往内容里混入 ANSI 转义;<c>diff.noprefix</c>/<c>diff.mnemonicPrefix</c>
    /// 会去掉或改写 a/ b/ 前缀,导致旧路径解析出错,更会让喂给 <c>git apply</c> 的块补丁因路径前缀
    /// 不符而应用失败(暂存/还原块)。命令行选项优先于配置。</summary>
    private static readonly string[] StableDiffOptions = ["--no-ext-diff", "--no-color", "--src-prefix=a/", "--dst-prefix=b/"];
    public async IAsyncEnumerable<GitDiffEvent> StreamDiffAsync(
        string repositoryPath,
        string path,
        bool staged,
        bool isUntracked = false,
        int maximumLines = 500_000,
        bool ignoreWhitespaceEndOfLine = false,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (isUntracked)
        {
            var fullPath = Path.Combine(repositoryPath, path);
            if (!File.Exists(fullPath))
            {
                yield return new GitDiffMetadataEvent(path, null, staged, false, true);
                yield return new GitDiffCompletedEvent(0, false);
                yield break;
            }

            await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 64 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            // NUL probe: fill the head in a loop — a single ReadAsync may return a partial
            // buffer whose zero-filled tail would misclassify a text file as binary.
            var head = new byte[Math.Min(BinaryProbeLength, stream.Length)];
            var filled = 0;
            while (filled < head.Length)
            {
                var read = await stream.ReadAsync(head.AsMemory(filled), cancellationToken).ConfigureAwait(false);
                if (read == 0) break;
                filled += read;
            }
            var isBinary = head.AsSpan(0, filled).Contains((byte)0);
            yield return new GitDiffMetadataEvent(path, null, staged, isBinary, true);
            if (isBinary) { yield return new GitDiffCompletedEvent(0, false); yield break; }
            stream.Position = 0;
            // The old 4 KB head probe classified the whole file from its first bytes: a legacy
            // GBK file with a long ASCII head was misread as UTF-8 and its later Chinese garbled.
            // Validate the entire content instead (same strategy as the read-only preview decoder).
            var (encoding, bomLength) = await DetectFileEncodingAsync(stream, cancellationToken).ConfigureAwait(false);
            if (bomLength > 0) stream.Position = bomLength;
            using var reader = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: false, 64 * 1024, leaveOpen: false);
            yield return new GitDiffHunkEvent(0, 0, 1, (int)Math.Min(int.MaxValue, stream.Length), "@@ -0,0 +1 @@");
            var lineNumber = 0;
            while (await reader.ReadLineAsync(cancellationToken).ConfigureAwait(false) is { } line)
            {
                if (++lineNumber > maximumLines) { yield return new GitDiffCompletedEvent(0, true); yield break; }
                yield return new GitDiffLineEvent(new GitDiffLine(GitDiffLineKind.Added, null, lineNumber, line));
            }
            yield return new GitDiffCompletedEvent(0, false);
            yield break;
        }

        var arguments = new List<string> { "-C", repositoryPath, "diff" };
        if (staged) arguments.Add("--cached");
        arguments.AddRange(StableDiffOptions);
        if (ignoreWhitespaceEndOfLine) arguments.Add("--ignore-space-at-eol");
        arguments.Add($"--unified={DiffReviewContextLines}");
        arguments.Add("--");
        arguments.Add(path);
        var parser = new GitDiffStreamParser(path, staged);
        ProcessStreamEvent? completion = null;
        var error = new StringBuilder();
        // `git diff` reads the index, so it must not overlap another command's write pass for the
        // same repository (same per-repository gate as RunGitAsync).
        using (await RepositoryGate(repositoryPath).EnterAsync(readOnly: true, cancellationToken).ConfigureAwait(false))
        {
            // Diff content lines carry the file's raw bytes; a legacy GBK/ANSI file garbles under
            // the fixed UTF-8 decode, so this goes through the strict-UTF-8→GB18030 fallback.
            await foreach (var item in processRunner.StreamLinesWithTextFallbackAsync(GitExecutable, arguments, maximumLines, OptionalLocksDisabled, cancellationToken).ConfigureAwait(false))
            {
                if (item.IsCompleted) { completion = item; break; }
                if (item.IsError)
                {
                    if (error.Length < 4096) error.AppendLine(item.Text);
                    continue;
                }
                foreach (var parsed in parser.Accept(item.Text ?? string.Empty)) yield return parsed;
            }
        }

        yield return parser.Metadata;
        yield return new GitDiffCompletedEvent(completion?.ExitCode ?? -1, completion?.OutputLimitReached == true, error.Length == 0 ? null : error.ToString());
    }

    /// <summary>Whole-content encoding decision for an untracked worktree file. A UTF-8 BOM is an
    /// authoritative declaration (decode as UTF-8, replacement-tolerant); otherwise the stream is
    /// scanned as strict UTF-8 in 64 KB chunks with carry-over across boundaries, stopping at the
    /// first invalid sequence — legacy GBK content then decodes as GB18030. Memory stays constant:
    /// the file is scanned, never buffered whole.</summary>
    private static async Task<(Encoding Encoding, int BomLength)> DetectFileEncodingAsync(FileStream stream, CancellationToken cancellationToken)
    {
        var bomHead = new byte[3];
        var bomRead = 0;
        while (bomRead < bomHead.Length)
        {
            var read = await stream.ReadAsync(bomHead.AsMemory(bomRead), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            bomRead += read;
        }

        var bomLength = bomRead == 3 ? TextEncodingDetector.Utf8BomLength(bomHead) : 0;
        if (bomLength > 0)
        {
            return (TextEncodingDetector.Utf8Replacement, bomLength);
        }

        stream.Position = 0;
        var isStrictUtf8 = true;
        byte[] carry = [];
        var chunk = new byte[64 * 1024];
        while (isStrictUtf8)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(), cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            isStrictUtf8 = TextEncodingDetector.IsStrictUtf8Chunk(chunk.AsSpan(0, read), carry, out carry);
        }

        stream.Position = 0;
        return (isStrictUtf8 ? TextEncodingDetector.Utf8Strict : TextEncodingDetector.Gb18030, 0);
    }

    public async Task<string> GetRawDiffAsync(
        string repositoryPath,
        bool staged,
        IReadOnlyList<string>? paths = null,
        CancellationToken cancellationToken = default)
    {
        var arguments = new List<string> { "diff" };
        if (staged)
        {
            arguments.Add("--cached");
        }

        arguments.AddRange(StableDiffOptions);
        arguments.Add($"--unified={DiffReviewContextLines}");
        if (paths is { Count: > 0 })
        {
            arguments.Add("--");
            arguments.AddRange(paths);
        }

        var result = await RunGitAsync(repositoryPath, arguments, cancellationToken: cancellationToken, readOnly: true);
        return result.StandardOutput;
    }

    /// <summary>Like <see cref="GetRawDiffAsync"/> but returns the diff as raw bytes: content
    /// lines carry the file's original encoding, and only byte-exact content can be fed back to
    /// <c>git apply</c> for legacy-encoded files (ApplyHunkAsync).</summary>
    private async Task<byte[]> GetRawDiffBytesAsync(
        string repositoryPath,
        bool staged,
        IReadOnlyList<string> paths,
        CancellationToken cancellationToken)
    {
        var arguments = new List<string> { "diff" };
        if (staged)
        {
            arguments.Add("--cached");
        }

        arguments.AddRange(StableDiffOptions);
        arguments.Add($"--unified={DiffReviewContextLines}");
        if (paths is { Count: > 0 })
        {
            arguments.Add("--");
            arguments.AddRange(paths);
        }

        var result = await RunGitRawAsync(repositoryPath, arguments, cancellationToken, readOnly: true).ConfigureAwait(false);
        return result.StandardOutput;
    }

    public async Task ApplyHunkAsync(
        string repositoryPath,
        string path,
        bool staged,
        GitDiffHunk hunk,
        GitHunkOperation operation,
        int? blockOrdinal = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(hunk);

        if (operation == GitHunkOperation.Stage && staged)
        {
            throw new GitOperationException("暂存块只能作用于未暂存 Diff。");
        }

        if (operation == GitHunkOperation.Unstage && !staged)
        {
            throw new GitOperationException("取消暂存块只能作用于已暂存 Diff。");
        }

        if (operation == GitHunkOperation.Restore && staged)
        {
            throw new GitOperationException("还原块只能作用于未暂存 Diff。");
        }

        // Re-read the raw patch immediately before applying. The tab is a review surface and can
        // be stale after an external edit or another Git operation; coordinates and header must
        // still identify the same hunk before anything is mutated. The diff is kept as raw
        // bytes end to end: legacy-encoded (GBK/ANSI) content lines must reach `git apply`
        // byte-identical, so re-encoding them through a text codec here would corrupt the
        // context and the hunk could no longer be located.
        var raw = await GetRawDiffBytesAsync(repositoryPath, staged, [path], cancellationToken).ConfigureAwait(false);
        var patch = SelectHunkPatchBytes(raw, hunk, operation, blockOrdinal);
        if (patch is null)
        {
            throw new GitOperationException("当前文件的 Diff 已发生变化，无法安全定位该块；请刷新后重试。");
        }

        var patchPath = Path.Combine(Path.GetTempPath(), $"nornia-hunk-{Guid.NewGuid():N}.patch");
        try
        {
            await File.WriteAllBytesAsync(patchPath, patch, cancellationToken).ConfigureAwait(false);
            var arguments = new List<string> { "apply" };
            if (operation is GitHunkOperation.Stage or GitHunkOperation.Unstage)
            {
                arguments.Add("--cached");
            }

            if (operation is GitHunkOperation.Unstage or GitHunkOperation.Restore)
            {
                arguments.Add("--reverse");
            }

            // A partial hunk can be applied while the same file still has other local hunks.
            // On Windows the index/worktree line-ending representation may differ even though
            // the displayed context is identical; ignore only whitespace while locating context.
            arguments.AddRange(["--recount", "--ignore-space-change", "--whitespace=nowarn", patchPath]);
            await RunGitAsync(repositoryPath, arguments, cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try { File.Delete(patchPath); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    /// <summary>Selects one hunk's patch region from a raw (undecoded) unified diff and returns
    /// the original bytes — legacy-encoded (GBK/ANSI) content lines pass through byte-identical
    /// so <c>git apply</c> matches the file's actual bytes. Structure decisions (hunk header,
    /// diff header, index line) are made on the ASCII markers; the hunk header's text comparison
    /// decodes that single line with the same strict-UTF-8→GB18030 strategy the diff view uses,
    /// so a legacy-encoded header still matches the tab's properly decoded header.</summary>
    private static byte[]? SelectHunkPatchBytes(byte[] raw, GitDiffHunk target, GitHunkOperation operation, int? blockOrdinal = null)
    {
        if (raw.Length == 0)
        {
            return null;
        }

        // Line starts: offset 0 plus the byte after every '\n'. Line k spans
        // [lineStarts[k], nextStart) and its trailing '\n' (when present) is the last byte of
        // that span, so line content never contains a separator.
        var lineStarts = new List<int> { 0 };
        for (var i = 0; i < raw.Length; i++)
        {
            if (raw[i] == (byte)'\n')
            {
                lineStarts.Add(i + 1);
            }
        }

        var hunkStart = -1;
        for (var index = 0; index < lineStarts.Count; index++)
        {
            var line = Line(raw, lineStarts, index);
            if (line.Length == 0 || line[0] != (byte)'@')
            {
                continue;
            }

            var headerText = DecodeLineForComparison(line);
            if (!TryParseHunkHeader(headerText, out var oldStart, out var oldCount, out var newStart, out var newCount))
            {
                continue;
            }

            if (oldStart == target.OldStart
                && oldCount == target.OldCount
                && newStart == target.NewStart
                && newCount == target.NewCount
                && (string.IsNullOrEmpty(target.Header) || string.Equals(headerText, target.Header, StringComparison.Ordinal)))
            {
                hunkStart = index;
                break;
            }
        }

        if (hunkStart < 0)
        {
            return null;
        }

        var patchStart = -1;
        for (var index = 0; index < lineStarts.Count; index++)
        {
            var line = Line(raw, lineStarts, index);
            if (line.StartsWith(DiffGitPrefix) || line.StartsWith(DashDashPrefix))
            {
                patchStart = index;
                break;
            }
        }

        if (patchStart < 0 || patchStart > hunkStart)
        {
            return null;
        }

        var end = hunkStart + 1;
        while (end < lineStarts.Count
               && !Line(raw, lineStarts, end).StartsWith(HunkPrefix)
               && !Line(raw, lineStarts, end).StartsWith(DiffGitPrefix))
        {
            end++;
        }

        // A trailing synthetic empty line (the one after Git's final newline) is not a blank
        // context line — real blank context lines start with a space — and keeping it makes
        // --recount reject the selected hunk as having one extra line.
        while (end > hunkStart + 1 && Line(raw, lineStarts, end - 1).IsEmpty)
        {
            end--;
        }

        // Narrow the hunk to one contiguous changed block (git merges nearby edits into a single
        // hunk; block-level apply is what lets the user stage one of them without the other).
        // The sibling blocks' +/- lines CANNOT simply be dropped: the pre/post image around the
        // dropped region must still match the apply target. For a forward apply the sibling's
        // '-' lines exist in the target, so they become context (' ') lines and the '+' lines
        // are dropped; for a reverse apply it is mirrored ('+' → context, '-' → dropped).
        var narrowed = blockOrdinal is { } ordinal
            ? SelectBlockNarrowing(raw, lineStarts, hunkStart + 1, end, ordinal,
                reverse: operation is GitHunkOperation.Unstage or GitHunkOperation.Restore)
            : null;
        if (narrowed is null && blockOrdinal is not null)
        {
            // 块序号超出当前 diff 的变更块数:hunk 内容与悬停快照已不一致,按不可定位处理。
            return null;
        }

        // The index line contains blob ids for the complete file. It is not valid metadata for
        // a patch that intentionally contains only one hunk: when another hunk is left unstaged,
        // Git can reject the otherwise matching partial patch at its target line. Keep the full
        // diff/path headers and remove only this whole-file identity line.
        using var patch = new MemoryStream();
        for (var index = patchStart; index < end; index++)
        {
            var line = Line(raw, lineStarts, index);
            if (index > patchStart && narrowed?.Dropped.Contains(index) == true)
            {
                continue;
            }

            if (index > patchStart && line.StartsWith(IndexPrefix))
            {
                continue;
            }

            if (narrowed?.Converted.Contains(index) == true)
            {
                // 兄弟块行转上下文:保留原内容字节,标记改为 ' '。
                patch.WriteByte((byte)' ');
                patch.Write(line[1..]);
            }
            else
            {
                patch.Write(line);
            }

            if (index + 1 < lineStarts.Count)
            {
                patch.WriteByte((byte)'\n'); // the original separator
            }
        }

        if (patch.Length == 0 || patch.GetBuffer()[(int)patch.Length - 1] != (byte)'\n')
        {
            patch.WriteByte((byte)'\n');
        }

        return patch.ToArray();
    }

    /// <summary>The raw byte span of diff line <paramref name="index"/> without its trailing
    /// '\n' (the separator itself is never part of the span). Shared by hunk selection and
    /// block filtering so both walk the diff with identical line semantics.</summary>
    private static ReadOnlySpan<byte> Line(byte[] data, List<int> starts, int index)
    {
        var start = starts[index];
        var end = index + 1 < starts.Count ? starts[index + 1] - 1 : data.Length;
        return data[start..end];
    }

    /// <summary>Computes the hunk-body line edits that narrow a patch to one contiguous changed
    /// block: the <paramref name="blockOrdinal"/>-th maximal +/- run stays as-is, and sibling
    /// runs are neutralized so the patch's pre/post image still matches the apply target. For a
    /// forward apply the sibling's '-' lines exist in the target (the index), so they become
    /// context lines while the '+' lines are dropped; for a reverse apply it is mirrored.
    /// A '\' notice is dropped exactly when the +/- line it annotates was dropped. Returns null
    /// when the ordinal exceeds the hunk's block count (the review snapshot no longer matches
    /// the fresh diff).</summary>
    private static (HashSet<int> Dropped, HashSet<int> Converted)? SelectBlockNarrowing(
        byte[] data, List<int> starts, int bodyStart, int bodyEnd, int blockOrdinal, bool reverse)
    {
        var runOfLine = new int[bodyEnd - bodyStart];
        var runCount = -1;
        var previousWasChange = false;
        for (var index = bodyStart; index < bodyEnd; index++)
        {
            var line = Line(data, starts, index);
            var isChange = line.Length > 0 && (line[0] == (byte)'+' || line[0] == (byte)'-');
            if (isChange && !previousWasChange)
            {
                runCount++;
            }

            runOfLine[index - bodyStart] = isChange ? runCount : -1;
            previousWasChange = isChange;
        }

        if (blockOrdinal < 0 || blockOrdinal > runCount)
        {
            return null;
        }

        var dropped = new HashSet<int>();
        var converted = new HashSet<int>();
        for (var index = bodyStart; index < bodyEnd; index++)
        {
            var line = Line(data, starts, index);
            var run = runOfLine[index - bodyStart];
            if (run >= 0)
            {
                if (run == blockOrdinal)
                {
                    continue;
                }

                var isMinus = line[0] == (byte)'-';
                // 正向:目标内容是 pre-image('-' 行存在)→ '-' 转上下文;反向镜像。
                if (reverse ? !isMinus : isMinus)
                {
                    converted.Add(index);
                }
                else
                {
                    dropped.Add(index);
                }
            }
            else if (line.Length > 0 && line[0] == (byte)'\\' && dropped.Contains(index - 1))
            {
                dropped.Add(index);
            }
        }

        return (dropped, converted);
    }

    /// <summary>Decodes one diff line for text comparison, stripping a trailing CR. Uses the same
    /// strict-UTF-8→GB18030 strategy as the diff view so a legacy-encoded header still matches
    /// the tab's properly decoded header; pure ASCII lines (the common case) decode identically
    /// either way.</summary>
    private static string DecodeLineForComparison(ReadOnlySpan<byte> line)
    {
        if (line.Length > 0 && line[^1] == (byte)'\r')
        {
            line = line[..^1];
        }

        return TextEncodingDetector.IsStrictUtf8(line)
            ? TextEncodingDetector.Utf8Strict.GetString(line)
            : TextEncodingDetector.Gb18030.GetString(line);
    }

    private static bool TryParseHunkHeader(
        string line,
        out int oldStart,
        out int oldCount,
        out int newStart,
        out int newCount)
    {
        var match = HunkHeaderRegex().Match(line);
        if (!match.Success
            || !int.TryParse(match.Groups["oldStart"].Value, out oldStart)
            || !int.TryParse(match.Groups["newStart"].Value, out newStart))
        {
            oldStart = oldCount = newStart = newCount = 0;
            return false;
        }

        oldCount = match.Groups["oldCount"].Success && int.TryParse(match.Groups["oldCount"].Value, out var parsedOldCount)
            ? parsedOldCount
            : 1;
        newCount = match.Groups["newCount"].Success && int.TryParse(match.Groups["newCount"].Value, out var parsedNewCount)
            ? parsedNewCount
            : 1;
        return true;
    }

    public Task StageAsync(string repositoryPath, IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default)
    {
        if (paths.Count == 0)
        {
            return RunGitAsync(repositoryPath, ["add", "--all"], cancellationToken: cancellationToken);
        }

        return RunPathChunkedAsync(repositoryPath, ["add"], paths, cancellationToken);
    }

    public async Task UnstageAsync(string repositoryPath, IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default)
    {
        // `git restore --staged` restores the index from HEAD. A repository created by `git init`
        // has an unborn HEAD until its first commit, so newly-added files must instead be removed
        // from the index while preserving their worktree copies.
        if (!await HasHeadAsync(repositoryPath, cancellationToken))
        {
            if (paths.Count == 0)
            {
                await RunGitAsync(repositoryPath, ["rm", "--cached", "-r", "--", "."], cancellationToken: cancellationToken);
                return;
            }

            await RunPathChunkedAsync(repositoryPath, ["rm", "--cached"], paths, cancellationToken);
            return;
        }

        if (paths.Count == 0)
        {
            await RunGitAsync(repositoryPath, ["restore", "--staged", "--", "."], cancellationToken: cancellationToken);
            return;
        }

        await RunPathChunkedAsync(repositoryPath, ["restore", "--staged"], paths, cancellationToken);
    }

    /// <summary>Checks whether the current branch has a commit. An unborn branch is a valid Git
    /// repository but cannot supply HEAD as the source for restore/reset operations.</summary>
    private async Task<bool> HasHeadAsync(string repositoryPath, CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(repositoryPath, ["rev-parse", "--verify", "--quiet", "HEAD"],
            cancellationToken, allowFailure: true, readOnly: true);
        return result.IsSuccess && !string.IsNullOrWhiteSpace(result.StandardOutput);
    }

    public async Task DiscardAsync(string repositoryPath, IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default)
    {
        IReadOnlyCollection<string> tracked;
        IReadOnlyCollection<string> untracked;

        if (paths.Count == 0)
        {
            // "Discard everything" only needs the untracked set (the tracked side is restored with a
            // single `restore ... -- .`). A full `git status` here would repeat the O(tracked files)
            // index refresh the view model performs right after this call — one user action paid two
            // whole-repository scans. `ls-files --others` reads the index without refreshing it.
            tracked = []; // restore everything below
            untracked = await ListUntrackedPathsAsync(repositoryPath, cancellationToken);
        }
        else
        {
            var listed = await RunGitAsync(repositoryPath, ["ls-files", "-z", "--", .. paths], cancellationToken, allowFailure: true, readOnly: true);
            var listedSet = listed.IsSuccess
                ? listed.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal)
                : [];
            tracked = paths.Where(path => listedSet.Contains(path)).ToArray();
            untracked = paths.Where(path => !listedSet.Contains(path)).ToArray();
        }

        if (paths.Count == 0 || tracked.Count > 0)
        {
            if (tracked.Count == 0)
            {
                await RunGitAsync(repositoryPath, ["restore", "--staged", "--worktree", "--", "."], cancellationToken: cancellationToken);
            }
            else
            {
                await RunPathChunkedAsync(repositoryPath, ["restore", "--staged", "--worktree"], tracked, cancellationToken);
            }
        }

        foreach (var path in untracked)
        {
            var fullPath = Path.Combine(repositoryPath, path);
            try
            {
                if (File.Exists(fullPath))
                {
                    File.Delete(fullPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new GitOperationException($"Unable to discard untracked file '{path}': {ex.Message}", ex.Message);
            }
        }
    }

    public async Task DiscardUnstagedAsync(string repositoryPath, IReadOnlyCollection<string> paths, CancellationToken cancellationToken = default)
    {
        // 只还原工作区(不触碰暂存区):暂存内容必须显式"取消暂存"后再丢弃,不能让
        // 未暂存列表的"丢弃"直接抹掉已暂存内容。
        IReadOnlyCollection<string> tracked;
        IReadOnlyCollection<string> untracked;

        if (paths.Count == 0)
        {
            // 与 DiscardAsync 同理:"丢弃全部未暂存"不需要一次完整 status。已跟踪侧用一条
            // `restore --worktree -- .`(等价于原先按 status 列表逐路径还原),未跟踪侧用
            // `ls-files --others`(不刷新索引,不重复视图层紧接着要做的那次全库扫描)。
            await RunGitAsync(repositoryPath, ["restore", "--worktree", "--", "."], cancellationToken: cancellationToken);
            untracked = await ListUntrackedPathsAsync(repositoryPath, cancellationToken);
            tracked = [];
        }
        else
        {
            var listed = await RunGitAsync(repositoryPath, ["ls-files", "-z", "--", .. paths], cancellationToken, allowFailure: true, readOnly: true);
            var listedSet = listed.IsSuccess
                ? listed.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal)
                : [];
            tracked = paths.Where(path => listedSet.Contains(path)).ToArray();
            untracked = paths.Where(path => !listedSet.Contains(path)).ToArray();
        }

        if (tracked.Count > 0)
        {
            // git restore --worktree: 用暂存区内容还原工作区,已暂存的修改保持不动。
            await RunPathChunkedAsync(repositoryPath, ["restore", "--worktree"], tracked, cancellationToken);
        }

        foreach (var path in untracked)
        {
            var fullPath = Path.Combine(repositoryPath, path);
            try
            {
                if (File.Exists(fullPath))
                {
                    File.Delete(fullPath);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new GitOperationException($"Unable to discard untracked file '{path}': {ex.Message}", ex.Message);
            }
        }
    }

    /// <summary>Untracked, non-ignored worktree files (<c>ls-files --others --exclude-standard -z</c>).
    /// Unlike <c>git status</c> this never refreshes the index, so it does not cost one stat (and,
    /// for changed entries, one content hash) per TRACKED file — the mutation paths that only need
    /// the untracked set use this instead of a whole-repository status read.</summary>
    private async Task<IReadOnlyCollection<string>> ListUntrackedPathsAsync(string repositoryPath, CancellationToken cancellationToken)
    {
        var listed = await RunGitAsync(
            repositoryPath,
            ["ls-files", "--others", "--exclude-standard", "-z"],
            cancellationToken,
            allowFailure: true,
            readOnly: true);
        return listed.IsSuccess
            ? listed.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries)
            : [];
    }

    public async Task CommitAsync(string repositoryPath, string message, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(message);

        var stagedCheck = await RunGitAsync(repositoryPath, ["diff", "--cached", "--quiet"], cancellationToken, allowFailure: true, readOnly: true);
        if (!stagedCheck.IsSuccess && stagedCheck.ExitCode != 1)
        {
            throw GitOperationException.FromResult("git diff --cached", stagedCheck.StandardOutput, stagedCheck.StandardError);
        }

        if (stagedCheck.ExitCode == 0)
        {
            throw new GitOperationException("No staged changes to commit.");
        }

        await RunGitAsync(repositoryPath, ["commit", "-m", message], cancellationToken: cancellationToken);
    }

    public async Task<IReadOnlyList<GitCommitInfo>> GetLogAsync(string repositoryPath, int count = 30, CancellationToken cancellationToken = default)
    {
        // --topo-order 与 git log --graph 同序(父提交出现在其所有子提交之后):按提交日期排序会把
        // 其它分支的提交插进主线之中,泳道分配会把主线拆成多根线("一条分支多根线")。
        // --decorate=full 让 %D 输出完整 refname,供 GitLogParser 按 refs/heads|remotes 分类;
        // --shortstat 为每条提交追加文件/新增/删除行统计(悬浮窗短统计段)。
        var result = await RunGitAsync(
            repositoryPath,
            ["log", "-n", Math.Clamp(count, 1, 200).ToString(), "--topo-order", "--decorate=full", "--shortstat", $"--pretty=format:{GitLogParser.Format}"],
            cancellationToken: cancellationToken,
            allowFailure: true,
            readOnly: true);
        if (!result.IsSuccess)
        {
            // 全新 init 的分支尚无提交:git log 报 "does not have any commits yet"(旧版本为
            // "bad default revision 'HEAD'")。这是正常的空历史状态,不是读取失败。
            if (IsUnbornHeadError(result.StandardError))
            {
                return [];
            }

            throw GitOperationException.FromResult("git log", result.StandardOutput, result.StandardError);
        }

        return GitLogParser.Parse(result.StandardOutput);
    }

    private static bool IsUnbornHeadError(string standardError) =>
        standardError.Contains("does not have any commits yet", StringComparison.OrdinalIgnoreCase)
        || standardError.Contains("bad default revision", StringComparison.OrdinalIgnoreCase);

    public Task<IReadOnlyList<GitCommitInfo>> GetIncomingCommitsAsync(
        string repositoryPath, string upstreamReference, int count = 30, CancellationToken cancellationToken = default) =>
        GetRangeLogAsync(repositoryPath, $"HEAD..{upstreamReference}", count, cancellationToken);

    public async Task<IReadOnlyList<GitCommitInfo>> GetFileLogAsync(
        string repositoryPath, string path, int count = 50, int skip = 0, CancellationToken cancellationToken = default)
    {
        // --follow 跨重命名跟随;--skip 偏移分页(与 LoadMore 的累积语义一致)。
        var arguments = new List<string>
        {
            "log", "-n", Math.Clamp(count, 1, 200).ToString(),
            "--follow", "--topo-order", "--decorate=full", "--shortstat",
            $"--pretty=format:{GitLogParser.Format}",
        };
        if (skip > 0)
        {
            arguments.Add($"--skip={skip}");
        }

        arguments.Add("--");
        arguments.Add(path);
        var result = await RunGitAsync(repositoryPath, arguments, cancellationToken, allowFailure: true, readOnly: true);
        return result.IsSuccess ? GitLogParser.Parse(result.StandardOutput) : [];
    }

    public async Task<GitBlame> GetBlameAsync(string repositoryPath, string path, CancellationToken cancellationToken = default)
    {
        // 有界读取:超限即终止子进程,保留前缀并标记截断(超大文件的 porcelain 输出可能远超 16MB)。
        var result = await RunGitBoundedAsync(
            repositoryPath,
            ["blame", "--porcelain", "--", path],
            cancellationToken,
            allowFailure: true);
        if (!result.IsSuccess && !result.OutputTruncated)
        {
            return GitBlame.Empty;
        }

        var blame = GitBlameParser.Parse(result.StandardOutput);
        return result.OutputTruncated ? blame with { Truncated = true } : blame;
    }

    public Task<IReadOnlyList<GitCommitInfo>> GetOutgoingCommitsAsync(
        string repositoryPath, string upstreamReference, int count = 30, CancellationToken cancellationToken = default) =>
        GetRangeLogAsync(repositoryPath, $"{upstreamReference}..HEAD", count, cancellationToken);

    private async Task<IReadOnlyList<GitCommitInfo>> GetRangeLogAsync(
        string repositoryPath, string range, int count, CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(
            repositoryPath,
            ["log", "-n", Math.Clamp(count, 1, 200).ToString(), "--topo-order", "--decorate=full", "--shortstat", $"--pretty=format:{GitLogParser.Format}", range],
            cancellationToken,
            allowFailure: true,
            readOnly: true);
        return result.IsSuccess ? GitLogParser.Parse(result.StandardOutput) : [];
    }

    public async Task<IReadOnlyList<GitStashInfo>> GetStashesAsync(string repositoryPath, CancellationToken cancellationToken = default)
    {
        var result = await RunGitAsync(
            repositoryPath,
            ["stash", "list", "--format=%gd%x1f%s"],
            cancellationToken,
            allowFailure: true,
            readOnly: true);
        if (!result.IsSuccess)
        {
            return [];
        }

        var stashes = new List<GitStashInfo>();
        foreach (var line in result.StandardOutput.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = line.IndexOf('\x1f');
            if (separator <= 0)
            {
                continue;
            }

            var reference = line[..separator];
            var open = reference.IndexOf('{');
            var close = reference.IndexOf('}', open + 1);
            if (open < 0 || close <= open || !int.TryParse(reference[(open + 1)..close], out var index))
            {
                continue;
            }

            stashes.Add(new GitStashInfo(index, line[(separator + 1)..]));
        }

        return stashes;
    }

    public Task StashAsync(string repositoryPath, CancellationToken cancellationToken = default) =>
        RunGitAsync(repositoryPath, ["stash", "push", "--include-untracked"], cancellationToken: cancellationToken);

    public Task PopStashAsync(string repositoryPath, int index, CancellationToken cancellationToken = default) =>
        RunGitAsync(repositoryPath, ["stash", "pop", $"stash@{{{index}}}"], cancellationToken: cancellationToken);

    public Task DropStashAsync(string repositoryPath, int index, CancellationToken cancellationToken = default) =>
        RunGitAsync(repositoryPath, ["stash", "drop", $"stash@{{{index}}}"], cancellationToken: cancellationToken);

    public async Task<IReadOnlyList<GitBranchInfo>> GetBranchesAsync(string repositoryPath, CancellationToken cancellationToken = default)
    {
        var result = await RunGitAsync(
            repositoryPath,
            ["for-each-ref", "--format=%(refname:short)%09%(upstream:short)%09%(upstream:track)%09%(HEAD)%09%(objectname)%00", "refs/heads"],
            cancellationToken: cancellationToken,
            readOnly: true);

        var branches = new List<GitBranchInfo>();
        foreach (var record in result.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = record.Split('\t');
            if (fields.Length == 0 || string.IsNullOrWhiteSpace(fields[0]))
            {
                continue;
            }

            var (ahead, behind) = ParseTrack(fields.Length > 2 ? fields[2] : string.Empty);
            branches.Add(new GitBranchInfo(
                fields[0],
                IsCurrent: fields.Length > 3 && fields[3] == "*",
                fields.Length > 1 && !string.IsNullOrWhiteSpace(fields[1]) ? fields[1] : null,
                ahead,
                behind,
                IsRemote: false,
                fields.Length > 4 && !string.IsNullOrWhiteSpace(fields[4]) ? fields[4].Trim() : null));
        }

        return branches;
    }

    public async Task<IReadOnlyList<GitBranchInfo>> GetRemoteBranchesAsync(string repositoryPath, CancellationToken cancellationToken = default)
    {
        var result = await RunGitAsync(
            repositoryPath,
            ["for-each-ref", "--format=%(refname:short)%09%(objectname)%00", "refs/remotes"],
            cancellationToken: cancellationToken,
            allowFailure: true,
            readOnly: true);
        if (!result.IsSuccess)
        {
            return [];
        }

        var branches = new List<GitBranchInfo>();
        foreach (var record in result.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = record.Split('\t');
            if (fields.Length == 0 || string.IsNullOrWhiteSpace(fields[0]))
            {
                continue;
            }

            var name = fields[0].Trim();
            // refs/remotes/origin/HEAD 的 %(refname:short) 为 "origin"（不含 /HEAD），需按是否含 '/' 过滤；仅保留 origin/* 形式。
            if (!name.Contains('/'))
            {
                continue;
            }

            if (name.EndsWith("/HEAD", StringComparison.Ordinal))
            {
                continue;
            }

            branches.Add(new GitBranchInfo(
                name,
                IsCurrent: false,
                Upstream: null,
                AheadCount: 0,
                BehindCount: 0,
                IsRemote: true,
                TipHash: fields.Length > 1 && !string.IsNullOrWhiteSpace(fields[1]) ? fields[1].Trim() : null));
        }

        return branches;
    }

    public Task CreateBranchAsync(string repositoryPath, string branchName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branchName);
        return RunGitAsync(repositoryPath, ["checkout", "-b", branchName], cancellationToken: cancellationToken);
    }

    public Task SwitchBranchAsync(string repositoryPath, string branchName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(branchName);
        return RunGitAsync(repositoryPath, ["checkout", branchName], cancellationToken: cancellationToken);
    }

    public async Task<IReadOnlyList<GitTagInfo>> GetTagsAsync(string repositoryPath, CancellationToken cancellationToken = default)
    {
        var result = await RunGitAsync(
            repositoryPath,
            ["for-each-ref", "--format=%(refname:short)%09%(objectname)%09%(objecttype)%00", "refs/tags"],
            cancellationToken: cancellationToken,
            readOnly: true);

        var tags = new List<GitTagInfo>();
        foreach (var record in result.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = record.Split('\t');
            if (fields.Length == 0 || string.IsNullOrWhiteSpace(fields[0]))
            {
                continue;
            }

            tags.Add(new GitTagInfo(
                Name: fields[0].Trim(),
                TipHash: fields.Length > 1 && !string.IsNullOrWhiteSpace(fields[1]) ? fields[1].Trim() : null,
                IsAnnotated: fields.Length > 2 && fields[2].Trim() == "tag"));
        }

        return tags;
    }

    public Task CreateTagAsync(string repositoryPath, string tagName, bool annotate = false, string? message = null, string? targetRef = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tagName);
        var args = new List<string> { "tag" };
        if (annotate)
        {
            args.Add("-a");
            // Annotated tags without -m would open the editor and block; always pass a message.
            args.Add("-m");
            args.Add(string.IsNullOrWhiteSpace(message) ? string.Empty : message);
        }
        args.Add(tagName);
        if (!string.IsNullOrWhiteSpace(targetRef)) args.Add(targetRef);
        // Failure (e.g. tag already exists / invalid logger) throws and surfaces via RunAsync.
        return RunGitAsync(repositoryPath, args, cancellationToken: cancellationToken);
    }

    public Task DeleteTagAsync(string repositoryPath, string tagName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tagName);
        return RunGitAsync(repositoryPath, ["tag", "-d", tagName], cancellationToken: cancellationToken);
    }

    public Task PushTagAsync(string repositoryPath, string tagName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tagName);
        return RunGitAsync(repositoryPath, ["push", "origin", tagName], cancellationToken: cancellationToken);
    }

    public Task PushAllTagsAsync(string repositoryPath, CancellationToken cancellationToken = default) =>
        RunGitAsync(repositoryPath, ["push", "origin", "--tags"], cancellationToken: cancellationToken);

    public Task FetchTagsAsync(string repositoryPath, CancellationToken cancellationToken = default) =>
        RunGitAsync(repositoryPath, ["fetch", "--tags"], cancellationToken: cancellationToken);

    public Task CheckoutTagAsync(string repositoryPath, string tagName, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tagName);
        return RunGitAsync(repositoryPath, ["checkout", tagName], cancellationToken: cancellationToken);
    }

    public Task FetchAsync(string repositoryPath, CancellationToken cancellationToken = default) =>
        RunGitAsync(repositoryPath, ["fetch", "--prune"], cancellationToken: cancellationToken);

    public Task PullAsync(string repositoryPath, CancellationToken cancellationToken = default) =>
        PullAsync(repositoryPath, GitPullOptions.SafeDefault, cancellationToken);

    public async Task<GitPullResult> PullAsync(string repositoryPath, GitPullOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        var beforeHead = await ResolveHeadAsync(repositoryPath, cancellationToken);

        if (options.CheckFirst)
        {
            var fetchResult = await RunGitAsync(repositoryPath, ["fetch", "--prune"], cancellationToken, allowFailure: true);
            if (!fetchResult.IsSuccess)
            {
                return new GitPullResult(GitPullResultKind.Error, 0,
                    $"git fetch failed: {Truncate(fetchResult.StandardError ?? fetchResult.StandardOutput)}", []);
            }
        }

        var args = options.BuildArguments().ToList();
        var pullResult = await RunGitAsync(repositoryPath, args, cancellationToken, allowFailure: true);
        if (!pullResult.IsSuccess)
        {
            var stderr = pullResult.StandardError ?? string.Empty;
            var kind = stderr.Contains("Not possible to fast-forward", StringComparison.OrdinalIgnoreCase)
                       || stderr.Contains("Fast forward", StringComparison.OrdinalIgnoreCase)
                ? GitPullResultKind.RefusedFastForward
                : stderr.Contains("CONFLICT", StringComparison.Ordinal)
                    ? GitPullResultKind.MergeConflict
                    : GitPullResultKind.Error;
            return new GitPullResult(kind, 0, Truncate(stderr), []);
        }

        var afterHead = await ResolveHeadAsync(repositoryPath, cancellationToken);
        var commits = beforeHead is not null && afterHead is not null && beforeHead != afterHead
            ? await CountAddedCommitsAsync(repositoryPath, beforeHead, afterHead, cancellationToken)
            : 0;
        var paths = commits > 0
            ? await GetChangedPathsBetweenAsync(repositoryPath, beforeHead!, afterHead!, cancellationToken)
            : [];

        var stdout = pullResult.StandardOutput ?? string.Empty;
        var resultKind = commits == 0
            ? GitPullResultKind.AlreadyUpToDate
            : options.Rebase
                ? GitPullResultKind.Rebased
                : stdout.Contains("Merge made by", StringComparison.Ordinal)
                    ? GitPullResultKind.Merged
                    : GitPullResultKind.FastForwarded;

        return new GitPullResult(resultKind, commits, Truncate(stdout), paths);
    }

    public Task PushAsync(string repositoryPath, CancellationToken cancellationToken = default) =>
        PushAsync(repositoryPath, new GitPushOptions(), cancellationToken);

    public async Task PushAsync(string repositoryPath, GitPushOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        // The branch name used to be read out of a full `git status`, which pays the whole
        // repository's index refresh just to learn "HEAD -> name". Two cheap probes replace it and
        // the expensive read stays where it belongs (the view model's own refresh).
        var currentBranch = await ResolveCurrentBranchAsync(repositoryPath, cancellationToken);
        if (currentBranch is null)
        {
            throw new GitOperationException("Push requires a checked-out branch (detached HEAD cannot be pushed).");
        }

        if (currentBranch.Length == 0)
        {
            throw new GitOperationException("Not a git repository.");
        }

        var args = options.BuildArguments(currentBranch).ToList();
        await RunGitAsync(repositoryPath, args, cancellationToken: cancellationToken);
    }

    /// <summary>Current branch short name without a status read. Returns the branch name, an empty
    /// string when the path is not a git repository, or <see langword="null"/> for a detached HEAD
    /// (or an unborn branch), which is what push must refuse.</summary>
    private async Task<string?> ResolveCurrentBranchAsync(string repositoryPath, CancellationToken cancellationToken)
    {
        var head = await RunGitAsync(
            repositoryPath,
            ["rev-parse", "--abbrev-ref", "HEAD"],
            cancellationToken,
            allowFailure: true,
            readOnly: true);
        var branch = head.IsSuccess ? head.StandardOutput.Trim() : string.Empty;
        if (branch.Length > 0 && !string.Equals(branch, "HEAD", StringComparison.Ordinal))
        {
            return branch;
        }

        // Ambiguous failure (detached HEAD, unborn branch, or not a repository) — one extra cheap
        // probe only on this error path decides which message the caller gets.
        var inside = await RunGitAsync(
            repositoryPath,
            ["rev-parse", "--is-inside-work-tree"],
            cancellationToken,
            allowFailure: true,
            readOnly: true);
        return inside.IsSuccess && inside.StandardOutput.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)
            ? null
            : string.Empty;
    }

    private async Task<string?> ResolveHeadAsync(string repositoryPath, CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(repositoryPath, ["rev-parse", "--verify", "HEAD"], cancellationToken, allowFailure: true, readOnly: true);
        return result.IsSuccess ? result.StandardOutput.Trim() : null;
    }

    private async Task<int> CountAddedCommitsAsync(string repositoryPath, string from, string to, CancellationToken cancellationToken)
    {
        var range = $"{from}..{to}";
        var result = await RunGitAsync(repositoryPath, ["rev-list", "--count", range], cancellationToken, allowFailure: true, readOnly: true);
        return result.IsSuccess && int.TryParse(result.StandardOutput.Trim(), out var count) ? count : 0;
    }

    private async Task<IReadOnlyList<string>> GetChangedPathsBetweenAsync(string repositoryPath, string from, string to, CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(repositoryPath, ["diff", "--name-only", "-z", from, to], cancellationToken, allowFailure: true, readOnly: true);
        if (!result.IsSuccess) return [];
        return result.StandardOutput.Split('\0', StringSplitOptions.RemoveEmptyEntries).ToArray();
    }

    private static string Truncate(string value, int maxLen = 500) =>
        string.IsNullOrWhiteSpace(value) ? string.Empty
        : value.Length <= maxLen ? value
        : string.Concat(value.AsSpan(0, maxLen - 3), "...");

    public async Task<IReadOnlyList<GitFileChange>> GetCommitFilesAsync(string repositoryPath, string commitHash, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commitHash);
        // "A...B" 范围(同步折叠栏的合并视图,如 HEAD...origin/main)不能用 git show,走 diff;
        // 普通提交哈希保持 git show(该提交涉及的文件)。
        string[] arguments = commitHash.Contains("...")
            ? ["diff", "--name-status", "--format=", commitHash]
            : ["show", "--name-status", "--format=", commitHash];
        var result = await RunGitAsync(
            repositoryPath,
            arguments,
            cancellationToken: cancellationToken,
            readOnly: true);

        return ParseNameStatus(result.StandardOutput);
    }

    public async Task<IReadOnlyList<GitFileChange>> GetIncomingFilesAsync(
        string repositoryPath,
        string upstreamReference,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(upstreamReference);
        var result = await RunGitAsync(
            repositoryPath,
            ["diff", "--name-status", "--format=", $"HEAD...{upstreamReference}"],
            cancellationToken: cancellationToken,
            readOnly: true);

        return ParseNameStatus(result.StandardOutput);
    }

    public async Task<IReadOnlyList<GitFileChange>> GetOutgoingFilesAsync(
        string repositoryPath,
        string upstreamReference,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(upstreamReference);
        var result = await RunGitAsync(
            repositoryPath,
            ["diff", "--name-status", "--format=", $"{upstreamReference}...HEAD"],
            cancellationToken: cancellationToken,
            readOnly: true);

        return ParseNameStatus(result.StandardOutput);
    }

    /// <summary>name-status 输出的逐行解析(状态字母 + 路径;重命名行为 状态/新路径/原路径)。</summary>
    private static IReadOnlyList<GitFileChange> ParseNameStatus(string output)
    {
        var changes = new List<GitFileChange>();
        foreach (var line in output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
        {
            var fields = line.Split('\t');
            if (fields.Length < 2 || fields[0].Length == 0)
            {
                continue;
            }

            var status = GitChangeStatusExtensions.FromStatusLetter(fields[0][0]);
            if (status == GitChangeStatus.Unmodified)
            {
                continue;
            }

            changes.Add(new GitFileChange(
                fields[^1],
                status,
                GitChangeStatus.Unmodified,
                fields.Length > 2 ? fields[1] : null));
        }

        return changes;
    }

    public async Task<GitFileDiff?> GetCommitFileDiffAsync(string repositoryPath, string commitHash, string path, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        // "A...B" 形式的范围(如 HEAD...origin/main 的传入合并视图)不能用 git show,走 git diff;
        // 普通提交哈希保持 git show(单文件在该提交中的变化)。
        return await CollectDiffAsync(StreamCommitFileDiffAsync(repositoryPath, commitHash, path, cancellationToken: cancellationToken), cancellationToken);
    }

    public async Task<string?> GetFileContentAtSpecAsync(
        string repositoryPath,
        string gitSpec,
        string path,
        int maxBytes = 2 * 1024 * 1024,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(repositoryPath)
            || string.IsNullOrWhiteSpace(gitSpec)
            || string.IsNullOrWhiteSpace(path)
            || maxBytes <= 0)
        {
            return null;
        }

        var normalizedPath = path.Replace('\\', '/');
        var result = await RunGitAsync(
            repositoryPath,
            ["show", $"{gitSpec}:{normalizedPath}"],
            cancellationToken,
            allowFailure: true,
            readOnly: true,
            maximumOutputBytes: maxBytes).ConfigureAwait(false);
        if (!result.IsSuccess || result.OutputTruncated || result.StandardOutput.IndexOf('\0') >= 0)
        {
            return null;
        }

        return result.StandardOutput;
    }

    public async IAsyncEnumerable<GitDiffEvent> StreamCommitFileDiffAsync(
        string repositoryPath,
        string commitHash,
        string path,
        int maximumLines = 500_000,
        bool ignoreWhitespaceEndOfLine = false,
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(commitHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var whitespaceArgument = ignoreWhitespaceEndOfLine ? "--ignore-space-at-eol" : null;
        string[] diffArguments;
        if (commitHash.Contains("...")) diffArguments = whitespaceArgument is null
            ? ["diff", "--no-ext-diff", "--no-color", "--src-prefix=a/", "--dst-prefix=b/", $"--unified={DiffReviewContextLines}", commitHash, "--", path]
            : ["diff", "--no-ext-diff", "--no-color", "--src-prefix=a/", "--dst-prefix=b/", "--ignore-space-at-eol", $"--unified={DiffReviewContextLines}", commitHash, "--", path];
        else diffArguments = whitespaceArgument is null
            ? ["show", "--no-ext-diff", "--no-color", "--src-prefix=a/", "--dst-prefix=b/", $"--unified={DiffReviewContextLines}", "--format=", commitHash, "--", path]
            : ["show", "--no-ext-diff", "--no-color", "--src-prefix=a/", "--dst-prefix=b/", "--ignore-space-at-eol", $"--unified={DiffReviewContextLines}", "--format=", commitHash, "--", path];
        var arguments = new List<string> { "-C", repositoryPath };
        arguments.AddRange(diffArguments);
        var parser = new GitDiffStreamParser(path, false);
        ProcessStreamEvent? completion = null;
        var error = new StringBuilder();
        using (await RepositoryGate(repositoryPath).EnterAsync(readOnly: true, cancellationToken).ConfigureAwait(false))
        {
            // Same legacy-encoding fallback as StreamDiffAsync: diff content lines carry the
            // file's raw bytes and must not be fixed-decoded as UTF-8.
            await foreach (var item in processRunner.StreamLinesWithTextFallbackAsync(GitExecutable, arguments, maximumLines, OptionalLocksDisabled, cancellationToken).ConfigureAwait(false))
            {
                if (item.IsCompleted) { completion = item; break; }
                if (item.IsError) { if (error.Length < 4096) error.AppendLine(item.Text); continue; }
                foreach (var parsed in parser.Accept(item.Text ?? string.Empty)) yield return parsed;
            }
        }
        yield return parser.Metadata;
        yield return new GitDiffCompletedEvent(completion?.ExitCode ?? -1, completion?.OutputLimitReached == true, error.Length == 0 ? null : error.ToString());
    }

    private static async Task<GitFileDiff?> CollectDiffAsync(
        IAsyncEnumerable<GitDiffEvent> events,
        CancellationToken cancellationToken)
    {
        var hunks = new List<GitDiffHunk>();
        GitDiffHunkEvent? current = null;
        List<GitDiffLine>? lines = null;
        GitDiffMetadataEvent? metadata = null;
        await foreach (var item in events.WithCancellation(cancellationToken).ConfigureAwait(false))
        {
            switch (item)
            {
                case GitDiffMetadataEvent value:
                    metadata = value;
                    break;
                case GitDiffHunkEvent value:
                    Flush();
                    current = value;
                    lines = [new GitDiffLine(GitDiffLineKind.HunkHeader, null, null, value.Header)];
                    break;
                case GitDiffLineEvent value when lines is not null:
                    lines.Add(value.Line);
                    break;
                case GitDiffCompletedEvent { ExitCode: not 0 }:
                    return null;
            }
        }

        Flush();
        var hasMetadata = metadata is not null;
        metadata ??= new GitDiffMetadataEvent(string.Empty, null, false, false, false);
        return new GitFileDiff(metadata.Path, metadata.OldPath, metadata.IsStaged, metadata.IsBinary,
            metadata.IsNewFile, hunks, HasMetadata: hasMetadata);

        void Flush()
        {
            if (current is null || lines is null) return;
            hunks.Add(new GitDiffHunk(current.OldStart, current.OldCount, current.NewStart, current.NewCount, current.Header, lines));
            current = null;
            lines = null;
        }
    }

    private static (int Ahead, int Behind) ParseTrack(string track)
    {
        var match = TrackRegex().Match(track);
        if (!match.Success)
        {
            return (0, 0);
        }

        var ahead = match.Groups["ahead"].Success ? int.Parse(match.Groups["ahead"].Value) : 0;
        var behind = match.Groups["behind"].Success ? int.Parse(match.Groups["behind"].Value) : 0;
        return (ahead, behind);
    }

    [GeneratedRegex("\\[ahead (?<ahead>\\d+)(?:, behind (?<behind>\\d+))?\\]|\\[behind (?<behind>\\d+)\\]")]
    private static partial Regex TrackRegex();

    [GeneratedRegex("^@@ -(?<oldStart>\\d+)(?:,(?<oldCount>\\d+))? \\+(?<newStart>\\d+)(?:,(?<newCount>\\d+))? @@")]
    private static partial Regex HunkHeaderRegex();

    // ASCII structural markers for the byte-level hunk selection (SelectHunkPatchBytes).
    private static readonly byte[] HunkPrefix = Encoding.ASCII.GetBytes("@@ ");
    private static readonly byte[] DiffGitPrefix = Encoding.ASCII.GetBytes("diff --git ");
    private static readonly byte[] DashDashPrefix = Encoding.ASCII.GetBytes("--- ");
    private static readonly byte[] IndexPrefix = Encoding.ASCII.GetBytes("index ");

    private async Task<string> ReadWorkingTreeObjectAsync(
        string repositoryPath,
        string path,
        CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(
            repositoryPath,
            ["hash-object", "--no-filters", "--", path],
            cancellationToken,
            allowFailure: true,
            readOnly: true);
        return result.IsSuccess && !string.IsNullOrWhiteSpace(result.StandardOutput)
            ? result.StandardOutput.Trim()
            : "<missing>";
    }

    private async Task<string> ReadGitObjectAsync(
        string repositoryPath,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken)
    {
        var result = await RunGitAsync(repositoryPath, arguments, cancellationToken, allowFailure: true, readOnly: true);
        return result.IsSuccess && !string.IsNullOrWhiteSpace(result.StandardOutput)
            ? result.StandardOutput.Trim()
            : "<missing>";
    }

    /// <summary>Runs a git command whose <c>-- &lt;paths&gt;</c> argument list is split into chunks
    /// whose cumulative path bytes stay under the Windows command-line limit (G8, VS Code's
    /// MAX_CLI_LENGTH=30000 with a conservative margin): thousands of paths in one command line can
    /// make the process fail to start. Each chunk runs as its own git invocation; an empty chunk
    /// list is not executed.</summary>
    private async Task RunPathChunkedAsync(
        string repositoryPath,
        IReadOnlyList<string> headArguments,
        IReadOnlyCollection<string> paths,
        CancellationToken cancellationToken)
    {
        foreach (var chunk in ChunkPathsByBytes(paths))
        {
            var arguments = new List<string>(headArguments.Count + 1 + chunk.Count);
            arguments.AddRange(headArguments);
            arguments.Add("--");
            arguments.AddRange(chunk);
            await RunGitAsync(repositoryPath, arguments, cancellationToken: cancellationToken);
        }
    }

    /// <summary>Windows 命令行上限的保守预算(VS Code 30000,这里留出其余参数的余量)。</summary>
    internal const int MaximumPathCommandBytes = 24_000;

    internal static IEnumerable<IReadOnlyList<string>> ChunkPathsByBytes(IEnumerable<string> paths)
    {
        var current = new List<string>();
        var bytes = 0;
        foreach (var path in paths)
        {
            var size = Encoding.UTF8.GetByteCount(path) + 1; // path + NUL terminator
            if (current.Count > 0 && bytes + size > MaximumPathCommandBytes)
            {
                yield return current;
                current = [];
                bytes = 0;
            }

            current.Add(path);
            bytes += size;
        }

        if (current.Count > 0)
        {
            yield return current;
        }
    }

    /// <summary>Runs a git command off the caller's thread. Git reads are subprocess-bound, and the
    /// Desktop workbench calls them from the dispatcher: without this hop <c>Process.Start</c> and the
    /// gate acquisition would both execute synchronously on the UI thread (a free semaphore slot
    /// completes its await inline), so even a fully <c>ConfigureAwait(false)</c> body could not keep
    /// the launch itself off the UI thread.</summary>
    private Task<ProcessResult> RunGitAsync(
        string repositoryPath,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        bool allowFailure = false,
        bool readOnly = false,
        int? maximumOutputBytes = null) =>
        Task.Run(() => RunGitCoreAsync(
            repositoryPath,
            arguments,
            cancellationToken,
            allowFailure,
            readOnly,
            maximumOutputBytes,
            stopAtOutputLimit: false,
            allowIndexWriteBack: false), cancellationToken);

    /// <summary>Bounded read variant of <see cref="RunGitAsync"/>: keeps the retained stdout under
    /// <paramref name="maximumOutputBytes"/> and stops the child once the cap is hit. Like the text
    /// variant it is launched on the thread pool, because <c>Process.Start</c> and an uncontended
    /// gate slot both complete synchronously on the caller's thread.</summary>
    /// <param name="allowIndexWriteBack">When true the child runs WITHOUT
    /// <c>GIT_OPTIONAL_LOCKS=0</c>, so git may persist the index refresh this read computed. The
    /// command still holds a read slot (it never takes the per-repository write turnstile); git's
    /// own <c>.git/index.lock</c> serializes the write against other git processes.</param>
    private Task<ProcessResult> RunGitBoundedAsync(
        string repositoryPath,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        bool allowFailure = false,
        int maximumOutputBytes = StatusMaximumOutputBytes,
        bool allowIndexWriteBack = false) =>
        Task.Run(() => RunGitCoreAsync(
            repositoryPath,
            arguments,
            cancellationToken,
            allowFailure,
            readOnly: true,
            maximumOutputBytes,
            stopAtOutputLimit: true,
            allowIndexWriteBack), cancellationToken);

    private async Task<ProcessResult> RunGitCoreAsync(        string repositoryPath,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        bool allowFailure,
        bool readOnly,
        int? maximumOutputBytes,
        bool stopAtOutputLimit,
        bool allowIndexWriteBack)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryPath);
        var args = new List<string>(arguments.Count + 2) { "-C", repositoryPath };
        args.AddRange(arguments);
        var environmentVariables = readOnly && !allowIndexWriteBack ? OptionalLocksDisabled : null;

        using (await RepositoryGate(repositoryPath).EnterAsync(readOnly, cancellationToken).ConfigureAwait(false))
        {
            var result = stopAtOutputLimit
                ? await processRunner.RunBoundedAsync(
                    GitExecutable,
                    args,
                    maximumOutputBytes ?? throw new ArgumentException(
                        "A bounded git read requires an output cap.", nameof(maximumOutputBytes)),
                    environmentVariables,
                    cancellationToken).ConfigureAwait(false)
                : await processRunner.RunAsync(
                    GitExecutable,
                    args,
                    cancellationToken: cancellationToken,
                    environmentVariables: environmentVariables,
                    maximumOutputBytes: maximumOutputBytes).ConfigureAwait(false);
            if (!result.IsSuccess && !allowFailure)
            {
                throw GitOperationException.FromResult($"git {arguments[0]}", result.StandardOutput, result.StandardError);
            }

            return result;
        }
    }

    /// <summary>Like <see cref="RunGitAsync"/> but keeps stdout as raw bytes (never decoded) so
    /// legacy-encoded diff content can round-trip to <c>git apply</c> byte-exact. Same
    /// per-repository gate and error semantics as the text variant.</summary>
    private async Task<ProcessRawResult> RunGitRawAsync(
        string repositoryPath,
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        bool readOnly = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(repositoryPath);
        var args = new List<string>(arguments.Count + 2) { "-C", repositoryPath };
        args.AddRange(arguments);

        using (await RepositoryGate(repositoryPath).EnterAsync(readOnly, cancellationToken).ConfigureAwait(false))
        {
            var result = await processRunner.RunRawAsync(
                GitExecutable,
                args,
                readOnly ? OptionalLocksDisabled : null,
                cancellationToken).ConfigureAwait(false);
            if (!result.IsSuccess)
            {
                throw GitOperationException.FromResult($"git {arguments[0]}", string.Empty, result.StandardError);
            }

            return result;
        }
    }
}

/// <summary>Async reader/writer gate for one repository. Up to two read-only Git processes may
/// overlap; a writer closes the turnstile first, then acquires all read slots, preventing both
/// overlap with existing readers and starvation by newly arriving readers.</summary>
internal sealed class RepositoryExecutionGate
{
    /// <summary>并发只读 git 进程的槽位数。曾经是 4:打开工作区时 status/branches/remoteBranches/log/
    /// stashes/remoteCommits 会同时抢槽,六个 <c>git</c> 进程与资源管理器的目录枚举、首屏排版抢同一批
    /// 线程池线程和同一块盘的 IO,界面因此整体卡顿。两个槽保留了"进程启动延迟重叠"的收益(读命令的
    /// 主要成本是 launch,而不是执行),同时把并发 IO 压到会与文件枚举交错的下限。</summary>
    private const int ReadSlots = 2;
    private readonly SemaphoreSlim _turnstile = new(1, 1);
    private readonly SemaphoreSlim _slots = new(ReadSlots, ReadSlots);

    public async ValueTask<IDisposable> EnterAsync(bool readOnly, CancellationToken cancellationToken)
    {
        if (readOnly)
        {
            await _turnstile.WaitAsync(cancellationToken).ConfigureAwait(false);
            _turnstile.Release();
            await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            return new Lease(_slots, 1, null);
        }

        await _turnstile.WaitAsync(cancellationToken).ConfigureAwait(false);
        var acquired = 0;
        try
        {
            for (; acquired < ReadSlots; acquired++)
            {
                await _slots.WaitAsync(cancellationToken).ConfigureAwait(false);
            }

            return new Lease(_slots, acquired, _turnstile);
        }
        catch
        {
            while (acquired-- > 0) _slots.Release();
            _turnstile.Release();
            throw;
        }
    }

    private sealed class Lease(SemaphoreSlim slots, int slotCount, SemaphoreSlim? turnstile) : IDisposable
    {
        private int _released;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _released, 1) != 0) return;
            for (var i = 0; i < slotCount; i++) slots.Release();
            turnstile?.Release();
        }
    }
}

/// <summary>Raised when a git command exits unsuccessfully. <see cref="StandardError"/> carries the
/// tool's own diagnostics so the UI/CLI can surface the real reason (merge conflicts, authentication
/// failures, dirty-worktree checkout errors, ...).</summary>
public sealed class GitOperationException(string message, string? standardError = null) : Exception(message)
{
    public string? StandardError { get; } = standardError;

    public static GitOperationException FromResult(string operation, string output, string error) =>
        new(
            $"{operation} failed: {FirstLine(error)}",
            error);

    private static string FirstLine(string text)
    {
        var trimmed = text.Trim();
        var lineBreak = trimmed.IndexOfAny(['\r', '\n']);
        return lineBreak < 0 ? trimmed : trimmed[..lineBreak];
    }
}
