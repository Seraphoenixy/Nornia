using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using TextMateSharp.Grammars;

namespace Nornia.Desktop.Code;

/// <summary>
/// Lightweight token span for viewport rendering. Carries the resolved <see cref="CodeScopeStyle"/>
/// directly so the render loop performs zero scope-string allocations.
/// </summary>
public readonly record struct ViewportTokenSpan(int Start, int Length, CodeScopeStyle Style);

/// <summary>
/// Viewport-first, state-cached TextMate tokenizer aligned with VS Code's tokenization model:
/// - Synchronously tokenizes the visible viewport within a small time budget so the first paint
///   already has final syntax colors (eliminating the uncolored-to-colored flash).
/// - Caches <see cref="IStateStack"/> checkpoints every <see cref="CheckpointStride"/> lines so
///   scrolling never re-tokenizes from line 1.
/// - Skips lines exceeding <see cref="MaxTokenizedLineLength"/> (20,000 chars) to avoid Oniguruma
///   backtracking stalls on minified files.
/// </summary>
public sealed class ViewportTextMateTokenizer
{
    public const int CheckpointStride = 32;
    public const int MaxTokenizedLineLength = 20_000;
    private const int MaxTokensPerLine = 4_096;

    private readonly IGrammarCatalog _catalog;
    private readonly TextMateGrammarStore _grammars;
    private readonly object _stateGate = new();

    private CodeTextBuffer _buffer = CodeTextBuffer.Empty;
    private CodeFileType _fileType = CodeFileType.PlainText();
    private LanguageProfile _profile = new("plaintext", "text.plain", string.Empty, false);
    private IGrammar? _grammar;
    private object? _grammarGate;
    private bool _grammarLoadAttempted;
    private int _generation;

    // Exact state stack at the start of line K (where (K - 1) % CheckpointStride == 0).
    private readonly Dictionary<int, IStateStack> _checkpoints = [];
    // Exact tokenized lines (1-based line -> spans).
    private readonly Dictionary<int, ViewportTokenSpan[]> _exactTokens = [];
    // Provisional tokens for lines jumped to before checkpoints caught up.
    private readonly Dictionary<int, ViewportTokenSpan[]> _provisionalTokens = [];

    public ViewportTextMateTokenizer(IGrammarCatalog? catalog = null, TextMateGrammarStore? grammars = null)
    {
        _catalog = catalog ?? BuiltInGrammarCatalog.Instance;
        _grammars = grammars ?? TextMateGrammarStore.Shared;
    }

    public int Generation => Volatile.Read(ref _generation);

    /// <summary>Raised (on a worker thread) once the language grammar finished loading, so the
    /// viewport can re-render with tokens on the next frame.</summary>
    public event EventHandler? GrammarLoaded;

    /// <summary>
    /// Starts a single background grammar load that is independent of any scroll-driven
    /// cancellation. Scroll catch-ups are cancelled and restarted rapidly; loading the grammar
    /// inside them could therefore be cancelled forever and leave the document uncolored.
    /// </summary>
    public void QueueGrammarLoad()
    {
        int generation;
        lock (_stateGate)
        {
            if (IsPlainText() || _grammar is not null || _grammarLoadAttempted)
            {
                return;
            }

            _grammarLoadAttempted = true;
            generation = _generation;
        }

        _ = Task.Run(() =>
        {
            lock (_stateGate)
            {
                if (generation != _generation || !LoadGrammarLocked())
                {
                    return;
                }
            }

            GrammarLoaded?.Invoke(this, EventArgs.Empty);
        });
    }

    public void SetDocument(CodeTextBuffer buffer, CodeFileType fileType)
    {
        lock (_stateGate)
        {
            _generation++;
            _buffer = buffer;
            _fileType = fileType;
            _profile = _catalog.GetProfile(fileType);
            _grammar = null;
            _grammarGate = null;
            _grammarLoadAttempted = false;
            _checkpoints.Clear();
            _exactTokens.Clear();
            _provisionalTokens.Clear();

            if (IsPlainText())
            {
                return;
            }

            _checkpoints[1] = StateStack.NULL;
        }
    }

