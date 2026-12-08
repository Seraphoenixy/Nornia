
namespace Nornia.Desktop.Code;

/// <summary>One selectable symbol in a file outline (right-hand outline panel).</summary>
public sealed record CodeOutlineEntry(
    string Kind,
    string Name,
    string DisplayName,
    string Signature,
    int Line,
    int Depth,
    string Id = "",
    int EndLine = 0,
    int StartColumn = 1,
    int EndColumn = 1,
    string? ParentId = null);

/// <summary>Parses a structural file outline through <see cref="CodeSymbolAnalyzer"/>; unsupported
/// kinds return no entries so the outline panel hides itself instead of showing an empty sidebar.</summary>
public interface ICodeOutlineParser
{
    IReadOnlyList<CodeOutlineEntry> Parse(string text, CodeOutlineKind kind);
}

public sealed class CodeOutlineParser : ICodeOutlineParser
{
    public static readonly CodeOutlineParser Instance = new();

    public IReadOnlyList<CodeOutlineEntry> Parse(string text, CodeOutlineKind kind) =>
        CodeSymbolAnalyzer.Instance.Analyze(text, kind).ToOutlineEntries();
}
