using Nornia.Core.Models;

namespace Nornia.Desktop.Code;

/// <summary>
/// 渲染前对已解析的 git diff 做行尾归一:git 会把“仅行尾换行符状态变化”的行(文件末尾
/// 新增/去掉换行符、或 CRLF↔LF)如实标记为 删+增 对,但两行可见文字完全相同。这类行若按
/// 增/删着色,用户会看到“末尾多出一块实际没有更改的内容块”。
/// 这里把文字(忽略结尾 CR 后)完全相同的 删/增 配对折叠为一条上下文行(保留两端行号与
/// 归一化文本);"\ No newline at end of file" 提示行原样保留,行尾差异的原因依然可见。
/// 纯函数,不触碰 git 模型之外的任何状态。
/// </summary>
public static class DiffLineEndingAdjuster
{
    /// <summary>折叠整个文件 diff 中的行尾-only 变更对;无变化时返回原实例。</summary>
    public static GitFileDiff Adjust(GitFileDiff diff)
    {
        if (diff.Hunks.Count == 0)
        {
            return diff;
        }

        var hunks = new List<GitDiffHunk>(diff.Hunks.Count);
        var changed = false;
        foreach (var hunk in diff.Hunks)
        {
            var lines = AdjustLines(hunk.Lines);
            if (!ReferenceEquals(lines, hunk.Lines))
            {
                changed = true;
                hunks.Add(hunk with { Lines = lines });
            }
            else
            {
                hunks.Add(hunk);
            }
        }

        return changed ? diff with { Hunks = hunks } : diff;
    }

    /// <summary>折叠单个 hunk 行序列(可含 HunkHeader 首行)中的行尾-only 变更对;
    /// 无折叠时返回原实例。</summary>
    public static IReadOnlyList<GitDiffLine> AdjustLines(IReadOnlyList<GitDiffLine> lines)
    {
        List<GitDiffLine>? result = null;
        var i = 0;
        while (i < lines.Count)
        {
            if (!IsChangeRegionKind(lines[i].Kind))
            {
                result?.Add(lines[i]);
                i++;
                continue;
            }

            var start = i;
            while (i < lines.Count && IsChangeRegionKind(lines[i].Kind))
            {
                i++;
            }

            var region = RewriteRegion(lines, start, i);
            if (region is null)
            {
                if (result is not null)
                {
                    for (var index = start; index < i; index++)
                    {
                        result.Add(lines[index]);
                    }
                }

                continue;
            }

            if (result is null)
            {
                result = new List<GitDiffLine>(lines.Count);
                for (var index = 0; index < start; index++)
                {
                    result.Add(lines[index]);
                }
            }

            result.AddRange(region);
        }

        return result ?? lines;
    }

    /// <summary>变更区域内“删除序列”与“新增序列”之间,最多这么多个 (删×增) 格子才做 LCS 对齐;
    /// 超出时只用头尾公共段(整文件 CRLF↔LF 转换的典型形态),不在中段做二次方的对齐。</summary>
    private const long MaxAlignmentCells = 1_000_000;

