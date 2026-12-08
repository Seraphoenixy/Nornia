using Nornia.Desktop.Code;
using Nornia.Desktop.Services;
using Nornia.Desktop.ViewModels;
using Nornia.Desktop.Views.Controls;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Nornia.Desktop.Views;

/// <summary>
/// Read-only code renderer: maps ViewModel state (text, language, display options,
/// search matches, folding and go-to-line requests) onto <see cref="ReadOnlyCodeViewport"/>
/// plus VS Code-style overview ruler, sticky scroll and minimap.
/// </summary>
public partial class CodeDocumentView : UserControl
{
    internal static string MonoFontFamilyValue =>
        (Application.Current?.TryFindResource("MonoFontFamily") as FontFamily)?.Source
        ?? ViewFonts.MonoFamily;

    public static readonly DependencyProperty SourceTextProperty = DependencyProperty.Register(
        nameof(SourceText), typeof(string), typeof(CodeDocumentView),
        new FrameworkPropertyMetadata(string.Empty, FrameworkPropertyMetadataOptions.AffectsRender, OnSourceTextChanged));

    public static readonly DependencyProperty HighlightingNameProperty = DependencyProperty.Register(
        nameof(HighlightingName), typeof(string), typeof(CodeDocumentView),
        new FrameworkPropertyMetadata(string.Empty, OnLanguageChanged));

    public static readonly DependencyProperty LanguageIdProperty = DependencyProperty.Register(
        nameof(LanguageId), typeof(string), typeof(CodeDocumentView),
        new FrameworkPropertyMetadata(string.Empty, OnLanguageChanged));

    public static readonly DependencyProperty WordWrapProperty = DependencyProperty.Register(
        nameof(WordWrap), typeof(bool), typeof(CodeDocumentView),
        new FrameworkPropertyMetadata(false, OnWordWrapChanged));

    public static readonly DependencyProperty ShowLineNumbersProperty = DependencyProperty.Register(
        nameof(ShowLineNumbers), typeof(bool), typeof(CodeDocumentView),
        new FrameworkPropertyMetadata(true, OnShowLineNumbersChanged));

    public static readonly DependencyProperty ShowIndentGuidesProperty = DependencyProperty.Register(
        nameof(ShowIndentGuides), typeof(bool), typeof(CodeDocumentView),
        new FrameworkPropertyMetadata(true, OnShowIndentGuidesChanged));

    public static readonly DependencyProperty ShowFoldingControlsProperty = DependencyProperty.Register(
        nameof(ShowFoldingControls), typeof(bool), typeof(CodeDocumentView),
        new FrameworkPropertyMetadata(true, OnShowFoldingControlsChanged));

    public static readonly DependencyProperty EditorFontSizeProperty = DependencyProperty.Register(
        nameof(EditorFontSize), typeof(double), typeof(CodeDocumentView),
        new FrameworkPropertyMetadata(14.0, OnEditorFontSizeChanged));

    public static readonly DependencyProperty ShowMinimapProperty = DependencyProperty.Register(
        nameof(ShowMinimap), typeof(bool), typeof(CodeDocumentView),
        new FrameworkPropertyMetadata(false, OnShowMinimapChanged));

    public static readonly DependencyProperty ShowStickyScrollProperty = DependencyProperty.Register(
        nameof(ShowStickyScroll), typeof(bool), typeof(CodeDocumentView),
        new FrameworkPropertyMetadata(true, OnShowStickyScrollChanged));

    public static readonly DependencyProperty MinimapRenderCharactersProperty = DependencyProperty.Register(
        nameof(MinimapRenderCharacters), typeof(bool), typeof(CodeDocumentView),
        new FrameworkPropertyMetadata(false, OnMinimapVisualsChanged));

    public static readonly DependencyProperty MinimapWidthProperty = DependencyProperty.Register(
        nameof(MinimapWidth), typeof(double), typeof(CodeDocumentView),
        new FrameworkPropertyMetadata(130d, OnMinimapVisualsChanged));

    public static readonly DependencyProperty LineNumbersRelativeProperty = DependencyProperty.Register(
        nameof(LineNumbersRelative), typeof(bool), typeof(CodeDocumentView),
        new FrameworkPropertyMetadata(false, OnLineNumbersModeChanged));

    public static readonly DependencyProperty RulerColumnsProperty = DependencyProperty.Register(
        nameof(RulerColumns), typeof(double[]), typeof(CodeDocumentView),
        new FrameworkPropertyMetadata(null, OnRulerColumnsChanged));

    public static readonly DependencyProperty PresentationSnapshotProperty = DependencyProperty.Register(
        nameof(PresentationSnapshot), typeof(CodePresentationSnapshot), typeof(CodeDocumentView),
        new FrameworkPropertyMetadata(null, OnPresentationSnapshotChanged));

    public static readonly DependencyProperty GlobalLineStartProperty = DependencyProperty.Register(
        nameof(GlobalLineStart), typeof(int), typeof(CodeDocumentView),
        new FrameworkPropertyMetadata(1, OnGlobalLineStartChanged));

