using System;
using System.Collections.Generic;
using System.Text;

namespace Nornia.Desktop.Code;

/// <summary>
/// 1-based line and 1-based column position within a <see cref="CodeTextBuffer"/>.
/// </summary>
public readonly record struct CodeTextPosition(int Line, int Column) : IComparable<CodeTextPosition>
{
    public int CompareTo(CodeTextPosition other)
    {
        var lineCmp = Line.CompareTo(other.Line);
        return lineCmp != 0 ? lineCmp : Column.CompareTo(other.Column);
    }
}

/// <summary>
/// Immutable, zero-WPF read-only text buffer with a flat line-offset index.
/// Replaces full-document rope/node trees for read-only viewing: builds line offsets in a single
/// <see cref="ReadOnlySpan{T}.IndexOf"/> pass and supports O(log N) offset-to-position mapping.
/// </summary>
public sealed class CodeTextBuffer
{
    public static readonly CodeTextBuffer Empty = new(string.Empty);

    private readonly string _text;
    private readonly int[] _lineStarts;
    private readonly int[] _lineLengths;

    public CodeTextBuffer(string? text)
    {
        _text = text ?? string.Empty;
        (_lineStarts, _lineLengths) = BuildLineIndex(_text);
    }

    public string Text => _text;

    public int TextLength => _text.Length;

    /// <summary>Total logical lines (always at least 1, matching editor conventions).</summary>
    public int LineCount => _lineStarts.Length;

    public int GetLineStartOffset(int oneBasedLine)
    {
        var idx = Math.Clamp(oneBasedLine - 1, 0, _lineStarts.Length - 1);
        return _lineStarts[idx];
    }

    /// <summary>Length of the line excluding CR/LF line terminators.</summary>
    public int GetLineLength(int oneBasedLine)
    {
        var idx = Math.Clamp(oneBasedLine - 1, 0, _lineLengths.Length - 1);
        return _lineLengths[idx];
    }

    /// <summary>Returns the 1-based line number and character length of the longest line in the
    /// buffer in a single flat array scan, so horizontal scrollbar bounds are known immediately.</summary>
    public (int LineNumber, int CharLength) GetLongestLine()
    {
        var bestLine = 1;
        var bestLen = 0;
        for (var i = 0; i < _lineLengths.Length; i++)
        {
            if (_lineLengths[i] > bestLen)
            {
                bestLen = _lineLengths[i];
                bestLine = i + 1;
            }
        }

        return (bestLine, bestLen);
    }

    public ReadOnlySpan<char> GetLineSpan(int oneBasedLine)
    {
        var idx = Math.Clamp(oneBasedLine - 1, 0, _lineStarts.Length - 1);
        var start = _lineStarts[idx];
        var len = _lineLengths[idx];
        return len == 0 ? ReadOnlySpan<char>.Empty : _text.AsSpan(start, len);
    }

    public string GetLineString(int oneBasedLine)
    {
        var idx = Math.Clamp(oneBasedLine - 1, 0, _lineStarts.Length - 1);
        var len = _lineLengths[idx];
        return len == 0 ? string.Empty : _text.Substring(_lineStarts[idx], len);
    }

    public string GetLineSlice(int oneBasedLine, int maxLength)
    {
        var idx = Math.Clamp(oneBasedLine - 1, 0, _lineStarts.Length - 1);
        var len = Math.Min(_lineLengths[idx], maxLength);
        return len <= 0 ? string.Empty : _text.Substring(_lineStarts[idx], len);
    }

    public CodeTextPosition ClampPosition(int oneBasedLine, int oneBasedColumn)
    {
        var line = Math.Clamp(oneBasedLine, 1, LineCount);
        var maxCol = GetLineLength(line) + 1;
        var col = Math.Clamp(oneBasedColumn, 1, maxCol);
        return new CodeTextPosition(line, col);
    }

    public int GetOffset(int oneBasedLine, int oneBasedColumn)
    {
        var pos = ClampPosition(oneBasedLine, oneBasedColumn);
        return _lineStarts[pos.Line - 1] + (pos.Column - 1);
    }