    public bool IsPlainText() =>
        _fileType.LanguageId is "plaintext" or "log" ||
        string.Equals(_profile.ScopeName, "text.plain", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Ensures lines [<paramref name="startLine"/>..<paramref name="endLine"/>] have tokens ready
    /// within <paramref name="timeBudget"/>. Returns whether exact state reached
    /// <paramref name="endLine"/> (false means background catch-up is needed).
    /// </summary>
    public bool EnsureRangeTokenized(int startLine, int endLine, TimeSpan timeBudget)
    {
        CodeTextBuffer buffer;
        LanguageProfile profile;
        int generation;
        IGrammar? grammar;
        object? grammarGate;
        var needsGrammarLoad = false;

        lock (_stateGate)
        {
            if (IsPlainText() || _buffer.TextLength == 0)
            {
                return true;
            }

            if (_grammar is null && _grammars.HasGrammar(_profile.ScopeName))
            {
                // The grammar is already compiled in the shared store: attaching it is cheap and
                // gives this document final colors on the first frame instead of a late repaint.
                LoadGrammarLocked();
            }

            if (_grammar is null)
            {
                // Never compile Oniguruma grammars synchronously on the UI thread.
                needsGrammarLoad = true;
                buffer = _buffer;
                profile = _profile;
                generation = _generation;
                grammar = null;
                grammarGate = null;
            }
            else
            {
                buffer = _buffer;
                profile = _profile;
                generation = _generation;
                grammar = _grammar;
                grammarGate = _grammarGate;
            }
        }

        if (needsGrammarLoad)
        {
            QueueGrammarLoad();
            return false;
        }

        if (grammar is null || grammarGate is null)
        {
            return true;
        }

        var clampedStart = Math.Clamp(startLine, 1, buffer.LineCount);
        var clampedEnd = Math.Clamp(endLine, clampedStart, buffer.LineCount);

        // Fast check: all requested lines already have exact tokens.
        lock (_stateGate)
        {
            if (generation != _generation)
            {
                return true;
            }

            var allCached = true;
            for (var line = clampedStart; line <= clampedEnd; line++)
            {
                if (!_exactTokens.ContainsKey(line))
                {
                    allCached = false;
                    break;
                }
            }

            if (allCached)
            {
                return true;
            }
        }

        var deadline = Stopwatch.GetTimestamp() + (long)(timeBudget.TotalSeconds * Stopwatch.Frequency);

        // Find the highest exact checkpoint <= clampedStart.
        var scanLine = 1;
        IStateStack state = StateStack.NULL;
        lock (_stateGate)
        {
            if (generation != _generation)
            {
                return true;
            }

            var targetCheckpoint = ((clampedStart - 1) / CheckpointStride) * CheckpointStride + 1;
            for (var cp = targetCheckpoint; cp >= 1; cp -= CheckpointStride)
            {
                if (_checkpoints.TryGetValue(cp, out var cpState))
                {
                    scanLine = cp;
                    state = cpState;
                    break;
                }
            }
        }

        // A jump deep into a large file has no nearby checkpoint. Scanning from line 1 on the UI
        // thread would burn the whole budget on every frame while the background catch-up is still
        // catching up; paint approximated viewport colors immediately instead.
        if (clampedStart - scanLine > 2_000)
        {
            TokenizeProvisionalRange(buffer, profile, grammar, grammarGate, clampedStart, clampedEnd, generation);
            return false;
        }

        while (scanLine <= clampedEnd)
        {
            if (Stopwatch.GetTimestamp() >= deadline && scanLine > 1)
            {
                if (scanLine <= clampedStart)
                {
                    TokenizeProvisionalRange(buffer, profile, grammar, grammarGate, clampedStart, clampedEnd, generation);
                }

                return false;
            }

            ViewportTokenSpan[] lineSpans;
            if (buffer.GetLineLength(scanLine) <= MaxTokenizedLineLength)
            {
                var lineText = buffer.GetLineString(scanLine);
                if (!Monitor.TryEnter(grammarGate, 0))
                {
                    return false;
                }

                try
                {
                    var result = grammar.TokenizeLine(new LineText(lineText), state, TimeSpan.FromMilliseconds(25));
                    state = result.RuleStack;
                    lineSpans = ConvertTokens(result.Tokens, profile, lineText);
                }
                finally
                {
                    Monitor.Exit(grammarGate);
                }
            }
            else
            {
                lineSpans = [];
            }

            lock (_stateGate)
            {
                if (generation != _generation)
                {
                    return true;
                }

                var nextLine = scanLine + 1;
                if (nextLine <= buffer.LineCount && (nextLine - 1) % CheckpointStride == 0)
                {
                    _checkpoints[nextLine] = state;
                }

                // Store exact tokens for lines in or near the viewport (or small files).
                if (scanLine >= clampedStart || buffer.LineCount <= 4_000)
                {
                    _exactTokens[scanLine] = lineSpans;
                    _provisionalTokens.Remove(scanLine);
                }
            }

            scanLine++;
        }

        return true;
    }

    /// <summary>
    /// Advances exact checkpoints in the background up to <paramref name="targetLine"/> and
    /// populates exact tokens for [<paramref name="visibleStart"/>..<paramref name="visibleEnd"/>].
    /// </summary>
    public Task<bool> CatchUpAsync(int targetLine, int visibleStart, int visibleEnd, CancellationToken cancellationToken)
    {
        int generation;
        CodeTextBuffer buffer;
        LanguageProfile profile;

        lock (_stateGate)
        {
            if (IsPlainText() || _buffer.TextLength == 0)
            {
                return Task.FromResult(false);
            }

            generation = _generation;
            buffer = _buffer;
            profile = _profile;
        }

        return Task.Run(() =>
        {
            IGrammar? grammar;
            object? grammarGate;
            lock (_stateGate)
            {
                if (generation != _generation || !EnsureGrammarLoadedLocked())
                {
                    return false;
                }

                grammar = _grammar;
                grammarGate = _grammarGate;
            }

            if (grammar is null || grammarGate is null)
            {
                return false;
            }
            var clampedTarget = Math.Clamp(targetLine, 1, buffer.LineCount);
            var scanLine = 1;
            IStateStack state = StateStack.NULL;

            lock (_stateGate)
            {
                if (generation != _generation)
                {
                    return false;
                }

                var maxCp = ((clampedTarget - 1) / CheckpointStride) * CheckpointStride + 1;
                for (var cp = maxCp; cp >= 1; cp -= CheckpointStride)
                {
                    if (_checkpoints.TryGetValue(cp, out var cpState))
                    {
                        scanLine = cp;
                        state = cpState;
                        break;
                    }
                }
            }

            while (scanLine <= clampedTarget)
            {
                if (cancellationToken.IsCancellationRequested || generation != Volatile.Read(ref _generation))
                {
                    return false;
                }

                ViewportTokenSpan[]? lineSpans = null;
                var inVisible = scanLine >= visibleStart && scanLine <= visibleEnd;

                if (buffer.GetLineLength(scanLine) <= MaxTokenizedLineLength)
                {
                    var lineText = buffer.GetLineString(scanLine);
                    lock (grammarGate)
                    {
                        var result = grammar.TokenizeLine(new LineText(lineText), state, TimeSpan.FromMilliseconds(25));
                        state = result.RuleStack;
                        if (inVisible)
                        {
                            lineSpans = ConvertTokens(result.Tokens, profile, lineText);
                        }
                    }
                }
                else if (inVisible)
                {
                    lineSpans = [];
                }

                lock (_stateGate)
                {
                    if (generation != _generation)
                    {
                        return false;
                    }

                    var nextLine = scanLine + 1;
                    if (nextLine <= buffer.LineCount && (nextLine - 1) % CheckpointStride == 0)
                    {
                        _checkpoints[nextLine] = state;
                    }

                    if (lineSpans is not null)
                    {
                        _exactTokens[scanLine] = lineSpans;
                        _provisionalTokens.Remove(scanLine);
                    }
                }

                scanLine++;
            }

            return true;
        }, cancellationToken);
    }

    public IReadOnlyList<ViewportTokenSpan> GetLineTokens(int oneBasedLine)
    {
        lock (_stateGate)
        {
            if (_exactTokens.TryGetValue(oneBasedLine, out var exact))
            {
                return exact;
            }

            if (_provisionalTokens.TryGetValue(oneBasedLine, out var provisional))
            {
                return provisional;
            }

            return [];
        }
    }

    private void TokenizeProvisionalRange(
        CodeTextBuffer buffer,
        LanguageProfile profile,
        IGrammar grammar,
        object grammarGate,
        int startLine,
        int endLine,
        int generation)
    {
        IStateStack state = StateStack.NULL;
        endLine = Math.Min(endLine, startLine + 150);
        for (var line = startLine; line <= endLine; line++)
        {
            if (generation != Volatile.Read(ref _generation))
            {
                return;
            }

            ViewportTokenSpan[] spans;
            if (buffer.GetLineLength(line) <= MaxTokenizedLineLength)
            {
                var lineText = buffer.GetLineString(line);
                lock (grammarGate)
                {
                    var result = grammar.TokenizeLine(new LineText(lineText), state, TimeSpan.FromMilliseconds(15));
                    state = result.RuleStack;
                    spans = ConvertTokens(result.Tokens, profile, lineText);
                }
            }
            else
            {
                spans = [];
            }

            lock (_stateGate)
            {
                if (generation != _generation)
                {
                    return;
                }

                if (!_exactTokens.ContainsKey(line))
                {
                    _provisionalTokens[line] = spans;
                }
            }
        }
    }

    private bool EnsureGrammarLoadedLocked()
    {
        if (_grammar is not null)
        {
            return true;
        }

        if (_grammarLoadAttempted)
        {
            return false;
        }

        _grammarLoadAttempted = true;
        return LoadGrammarLocked();
    }

    /// <summary>Loads the grammar; the caller owns the "only once per document" bookkeeping.</summary>
    private bool LoadGrammarLocked()
    {
        if (_grammar is not null)
        {
            return true;
        }

        try
        {
            TextMateNativeRuntime.EnsureRegistered();
            var loaded = _grammars.GetOrLoad(_profile.ScopeName);
            _grammar = loaded.Grammar;
            _grammarGate = loaded.Gate;
            return true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or TypeInitializationException or InvalidOperationException)
        {
            return false;
        }
    }

    private static ViewportTokenSpan[] ConvertTokens(
        IReadOnlyCollection<TextMateSharp.Grammars.IToken> resultTokens,
        LanguageProfile profile,
        string lineText)
    {
        if (resultTokens.Count == 0)
        {
            return [];
        }

        var list = new List<ViewportTokenSpan>(Math.Min(resultTokens.Count, MaxTokensPerLine));
        var count = 0;
        var lineSpan = lineText.AsSpan();

        foreach (var token in resultTokens)
        {
            if (++count > MaxTokensPerLine)
            {
                break;
            }

            var start = Math.Clamp(token.StartIndex, 0, lineText.Length);
            var end = Math.Clamp(token.EndIndex, start, lineText.Length);
            var length = end - start;
            if (length <= 0)
            {
                continue;
            }

            var style = CodeScopePalette.Resolve(token.Scopes);
            if (style is null && TextMateLanguageTokenizer.IsLanguageKeyword(profile.LanguageId, lineSpan.Slice(start, length)))
            {
                style = new CodeScopeStyle("CodeTokenKeywordBrush");
            }

            if (style is not null)
            {
                list.Add(new ViewportTokenSpan(start, length, style));
            }
        }

        return list.Count == 0 ? [] : list.ToArray();
    }
}