    private readonly DispatcherTimer _minimapThrottle;
    private readonly HashSet<int> _matchLines = [];
    private CodePresentationSnapshot? _presentationSnapshot;
    private IReadOnlyDictionary<int, CodeTokenKind> _minimapTokenKindByLine = new Dictionary<int, CodeTokenKind>();
    private MinimapLayout.Map _minimapLayout = default!;
    private bool _minimapDirty;
    private bool _isDraggingMinimap;
    // Overview ruler: the match geometry only changes when the match set or size changes, so
    // caret movement just moves one rectangle instead of re-emitting thousands of figures.
    private bool _overviewMatchesDirty = true;
    private Rectangle? _overviewCaretMarker;
    private int _lastOverviewCaretLine = -1;
    private (int Line, int Column, bool CenterVertically, bool Emphasize, int SelectionLength)? _pendingJump;

    private Brush _minimapTextBrush = Brushes.Gray;
    private Brush _minimapMatchBrush = Brushes.Transparent;
    private Brush _minimapViewportFill = Brushes.Transparent;
    private Brush _minimapViewportBorder = Brushes.Transparent;
    private Dictionary<CodeTokenKind, Brush> _minimapTokenBrushCache = [];

    public event EventHandler<int>? CaretLineChanged;
    public event EventHandler? CaretPositionChanged;
    public event EventHandler? SelectionChanged;
    public event EventHandler? DocumentChanged;

    public CodeDocumentView()
    {
        InitializeComponent();

        _minimapThrottle = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(110),
        };
        _minimapThrottle.Tick += (_, _) =>
        {
            _minimapThrottle.Stop();
            if (_minimapDirty)
            {
                _minimapDirty = false;
                DrawMinimap();
            }
        };

        Viewport.EditorFontFamily = new FontFamily(MonoFontFamilyValue);
        Viewport.EditorFontSize = EditorFontSize;
        Viewport.DocumentChanged += (_, _) => DocumentChanged?.Invoke(this, EventArgs.Empty);
        Viewport.CaretPositionChanged += OnViewportCaretChanged;
        Viewport.SelectionChanged += (_, _) => SelectionChanged?.Invoke(this, EventArgs.Empty);
        Viewport.ScrollChanged += OnViewportScrollChanged;
        Viewport.FoldStateChanged += (_, _) => UpdateSticky();
        Viewport.ViewportSizeChanged += (_, _) =>
        {
            UpdateScrollBarInsets();
            TryApplyPendingJump();
        };
        // Ctrl+wheel zoom: the DP is two-way bound to the tab's font size, so the change persists
        // through the same settings path as the editor font-size control.
        Viewport.ZoomRequested += (_, delta) =>
            EditorFontSize = Math.Clamp(EditorFontSize + delta, 8, 28);

        MinimapCanvas.MouseLeftButtonDown += OnMinimapMouseDown;
        MinimapCanvas.MouseMove += OnMinimapMouseMove;
        MinimapCanvas.MouseLeftButtonUp += OnMinimapMouseUp;
        MinimapCanvas.SizeChanged += (_, _) => RequestMinimapDraw();
        CodeOverviewCanvas.SizeChanged += (_, _) =>
        {
            _overviewMatchesDirty = true;
            RedrawCodeOverview();
        };

        ThemeEvents.ThemeChanged += OnThemeChanged;
        Unloaded += (_, _) => ThemeEvents.ThemeChanged -= OnThemeChanged;
        Loaded += (_, _) =>
        {
            ApplyTheme();
            UpdateScrollBarInsets();
            TryApplyPendingJump();
        };