    public CodeTextPosition GetPositionFromOffset(int offset)
    {
        var clamped = Math.Clamp(offset, 0, _text.Length);
        var idx = Array.BinarySearch(_lineStarts, clamped);
        if (idx < 0)
        {
            idx = ~idx - 1;
        }

        idx = Math.Clamp(idx, 0, _lineStarts.Length - 1);
        var lineStart = _lineStarts[idx];
        var maxCol = _lineLengths[idx] + 1;
        var col = Math.Clamp(clamped - lineStart + 1, 1, maxCol);
        return new CodeTextPosition(idx + 1, col);
    }

    public string GetTextRange(CodeTextPosition a, CodeTextPosition b)
    {
        var start = a.CompareTo(b) <= 0 ? a : b;
        var end = a.CompareTo(b) <= 0 ? b : a;
        start = ClampPosition(start.Line, start.Column);
        end = ClampPosition(end.Line, end.Column);

        if (start == end)
        {
            return string.Empty;
        }

        if (start.Line == end.Line)
        {
            var lineStart = _lineStarts[start.Line - 1];
            return _text.Substring(lineStart + start.Column - 1, end.Column - start.Column);
        }

        var sb = new StringBuilder();
        for (var line = start.Line; line <= end.Line; line++)
        {
            var span = GetLineSpan(line);
            if (line == start.Line)
            {
                var colIdx = Math.Min(start.Column - 1, span.Length);
                sb.Append(span[colIdx..]);
                if (line != end.Line)
                {
                    AppendLineTerminator(sb, line);
                }
            }
            else if (line == end.Line)
            {
                var colLen = Math.Min(end.Column - 1, span.Length);
                sb.Append(span[..colLen]);
            }
            else
            {
                sb.Append(span);
                AppendLineTerminator(sb, line);
            }
        }

        return sb.ToString();
    }

    /// <summary>Appends the document's own line terminator (LF or CRLF) rather than a platform
    /// default, so copied text matches the file it was read from.</summary>
    private void AppendLineTerminator(StringBuilder sb, int oneBasedLine)
    {
        var idx = oneBasedLine - 1;
        if (idx < 0 || idx >= _lineStarts.Length - 1)
        {
            return;
        }

        var start = _lineStarts[idx] + _lineLengths[idx];
        var next = _lineStarts[idx + 1];
        if (next > start)
        {
            sb.Append(_text, start, next - start);
        }
    }

    /// <summary>
    /// Returns the 1-based inclusive-start, exclusive-end column range for the word under
    /// <paramref name="oneBasedColumn"/> (for double-click selection).
    /// </summary>
    public (int StartColumn, int EndColumn) GetWordRangeAt(int oneBasedLine, int oneBasedColumn)
    {
        var span = GetLineSpan(oneBasedLine);
        if (span.IsEmpty)
        {
            return (1, 1);
        }

        var index = Math.Clamp(oneBasedColumn - 1, 0, span.Length - 1);
        var kind = ClassifyWordChar(span[index]);

        var start = index;
        while (start > 0 && ClassifyWordChar(span[start - 1]) == kind)
        {
            start--;
        }

        var end = index + 1;
        while (end < span.Length && ClassifyWordChar(span[end]) == kind)
        {
            end++;
        }

        return (start + 1, end + 1);
    }

    private static int ClassifyWordChar(char ch)
    {
        if (char.IsLetterOrDigit(ch) || ch == '_')
        {
            return 1;
        }

        if (char.IsWhiteSpace(ch))
        {
            return 2;
        }

        return 3;
    }

    private static (int[] Starts, int[] Lengths) BuildLineIndex(string text)
    {
        if (text.Length == 0)
        {
            return ([0], [0]);
        }

        var starts = new List<int>(Math.Max(16, text.Length / 40)) { 0 };
        var lengths = new List<int>(Math.Max(16, text.Length / 40));

        var span = text.AsSpan();
        var pos = 0;
        while (pos <= span.Length)
        {
            var rel = span[pos..].IndexOf('\n');
            if (rel < 0)
            {
                var end = span.Length;
                if (end > pos && span[end - 1] == '\r')
                {
                    end--;
                }

                lengths.Add(end - pos);
                break;
            }

            var lineEnd = pos + rel;
            if (lineEnd > pos && span[lineEnd - 1] == '\r')
            {
                lineEnd--;
            }

            lengths.Add(lineEnd - pos);
            pos = pos + rel + 1;
            starts.Add(pos);
        }

        return (starts.ToArray(), lengths.ToArray());
    }
}