    /// <summary>重写一个变更区域:把“文字(忽略结尾 CR)相同”的 删/增 行按出现顺序对齐为上下文行,
    /// 其余删/增行保持相对位置——每两个对齐点之间先输出删除行、再输出新增行(git 的标准顺序)。
    /// 旧实现只按下标 p 配对 removed[p]/added[p],并把折叠出的上下文行放在删除行的位置:
    /// CRLF→LF 的同时改了其中几行时,上下文行会被排到该处修改的“新增行”之前,
    /// 显示成 a, -b, c, d, +b2(新行号 1,3,4,2),与文件真实顺序不符。
    /// “\ No newline” 提示行跟随它前面的那一行(删或增),对齐后随该行一起输出。
    /// 没有任何对齐时返回 null(调用方原样保留)。</summary>
    private static List<GitDiffLine>? RewriteRegion(IReadOnlyList<GitDiffLine> lines, int start, int end)
    {
        var removed = new List<RegionEntry>();
        var added = new List<RegionEntry>();
        var leadingNotices = new List<GitDiffLine>();
        RegionEntry? owner = null;
        for (var index = start; index < end; index++)
        {
            var line = lines[index];
            switch (line.Kind)
            {
                case GitDiffLineKind.Removed:
                    owner = new RegionEntry(line, line.Text.TrimEnd('\r'));
                    removed.Add(owner);
                    break;
                case GitDiffLineKind.Added:
                    owner = new RegionEntry(line, line.Text.TrimEnd('\r'));
                    added.Add(owner);
                    break;
                default:
                    if (owner is null)
                    {
                        leadingNotices.Add(line);
                    }
                    else
                    {
                        owner.Notices.Add(line);
                    }

                    break;
            }
        }

        if (removed.Count == 0 || added.Count == 0)
        {
            return null;
        }

        var matches = AlignByNormalizedText(removed, added);
        if (matches.Count == 0)
        {
            return null;
        }

        var result = new List<GitDiffLine>(end - start);
        result.AddRange(leadingNotices);
        var removedCursor = 0;
        var addedCursor = 0;
        foreach (var (removedIndex, addedIndex) in matches)
        {
            EmitEntries(result, removed, removedCursor, removedIndex);
            EmitEntries(result, added, addedCursor, addedIndex);
            var removedEntry = removed[removedIndex];
            var addedEntry = added[addedIndex];
            result.Add(new GitDiffLine(
                GitDiffLineKind.Context,
                removedEntry.Line.OldLineNumber,
                addedEntry.Line.NewLineNumber,
                removedEntry.Normalized));
            result.AddRange(removedEntry.Notices);
            result.AddRange(addedEntry.Notices);
            removedCursor = removedIndex + 1;
            addedCursor = addedIndex + 1;
        }

        EmitEntries(result, removed, removedCursor, removed.Count);
        EmitEntries(result, added, addedCursor, added.Count);
        return result;
    }

    private static void EmitEntries(List<GitDiffLine> result, List<RegionEntry> entries, int from, int to)
    {
        for (var index = from; index < to; index++)
        {
            result.Add(entries[index].Line);
            result.AddRange(entries[index].Notices);
        }
    }

    /// <summary>对删除序列与新增序列按归一化文字做单调对齐(最长公共子序列);先剥离头尾公共段,
    /// 中段只在规模可控时才做 LCS。返回按升序排列的 (删下标, 增下标)。</summary>
    private static List<(int Removed, int Added)> AlignByNormalizedText(List<RegionEntry> removed, List<RegionEntry> added)
    {
        var matches = new List<(int, int)>();
        var prefix = 0;
        while (prefix < removed.Count && prefix < added.Count
               && removed[prefix].Normalized == added[prefix].Normalized)
        {
            matches.Add((prefix, prefix));
            prefix++;
        }

        var suffix = 0;
        while (suffix < removed.Count - prefix && suffix < added.Count - prefix
               && removed[removed.Count - 1 - suffix].Normalized == added[added.Count - 1 - suffix].Normalized)
        {
            suffix++;
        }

        var middleRemoved = removed.Count - prefix - suffix;
        var middleAdded = added.Count - prefix - suffix;
        if (middleRemoved > 0 && middleAdded > 0 && (long)middleRemoved * middleAdded <= MaxAlignmentCells)
        {
            var columns = middleAdded + 1;
            var table = new int[(middleRemoved + 1) * columns];
            for (var r = middleRemoved - 1; r >= 0; r--)
            {
                for (var a = middleAdded - 1; a >= 0; a--)
                {
                    table[r * columns + a] = removed[prefix + r].Normalized == added[prefix + a].Normalized
                        ? table[(r + 1) * columns + a + 1] + 1
                        : Math.Max(table[(r + 1) * columns + a], table[r * columns + a + 1]);
                }
            }

            int ri = 0, ai = 0;
            while (ri < middleRemoved && ai < middleAdded)
            {
                if (removed[prefix + ri].Normalized == added[prefix + ai].Normalized)
                {
                    matches.Add((prefix + ri, prefix + ai));
                    ri++;
                    ai++;
                }
                else if (table[(ri + 1) * columns + ai] >= table[ri * columns + ai + 1])
                {
                    ri++;
                }
                else
                {
                    ai++;
                }
            }
        }

        for (var offset = suffix; offset > 0; offset--)
        {
            matches.Add((removed.Count - offset, added.Count - offset));
        }

        return matches;
    }

    private sealed class RegionEntry(GitDiffLine line, string normalized)
    {
        public GitDiffLine Line { get; } = line;

        public string Normalized { get; } = normalized;

        public List<GitDiffLine> Notices { get; } = [];
    }
    private static bool IsChangeRegionKind(GitDiffLineKind kind) =>
        kind is GitDiffLineKind.Added or GitDiffLineKind.Removed or GitDiffLineKind.Notice;
}
