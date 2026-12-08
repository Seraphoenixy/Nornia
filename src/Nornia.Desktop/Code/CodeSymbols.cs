using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Xml;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Nornia.Core.Models;

namespace Nornia.Desktop.Code;

/// <summary>1-based line/column range. The end position is exclusive, matching VS Code ranges.</summary>
public readonly record struct CodeSymbolRange(int StartLine, int StartColumn, int EndLine, int EndColumn)
{
    public bool IsMultiLine => EndLine > StartLine;

    public bool Contains(int line, int column = 1)
    {
        if (line < StartLine || line > EndLine)
        {
            return false;
        }

        if (line == StartLine && column < StartColumn)
        {
            return false;
        }

        return line != EndLine || column < EndColumn;
    }

    /// <summary>Line-only containment (any column): callers that only track the carets line must not
    /// be rejected by the start column of an indented declaration.</summary>
    public bool ContainsLine(int line) => line >= StartLine && line <= EndLine;

    public bool Contains(CodeSymbolRange other) =>
        Contains(other.StartLine, other.StartColumn)
        && (other.EndLine < EndLine || other.EndLine == EndLine && other.EndColumn <= EndColumn);

    public int SpanLength => Math.Max(0, (EndLine - StartLine) * 10_000 + EndColumn - StartColumn);
}

/// <summary>One symbol node shared by the outline, breadcrumbs and folding projection.</summary>
public sealed class CodeSymbolNode : INotifyPropertyChanged
{
    private bool _isExpanded = true;
    private bool _isActive;
    private IReadOnlyList<CodeSymbolNode> _visibleChildren = [];

    internal CodeSymbolNode(
        string id,
        string kind,
        string name,
        string displayName,
        string signature,
        CodeSymbolRange range,
        CodeSymbolRange selectionRange,
        CodeSymbolRange? foldingRange,
        bool showInOutline,
        bool preserveEndLine)
    {
        Id = id;
        Kind = kind;
        Name = name;
        DisplayName = displayName;
        Signature = signature;
        Range = range;
        SelectionRange = selectionRange;
        FoldingRange = foldingRange ?? range;
        ShowInOutline = showInOutline;
        PreserveEndLine = preserveEndLine;
    }

    public string Id { get; internal set; }
    public string Kind { get; }
    public string Name { get; }
    public string DisplayName { get; }
    public string Signature { get; }
    public CodeSymbolRange Range { get; }
    public CodeSymbolRange SelectionRange { get; }
    public CodeSymbolRange FoldingRange { get; }
    public CodeSymbolNode? Parent { get; internal set; }
    public IReadOnlyList<CodeSymbolNode> Children { get; internal set; } = [];
    public IReadOnlyList<CodeSymbolNode> VisibleChildren
    {
        get => _visibleChildren;
        internal set => SetField(ref _visibleChildren, value);
    }
    public bool ShowInOutline { get; }
    public bool PreserveEndLine { get; }
    public bool IsFoldable => Range.IsMultiLine;

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetField(ref _isExpanded, value);
    }

    public bool IsActive
    {
        get => _isActive;
        set => SetField(ref _isActive, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void SetField<T>(ref T field, T value, [CallerMemberName] string? propertyName = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
        {
            return;
        }

        field = value;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(propertyName));
    }
}

/// <summary>Immutable symbol document with VS Code-style containment queries.</summary>
public sealed class CodeSymbolDocument
{
    internal CodeSymbolDocument(IReadOnlyList<CodeSymbolNode> roots)
    {
        Roots = roots;
        All = Flatten(roots).ToArray();
    }

    public static CodeSymbolDocument Empty { get; } = new([]);
    public IReadOnlyList<CodeSymbolNode> Roots { get; }
    public IReadOnlyList<CodeSymbolNode> All { get; }

    public CodeSymbolNode? FindById(string? id) =>
        string.IsNullOrEmpty(id) ? null : All.FirstOrDefault(node => node.Id == id);

    public CodeSymbolNode? FindDeepestContaining(int line, int? column = null)
    {
        CodeSymbolNode? result = null;
        foreach (var node in All)
        {
            var contains = column is int value ? node.Range.Contains(line, value) : node.Range.ContainsLine(line);
            if (node.ShowInOutline && contains
                && (result is null || node.Range.SpanLength < result.Range.SpanLength))
            {
                result = node;
            }
        }

        return result;
    }

    public IReadOnlyList<CodeSymbolNode> GetAncestors(CodeSymbolNode? node, int maxCount = int.MaxValue)
    {
        var chain = new List<CodeSymbolNode>();
        for (var current = node; current is not null; current = current.Parent)
        {
            if (current.ShowInOutline)
            {
                chain.Add(current);
            }
        }

        chain.Reverse();
        return chain.Count <= maxCount ? chain : chain[^maxCount..];
    }

    public IReadOnlyList<CodeOutlineEntry> ToOutlineEntries()
    {
        var entries = new List<CodeOutlineEntry>();
        AddVisibleEntries(Roots, 0, null, entries);
        return entries;
    }

    public IReadOnlyList<CodeSymbolNode> Filter(string query)
    {
        var normalized = query.Trim();
        var roots = new List<CodeSymbolNode>();
        foreach (var root in Roots)
        {
            if (ApplyFilter(root, normalized))
            {
                roots.Add(root);
            }
        }

        return roots;
    }

