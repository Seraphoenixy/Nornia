using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;

namespace Nornia.Desktop.Code;

/// <summary>
/// Semantic style resolved from a TextMate scope stack for the viewport code reader.
/// Supports VS Code Dark+/Light+ granularity (control keywords, variables, constants,
/// types, functions, preprocessor, operators) plus font styles.
/// </summary>
public sealed record CodeScopeStyle(string BrushResourceKey, bool Bold = false, bool Italic = false, bool Underline = false);

/// <summary>
/// Maps TextMate scope stacks to theme brush keys + font styles using VS Code's
/// last-match-wins TMTheme selector semantics.
/// </summary>
public static class CodeScopePalette
{
    private static readonly (string Fragment, string BrushKey, bool Bold, bool Italic, bool Underline)[] Rules =
    [
        ("variable", "CodeTokenVariableBrush", false, false, false),
        ("variable.parameter", "CodeTokenVariableBrush", false, false, false),
        ("variable.other.property", "CodeTokenVariableBrush", false, false, false),
        ("variable.other.constant", "CodeTokenConstantBrush", false, false, false),
        ("constant", "CodeTokenConstantBrush", false, false, false),
        ("constant.language", "CodeTokenKeywordBrush", false, false, false),
        ("constant.numeric", "CodeTokenNumberBrush", false, false, false),
        ("numeric", "CodeTokenNumberBrush", false, false, false),
        ("number", "CodeTokenNumberBrush", false, false, false),
        ("string", "CodeTokenStringBrush", false, false, false),
        ("constant.character.escape", "CodeTokenControlKeywordBrush", false, false, false),
        ("string.regexp", "CodeTokenStringBrush", false, false, false),
        ("preprocessor", "CodeTokenPreprocessorBrush", false, false, false),
        ("meta.preprocessor", "CodeTokenPreprocessorBrush", false, false, false),
        ("keyword.operator", "CodeTokenOperatorBrush", false, false, false),
        ("storage", "CodeTokenKeywordBrush", false, false, false),
        ("storage.type", "CodeTokenKeywordBrush", false, false, false),
        ("storage.modifier", "CodeTokenKeywordBrush", false, false, false),
        ("keyword", "CodeTokenKeywordBrush", false, false, false),
        ("keyword.control", "CodeTokenControlKeywordBrush", false, false, false),
        ("attribute", "CodeTokenAttributeBrush", false, false, false),
        ("entity.other.attribute-name", "CodeTokenAttributeBrush", false, false, false),
        ("entity.name.type", "CodeTokenTypeBrush", false, false, false),
        ("entity.name.class", "CodeTokenTypeBrush", false, false, false),
        ("entity.name.struct", "CodeTokenTypeBrush", false, false, false),
        ("entity.name.interface", "CodeTokenTypeBrush", false, false, false),
        ("entity.name.enum", "CodeTokenTypeBrush", false, false, false),
        ("entity.name.namespace", "CodeTokenTypeBrush", false, false, false),
        ("support.type", "CodeTokenTypeBrush", false, false, false),
        ("support.class", "CodeTokenTypeBrush", false, false, false),
        ("class", "CodeTokenTypeBrush", false, false, false),
        ("type", "CodeTokenTypeBrush", false, false, false),
        ("entity.name.tag", "CodeTokenTagBrush", false, false, false),
        ("tag", "CodeTokenTagBrush", false, false, false),
        ("entity.name.function", "CodeTokenFunctionBrush", false, false, false),
        ("support.function", "CodeTokenFunctionBrush", false, false, false),
        ("method", "CodeTokenFunctionBrush", false, false, false),
        ("function", "CodeTokenFunctionBrush", false, false, false),
        ("markup.heading", "CodeTokenTypeBrush", true, false, false),
        ("markup.fenced_code", "CodeTokenStringBrush", false, false, false),
        ("markup.raw", "CodeTokenStringBrush", false, false, false),
        ("meta.embedded.block", "CodeTokenStringBrush", false, false, false),
        ("fenced_code.block.language", "CodeTokenKeywordBrush", false, false, false),
        ("markup.bold", "TextBrush", true, false, false),
        ("markup.italic", "TextBrush", false, true, false),
        ("markup.underline.link", "CodeTokenLinkBrush", false, false, true),
        ("url", "CodeTokenLinkBrush", false, false, false),
        ("link", "CodeTokenLinkBrush", false, false, false),
        ("comment", "CodeTokenCommentBrush", false, true, false),
    ];

    private static readonly ConcurrentDictionary<string, CodeScopeStyle?> Cache = new(StringComparer.Ordinal);
    private static int _insertCount;

    public static CodeScopeStyle? Resolve(IReadOnlyList<string>? scopes)
    {
        if (scopes is null || scopes.Count == 0)
        {
            return null;
        }

        var key = scopes.Count == 1 ? scopes[0] : string.Join('\n', scopes);
        if (Cache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        CodeScopeStyle? style = null;
        for (var s = 0; s < scopes.Count; s++)
        {
            var scope = scopes[s];
            for (var r = 0; r < Rules.Length; r++)
            {
                var rule = Rules[r];
                if (scope.Contains(rule.Fragment, StringComparison.OrdinalIgnoreCase))
                {
                    style = new CodeScopeStyle(rule.BrushKey, rule.Bold, rule.Italic, rule.Underline);
                }
            }
        }

        if (Cache.Count > 4096 && Interlocked.Increment(ref _insertCount) % 512 == 0)
        {
            Cache.Clear();
        }

        Cache[key] = style;
        return style;
    }
}
