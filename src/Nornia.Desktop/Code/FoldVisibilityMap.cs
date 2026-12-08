using System;
using System.Collections.Generic;

namespace Nornia.Desktop.Code;

/// <summary>
/// Pure-logic bidirectional mapping between 1-based document lines and 0-based visual
/// (unfolded) lines. Merged collapsed intervals enable O(log K) conversion regardless of file size.
/// </summary>
public sealed class FoldVisibilityMap
{
    private readonly record struct HiddenSpan(int StartLine, int EndLine, int CumulativeHiddenBefore);

    private readonly int _totalLines;
    private readonly HiddenSpan[] _hiddenSpans;
    private readonly int _totalHiddenLines;

    public FoldVisibilityMap(int totalLines, IReadOnlyList<FoldRegion>? regions)
    {
        _totalLines = Math.Max(1, totalLines);

        if (regions is null || regions.Count == 0)
        {
            _hiddenSpans = [];
            _totalHiddenLines = 0;
            return;
        }

        var raw = new List<(int Start, int End)>();
        for (var i = 0; i < regions.Count; i++)
        {
            var r = regions[i];
            if (!r.IsCollapsed || r.EndLine <= r.StartLine)
            {
                continue;
            }

            var hideStart = Math.Clamp(r.StartLine + 1, 1, _totalLines);
            var hideEnd = Math.Clamp(r.EndLine, 1, _totalLines);
            if (hideEnd >= hideStart && r.StartLine < _totalLines)
            {
                raw.Add((hideStart, hideEnd));
            }
        }

        if (raw.Count == 0)
        {
            _hiddenSpans = [];
            _totalHiddenLines = 0;
            return;
        }

        raw.Sort((a, b) =>
        {
            var cmp = a.Start.CompareTo(b.Start);
            return cmp != 0 ? cmp : a.End.CompareTo(b.End);
        });

        var merged = new List<HiddenSpan>(raw.Count);
        var curStart = raw[0].Start;
        var curEnd = raw[0].End;
        var cumHidden = 0;

        for (var i = 1; i < raw.Count; i++)
        {
            var (s, e) = raw[i];
            if (s <= curEnd + 1)
            {
                curEnd = Math.Max(curEnd, e);
            }
            else
            {
                merged.Add(new HiddenSpan(curStart, curEnd, cumHidden));
                cumHidden += curEnd - curStart + 1;
                curStart = s;
                curEnd = e;
            }
        }

        merged.Add(new HiddenSpan(curStart, curEnd, cumHidden));
        cumHidden += curEnd - curStart + 1;

        _hiddenSpans = merged.ToArray();
        _totalHiddenLines = cumHidden;
    }

    public int VisibleLineCount => Math.Max(1, _totalLines - _totalHiddenLines);

    /// <summary>Converts a 0-based visual line index to a 1-based document line.</summary>
    public int VisualToDocumentLine(int zeroBasedVisualIndex)
    {
        var visual = Math.Clamp(zeroBasedVisualIndex, 0, VisibleLineCount - 1);
        if (_hiddenSpans.Length == 0)
        {
            return visual + 1;
        }

        // Binary search for the last span whose first visible doc line before it has visual index <= visual.
        var lo = 0;
        var hi = _hiddenSpans.Length - 1;
        var hiddenBefore = 0;

        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) / 2);
            var span = _hiddenSpans[mid];
            var spanLen = span.EndLine - span.StartLine + 1;
            // Number of visible lines strictly before span.StartLine:
            var visibleBeforeSpan = (span.StartLine - 1) - span.CumulativeHiddenBefore;
            if (visibleBeforeSpan <= visual)
            {
                hiddenBefore = span.CumulativeHiddenBefore + spanLen;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return Math.Clamp(visual + 1 + hiddenBefore, 1, _totalLines);
    }

    /// <summary>
    /// Converts a 1-based document line to a 0-based visual line index.
    /// If the line is hidden inside a collapsed fold, returns the visual index of the
    /// enclosing collapsed header line and sets <paramref name="isHidden"/> to true.
    /// </summary>
    public int DocumentToVisualLine(int oneBasedDocLine, out bool isHidden)
    {
        var docLine = Math.Clamp(oneBasedDocLine, 1, _totalLines);
        if (_hiddenSpans.Length == 0)
        {
            isHidden = false;
            return docLine - 1;
        }

        var lo = 0;
        var hi = _hiddenSpans.Length - 1;
        var hiddenBefore = 0;

        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) / 2);
            var span = _hiddenSpans[mid];
            if (docLine < span.StartLine)
            {
                hi = mid - 1;
            }
            else if (docLine > span.EndLine)
            {
                hiddenBefore = span.CumulativeHiddenBefore + (span.EndLine - span.StartLine + 1);
                lo = mid + 1;
            }
            else
            {
                // docLine is inside [span.StartLine, span.EndLine]; header is span.StartLine - 1.
                isHidden = true;
                var headerLine = Math.Max(1, span.StartLine - 1);
                return Math.Max(0, (headerLine - 1) - span.CumulativeHiddenBefore);
            }
        }

        isHidden = false;
        return Math.Max(0, (docLine - 1) - hiddenBefore);
    }
}