    private static bool ApplyFilter(CodeSymbolNode node, string query)
    {
        var matching = query.Length == 0
            || node.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || node.DisplayName.Contains(query, StringComparison.OrdinalIgnoreCase)
            || node.Signature.Contains(query, StringComparison.OrdinalIgnoreCase);
        var children = node.Children.Where(child => ApplyFilter(child, query)).ToArray();
        node.VisibleChildren = query.Length == 0
            ? VisibleChildren(node.Children)
            : children.SelectMany(child => child.ShowInOutline ? [child] : child.VisibleChildren).ToArray();
        return matching || children.Length > 0;
    }

    internal static IReadOnlyList<CodeSymbolNode> VisibleChildren(IEnumerable<CodeSymbolNode> nodes) =>
        nodes.SelectMany(child => child.ShowInOutline ? [child] : VisibleChildren(child.Children)).ToArray();

    public IReadOnlyList<CodeFoldSection> ToFoldSections()
    {
        return All
            .Where(node => node.IsFoldable)
            .GroupBy(node => (node.FoldingRange.StartLine, node.FoldingRange.EndLine, node.PreserveEndLine))
            .Select(group =>
            {
                var node = group.FirstOrDefault(candidate => candidate.ShowInOutline) ?? group.First();
                return new CodeFoldSection(
                    group.Key.StartLine,
                    group.Key.EndLine,
                    group.Key.PreserveEndLine,
                    node.Id);
            })
            .OrderBy(section => section.StartLine)
            .ThenByDescending(section => section.EndLine)
            .ToArray();
    }

    private static void AddVisibleEntries(
        IEnumerable<CodeSymbolNode> nodes,
        int depth,
        string? visibleParentId,
        ICollection<CodeOutlineEntry> entries)
    {
        foreach (var node in nodes)
        {
            var nextDepth = depth;
            var nextParentId = visibleParentId;
            if (node.ShowInOutline)
            {
                entries.Add(new CodeOutlineEntry(
                    node.Kind,
                    node.Name,
                    node.DisplayName,
                    node.Signature,
                    node.Range.StartLine,
                    depth,
                    node.Id,
                    node.Range.EndLine,
                    node.Range.StartColumn,
                    node.Range.EndColumn,
                    visibleParentId));
                nextDepth++;
                nextParentId = node.Id;
            }

            AddVisibleEntries(node.Children, nextDepth, nextParentId, entries);
        }
    }

    private static IEnumerable<CodeSymbolNode> Flatten(IEnumerable<CodeSymbolNode> roots)
    {
        foreach (var root in roots)
        {
            yield return root;
            foreach (var child in Flatten(root.Children))
            {
                yield return child;
            }
        }
    }
}

public interface ICodeSymbolAnalyzer
{
    CodeSymbolDocument Analyze(string text, CodeOutlineKind kind);
}

/// <summary>Builds the shared symbol tree consumed by outline, breadcrumbs and folding.</summary>
public sealed class CodeSymbolAnalyzer : ICodeSymbolAnalyzer
{
    private sealed record Seed(
        string Kind,
        string Name,
        string DisplayName,
        string Signature,
        CodeSymbolRange Range,
        CodeSymbolRange SelectionRange,
        CodeSymbolRange? FoldingRange = null,
        bool ShowInOutline = true,
        bool PreserveEndLine = true,
        int? HierarchyLevel = null);

    private sealed class XmlDraft
    {
        public required string Name { get; init; }
        public required int NameLength { get; init; }
        public required int StartLine { get; init; }
        public required int StartColumn { get; init; }
        public int EndLine { get; set; }
        public int EndColumn { get; set; }
        public bool Completed { get; set; }
    }

    private sealed class JsonFrame
    {
        public required Seed Container { get; set; }
        public Seed? OwnerProperty { get; init; }
        public Seed? PendingProperty { get; set; }
        public int SeedIndex { get; init; }
        public int StartByte { get; init; }
    }

    public static readonly CodeSymbolAnalyzer Instance = new();

    public CodeSymbolDocument Analyze(string text, CodeOutlineKind kind)
    {
        if (string.IsNullOrWhiteSpace(text) || kind == CodeOutlineKind.None)
        {
            return CodeSymbolDocument.Empty;
        }

        try
        {
            var seeds = kind switch
            {
                CodeOutlineKind.CSharp => AnalyzeCSharp(text),
                CodeOutlineKind.Xml => AnalyzeXml(text),
                CodeOutlineKind.Json => AnalyzeJson(text),
                CodeOutlineKind.Brace => AnalyzeBraces(text),
                CodeOutlineKind.Indentation => AnalyzeIndentation(text),
                CodeOutlineKind.Python => AnalyzePython(text),
                CodeOutlineKind.Markdown => AnalyzeMarkdown(text),
                _ => [],
            };
            return BuildDocument(seeds);
        }
        catch (Exception) when (kind is CodeOutlineKind.CSharp or CodeOutlineKind.Xml or CodeOutlineKind.Json)
        {
            // Keep the preview usable. Individual language analyzers already retain completed
            // nodes; this final guard only protects the UI from an unexpected parser failure.
            return CodeSymbolDocument.Empty;
        }
    }