        ApplyTheme();
        UpdateScrollBarInsets();
    }

    /// <summary>概览标尺宽度与它左侧的间距,与 XAML 中 CodeOverviewCanvas 的尺寸保持一致。</summary>
    private const double OverviewRulerWidth = 6;
    private const double OverviewRulerGap = 4;

    /// <summary>右缘从内到外依次是:文本区 | 概览标尺(6px) | 间距(4px) | 竖轴滚动条。
    /// 吸顶段头横向拉伸时必须让出后两者,否则顶部的滚动条轨道与滑块会被不透明段头盖住,
    /// 该区间无法点击/拖动。滚动条隐藏时标尺贴右缘,段头仍让出标尺宽度。</summary>
    private void UpdateScrollBarInsets()
    {
        var barWidth = Viewport.VerticalScrollBarWidth;
        CodeOverviewCanvas.Margin = new Thickness(0, 0, barWidth + OverviewRulerGap, 0);
        StickyHost.Margin = new Thickness(0, 0, barWidth + OverviewRulerGap + OverviewRulerWidth, 0);
    }

    public string SourceText
    {
        get => (string)GetValue(SourceTextProperty);
        set => SetValue(SourceTextProperty, value);
    }

    public string HighlightingName
    {
        get => (string)GetValue(HighlightingNameProperty);
        set => SetValue(HighlightingNameProperty, value);
    }

    public string LanguageId
    {
        get => (string)GetValue(LanguageIdProperty);
        set => SetValue(LanguageIdProperty, value);
    }

    public bool WordWrap
    {
        get => (bool)GetValue(WordWrapProperty);
        set => SetValue(WordWrapProperty, value);
    }

    public bool ShowLineNumbers
    {
        get => (bool)GetValue(ShowLineNumbersProperty);
        set => SetValue(ShowLineNumbersProperty, value);
    }

    public bool ShowIndentGuides
    {
        get => (bool)GetValue(ShowIndentGuidesProperty);
        set => SetValue(ShowIndentGuidesProperty, value);
    }

    public bool ShowFoldingControls
    {
        get => (bool)GetValue(ShowFoldingControlsProperty);
        set => SetValue(ShowFoldingControlsProperty, value);
    }

    public double EditorFontSize
    {
        get => (double)GetValue(EditorFontSizeProperty);
        set => SetValue(EditorFontSizeProperty, value);
    }

    public bool ShowMinimap
    {
        get => (bool)GetValue(ShowMinimapProperty);
        set => SetValue(ShowMinimapProperty, value);
    }

    public bool ShowStickyScroll
    {
        get => (bool)GetValue(ShowStickyScrollProperty);
        set => SetValue(ShowStickyScrollProperty, value);
    }

    public bool MinimapRenderCharacters
    {
        get => (bool)GetValue(MinimapRenderCharactersProperty);
        set => SetValue(MinimapRenderCharactersProperty, value);
    }

    public double MinimapWidth
    {
        get => (double)GetValue(MinimapWidthProperty);
        set => SetValue(MinimapWidthProperty, value);
    }

    public bool LineNumbersRelative
    {
        get => (bool)GetValue(LineNumbersRelativeProperty);
        set => SetValue(LineNumbersRelativeProperty, value);
    }

    public double[] RulerColumns
    {
        get => (double[])GetValue(RulerColumnsProperty);
        set => SetValue(RulerColumnsProperty, value);
    }

    public CodePresentationSnapshot? PresentationSnapshot
    {
        get => (CodePresentationSnapshot?)GetValue(PresentationSnapshotProperty);
        set => SetValue(PresentationSnapshotProperty, value);
    }

    public int GlobalLineStart
    {
        get => (int)GetValue(GlobalLineStartProperty);
        set => SetValue(GlobalLineStartProperty, value);
    }

    internal ReadOnlyCodeViewport ViewportControl => Viewport;
    public int LineCount => Viewport.LineCount;
    public int TextLength => Viewport.Buffer.TextLength;
    public int CaretLine => Viewport.CaretLine;
    public int CaretColumn => Viewport.CaretColumn;
    public bool HasSelection => Viewport.HasSelection;
    public string SelectedText => Viewport.SelectedText;
    public double LineHeight => Viewport.LineHeight;
    public double ViewportActualHeight => Viewport.ViewportHeight;

    public int ToLocalLine(int globalLine) => Math.Max(1, globalLine - GlobalLineStart + 1);
    public int ToGlobalLine(int localLine) => Math.Max(1, GlobalLineStart + localLine - 1);

    public void FocusEditor() => Viewport.Focus();

    public (int Start, int End)? GetSelectionOffsets() => Viewport.GetSelectionOffsets();

    public (int Chars, int Lines) GetSelectionMetrics()
    {
        if (!Viewport.HasSelection) return (0, 0);
        var selected = Viewport.SelectedText;
        if (string.IsNullOrEmpty(selected)) return (0, 0);
        var lineCount = 1;
        foreach (var ch in selected)
        {
            if (ch == '\n') lineCount++;
        }

        return (selected.Length, lineCount);
    }

    private static void OnSourceTextChanged(DependencyObject source, DependencyPropertyChangedEventArgs args)
    {
        var view = (CodeDocumentView)source;
        view.SetDocument(args.NewValue as string ?? string.Empty);
    }

    private static void OnLanguageChanged(DependencyObject source, DependencyPropertyChangedEventArgs args)
    {
        var view = (CodeDocumentView)source;
        view.Viewport.SetLanguage(view.ResolveEffectiveFileType());
    }

    private static void OnWordWrapChanged(DependencyObject source, DependencyPropertyChangedEventArgs args) =>
        ((CodeDocumentView)source).Viewport.WordWrap = (bool)args.NewValue;

    private static void OnShowLineNumbersChanged(DependencyObject source, DependencyPropertyChangedEventArgs args) =>
        ((CodeDocumentView)source).Viewport.ShowLineNumbers = (bool)args.NewValue;

    private static void OnShowIndentGuidesChanged(DependencyObject source, DependencyPropertyChangedEventArgs args) =>
        ((CodeDocumentView)source).Viewport.ShowIndentGuides = (bool)args.NewValue;

    private static void OnShowFoldingControlsChanged(DependencyObject source, DependencyPropertyChangedEventArgs args) =>
        ((CodeDocumentView)source).Viewport.ShowFoldingControls = (bool)args.NewValue;

    private static void OnEditorFontSizeChanged(DependencyObject source, DependencyPropertyChangedEventArgs args)
    {
        var view = (CodeDocumentView)source;
        view.Viewport.EditorFontSize = Math.Clamp((double)args.NewValue, 8, 28);
        view.InvalidateSticky();
        view.UpdateSticky();
    }

    private static void OnShowMinimapChanged(DependencyObject source, DependencyPropertyChangedEventArgs args) =>
        ((CodeDocumentView)source).RefreshMinimapVisibility();

    private static void OnShowStickyScrollChanged(DependencyObject source, DependencyPropertyChangedEventArgs args)
    {
        var view = (CodeDocumentView)source;
        view.InvalidateSticky();
        view.UpdateSticky();
    }

    private static void OnMinimapVisualsChanged(DependencyObject source, DependencyPropertyChangedEventArgs args)
    {
        var view = (CodeDocumentView)source;
        view.MinimapHost.Width = Math.Clamp(view.MinimapWidth, 60, 260);
        view.RequestMinimapDraw();
    }

    private static void OnLineNumbersModeChanged(DependencyObject source, DependencyPropertyChangedEventArgs args) =>
        ((CodeDocumentView)source).Viewport.LineNumbersRelative = (bool)args.NewValue;

    private static void OnRulerColumnsChanged(DependencyObject source, DependencyPropertyChangedEventArgs args) =>
        ((CodeDocumentView)source).Viewport.RulerColumns = args.NewValue as double[] ?? [];

    private static void OnGlobalLineStartChanged(DependencyObject source, DependencyPropertyChangedEventArgs args) =>
        ((CodeDocumentView)source).Viewport.GlobalLineStart = Math.Max(1, (int)args.NewValue);

    private static void OnPresentationSnapshotChanged(DependencyObject source, DependencyPropertyChangedEventArgs args)
    {
        var view = (CodeDocumentView)source;
        view._presentationSnapshot = args.NewValue as CodePresentationSnapshot;
        view.Viewport.SetPresentationSnapshot(view._presentationSnapshot);

        if (args.NewValue is CodePresentationSnapshot { MinimapKindByLine: not null } snapshot)
        {
            view._minimapTokenKindByLine = snapshot.MinimapKindByLine;
        }
        else
        {
            var fallback = new Dictionary<int, CodeTokenKind>();
            if (args.NewValue is CodePresentationSnapshot plain)
            {
                foreach (var token in plain.Tokens)
                {
                    if (!fallback.ContainsKey(token.Line))
                    {
                        fallback[token.Line] = token.Kind;
                    }
                }
            }

            view._minimapTokenKindByLine = fallback;
        }

        view.RefreshMinimapVisibility();
        view.RequestMinimapDraw();
    }

    private void SetDocument(string text)
    {
        Viewport.SetDocument(text, ResolveEffectiveFileType());
        RefreshMinimapVisibility();
        RequestMinimapDraw();
        _overviewMatchesDirty = true;
        RedrawCodeOverview();
        InvalidateSticky();
        UpdateSticky();
        TryApplyPendingJump();
    }

    private CodeFileType ResolveEffectiveFileType()
    {
        if (!string.IsNullOrWhiteSpace(LanguageId))
        {
            var byId = ResolveFileType(LanguageId);
            if (!string.Equals(byId.LanguageId, "plaintext", StringComparison.OrdinalIgnoreCase))
            {
                return byId;
            }
        }

        return ResolveFileType(HighlightingName);
    }

    private static CodeFileType ResolveFileType(string? highlightingName)
    {
        if (string.IsNullOrWhiteSpace(highlightingName))
        {
            return CodeFileType.PlainText();
        }

        foreach (var profile in BuiltInGrammarCatalog.Instance.Profiles)
        {
            if (profile.LanguageId.Equals(highlightingName, StringComparison.OrdinalIgnoreCase))
            {
                return new CodeFileType(profile.LanguageId, highlightingName, highlightingName, string.Empty, CodeOutlineKind.None);
            }
        }

        var byExt = CodeFileTypeRegistry.Instance.FromExtension(highlightingName);
        if (!string.Equals(byExt.LanguageId, "plaintext", StringComparison.OrdinalIgnoreCase))
        {
            return byExt;
        }

        return highlightingName.ToLowerInvariant() switch
        {
            "c#" => CodeFileTypeRegistry.Instance.FromExtension("cs"),
            "c++" => CodeFileTypeRegistry.Instance.FromExtension("cpp"),
            "c" => CodeFileTypeRegistry.Instance.FromExtension("c"),
            "typescript" => CodeFileTypeRegistry.Instance.FromExtension("ts"),
            "javascript" => CodeFileTypeRegistry.Instance.FromExtension("js"),
            "python" => CodeFileTypeRegistry.Instance.FromExtension("py"),
            "json" => CodeFileTypeRegistry.Instance.FromExtension("json"),
            "xml" => CodeFileTypeRegistry.Instance.FromExtension("xml"),
            "xaml" => CodeFileTypeRegistry.Instance.FromExtension("xaml"),
            "markdown" => CodeFileTypeRegistry.Instance.FromExtension("md"),
            "powershell" => CodeFileTypeRegistry.Instance.FromExtension("ps1"),
            _ => CodeFileType.PlainText(),
        };
    }

    public void JumpToLine(int line, bool emphasize = true) => JumpToPosition(line, 1, emphasize);

    public void JumpToPosition(int line, int column, bool emphasize = true) =>
        NavigateTo(line, column, emphasize, selectionLength: 0);

    /// <summary>跳转并选中从 1-based 行列起 <paramref name="length"/> 个字符(搜索结果跳转)。
    /// 目标行按普通跳转同样的规则居中,文档尚未装入/尚未布局时挂起,装入后补做。</summary>
    public void SelectRange(int line, int column, int length) =>
        NavigateTo(line, column, emphasize: true, selectionLength: Math.Max(0, length));

    private void NavigateTo(int line, int column, bool emphasize, int selectionLength)
    {
        if (Viewport.Buffer.TextLength == 0 && Viewport.LineCount <= 1 && line > 1)
        {
            _pendingJump = (line, column, CenterVertically: true, emphasize, selectionLength);
            return;
        }

        if (Viewport.ViewportHeight <= 1)
        {
            _pendingJump = (line, column, CenterVertically: true, emphasize, selectionLength);
            ApplyJump(line, column, selectionLength);
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, TryApplyPendingJump);
            return;
        }

        _pendingJump = null;
        ApplyJump(line, column, selectionLength);
    }

    private void ApplyJump(int line, int column, int selectionLength)
    {
        if (selectionLength > 0)
        {
            Viewport.SelectRange(line, column, selectionLength);
            return;
        }

        Viewport.JumpToPosition(line, column, centerVertically: true);
    }

    private void TryApplyPendingJump()
    {
        if (_pendingJump is not { } jump || Viewport.Buffer.TextLength == 0)
        {
            return;
        }

        if (Viewport.ViewportHeight <= 1)
        {
            Viewport.SetCaretOnly(jump.Line, jump.Column);
            if (jump.SelectionLength > 0)
            {
                Viewport.SelectRange(jump.Line, jump.Column, jump.SelectionLength);
            }

            return;
        }

        _pendingJump = null;
        ApplyJump(jump.Line, jump.Column, jump.SelectionLength);
    }

    public void SetSearchMatches(IReadOnlyList<TextSearchMatch> matches, int activeIndex)
    {
        _matchLines.Clear();
        if (matches is not null)
        {
            foreach (var m in matches)
            {
                if (m.Line >= 1) _matchLines.Add(m.Line);
            }
        }

        Viewport.SetSearchMatches(matches ?? [], activeIndex);
        _overviewMatchesDirty = true;
        RedrawCodeOverview();
        RequestMinimapDraw();

        if (matches is not null && activeIndex >= 0 && activeIndex < matches.Count)
        {
            var active = matches[activeIndex];
            var col = Math.Max(1, active.Offset - Viewport.Buffer.GetLineStartOffset(active.Line) + 1);
            JumpToPosition(active.Line, col, emphasize: true);
        }
    }

    public void ClearSearchMarkers()
    {
        _matchLines.Clear();
        Viewport.ClearSearchMarkers();
        _overviewMatchesDirty = true;
        RedrawCodeOverview();
        RequestMinimapDraw();
    }

    public void SetFoldingSections(
        IReadOnlyList<CodeFoldSection> sections,
        IReadOnlySet<int>? foldedOffsets,
        IReadOnlySet<string>? foldedSymbolIds = null)
    {
        Viewport.SetFoldingSections(sections, foldedOffsets, foldedSymbolIds);
        InvalidateSticky();
        UpdateSticky();
    }

    public void SetAllFoldState(bool folded) => Viewport.SetAllFoldState(folded);

    public void FoldToLevel(int level) => Viewport.FoldToLevel(level);

    internal static (int StartLine, int EndLine) ExpandScanWindow(int first, int last, int lineCount, int margin)
    {
        if (lineCount <= 0) return (1, 1);
        var clampedFirst = Math.Clamp(first, 1, lineCount);
        var clampedLast = Math.Clamp(last, 1, lineCount);
        return (Math.Max(1, clampedFirst - margin), Math.Min(lineCount, clampedLast + margin));
    }

    internal static int[] ComputeFoldDepths(IReadOnlyList<int> starts, IReadOnlyList<int> ends)
    {
        var count = starts.Count;
        var endRanks = ends.Distinct().OrderBy(end => end).ToArray();
        var tree = new int[endRanks.Length + 1];
        var depths = new int[count];
        var added = 0;
        var index = 0;
        while (index < count)
        {
            var start = starts[index];
            var groupEnd = index + 1;
            while (groupEnd < count && starts[groupEnd] == start) groupEnd++;

            for (var i = index; i < groupEnd; i++)
            {
                var rank = Array.BinarySearch(endRanks, ends[i]) + 1;
                depths[i] = added - QueryFoldTree(tree, rank);
            }

            for (var i = index; i < groupEnd; i++)
            {
                AddFoldTree(tree, Array.BinarySearch(endRanks, ends[i]) + 1, 1);
                added++;
            }

            index = groupEnd;
        }

        return depths;
    }

    private static int QueryFoldTree(int[] tree, int index)
    {
        var sum = 0;
        for (var i = index; i > 0; i -= i & -i) sum += tree[i];
        return sum;
    }

    private static void AddFoldTree(int[] tree, int index, int delta)
    {
        for (var i = index; i < tree.Length; i += i & -i) tree[i] += delta;
    }

    public EditorViewState CaptureViewState()
    {
        return new EditorViewState(
            Viewport.VerticalOffset,
            Viewport.CaretLine,
            Viewport.CaretColumn,
            Viewport.GetFoldedOffsets(),
            Viewport.GetFoldedSymbolIds(),
            Viewport.HorizontalOffset);
    }

    public void RestoreViewState(EditorViewState? state)
    {
        if (state is null) return;
        Viewport.JumpToPosition(state.CaretLine, state.CaretColumn, centerVertically: false);
        Viewport.ScrollToVerticalOffset(state.VerticalOffset);
        Viewport.ScrollToHorizontalOffset(state.HorizontalOffset);
    }

    public void UpdateBlame(IReadOnlyList<BlameAnnotation>? annotations, bool loading) =>
        Viewport.UpdateBlame(annotations, loading);

    private void OnViewportCaretChanged(object? sender, EventArgs e)
    {
        CaretLineChanged?.Invoke(this, ToGlobalLine(Viewport.CaretLine));
        CaretPositionChanged?.Invoke(this, EventArgs.Empty);
        if (Viewport.CaretLine != _lastOverviewCaretLine)
        {
            _lastOverviewCaretLine = Viewport.CaretLine;
            RedrawCodeOverview();
        }
    }

    private void OnViewportScrollChanged(object? sender, EventArgs e)
    {
        // The overview ruler only shows match lines and the caret line; neither moves when the
        // viewport scrolls, so rebuilding it on every wheel tick was pure allocation churn.
        UpdateSticky();
        RequestMinimapDraw();
    }

    // ===== Sticky Scroll =====

    /// <summary>最近一次构建段头链的键;滚动事件只重建段头链真正变化的帧。</summary>
    private int _stickyChainKey = int.MinValue;
    private bool _stickyRowsVisible;

    private void UpdateSticky()
    {
        if (!ShowStickyScroll || Viewport.FoldRegions.Count == 0 || Viewport.VerticalOffset <= Viewport.LineHeight * 0.5)
        {
            HideStickyRows();
            return;
        }

        var topDocLine = Viewport.GetLineAtViewportY(0);
        if (topDocLine < 1)
        {
            topDocLine = 1;
        }

        topDocLine = Math.Clamp(topDocLine, 1, Viewport.LineCount);
        var enclosing = new List<FoldRegion>();
        foreach (var r in Viewport.FoldRegions)
        {
            if (!r.IsCollapsed && r.StartLine < topDocLine && r.EndLine >= topDocLine)
            {
                enclosing.Add(r);
            }
        }

        if (enclosing.Count == 0)
        {
            HideStickyRows();
            return;
        }

        var chain = enclosing.OrderBy(r => r.StartLine).Take(3).ToList();
        var key = ComputeStickyChainKey(chain);
        if (_stickyRowsVisible && key == _stickyChainKey)
        {
            // The enclosing chain did not change: scrolling within the same chain must not
            // rebuild (and re-allocate) the sticky row elements on every wheel tick.
            return;
        }

        _stickyChainKey = key;
        _stickyRowsVisible = true;
        StickyRows.Children.Clear();
        var fg = Brush("TextBrush") ?? Brushes.LightGray;
        var numFg = Brush("CodeLineNumberBrush") ?? Brushes.Gray;
        var font = Viewport.EditorFontFamily;

        foreach (var region in chain)
        {
            var row = new Border
            {
                Cursor = Cursors.Hand,
                Padding = new Thickness(12, 1, 8, 1),
                Background = Brushes.Transparent,
            };
            var lineText = Viewport.Buffer.GetLineString(region.StartLine).TrimEnd();
            var tb = new TextBlock
            {
                FontFamily = font,
                FontSize = Math.Max(10, Viewport.EditorFontSize - 1),
                Foreground = fg,
                TextTrimming = TextTrimming.CharacterEllipsis,
            };
            // 行号与段头文本同屏但不同色:行号用 gutter 的弱化前景,便于快速区分层级。
            tb.Inlines.Add(new Run($"{ToGlobalLine(region.StartLine)}  ") { Foreground = numFg });
            tb.Inlines.Add(new Run(lineText));
            row.Child = tb;
            var targetLine = region.StartLine;
            row.MouseLeftButtonDown += (_, args) =>
            {
                Viewport.JumpToPosition(targetLine, 1, centerVertically: false);
                args.Handled = true;
            };
            StickyRows.Children.Add(row);
        }

        StickyHost.Visibility = Visibility.Visible;
    }

    private void HideStickyRows()
    {
        if (_stickyRowsVisible || StickyHost.Visibility == Visibility.Visible)
        {
            StickyRows.Children.Clear();
            StickyHost.Visibility = Visibility.Collapsed;
        }

        _stickyRowsVisible = false;
        _stickyChainKey = int.MinValue;
    }

    /// <summary>强制下一次 UpdateSticky 重建(主题/字号/文档/折叠变化后段头内容会过期)。</summary>
    private void InvalidateSticky()
    {
        _stickyChainKey = int.MinValue;
        _stickyRowsVisible = false;
    }

    private static int ComputeStickyChainKey(List<FoldRegion> chain)
    {
        var hash = chain.Count;
        foreach (var region in chain)
        {
            hash = unchecked(hash * 397 ^ region.StartLine);
        }

        return hash;
    }

    // ===== Overview Ruler =====

    private void RedrawCodeOverview()
    {
        var height = CodeOverviewCanvas.ActualHeight;
        var width = CodeOverviewCanvas.ActualWidth;
        if (height <= 0 || width <= 0 || Viewport.LineCount <= 0)
        {
            CodeOverviewCanvas.Children.Clear();
            _overviewCaretMarker = null;
            _overviewMatchesDirty = true;
            return;
        }

        var totalLines = Math.Max(1, Viewport.LineCount);
        var matchBrush = Brush("CodeSearchMatchBrush") ?? Brushes.Transparent;
        var caretBrush = Brush("AccentBrush") ?? Brushes.Transparent;

        if (_overviewMatchesDirty)
        {
            CodeOverviewCanvas.Children.Clear();
            _overviewCaretMarker = null;
            _overviewMatchesDirty = false;

            if (_matchLines.Count > 0 && matchBrush != Brushes.Transparent)
            {
                var geo = new StreamGeometry();
                using (var ctx = geo.Open())
                {
                    foreach (var line in _matchLines)
                    {
                        var y = Math.Clamp(((double)(line - 1) / totalLines) * height, 0, Math.Max(0, height - 2));
                        ctx.BeginFigure(new Point(0, y), true, true);
                        ctx.LineTo(new Point(width, y), false, false);
                        ctx.LineTo(new Point(width, y + 2), false, false);
                        ctx.LineTo(new Point(0, y + 2), false, false);
                    }
                }

                geo.Freeze();
                CodeOverviewCanvas.Children.Add(new Path { Data = geo, Fill = matchBrush });
            }
        }

        if (caretBrush == Brushes.Transparent)
        {
            if (_overviewCaretMarker is not null)
            {
                CodeOverviewCanvas.Children.Remove(_overviewCaretMarker);
                _overviewCaretMarker = null;
            }

            return;
        }

        var cy = ((double)(Viewport.CaretLine - 1) / totalLines) * height;
        if (_overviewCaretMarker is null)
        {
            _overviewCaretMarker = new Rectangle { Width = width, Height = 2, Fill = caretBrush };
            CodeOverviewCanvas.Children.Add(_overviewCaretMarker);
        }
        else
        {
            _overviewCaretMarker.Width = width;
            _overviewCaretMarker.Fill = caretBrush;
        }

        Canvas.SetTop(_overviewCaretMarker, Math.Clamp(cy, 0, Math.Max(0, height - 2)));
    }

    // ===== Minimap =====

    private void RefreshMinimapVisibility()
    {
        var show = ShowMinimap && Viewport.Buffer.TextLength > 0;
        MinimapHost.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private void RequestMinimapDraw()
    {
        if (MinimapHost.Visibility != Visibility.Visible) return;
        _minimapDirty = true;
        if (!_minimapThrottle.IsEnabled)
        {
            _minimapThrottle.Start();
        }
    }

    private void DrawMinimap()
    {
        MinimapCanvas.Children.Clear();
        var width = MinimapCanvas.ActualWidth;
        var height = MinimapCanvas.ActualHeight;
        if (width <= 0 || height <= 0 || Viewport.LineCount <= 0) return;

        var totalLines = Viewport.LineCount;
        _minimapLayout = MinimapLayout.Compute(
            totalLines,
            Viewport.LineHeight,
            Math.Max(Viewport.LineHeight, Viewport.ViewportHeight),
            height,
            Viewport.VerticalOffset);

        // Viewport slider
        var slider = new Rectangle
        {
            Width = width,
            Height = Math.Max(14, _minimapLayout.ViewportHeightInMap * height),
            Fill = _minimapViewportFill,
            Stroke = _minimapViewportBorder,
            StrokeThickness = 1,
        };
        Canvas.SetTop(slider, Math.Clamp(_minimapLayout.ViewportTopInMap * height, 0, Math.Max(0, height - slider.Height)));
        MinimapCanvas.Children.Add(slider);

        // Sampled line density strips (single StreamGeometry Path, zero per-bar UIElements)
        var density = _presentationSnapshot?.LineDensity;
        var maxBars = Math.Min(200, Math.Max(1, (int)(height / 2)));
        var stride = Math.Max(1, totalLines / maxBars);
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            for (var line = 1; line <= totalLines; line += stride)
            {
                var y = ((double)(line - 1) / totalLines) * height;
                var chars = density is not null && line - 1 < density.Count
                    ? density[line - 1]
                    : Math.Min(120, Viewport.Buffer.GetLineLength(line));
                if (chars <= 0) continue;

                var barWidth = Math.Clamp((chars / 120.0) * (width - 8), 4, width - 8);
                ctx.BeginFigure(new Point(4, y), true, true);
                ctx.LineTo(new Point(4 + barWidth, y), false, false);
                ctx.LineTo(new Point(4 + barWidth, y + 1.5), false, false);
                ctx.LineTo(new Point(4, y + 1.5), false, false);
            }
        }

        geo.Freeze();
        MinimapCanvas.Children.Add(new Path { Data = geo, Fill = _minimapTextBrush, Opacity = 0.7 });
    }

    private void OnMinimapMouseDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingMinimap = true;
        MinimapCanvas.CaptureMouse();
        ScrollFromMinimapPoint(e.GetPosition(MinimapCanvas));
        e.Handled = true;
    }

    private void OnMinimapMouseMove(object sender, MouseEventArgs e)
    {
        if (_isDraggingMinimap)
        {
            ScrollFromMinimapPoint(e.GetPosition(MinimapCanvas));
        }
    }

    private void OnMinimapMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDraggingMinimap)
        {
            _isDraggingMinimap = false;
            MinimapCanvas.ReleaseMouseCapture();
        }
    }

    private void ScrollFromMinimapPoint(Point p)
    {
        var height = MinimapCanvas.ActualHeight;
        if (height <= 0 || Viewport.LineCount <= 0) return;
        var ratio = Math.Clamp(p.Y / height, 0, 1);
        var targetOffset = ratio * Math.Max(0, Viewport.ExtentHeight - Viewport.ViewportHeight);
        Viewport.ScrollToVerticalOffset(targetOffset);
    }

    // ===== Theme =====

    private void OnThemeChanged(object? sender, AppTheme theme)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(ApplyTheme);
            return;
        }

        ApplyTheme();
    }

    private void ApplyTheme()
    {
        Viewport.RefreshTheme();
        _minimapTextBrush = Brush("CodeMinimapTextBrush") ?? Brushes.Gray;
        _minimapMatchBrush = Brush("CodeMinimapMatchBrush") ?? Brushes.Transparent;
        _minimapViewportFill = Brush("ScrollBarThumbBrush") ?? new SolidColorBrush(Color.FromArgb(0x66, 0x80, 0x80, 0x80));
        _minimapViewportBorder = Brush("BorderBrush") ?? Brushes.Transparent;

        _minimapTokenBrushCache = new Dictionary<CodeTokenKind, Brush>
        {
            [CodeTokenKind.Comment] = Brush("CodeTokenCommentBrush") ?? _minimapTextBrush,
            [CodeTokenKind.String] = Brush("CodeTokenStringBrush") ?? _minimapTextBrush,
            [CodeTokenKind.Number] = Brush("CodeTokenNumberBrush") ?? _minimapTextBrush,
            [CodeTokenKind.Keyword] = Brush("CodeTokenKeywordBrush") ?? _minimapTextBrush,
            [CodeTokenKind.Type] = Brush("CodeTokenTypeBrush") ?? _minimapTextBrush,
            [CodeTokenKind.Function] = Brush("CodeTokenFunctionBrush") ?? _minimapTextBrush,
            [CodeTokenKind.Tag] = Brush("CodeTokenTagBrush") ?? _minimapTextBrush,
            [CodeTokenKind.Attribute] = Brush("CodeTokenAttributeBrush") ?? _minimapTextBrush,
            [CodeTokenKind.Link] = Brush("CodeTokenLinkBrush") ?? _minimapTextBrush,
        };

        RequestMinimapDraw();
        _overviewMatchesDirty = true;
        RedrawCodeOverview();
        InvalidateSticky();
        UpdateSticky();
    }

    private Brush? Brush(string key) => TryFindResource(key) as Brush ?? Application.Current?.TryFindResource(key) as Brush;
}