    private static IReadOnlyList<Seed> AnalyzeCSharp(string text)
    {
        var tree = CSharpSyntaxTree.ParseText(text);
        var seeds = new List<Seed>();
        foreach (var node in tree.GetRoot().DescendantNodes())
        {
            switch (node)
            {
                case NamespaceDeclarationSyntax ns:
                    AddSyntaxSeed(seeds, ns, "namespace", ns.Name.ToString(), ns.Name.ToString(), ns.Name.GetFirstToken());
                    break;
                case FileScopedNamespaceDeclarationSyntax fileNs:
                    AddSyntaxSeed(seeds, fileNs, "namespace", fileNs.Name.ToString(), fileNs.Name.ToString(), fileNs.Name.GetFirstToken());
                    break;
                case BaseTypeDeclarationSyntax type:
                    AddSyntaxSeed(seeds, type, "type", TypeName(type), TypeKeyword(type) + " " + TypeName(type), type.Identifier);
                    break;
                case DelegateDeclarationSyntax declaration:
                    AddSyntaxSeed(seeds, declaration, "type", declaration.Identifier.Text,
                        "delegate " + declaration.ReturnType + " " + declaration.Identifier.Text + MethodParams(declaration.ParameterList),
                        declaration.Identifier);
                    break;
                case MethodDeclarationSyntax method:
                    AddSyntaxSeed(seeds, method, "member", method.Identifier.Text,
                        method.ReturnType + " " + method.Identifier.Text + MethodParams(method.ParameterList), method.Identifier);
                    break;
                case ConstructorDeclarationSyntax ctor:
                    AddSyntaxSeed(seeds, ctor, "member", ctor.Identifier.Text,
                        ctor.Identifier.Text + MethodParams(ctor.ParameterList), ctor.Identifier);
                    break;
                case DestructorDeclarationSyntax dtor:
                    AddSyntaxSeed(seeds, dtor, "member", "~" + dtor.Identifier.Text,
                        "~" + dtor.Identifier.Text + MethodParams(dtor.ParameterList), dtor.Identifier);
                    break;
                case OperatorDeclarationSyntax op:
                    AddSyntaxSeed(seeds, op, "member", op.OperatorToken.Text,
                        op.ReturnType + " operator " + op.OperatorToken.Text + MethodParams(op.ParameterList), op.OperatorToken);
                    break;
                case ConversionOperatorDeclarationSyntax conversion:
                    AddSyntaxSeed(seeds, conversion, "member",
                        conversion.ImplicitOrExplicitKeyword.Text + " " + conversion.Type,
                        conversion.ImplicitOrExplicitKeyword.Text + " operator " + conversion.Type + MethodParams(conversion.ParameterList),
                        conversion.ImplicitOrExplicitKeyword);
                    break;
                case PropertyDeclarationSyntax property:
                    AddSyntaxSeed(seeds, property, "member", property.Identifier.Text,
                        property.Type + " " + property.Identifier.Text, property.Identifier);
                    break;
                case EventDeclarationSyntax @event:
                    AddSyntaxSeed(seeds, @event, "member", @event.Identifier.Text,
                        @event.Type + " event " + @event.Identifier.Text, @event.Identifier);
                    break;
                case EventFieldDeclarationSyntax eventField:
                    AddVariableSeed(seeds, eventField, eventField.Declaration, "event");
                    break;
                case FieldDeclarationSyntax field:
                    AddVariableSeed(seeds, field, field.Declaration, "field");
                    break;
                case IndexerDeclarationSyntax indexer:
                    AddSyntaxSeed(seeds, indexer, "member", "this[]",
                        "this" + MethodParams(indexer.ParameterList), indexer.ThisKeyword);
                    break;
                case EnumMemberDeclarationSyntax member:
                    AddSyntaxSeed(seeds, member, "member", member.Identifier.Text, member.Identifier.Text, member.Identifier);
                    break;
            }
        }

        // Roslyn's declaration range starts on the declaration line, while the editor's fold
        // marker belongs on the line containing the opening brace. Keep both identities.
        var hasDeclaration = seeds.Count > 0;
        var braceSeeds = AnalyzeBraces(text, showInOutline: false, includeMarkers: false);
        if (!hasDeclaration || braceSeeds.Count > 0)
        {
            seeds.AddRange(braceSeeds);
        }

        AddMarkerSeeds(text, seeds);
        return seeds;
    }

    private static void AddSyntaxSeed(List<Seed> seeds, SyntaxNode node, string kind, string name, string signature,
        SyntaxToken? nameToken = null)
    {
        var span = node.GetLocation().GetLineSpan();
        var range = new CodeSymbolRange(
            span.StartLinePosition.Line + 1,
            span.StartLinePosition.Character + 1,
            span.EndLinePosition.Line + 1,
            span.EndLinePosition.Character + 1);
        // The click target is the symbol name, not the declaration start: attributes and modifiers
        // can put the declaration's first token on an earlier line or column.
        var tokenSpan = (nameToken ?? node.GetFirstToken()).GetLocation().GetLineSpan();
        var selection = new CodeSymbolRange(
            tokenSpan.StartLinePosition.Line + 1,
            tokenSpan.StartLinePosition.Character + 1,
            tokenSpan.StartLinePosition.Line + 1,
            tokenSpan.StartLinePosition.Character + 1 + Math.Max(1, name.Length));
        var openBrace = node.DescendantTokens().FirstOrDefault(token => token.IsKind(Microsoft.CodeAnalysis.CSharp.SyntaxKind.OpenBraceToken));
        CodeSymbolRange? foldingRange = null;
        if (openBrace.RawKind != 0)
        {
            var open = openBrace.GetLocation().GetLineSpan().StartLinePosition;
            foldingRange = new CodeSymbolRange(open.Line + 1, open.Character + 1, range.EndLine, range.EndColumn);
        }

        seeds.Add(new Seed(kind, name, name, Truncate(signature), range, selection, foldingRange));
    }

    /// <summary>Field/event-field declarations can name several variables; outline the first one
    /// (identical ranges would otherwise nest the siblings inside each other).</summary>
    private static void AddVariableSeed(List<Seed> seeds, SyntaxNode node, VariableDeclarationSyntax declaration, string keyword)
    {
        var variable = declaration.Variables.FirstOrDefault();
        if (variable is null)
        {
            return;
        }

        var name = variable.Identifier.Text;
        AddSyntaxSeed(seeds, node, "member", name, $"{declaration.Type} {keyword} {name}", variable.Identifier);
    }

    private static IReadOnlyList<Seed> AnalyzeXml(string text)
    {
        var drafts = new List<XmlDraft>();
        var stack = new Stack<XmlDraft>();
        try
        {
            using var reader = XmlReader.Create(new StringReader(text), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Ignore,
                IgnoreComments = false,
                IgnoreWhitespace = false,
            });
            while (reader.Read())
            {
                if (reader is not IXmlLineInfo info || !info.HasLineInfo())
                {
                    continue;
                }

                if (reader.NodeType == XmlNodeType.Element)
                {
                    // IXmlLineInfo.LinePosition is the 1-based column of the element *name*; the
                    // range starts at the '<' before it (LinePosition - 1).
                    var draft = new XmlDraft
                    {
                        Name = reader.LocalName,
                        NameLength = reader.Name.Length,
                        StartLine = info.LineNumber,
                        StartColumn = Math.Max(1, info.LinePosition - 1),
                    };
                    drafts.Add(draft);
                    if (reader.IsEmptyElement)
                    {
                        // `<Name/>` starts at LinePosition - 1 and is Name.Length + 3 wide (the
                        // qualified name, so a namespace prefix is counted).
                        draft.EndLine = info.LineNumber;
                        draft.EndColumn = info.LinePosition + reader.Name.Length + 2;
                        draft.Completed = true;
                    }
                    else
                    {
                        stack.Push(draft);
                    }
                }
                else if (reader.NodeType == XmlNodeType.EndElement && stack.Count > 0)
                {
                    var draft = stack.Pop();
                    // `</Name>`: the '<' is two columns before the reported name position and the
                    // exclusive end is Name.Length + 3 past it (qualified name).
                    draft.EndLine = info.LineNumber;
                    draft.EndColumn = Math.Max(1, info.LinePosition - 2) + reader.Name.Length + 3;
                    draft.Completed = true;
                }
            }
        }
        catch (XmlException)
        {
            // Completed elements remain usable even when a later element is malformed.
        }

        return drafts
            .Where(draft => draft.Completed)
            .Select(draft =>
            {
                var range = new CodeSymbolRange(draft.StartLine, draft.StartColumn, draft.EndLine, draft.EndColumn);
                // Selection covers the element name only; attributes and angle brackets are not
                // part of the symbol, and an element with attributes must not select past the name.
                var nameColumn = draft.StartColumn + 1;
                return new Seed("element", draft.Name, "<" + draft.Name + ">", "<" + draft.Name + ">", range,
                    new CodeSymbolRange(draft.StartLine, nameColumn, draft.StartLine, nameColumn + draft.NameLength));
            })
            .ToArray();
    }

    private static IReadOnlyList<Seed> AnalyzeJson(string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        var lineStarts = BuildUtf8LineStarts(bytes);
        var seeds = new List<Seed>();
        var frames = new Stack<JsonFrame>();
        try
        {
            var reader = new Utf8JsonReader(bytes);
            while (reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject:
                    case JsonTokenType.StartArray:
                    {
                        var startByte = (int)reader.TokenStartIndex;
                        var start = RangeAt(bytes, lineStarts, startByte, startByte + 1);
                        var container = new Seed(
                            reader.TokenType == JsonTokenType.StartObject ? "object" : "array",
                            reader.TokenType == JsonTokenType.StartObject ? "{}" : "[]",
                            reader.TokenType == JsonTokenType.StartObject ? "{}" : "[]",
                            reader.TokenType == JsonTokenType.StartObject ? "object" : "array",
                            start, start, ShowInOutline: false);
                        var ownerProperty = frames.Count > 0 ? frames.Peek().PendingProperty : null;
                        if (frames.Count > 0) frames.Peek().PendingProperty = null;

                        var seedIndex = seeds.Count;
                        seeds.Add(container);
                        frames.Push(new JsonFrame { Container = container, OwnerProperty = ownerProperty, SeedIndex = seedIndex, StartByte = startByte });
                        break;
                    }
                    case JsonTokenType.PropertyName:
                        if (frames.Count > 0)
                        {
                            var name = reader.GetString() ?? string.Empty;
                            var tokenStart = (int)reader.TokenStartIndex;
                            var tokenEnd = PropertyNameEnd(bytes, tokenStart, (int)reader.BytesConsumed);
                            // Range spans name + value (completed when the value token is read);
                            // the selection is the key text alone, without quotes or the colon.
                            var start = RangeAt(bytes, lineStarts, tokenStart, tokenStart + 1);
                            var selection = RangeAt(bytes, lineStarts,
                                Math.Min(tokenStart + 1, tokenEnd), tokenEnd);
                            frames.Peek().PendingProperty = new Seed("property", name, name, name, start, selection);
                        }

                        break;
                    case JsonTokenType.EndObject:
                    case JsonTokenType.EndArray:
                        if (frames.Count > 0)
                        {
                            var frame = frames.Pop();
                            var end = RangeAt(bytes, lineStarts, frame.StartByte, (int)reader.BytesConsumed);
                            frame.Container = frame.Container with
                            {
                                Range = new CodeSymbolRange(frame.Container.Range.StartLine, frame.Container.Range.StartColumn, end.EndLine, end.EndColumn),
                            };
                            seeds[frame.SeedIndex] = frame.Container;
                            if (frame.OwnerProperty is { } ownerProperty)
                            {
                                seeds.Add(ownerProperty with
                                {
                                    Range = new CodeSymbolRange(ownerProperty.Range.StartLine, ownerProperty.Range.StartColumn, end.EndLine, end.EndColumn),
                                });
                            }
                        }

                        break;
                    default:
                        if (frames.Count > 0 && frames.Peek().PendingProperty is { } scalarProperty
                            && reader.TokenType is not JsonTokenType.Comment)
                        {
                            var end = RangeAt(bytes, lineStarts, (int)reader.TokenStartIndex, (int)reader.BytesConsumed);
                            seeds.Add(scalarProperty with
                            {
                                Range = new CodeSymbolRange(scalarProperty.Range.StartLine, scalarProperty.Range.StartColumn, end.EndLine, end.EndColumn),
                            });
                            frames.Peek().PendingProperty = null;
                        }

                        break;
                }
            }
        }
        catch (JsonException)
        {
            // Keep completed scalar/property and closed-container seeds collected so far.
        }

        return seeds.ToArray();
    }

    private static IReadOnlyList<Seed> AnalyzeBraces(string text, bool showInOutline = true, bool includeMarkers = true)
    {
        var seeds = new List<Seed>();
        var stack = new Stack<(int Offset, char Open)>();
        var lineStarts = BuildLineStarts(text);
        for (var i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '"': SkipString(text, ref i, '"'); break;
                case '\'': SkipString(text, ref i, '\''); break;
                case '/' when i + 1 < text.Length && text[i + 1] == '/': SkipLineComment(text, ref i); break;
                case '{': stack.Push((i, '{')); break;
                case '}' when stack.Count > 0:
                {
                    var start = stack.Pop().Offset;
                    if (start < i)
                    {
                        var startPos = PositionAt(lineStarts, start, text);
                        var endPos = PositionAt(lineStarts, i, text);
                        var name = HeaderName(text, start);
                        seeds.Add(new Seed("block", name, name, name,
                            new CodeSymbolRange(startPos.Line, startPos.Column, endPos.Line, endPos.Column + 1),
                            new CodeSymbolRange(startPos.Line, startPos.Column, startPos.Line, startPos.Column + Math.Max(1, name.Length)),
                            ShowInOutline: showInOutline));
                    }

                    break;
                }
            }
        }

        if (includeMarkers)
        {
            AddMarkerSeeds(text, seeds);
        }
        return seeds;
    }

    private static IReadOnlyList<Seed> AnalyzeIndentation(string text)
    {
        var seeds = new List<Seed>();
        var lines = NormalizeLines(text);
        var stack = new Stack<(int Indent, int Line, string Name, int NameColumn)>();
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith('#')) continue;
            var indent = IndentOf(line);
            while (stack.Count > 0 && indent <= stack.Peek().Indent)
            {
                var section = stack.Pop();
                var endLine = Math.Max(section.Line, index);
                AddLineSeed(seeds, lines, section.Line, endLine, "section", section.Name, true,
                    selectionColumn: section.NameColumn);
            }

            // YAML: only mapping keys form outline sections; scalar/list values are content.
            if (TryGetYamlKey(line, out var name, out var nameColumn))
            {
                stack.Push((indent, index + 1, name, nameColumn));
            }
        }

        while (stack.Count > 0)
        {
            var section = stack.Pop();
            // A final key without a trailing newline is still a section; its range ends at the
            // last line of the document.
            AddLineSeed(seeds, lines, section.Line, lines.Length, "section", section.Name, false,
                selectionColumn: section.NameColumn);
        }

        return seeds;
    }

    /// <summary>`key: value` mapping key at the start of a YAML line (list-item keys included).
    /// Returns the 1-based column of the key text, so a list item jumps to the key instead of
    /// the `-` marker.</summary>
    private static bool TryGetYamlKey(string line, out string name, out int nameColumn)
    {
        name = string.Empty;
        nameColumn = 1;
        var indent = line.Length - line.TrimStart().Length;
        var offset = indent;
        var trimmed = line[indent..];
        if (trimmed is "---" or "...")
        {
            return false;
        }

        if (trimmed.StartsWith("- ", StringComparison.Ordinal))
        {
            offset += 2;
            while (offset < line.Length && line[offset] is ' ' or '\t')
            {
                offset++;
            }

            trimmed = line[offset..];
        }

        var colon = trimmed.IndexOf(':');
        if (colon <= 0)
        {
            return false;
        }

        if (colon + 1 < trimmed.Length && trimmed[colon + 1] is not (' ' or '\t'))
        {
            return false; // e.g. a URL or a quoted scalar
        }

        var raw = trimmed[..colon];
        var nameStart = 0;
        while (nameStart < raw.Length && raw[nameStart] is ' ' or '\t')
        {
            nameStart++;
        }

        var nameEnd = raw.Length;
        while (nameEnd > nameStart && raw[nameEnd - 1] is ' ' or '\t')
        {
            nameEnd--;
        }

        var quoted = nameEnd - nameStart >= 2 && raw[nameStart] is '"' or '\'';
        name = raw[nameStart..nameEnd].Trim('"', '\'');
        if (name.Length is <= 0 or >= 100)
        {
            name = string.Empty;
            return false;
        }

        nameColumn = offset + nameStart + (quoted ? 2 : 1);
        return true;
    }

    private static IReadOnlyList<Seed> AnalyzePython(string text)
    {
        var lines = NormalizeLines(text);
        var seeds = new List<Seed>();
        var stack = new Stack<(int Indent, int SeedIndex)>();
        var lastSignificantLine = 0;
        void CloseBlock(int endLine)
        {
            var (_, index) = stack.Pop();
            var seed = seeds[index];
            var lastLine = Math.Clamp(endLine, seed.Range.StartLine, Math.Max(seed.Range.StartLine, lines.Length));
            var endColumn = lastLine >= 1 && lastLine <= lines.Length ? lines[lastLine - 1].Length + 1 : 1;
            seeds[index] = seed with
            {
                Range = new CodeSymbolRange(seed.Range.StartLine, seed.Range.StartColumn, lastLine, endColumn),
            };
        }

        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            var trimmed = line.TrimStart();
            if (trimmed.Length == 0 || trimmed.StartsWith('#') || trimmed.StartsWith('@'))
            {
                // Blank lines, comments and decorators never end a definition block.
                continue;
            }

            var indent = IndentOf(line);
            while (stack.Count > 0 && indent <= stack.Peek().Indent)
            {
                // End at the last significant line, not at the blank/comment lines that sit
                // between the block and the next definition.
                CloseBlock(lastSignificantLine);
            }

            if (!TryParsePythonDefinition(line, out var name, out var nameColumn, out var kind))
            {
                lastSignificantLine = index + 1;
                continue;
            }

            var startLine = index + 1;
            var seed = new Seed(
                kind,
                name,
                name,
                Truncate(trimmed),
                new CodeSymbolRange(startLine, indent + 1, startLine, line.Length + 1),
                new CodeSymbolRange(startLine, nameColumn, startLine, nameColumn + Math.Max(1, name.Length)),
                PreserveEndLine: false,
                HierarchyLevel: indent);
            seeds.Add(seed);
            stack.Push((indent, seeds.Count - 1));
            lastSignificantLine = startLine;
        }

        while (stack.Count > 0)
        {
            CloseBlock(lastSignificantLine);
        }

        return seeds;
    }

    /// <summary>Recognizes `def name`, `async def name` and `class name` at the start of a
    /// stripped Python line; returns the identifier's 1-based column.</summary>
    private static bool TryParsePythonDefinition(string line, out string name, out int nameColumn, out string kind)
    {
        name = string.Empty;
        nameColumn = 1;
        kind = "member";
        var offset = line.Length - line.TrimStart().Length;
        var span = line.AsSpan(offset);
        if (span.StartsWith("async ", StringComparison.Ordinal))
        {
            span = span[6..];
            offset += 6;
        }

        int keywordLength;
        if (span.StartsWith("def ", StringComparison.Ordinal))
        {
            keywordLength = 4;
        }
        else if (span.StartsWith("class ", StringComparison.Ordinal))
        {
            keywordLength = 6;
            kind = "type";
        }
        else
        {
            return false;
        }

        var nameStart = keywordLength;
        var nameEnd = nameStart;
        while (nameEnd < span.Length && (char.IsLetterOrDigit(span[nameEnd]) || span[nameEnd] == '_'))
        {
            nameEnd++;
        }

        if (nameEnd == nameStart)
        {
            return false;
        }

        name = span[nameStart..nameEnd].ToString();
        nameColumn = offset + nameStart + 1;
        return true;
    }

    private static IReadOnlyList<Seed> AnalyzeMarkdown(string text)
    {
        var lines = NormalizeLines(text);
        // 与预览渲染共用同一套 Markdig 标题模型(ATX + Setext,排除代码围栏),
        // 保证大纲树与渲染出的标题一一对应。
        var headings = Nornia.Desktop.Markdown.MarkdownHeadingModel.ExtractHeadings(text).ToArray();
        var seeds = new List<Seed>(headings.Length);
        for (var i = 0; i < headings.Length; i++)
        {
            var heading = headings[i];
            // Keep a heading's section open through deeper headings, and close it
            // immediately before the next heading at the same or higher level.
            var endLine = lines.Length;
            for (var next = i + 1; next < headings.Length; next++)
            {
                if (headings[next].Level <= heading.Level)
                {
                    endLine = Math.Max(heading.Line, headings[next].Line - 1);
                    break;
                }
            }

            AddLineSeed(seeds, lines, heading.Line, endLine, "heading", heading.Text, false, heading.Level);
        }

        return seeds;
    }

    private static void AddLineSeed(List<Seed> seeds, string[] lines, int startLine, int endLine,
        string kind, string name, bool preserveEndLine, int? hierarchyLevel = null, int? selectionColumn = null)
    {
        var startColumn = Math.Max(1, lines[startLine - 1].Length - lines[startLine - 1].TrimStart().Length + 1);
        var endColumn = endLine <= lines.Length ? lines[endLine - 1].Length + 1 : 1;
        var range = new CodeSymbolRange(startLine, startColumn, endLine, endColumn);
        var selectionStart = Math.Max(1, selectionColumn ?? startColumn);
        seeds.Add(new Seed(kind, name, name, name, range,
            new CodeSymbolRange(startLine, selectionStart, startLine, selectionStart + Math.Max(1, name.Length)),
            PreserveEndLine: preserveEndLine, HierarchyLevel: hierarchyLevel));
    }

    private static void AddMarkerSeeds(string text, List<Seed> seeds)
    {
        var lines = NormalizeLines(text);
        var stack = new Stack<int>();
        for (var i = 0; i < lines.Length; i++)
        {
            var trimmed = lines[i].TrimStart();
            if (trimmed.StartsWith("#region", StringComparison.Ordinal))
            {
                stack.Push(i + 1);
            }
            else if (trimmed.StartsWith("#endregion", StringComparison.Ordinal) && stack.Count > 0)
            {
                var start = stack.Pop();
                if (i + 1 > start)
                {
                    AddLineSeed(seeds, lines, start, i + 1, "region", lines[start - 1].Trim(), true);
                }
            }
        }
    }

    private static CodeSymbolDocument BuildDocument(IReadOnlyList<Seed> seeds)
    {
        var ordered = seeds
            .Where(seed => seed.Range.EndLine > seed.Range.StartLine || seed.ShowInOutline)
            .OrderBy(seed => seed.Range.StartLine)
            .ThenBy(seed => seed.Range.StartColumn)
            .ThenByDescending(seed => seed.Range.EndLine)
            .ThenByDescending(seed => seed.Range.EndColumn)
            .ToArray();
        var nodes = ordered.Select(seed => new CodeSymbolNode(
            string.Empty, seed.Kind, seed.Name, seed.DisplayName, seed.Signature, seed.Range,
            seed.SelectionRange, seed.FoldingRange, seed.ShowInOutline, seed.PreserveEndLine)).ToArray();
        var roots = new List<CodeSymbolNode>();
        var children = new Dictionary<CodeSymbolNode, List<CodeSymbolNode>>(nodes.Length);
        for (var i = 0; i < nodes.Length; i++)
        {
            children[nodes[i]] = [];
        }

        var rangeStack = new Stack<int>();
        var hierarchyStack = new Stack<int>();

        for (var i = 0; i < nodes.Length; i++)
        {
            CodeSymbolNode? parent = null;
            if (ordered[i].HierarchyLevel is int childLevel)
            {
                while (hierarchyStack.Count > 0 && (ordered[hierarchyStack.Peek()].HierarchyLevel ?? int.MaxValue) >= childLevel)
                {
                    hierarchyStack.Pop();
                }

                if (hierarchyStack.Count > 0)
                {
                    parent = nodes[hierarchyStack.Peek()];
                }

                hierarchyStack.Push(i);
            }
            else
            {
                while (rangeStack.Count > 0 && !nodes[rangeStack.Peek()].Range.Contains(ordered[i].Range))
                {
                    rangeStack.Pop();
                }

                if (rangeStack.Count > 0)
                {
                    parent = nodes[rangeStack.Peek()];
                }

                rangeStack.Push(i);
            }

            if (parent is null)
            {
                roots.Add(nodes[i]);
            }
            else
            {
                nodes[i].Parent = parent;
                children[parent].Add(nodes[i]);
            }
        }

        foreach (var pair in children)
        {
            pair.Key.Children = pair.Value;
        }

        AssignIds(roots, "symbol");
        foreach (var node in nodes)
        {
            node.VisibleChildren = CodeSymbolDocument.VisibleChildren(node.Children);
        }
        return new CodeSymbolDocument(roots);
    }

    private static void AssignIds(IEnumerable<CodeSymbolNode> nodes, string parentId)
    {
        var counters = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var node in nodes)
        {
            var key = node.Kind + ":" + node.Name;
            counters.TryGetValue(key, out var count);
            counters[key] = count + 1;
            node.Id = $"{parentId}/{key}@{node.Range.StartLine}:{node.Range.StartColumn}:{count}";
            AssignIds(node.Children, node.Id);
        }
    }

    private static string[] NormalizeLines(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

    private static int[] BuildLineStarts(string text)
    {
        var starts = new List<int> { 0 };
        for (var i = 0; i < text.Length; i++) if (text[i] == '\n') starts.Add(i + 1);
        return starts.ToArray();
    }

    private static (int Line, int Column) PositionAt(int[] starts, int offset, string text)
    {
        var line = Array.BinarySearch(starts, offset);
        if (line < 0) line = ~line - 1;
        return (line + 1, offset - starts[line] + 1);
    }

    private static int[] BuildUtf8LineStarts(byte[] bytes)
    {
        var starts = new List<int>(Math.Max(16, bytes.Length / 40)) { 0 };
        var span = bytes.AsSpan();
        var pos = 0;
        while (pos < span.Length)
        {
            var rel = span[pos..].IndexOf((byte)'\n');
            if (rel < 0) break;
            pos += rel + 1;
            starts.Add(pos);
        }

        return starts.ToArray();
    }

    /// <summary>Maps UTF-8 byte offsets to a 1-based line + UTF-16 character column. Lines come
    /// from the byte index; columns must be counted in decoded characters, otherwise non-ASCII
    /// text (Chinese keys in JSON) reports byte-based columns and jumps land right of the token.</summary>
    private static CodeSymbolRange RangeAt(byte[] bytes, int[] lineStarts, int start, int end)
    {
        var startLineIdx = Array.BinarySearch(lineStarts, start);
        if (startLineIdx < 0) startLineIdx = ~startLineIdx - 1;
        startLineIdx = Math.Clamp(startLineIdx, 0, lineStarts.Length - 1);

        var endLineIdx = Array.BinarySearch(lineStarts, end);
        if (endLineIdx < 0) endLineIdx = ~endLineIdx - 1;
        endLineIdx = Math.Clamp(endLineIdx, startLineIdx, lineStarts.Length - 1);

        return new CodeSymbolRange(
            startLineIdx + 1,
            1 + Encoding.UTF8.GetCharCount(bytes, lineStarts[startLineIdx], Math.Max(0, start - lineStarts[startLineIdx])),
            endLineIdx + 1,
            1 + Encoding.UTF8.GetCharCount(bytes, lineStarts[endLineIdx], Math.Max(0, end - lineStarts[endLineIdx])));
    }

    private static int IndentOf(string line) => line.TakeWhile(ch => ch is ' ' or '\t').Sum(ch => ch == '\t' ? 4 : 1);

    /// <summary>End byte of the JSON property name token itself: <see cref="Utf8JsonReader.BytesConsumed"/>
    /// after a PropertyName token also covers the colon and following whitespace, which would make
    /// the outline selection include the separator. Trims those, then the closing quote.</summary>
    private static int PropertyNameEnd(byte[] bytes, int start, int end)
    {
        while (end > start && bytes[end - 1] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n' or (byte)':')
        {
            end--;
        }

        if (end > start + 1 && bytes[end - 1] == (byte)'"')
        {
            end--;
        }

        return Math.Max(start + 1, end);
    }

    private static string HeaderName(string text, int braceOffset)
    {
        var lineStart = text.LastIndexOf('\n', Math.Max(0, braceOffset - 1));
        var header = text[(lineStart + 1)..braceOffset].Trim();
        return header.Length == 0 ? "block" : header;
    }

    private static string TypeName(BaseTypeDeclarationSyntax type) =>
        type.Identifier.Text + (type is TypeDeclarationSyntax { TypeParameterList: { } parameters } ? parameters.ToString() : string.Empty);

    private static string TypeKeyword(BaseTypeDeclarationSyntax type) => type switch
    {
        EnumDeclarationSyntax => "enum",
        TypeDeclarationSyntax declaration => declaration.Keyword.Text,
        _ => "type",
    };

    private static string MethodParams(BaseParameterListSyntax parameters) =>
        "(" + string.Join(", ", parameters.Parameters.Select(parameter => parameter.Type?.ToString().Split('.').LastOrDefault() ?? "?")) + ")";

    private static string Truncate(string text, int maxLength = 140)
    {
        var single = text.Replace("\r", " ").Replace("\n", " ").Trim();
        return single.Length <= maxLength ? single : single[..maxLength] + "…";
    }

    private static void SkipString(string text, ref int index, char quote)
    {
        index++;
        while (index < text.Length)
        {
            if (text[index] == '\\') { index += 2; continue; }
            if (text[index] == quote) return;
            index++;
        }
    }

    private static void SkipLineComment(string text, ref int index)
    {
        while (index < text.Length && text[index] != '\n') index++;
    }

    private static void ReplaceSeed(List<Seed> seeds, Seed replacement)
    {
        var index = seeds.FindIndex(seed => seed.Kind == replacement.Kind && seed.Range.StartLine == replacement.Range.StartLine
            && seed.Range.StartColumn == replacement.Range.StartColumn && seed.Name == replacement.Name);
        if (index >= 0) seeds[index] = replacement;
    }
}
