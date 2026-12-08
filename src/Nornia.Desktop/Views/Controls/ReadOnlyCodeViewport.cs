using Nornia.Desktop.Code;
using Nornia.Desktop.Services;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.TextFormatting;
using System.Windows.Threading;

namespace Nornia.Desktop.Views.Controls;

/// <summary>
/// VS Code-inspired, viewport-virtualized read-only code rendering control.
/// - Renders only visible lines via WPF <see cref="TextFormatter"/> (<see cref="TextFormattingMode.Display"/>).
/// - Uses <see cref="CodeTextBuffer"/> (flat line-offset index) + <see cref="FoldVisibilityMap"/>
///   for O(log N) / O(1) line mapping without per-line document objects or 5,000-line paging.
/// - Drives syntax colors via <see cref="ViewportTextMateTokenizer"/> with synchronous first-frame
///   viewport budgeting and state-stack checkpoints.
/// </summary>
public sealed class ReadOnlyCodeViewport : Grid
{
    private const double TextLeftPadding = 12;
    private const double TextRightPadding = 16;
    private const double LineNumberLeftPadding = 10;
    private const double LineNumberRightPadding = 10;
    private const double FoldGutterWidth = 18;
    private const double BlameMaxWidth = 260;
    private const double BlamePadding = 8;
    private const int MaxFormattedLineChars = 4_000;
    private const int MaxCachedLines = 300;
    private static readonly TimeSpan FirstPaintTokenBudget = TimeSpan.FromMilliseconds(18);
    private static readonly TimeSpan ScrollTokenBudget = TimeSpan.FromMilliseconds(8);
    // Use zh-CN for text run shaping so WPF/DirectWrite selects Simplified Chinese CJK fallback glyphs
    // instead of Japanese/generic InvariantCulture glyph variants.
    private static readonly CultureInfo TextCulture = CultureInfo.GetCultureInfo("zh-CN");

    private readonly ViewportSurface _surface;
    private readonly ScrollBar _verticalScrollBar;
    private readonly ScrollBar _horizontalScrollBar;
    private readonly TextFormatter _textFormatter;
    private readonly ViewportTextMateTokenizer _tokenizer = new();

    private CodeTextBuffer _buffer = CodeTextBuffer.Empty;
    private CodeFileType _fileType = CodeFileType.PlainText();
    private CodePresentationSnapshot? _externalSnapshot;

    // Folding state
    private IReadOnlyList<CodeFoldSection> _foldSections = [];
    private List<FoldRegion> _foldRegions = [];
    private bool[] _foldedFlags = [];
    private FoldVisibilityMap _visibilityMap = new(1, null);
    private bool _foldGutterRevealing;
    // 折叠后为保持被点击行不动而产生的临时越界偏移(视口底部留白);
    // 该状态下 UpdateScrollBars 不得把偏移夹回滚动条最大值。
    private bool _foldOverscroll;

    // Search highlights
    private readonly Dictionary<int, List<(int StartCol, int Length, bool IsActive)>> _searchByLine = [];
    private IReadOnlyDictionary<int, List<(int StartCol, int Length, Brush Brush)>>? _customHighlights;
    private double _customGutterWidth;

    // Blame gutter
    private IReadOnlyList<BlameAnnotation>? _blameAnnotations;
    private bool _blameLoading;
    private double _blameWidth;
    private DateTimeOffset _blameNow = DateTimeOffset.Now;

    // Options & layout
    private FontFamily _fontFamily = new(ViewFonts.MonoFamily);
    private double _fontSize = 14.0;
    private double _lineHeight = 20.0;
    private double _charWidth = 8.4;
    private bool _wordWrap;
    // Wrapped-row index: one estimated/exact row count per visual line plus a Fenwick tree over
    // those counts. Prefix queries and single-line corrections are O(log N), so measuring a line
    // while scrolling never walks the whole document (the previous prefix-array rewrite was
    // O(N) per measured line and made wrapped scrolling of large files stall).
    private int[]? _wrapCounts;
    private int[]? _wrapRowTree;
    private int _totalWrappedVisualRows = 1;
    private bool _showLineNumbers = true;
    private bool _lineNumbersRelative;
    private bool _showIndentGuides = true;
    private bool _showFoldingControls = true;
    private int _globalLineStart = 1;
    private double[] _rulerColumns = [];

    // Scroll & selection
    private double _verticalOffset;
    private double _horizontalOffset;
    private double _lastRenderedHeight;
    private double _maxMeasuredLineWidth;
    private bool _scrollBarSyncPending;
    private CodeTextPosition _caret = new(1, 1);
    private CodeTextPosition? _selectionAnchor;
    // A centered jump stays anchored until the user scrolls or moves the caret: surrounding
    // chrome (find/go-to bar) can change the viewport height right after the jump, and the target
    // must remain centered once the final height is known.
    private bool _centerCaretOnResize;
    private bool _isDraggingSelection;
    // Dragging out of the line-number gutter selects whole lines (VS Code behavior) instead of
    // free character ranges.
    private bool _isLineSelectionDrag;
    private readonly DispatcherTimer _autoScrollTimer;
    private Point _lastDragPoint;

    // Background tokenization catchup
    private CancellationTokenSource? _catchupCts;
    private Task? _catchupTask;
    private int _catchupTargetLine = -1;
    private int _tokenCacheVersion;
    private readonly Dictionary<int, CachedLineLayout> _lineLayoutCache = [];
    private readonly LinkedList<int> _lineLayoutLru = new();

    // Theme brushes & typefaces
    private int _themeVersion;
    private Brush _backgroundBrush = Brushes.Transparent;
    private Brush _foregroundBrush = Brushes.LightGray;
    private Brush _caretBrush = Brushes.White;
    private Brush _currentLineBrush = Brushes.Transparent;
    private Brush _selectionBrush = Brushes.SteelBlue;
    private Brush _lineNumberBrush = Brushes.Gray;
    private Brush _activeLineNumberBrush = Brushes.White;
    private Brush _indentGuideBrush = Brushes.Transparent;
    private Brush _activeIndentGuideBrush = Brushes.Transparent;
    private Brush _searchMatchBrush = Brushes.Transparent;
    private Brush _activeSearchMatchBrush = Brushes.Transparent;
    private Brush _foldChevronBrush = Brushes.Gray;
    private Brush _foldChevronHoverBrush = Brushes.White;
    private Brush _foldHoverBgBrush = Brushes.Transparent;
    private Brush _rulerBrush = Brushes.Transparent;
    private Brush _blameForeground = Brushes.Gray;
    private Brush _blameUncommittedForeground = Brushes.Orange;
    // Pens are theme-derived and immutable; allocating one per line per frame (indent guides,
    // fold chevrons) was visible churn while scrolling a large indented file.
    private Pen? _indentGuidePen;
    private Pen? _activeIndentGuidePen;
    private Pen? _rulerPen;
    private Pen? _foldChevronPen;
    private Pen? _foldChevronHoverPen;
    private readonly Dictionary<int, (string Text, Brush Brush, double Width, double Dip, FormattedText Layout)> _blameTextCache = [];
    private readonly Dictionary<string, Brush> _tokenBrushCache = new(StringComparer.Ordinal);
    private readonly Dictionary<(bool Bold, bool Italic), Typeface> _typefaceCache = [];
    // Line-number FormattedText objects are reused across frames; scrolling by a few rows keeps
    // almost every visible number, and rebuilding one per line per frame was measurable.
    private readonly Dictionary<(int Number, bool Active), FormattedText> _lineNumberCache = [];

    public event EventHandler? CaretPositionChanged;
    public event EventHandler? SelectionChanged;
    public event EventHandler? ScrollChanged;
    public event EventHandler? DocumentChanged;
    public event EventHandler? FoldStateChanged;
    public event EventHandler? ViewportSizeChanged;
    /// <summary>Ctrl+wheel requested a font-size change (+1/-1); the host binds it to the tab's font size.</summary>
    public event EventHandler<int>? ZoomRequested;

    public ReadOnlyCodeViewport()
    {
        Focusable = true;
        FocusVisualStyle = null;
        ClipToBounds = true;

        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

        UseLayoutRounding = true;
        SnapsToDevicePixels = true;
        _textFormatter = TextFormatter.Create(TextFormattingMode.Display);

        _surface = new ViewportSurface(this);
        SetColumn(_surface, 0);
        SetRow(_surface, 0);
        Children.Add(_surface);

        _verticalScrollBar = new ScrollBar
        {
            Orientation = Orientation.Vertical,
            SmallChange = 20,
            LargeChange = 200,
            Visibility = Visibility.Collapsed,
        };
        _verticalScrollBar.Scroll += (_, e) =>
        {
            _centerCaretOnResize = false;
            SetVerticalOffset(e.NewValue);
        };
        SetColumn(_verticalScrollBar, 1);
        SetRow(_verticalScrollBar, 0);
        Children.Add(_verticalScrollBar);

        _horizontalScrollBar = new ScrollBar
        {
            Orientation = Orientation.Horizontal,
            SmallChange = 24,
            LargeChange = 200,
            Visibility = Visibility.Collapsed,
        };
        _horizontalScrollBar.Scroll += (_, e) => SetHorizontalOffset(e.NewValue);
        SetColumn(_horizontalScrollBar, 0);
        SetRow(_horizontalScrollBar, 1);
        Children.Add(_horizontalScrollBar);

        _autoScrollTimer = new DispatcherTimer(DispatcherPriority.Normal)
        {
            Interval = TimeSpan.FromMilliseconds(45),
        };
        _autoScrollTimer.Tick += OnAutoScrollTick;

        // The grammar is compiled on a worker that is independent of scroll-driven cancellation;
        // re-render with tokens as soon as it is ready.
        _tokenizer.GrammarLoaded += (_, _) => Dispatcher.InvokeAsync(() =>
        {
            InvalidateAllLineLayouts();
            EnsureViewportTokenized(FirstPaintTokenBudget);
            _surface.InvalidateVisual();
        }, DispatcherPriority.Background);

        ContextMenu = BuildContextMenu();
        RefreshMetrics();
        RefreshTheme();

        GotFocus += (_, _) => _surface.InvalidateVisual();
        LostFocus += (_, _) => _surface.InvalidateVisual();
    }

    public static readonly DependencyProperty FontFamilyProperty =
        System.Windows.Documents.TextElement.FontFamilyProperty.AddOwner(
            typeof(ReadOnlyCodeViewport),
            new FrameworkPropertyMetadata(OnControlFontFamilyChanged));

    public FontFamily FontFamily
    {
        get => (FontFamily)GetValue(FontFamilyProperty);
        set => SetValue(FontFamilyProperty, value);
    }

    private static void OnControlFontFamilyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is ReadOnlyCodeViewport viewport && e.NewValue is FontFamily family)
        {
            viewport.EditorFontFamily = family;
        }
    }

    public CodeTextBuffer Buffer => _buffer;
    public int LineCount => _buffer.LineCount;
    public int VisibleLineCount => _visibilityMap.VisibleLineCount;
    public int CaretLine => _caret.Line;
    public int CaretColumn => _caret.Column;
    public double LineHeight => _lineHeight;
    public double CharWidth => _charWidth;
    public double VerticalOffset => _verticalOffset;
    public double HorizontalOffset => _horizontalOffset;
    public double ViewportHeight => _surface.ActualHeight;
    public double ViewportWidth => _surface.ActualWidth;

    /// <summary>竖轴滚动条当前占用的宽度(滚动条隐藏时为 0)。宿主据此让吸顶段头与概览标尺
    /// 避开滚动条:三者叠在同一右缘时,后者会盖住滚动条滑块导致无法拖动。</summary>
    public double VerticalScrollBarWidth
    {
        get
        {
            if (_verticalScrollBar.Visibility != Visibility.Visible)
            {
                return 0;
            }

            var width = _verticalScrollBar.ActualWidth;
            if (width <= 0 || double.IsNaN(width))
            {
                width = _verticalScrollBar.Width;
            }

            return double.IsNaN(width) ? 0 : Math.Max(0, width);
        }
    }
    public double ExtentHeight => Math.Max(
        _surface.ActualHeight,
        (_wordWrap ? _totalWrappedVisualRows : _visibilityMap.VisibleLineCount) * _lineHeight);
    public double ExtentWidth => Math.Max(_surface.ActualWidth, _maxMeasuredLineWidth + ComputeTextOriginX() + TextRightPadding);
    public IReadOnlyList<FoldRegion> FoldRegions => _foldRegions;
    internal ScrollBar VerticalScrollBarControl => _verticalScrollBar;

    public Func<int, Brush?>? LineBackgroundProvider { get; set; }
    public Func<int, Brush?>? LineForegroundOverrideProvider { get; set; }
    public Action<DrawingContext, int, double, double, double>? CustomGutterRenderer { get; set; }

    public double CustomGutterWidth
    {
        get => _customGutterWidth;
        set
        {
            if (Math.Abs(_customGutterWidth - value) < 0.1) return;
            _customGutterWidth = Math.Max(0, value);
            InvalidateLayoutMetrics();
            _surface.InvalidateVisual();
        }
    }

    public void SetCustomHighlights(IReadOnlyDictionary<int, List<(int StartCol, int Length, Brush Brush)>>? highlights)
    {
        _customHighlights = highlights;
        _surface.InvalidateVisual();
    }

    public void InvalidateViewport() => _surface.InvalidateVisual();

    public int GetLineAtViewportY(double y)
    {
        if (y < 0 || y > _surface.ActualHeight || _buffer.LineCount == 0) return -1;
        var (_, docLine, _, _) = GetVisualLineAndSubLineAtY(y + _verticalOffset);
        return docLine;
    }

    public (double Top, double Bottom)? GetLineRangeViewportBounds(int startDocLine, int endDocLine)
    {
        if (startDocLine < 1 || endDocLine < startDocLine || _surface.ActualHeight <= 0) return null;
        var (firstVisual, lastVisual) = GetVisibleVisualRange();
        double minTop = double.MaxValue;
        double maxBottom = double.MinValue;
        for (var v = firstVisual; v <= lastVisual; v++)
        {
            var docLine = _visibilityMap.VisualToDocumentLine(v);
            if (docLine >= startDocLine && docLine <= endDocLine)
            {
                var y = GetVisualLineTopDocY(v) - _verticalOffset;
                var rowHeight = _wordWrap ? GetOrBuildLineLayout(docLine).SubLines.Count * _lineHeight : _lineHeight;
                minTop = Math.Min(minTop, y);
                maxBottom = Math.Max(maxBottom, y + rowHeight);
            }
        }

        return minTop <= maxBottom ? (minTop, maxBottom) : null;
    }

    public bool HasSelection => _selectionAnchor is { } anchor && anchor != _caret;

    public string SelectedText => HasSelection
        ? _buffer.GetTextRange(_selectionAnchor!.Value, _caret)
        : string.Empty;

    /// <summary>Exact [start, end) character offsets of the selection in the buffer's own text.</summary>
    public (int Start, int End)? GetSelectionOffsets()
    {
        if (_selectionAnchor is not { } anchor || anchor == _caret)
        {
            return null;
        }

        var a = _buffer.GetOffset(anchor.Line, anchor.Column);
        var b = _buffer.GetOffset(_caret.Line, _caret.Column);
        return a <= b ? (a, b) : (b, a);
    }

    public int GlobalLineStart
    {
        get => _globalLineStart;
        set
        {
            if (_globalLineStart == value) return;
            _globalLineStart = Math.Max(1, value);
            // Digit count (and therefore gutter width) can change.
            InvalidateLayoutMetrics();
            _surface.InvalidateVisual();
        }
    }

    public FontFamily EditorFontFamily
    {
        get => _fontFamily;
        set
        {
            if (Equals(_fontFamily, value)) return;
            var anchor = CaptureReadingAnchor();
            _fontFamily = value ?? new FontFamily(ViewFonts.MonoFamily);
            _typefaceCache.Clear();
            RefreshMetrics();
            InvalidateLayoutMetrics();
            RestoreReadingAnchor(anchor);
            UpdateScrollBars();
            _surface.InvalidateVisual();
        }
    }

    public double EditorFontSize
    {
        get => _fontSize;
        set
        {
            var clamped = Math.Clamp(value, 8, 28);
            if (Math.Abs(_fontSize - clamped) < 0.01) return;
            var anchor = CaptureReadingAnchor();
            _fontSize = clamped;
            RefreshMetrics();
            InvalidateLayoutMetrics();
            RestoreReadingAnchor(anchor);
            UpdateScrollBars();
            _surface.InvalidateVisual();
        }
    }

    public bool WordWrap
    {
        get => _wordWrap;
        set
        {
            if (_wordWrap == value) return;
            var anchor = CaptureReadingAnchor();
            _wordWrap = value;
            if (_wordWrap) _horizontalOffset = 0;
            InvalidateAllLineLayouts();
            RebuildWrapEstimates();
            RestoreReadingAnchor(anchor);
            UpdateScrollBars();
            _surface.InvalidateVisual();
        }
    }

    /// <summary>捕获视口顶端所在的文档行、折行子行与其行内像素偏移。字号、字体或自动换行
    /// 改变行高/折行数时据此恢复偏移,避免上方文字整体跳动。行内偏移保留像素值而不是比例,
    /// 字号变化时同一行才会停在相同视口坐标。</summary>
    private (int DocLine, int SubLine, double Offset)? CaptureReadingAnchor()
    {
        if (_lineHeight <= 0 || _visibilityMap.VisibleLineCount == 0) return null;
        var (_, docLine, subLine, lineTop) = GetVisualLineAndSubLineAtY(_verticalOffset);
        var rowTop = lineTop + subLine * _lineHeight;
        var offset = Math.Clamp(_verticalOffset - rowTop, 0, Math.Max(0, _lineHeight - 0.001));
        return (docLine, subLine, offset);
    }

    private void RestoreReadingAnchor((int DocLine, int SubLine, double Offset)? anchor)
    {
        if (anchor is not { } value || _lineHeight <= 0 || _visibilityMap.VisibleLineCount == 0) return;
        var visual = _visibilityMap.DocumentToVisualLine(value.DocLine, out var hidden);
        if (hidden) return;
        var subRows = _wordWrap && _wrapCounts is not null && visual < _wrapCounts.Length
            ? Math.Max(1, _wrapCounts[visual])
            : 1;
        var subLine = Math.Clamp(value.SubLine, 0, subRows - 1);
        var offset = Math.Min(value.Offset, Math.Max(0, _lineHeight - 0.001));
        _verticalOffset = Math.Max(0, GetVisualLineTopDocY(visual) + subLine * _lineHeight + offset);
    }

    public bool ShowLineNumbers
    {
        get => _showLineNumbers;
        set
        {
            if (_showLineNumbers == value) return;
            _showLineNumbers = value;
            InvalidateLayoutMetrics();
            _surface.InvalidateVisual();
        }
    }

    public bool LineNumbersRelative
    {
        get => _lineNumbersRelative;
        set
        {
            if (_lineNumbersRelative == value) return;
            _lineNumbersRelative = value;
            _surface.InvalidateVisual();
        }
    }

    public bool ShowIndentGuides
    {
        get => _showIndentGuides;
        set
        {
            if (_showIndentGuides == value) return;
            _showIndentGuides = value;
            _surface.InvalidateVisual();
        }
    }

    public bool ShowFoldingControls
    {
        get => _showFoldingControls;
        set
        {
            if (_showFoldingControls == value) return;
            _showFoldingControls = value;
            InvalidateLayoutMetrics();
            _surface.InvalidateVisual();
        }
    }

    public double[] RulerColumns
    {
        get => _rulerColumns;
        set
        {
            _rulerColumns = value ?? [];
            _surface.InvalidateVisual();
        }
    }

    public void SetDocument(string text, CodeFileType fileType, bool resetScroll = true)
    {
        var nextText = text ?? string.Empty;
        if (ReferenceEquals(_buffer.Text, nextText) && _fileType.LanguageId == fileType.LanguageId)
        {
            return;
        }

        _catchupCts?.Cancel();
        _catchupCts?.Dispose();
        _catchupCts = null;
        _catchupTask = null;
        _catchupTargetLine = -1;

        _buffer = new CodeTextBuffer(nextText);
        _centerCaretOnResize = false;
        _fileType = fileType;
        _externalSnapshot = null;
        _tokenizer.SetDocument(_buffer, fileType);

        if (resetScroll)
        {
            _caret = new CodeTextPosition(1, 1);
            _selectionAnchor = null;
            _verticalOffset = 0;
            _horizontalOffset = 0;
        }
        else
        {
            _caret = _buffer.ClampPosition(_caret.Line, _caret.Column);
            _selectionAnchor = _selectionAnchor is { } a ? _buffer.ClampPosition(a.Line, a.Column) : null;
        }

        _maxMeasuredLineWidth = 0;
        _foldSections = [];
        _foldRegions = [];
        _foldedFlags = [];
        _foldOverscroll = false;
        _visibilityMap = new FoldVisibilityMap(_buffer.LineCount, null);

        InvalidateAllLineLayouts();
        RebuildWrapEstimates();
        EnsureInitialMaxLineWidth();
        UpdateScrollBars();
        EnsureViewportTokenized(FirstPaintTokenBudget);
        _surface.InvalidateVisual();

        DocumentChanged?.Invoke(this, EventArgs.Empty);
        CaretPositionChanged?.Invoke(this, EventArgs.Empty);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
        ScrollChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetLanguage(CodeFileType fileType)
    {
        if (_fileType.LanguageId == fileType.LanguageId) return;
        _fileType = fileType;
        _tokenizer.SetDocument(_buffer, fileType);
        InvalidateLayoutMetrics();
        EnsureViewportTokenized(FirstPaintTokenBudget);
        _surface.InvalidateVisual();
    }

    public void SetPresentationSnapshot(CodePresentationSnapshot? snapshot)
    {
        _externalSnapshot = snapshot;
        InvalidateLayoutMetrics();
        _surface.InvalidateVisual();
    }

    public void RefreshTheme()
    {
        _themeVersion++;
        _tokenBrushCache.Clear();
        _lineNumberCache.Clear();
        _backgroundBrush = ResolveBrush("EditorBrush") ?? Brushes.Transparent;
        _foregroundBrush = ResolveBrush("TextBrush") ?? Brushes.LightGray;
        _caretBrush = ResolveBrush("CaretBrush") ?? Brushes.White;
        _currentLineBrush = ResolveBrush("CodeCurrentLineBrush") ?? Brushes.Transparent;
        _selectionBrush = ResolveBrush("CodeSelectionBrush") ?? new SolidColorBrush(Color.FromArgb(0x55, 0x26, 0x4F, 0x78));
        _lineNumberBrush = ResolveBrush("CodeLineNumberBrush") ?? Brushes.Gray;
        _activeLineNumberBrush = ResolveBrush("CodeLineNumberActiveBrush") ?? _foregroundBrush;
        _indentGuideBrush = ResolveBrush("CodeIndentationGuideBrush") ?? Brushes.Transparent;
        _activeIndentGuideBrush = ResolveBrush("CodeIndentationGuideActiveBrush") ?? _indentGuideBrush;
        _searchMatchBrush = ResolveBrush("CodeSearchMatchBrush") ?? Brushes.Transparent;
        _activeSearchMatchBrush = ResolveBrush("CodeSearchCurrentMatchBrush") ?? Brushes.Transparent;
        _foldChevronBrush = ResolveBrush("CodeFoldingControlForegroundBrush") ?? ResolveBrush("MutedTextBrush") ?? Brushes.Gray;
        _foldChevronHoverBrush = ResolveBrush("BrightTextBrush") ?? _foregroundBrush;
        _foldHoverBgBrush = ResolveBrush("HoverBrush") ?? Brushes.Transparent;
        _rulerBrush = ResolveBrush("BorderBrush") ?? Brushes.Transparent;
        _blameForeground = ResolveBrush("MutedTextBrush") ?? Brushes.Gray;
        _blameUncommittedForeground = ResolveBrush("WarningBrush") ?? Brushes.Orange;

        _indentGuidePen = CreatePen(_indentGuideBrush, 1);
        _activeIndentGuidePen = CreatePen(_activeIndentGuideBrush, 1);
        _rulerPen = CreatePen(_rulerBrush, 1);
        _foldChevronPen = CreateFoldChevronPen(_foldChevronBrush);
        _foldChevronHoverPen = CreateFoldChevronPen(_foldChevronHoverBrush);
        _blameTextCache.Clear();

        Background = _backgroundBrush;
        InvalidateAllLineLayouts();
        _surface.InvalidateVisual();
    }

    public void ScrollToVerticalOffset(double offset)
    {
        _centerCaretOnResize = false;
        SetVerticalOffset(offset);
    }

    public void ScrollToHorizontalOffset(double offset) => SetHorizontalOffset(offset);

    public void SetCaretOnly(int localLine, int column)
    {
        var pos = _buffer.ClampPosition(localLine, column);
        if (_caret == pos) return;
        _caret = pos;
        _selectionAnchor = null;
        _surface.InvalidateVisual();
        CaretPositionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void JumpToPosition(int localLine, int column, bool centerVertically)
    {
        var pos = _buffer.ClampPosition(localLine, column);
        ExpandEnclosingFolds(pos.Line);

        var prevCaret = _caret;
        var hadSelection = HasSelection;
        _caret = pos;
        _selectionAnchor = null;

        var (lineTop, lineBottom) = GetCaretDocBounds(pos);
        var vpHeight = Math.Max(_lineHeight, _surface.ActualHeight);

        if (centerVertically)
        {
            _centerCaretOnResize = true;
            var targetOffset = Math.Max(0, lineTop - (vpHeight - (lineBottom - lineTop)) / 2.0);
            SetVerticalOffset(targetOffset);
        }
        else
        {
            _centerCaretOnResize = false;
            if (lineTop < _verticalOffset)
            {
                SetVerticalOffset(lineTop);
            }
            else if (lineBottom > _verticalOffset + vpHeight)
            {
                SetVerticalOffset(lineBottom - vpHeight);
            }
        }

        EnsureCaretHorizontallyVisible();
        _surface.InvalidateVisual();

        if (prevCaret != _caret) CaretPositionChanged?.Invoke(this, EventArgs.Empty);
        if (hadSelection) SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>选中从 1-based 行列起 <paramref name="length"/> 个字符并居中该行,用于搜索结果
    /// 跳转。<paramref name="length"/> ≤ 0 时退化为普通定位。</summary>
    public void SelectRange(int line, int column, int length)
    {
        if (_buffer.LineCount == 0 || length <= 0)
        {
            JumpToPosition(line, column, centerVertically: true);
            return;
        }

        var start = _buffer.ClampPosition(line, column);
        ExpandEnclosingFolds(start.Line);
        var endColumn = Math.Clamp(start.Column + length, start.Column, _buffer.GetLineLength(start.Line) + 1);
        var end = new CodeTextPosition(start.Line, endColumn);

        var prevCaret = _caret;
        _selectionAnchor = start;
        _caret = end;

        var (lineTop, lineBottom) = GetCaretDocBounds(start);
        var vpHeight = Math.Max(_lineHeight, _surface.ActualHeight);
        _centerCaretOnResize = true;
        SetVerticalOffset(Math.Max(0, lineTop - (vpHeight - (lineBottom - lineTop)) / 2.0));
        EnsureCaretHorizontallyVisible();
        _surface.InvalidateVisual();

        if (prevCaret != _caret) CaretPositionChanged?.Invoke(this, EventArgs.Empty);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    public void SetSearchMatches(IReadOnlyList<TextSearchMatch> matches, int activeIndex)
    {
        _searchByLine.Clear();
        if (matches is not null)
        {
            for (var i = 0; i < matches.Count; i++)
            {
                var m = matches[i];
                if (m.Line < 1 || m.Line > _buffer.LineCount || m.Length <= 0) continue;
                if (!_searchByLine.TryGetValue(m.Line, out var list))
                {
                    list = [];
                    _searchByLine[m.Line] = list;
                }

                var col = Math.Max(1, m.Offset - _buffer.GetLineStartOffset(m.Line) + 1);
                list.Add((col, m.Length, i == activeIndex));
            }
        }

        _surface.InvalidateVisual();
    }

    public void ClearSearchMarkers()
    {
        if (_searchByLine.Count == 0) return;
        _searchByLine.Clear();
        _surface.InvalidateVisual();
    }

    public void SetFoldingSections(
        IReadOnlyList<CodeFoldSection> sections,
        IReadOnlySet<int>? foldedOffsets,
        IReadOnlySet<string>? foldedSymbolIds = null)
    {
        _foldSections = sections ?? [];
        if (_foldSections.Count == 0)
        {
            _foldRegions = [];
            _foldedFlags = [];
            _visibilityMap = new FoldVisibilityMap(_buffer.LineCount, null);
            InvalidateLayoutMetrics();
            _surface.InvalidateVisual();
            return;
        }

        var raw = new List<(int StartLine, int EndLine, bool IsCollapsed)>(_foldSections.Count);
        foreach (var s in _foldSections)
        {
            var startLine = Math.Clamp(s.StartLine, 1, _buffer.LineCount);
            var endLine = Math.Clamp(s.EndLine, startLine, _buffer.LineCount);
            if (endLine <= startLine) continue;

            var startOffset = _buffer.GetLineStartOffset(startLine);
            var collapsed = (foldedOffsets is not null && foldedOffsets.Contains(startOffset)) ||
                            (foldedSymbolIds is not null && !string.IsNullOrEmpty(s.SymbolId) && foldedSymbolIds.Contains(s.SymbolId));
            raw.Add((startLine, endLine, collapsed));
        }

        _foldRegions = FoldingRegions.Build(raw).ToList();
        _foldedFlags = _foldRegions.Select(r => r.IsCollapsed).ToArray();
        RebuildFoldVisibilityMap();
    }

    public void SetAllFoldState(bool folded)
    {
        if (_foldRegions.Count == 0) return;
        for (var i = 0; i < _foldRegions.Count; i++)
        {
            _foldRegions[i] = _foldRegions[i] with { IsCollapsed = folded };
            _foldedFlags[i] = folded;
        }

        RebuildFoldVisibilityMap();
        FoldStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void FoldToLevel(int level)
    {
        if (_foldRegions.Count == 0) return;
        for (var i = 0; i < _foldRegions.Count; i++)
        {
            var r = _foldRegions[i];
            var shouldCollapse = r.Level >= level;
            _foldRegions[i] = r with { IsCollapsed = shouldCollapse };
            _foldedFlags[i] = shouldCollapse;
        }

        RebuildFoldVisibilityMap();
        FoldStateChanged?.Invoke(this, EventArgs.Empty);
    }

    public IReadOnlySet<int> GetFoldedOffsets()
    {
        var set = new HashSet<int>();
        foreach (var r in _foldRegions)
        {
            if (r.IsCollapsed)
            {
                set.Add(_buffer.GetLineStartOffset(r.StartLine));
            }
        }

        return set;
    }

    public IReadOnlySet<string> GetFoldedSymbolIds()
    {
        if (_foldRegions.Count == 0 || _foldSections.Count == 0)
        {
            return new HashSet<string>(StringComparer.Ordinal);
        }

        var collapsedStarts = new HashSet<int>();
        foreach (var r in _foldRegions)
        {
            if (r.IsCollapsed) collapsedStarts.Add(r.StartLine);
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in _foldSections)
        {
            if (!string.IsNullOrEmpty(s.SymbolId) && collapsedStarts.Contains(s.StartLine))
            {
                ids.Add(s.SymbolId);
            }
        }

        return ids;
    }

    public void UpdateBlame(IReadOnlyList<BlameAnnotation>? annotations, bool loading)
    {
        _blameAnnotations = annotations;
        _blameLoading = loading;
        _blameNow = DateTimeOffset.Now;
        _blameTextCache.Clear();

        if (loading && (annotations is null || annotations.Count == 0))
        {
            _blameWidth = Math.Min(MeasureSimpleText("读取 Blame…").Width + BlamePadding * 2, BlameMaxWidth);
        }
        else if (annotations is null || annotations.Count == 0)
        {
            _blameWidth = 0;
        }
        else
        {
            double maxW = BlamePadding * 2;
            var sampleLimit = Math.Min(annotations.Count, 200);
            for (var i = 0; i < sampleLimit; i++)
            {
                var text = BlameAnnotationLayout.Format(annotations[i], _blameNow);
                if (!string.IsNullOrEmpty(text))
                {
                    maxW = Math.Max(maxW, MeasureSimpleText(text).Width + BlamePadding * 2);
                }
            }

            _blameWidth = Math.Min(maxW, BlameMaxWidth);
        }

        InvalidateLayoutMetrics();
        _surface.InvalidateVisual();
    }

    /// <summary>Copies the selection, or the caret line when there is no selection (VS Code
    /// semantics for Ctrl+C).</summary>
    public void CopySelection()
    {
        var text = HasSelection ? SelectedText : _buffer.GetLineString(_caret.Line);
        if (string.IsNullOrEmpty(text)) return;
        try
        {
            Clipboard.SetText(text);
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            // Clipboard locked by another process.
        }
    }

    public void SelectAll()
    {
        var lastLine = _buffer.LineCount;
        var lastCol = _buffer.GetLineLength(lastLine) + 1;
        _selectionAnchor = new CodeTextPosition(1, 1);
        _caret = new CodeTextPosition(lastLine, lastCol);
        _surface.InvalidateVisual();
        CaretPositionChanged?.Invoke(this, EventArgs.Empty);
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Selects every line between the two document lines (inclusive); used by gutter
    /// clicks and line-wise drag selection.</summary>
    public void SelectLineRange(int anchorLine, int caretLine)
    {
        var first = _buffer.ClampPosition(Math.Min(anchorLine, caretLine), 1).Line;
        var last = _buffer.ClampPosition(Math.Max(anchorLine, caretLine), 1).Line;
        _selectionAnchor = new CodeTextPosition(first, 1);
        _caret = new CodeTextPosition(last, _buffer.GetLineLength(last) + 1);
        _surface.InvalidateVisual();
    }

    public void ToggleFoldAtLine(int oneBasedDocLine)
    {
        for (var i = 0; i < _foldRegions.Count; i++)
        {
            var r = _foldRegions[i];
            if (r.StartLine == oneBasedDocLine && !FoldingRegions.IsRegionHidden(_foldRegions, r))
            {
                // 折叠改变的是起始行之后的内容:点击的折行必须在视口里保持原位,
                // 其上方文字因此不移动。文档接近末尾时折叠会让总高度小于当前偏移 + 视口,
                // 单纯的滚动条夹取会把整页向上推(实测 110px),这里以起始行的视口顶为锚点恢复偏移。
                var anchorViewportTop = GetLineViewportTop(oneBasedDocLine);
                _foldRegions[i] = r with { IsCollapsed = !r.IsCollapsed };
                _foldedFlags[i] = _foldRegions[i].IsCollapsed;
                RebuildFoldVisibilityMap();
                RestoreLineViewportTop(oneBasedDocLine, anchorViewportTop);
                FoldStateChanged?.Invoke(this, EventArgs.Empty);
                return;
            }
        }
    }

    /// <summary>可见行的视口顶坐标;行被折叠隐藏时返回 null。</summary>
    private double? GetLineViewportTop(int oneBasedDocLine)
    {
        var visual = _visibilityMap.DocumentToVisualLine(oneBasedDocLine, out var hidden);
        return hidden ? null : GetVisualLineTopDocY(visual) - _verticalOffset;
    }

    /// <summary>让指定行在折叠/展开后仍停在原来的视口纵坐标。折叠使内容总高缩短时,
    /// 允许偏移短暂超过滚动条最大值(视口底部留白),而不是把上方内容整体上移。</summary>
    private void RestoreLineViewportTop(int oneBasedDocLine, double? viewportTop)
    {
        if (viewportTop is not { } top)
        {
            return;
        }

        var visual = _visibilityMap.DocumentToVisualLine(oneBasedDocLine, out var hidden);
        if (hidden)
        {
            return;
        }

        var target = Math.Max(0, GetVisualLineTopDocY(visual) - top);
        if (Math.Abs(_verticalOffset - target) < 0.01)
        {
            return;
        }

        _verticalOffset = target;
        // 内容不足时滚动条停在最大值,偏移可以比它更大:视口底部因此留白,上方文字保持不动。
        var totalRows = _wordWrap ? _totalWrappedVisualRows : _visibilityMap.VisibleLineCount;
        var maxOffset = Math.Max(0, totalRows * _lineHeight - _surface.ActualHeight);
        _foldOverscroll = target > maxOffset + 0.01;
        _verticalScrollBar.Value = Math.Min(target, maxOffset);
        EnsureViewportTokenized(ScrollTokenBudget);
        _surface.InvalidateVisual();
        ScrollChanged?.Invoke(this, EventArgs.Empty);
    }

    private void ExpandEnclosingFolds(int oneBasedDocLine)
    {
        if (_foldRegions.Count == 0) return;
        var changed = false;
        for (var i = 0; i < _foldRegions.Count; i++)
        {
            var r = _foldRegions[i];
            if (r.IsCollapsed && oneBasedDocLine > r.StartLine && oneBasedDocLine <= r.EndLine)
            {
                _foldRegions[i] = r with { IsCollapsed = false };
                _foldedFlags[i] = false;
                changed = true;
            }
        }

        if (changed)
        {
            RebuildFoldVisibilityMap();
            FoldStateChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void RebuildFoldVisibilityMap()
    {
        var previousMap = _visibilityMap;
        var previousCounts = _wrapCounts;
        _visibilityMap = new FoldVisibilityMap(_buffer.LineCount, _foldRegions);
        // 折叠只改变起始行之后的行;此前已经实测修正过的换行行数必须原样保留,
        // 否则重新估算会改变折叠行上方的行索引,导致上方文字整体位移。
        RebuildWrapEstimates(previousMap, previousCounts);
        UpdateScrollBars();
        EnsureViewportTokenized(ScrollTokenBudget);
        _surface.InvalidateVisual();
    }

    private void RefreshMetrics()
    {
        var typeface = GetTypeface(bold: false, italic: false);
        var formatted = new FormattedText(
            "0",
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            typeface,
            _fontSize,
            _foregroundBrush,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);

        _charWidth = Math.Max(4.0, formatted.WidthIncludingTrailingWhitespace);
        _lineHeight = Math.Max(14.0, Math.Ceiling(formatted.Height * 1.25));
        _lineNumberCache.Clear();
    }

    private FormattedText MeasureSimpleText(string text)
    {
        return new FormattedText(
            text,
            CultureInfo.InvariantCulture,
            FlowDirection.LeftToRight,
            GetTypeface(bold: false, italic: false),
            Math.Max(10, _fontSize - 2),
            _blameForeground,
            VisualTreeHelper.GetDpi(this).PixelsPerDip);
    }

    private double ComputeLineNumberGutterWidth()
    {
        if (!_showLineNumbers) return 0;
        var maxDisplayLine = Math.Max(1, _globalLineStart + _buffer.LineCount - 1);
        var digits = Math.Max(3, maxDisplayLine.ToString(CultureInfo.InvariantCulture).Length);
        return LineNumberLeftPadding + (digits * _charWidth) + LineNumberRightPadding;
    }

    private double ComputeFoldGutterWidth() =>
        _showFoldingControls && _foldRegions.Count > 0 ? FoldGutterWidth : 0;

    private double ComputeTextOriginX() =>
        _customGutterWidth + _blameWidth + ComputeLineNumberGutterWidth() + ComputeFoldGutterWidth() + TextLeftPadding;

    private (int FirstVisual, int LastVisual) GetVisibleVisualRange()
    {
        var total = _visibilityMap.VisibleLineCount;
        if (total <= 0) return (0, 0);
        if (!_wordWrap)
        {
            var first = Math.Clamp((int)Math.Floor(_verticalOffset / _lineHeight), 0, total - 1);
            var visibleCount = Math.Max(1, (int)Math.Ceiling(_surface.ActualHeight / _lineHeight) + 1);
            var last = Math.Clamp(first + visibleCount, first, total - 1);
            return (first, last);
        }

        var (firstV, _, _, _) = GetVisualLineAndSubLineAtY(_verticalOffset);
        var (lastV, _, _, _) = GetVisualLineAndSubLineAtY(_verticalOffset + Math.Max(_lineHeight, _surface.ActualHeight));
        return (firstV, Math.Clamp(lastV + 1, firstV, total - 1));
    }

    private void RebuildWrapEstimates(
        FoldVisibilityMap? previousMap = null,
        int[]? previousCounts = null)
    {
        var total = Math.Max(1, _visibilityMap.VisibleLineCount);
        if (!_wordWrap)
        {
            _wrapCounts = null;
            _wrapRowTree = null;
            _totalWrappedVisualRows = total;
            return;
        }

        var textVpWidth = Math.Max(_charWidth * 8, _surface.ActualWidth - ComputeTextOriginX() - TextRightPadding);
        var counts = new int[total];
        var sum = 0;
        var stablePrefix = StablePrefixLength(previousMap, previousCounts, total);
        for (var v = 0; v < total; v++)
        {
            var count = v < stablePrefix
                ? previousCounts![v]
                : EstimateWrapCount(_visibilityMap.VisualToDocumentLine(v), textVpWidth);
            counts[v] = count;
            sum += count;
        }

        _wrapCounts = counts;
        _wrapRowTree = BuildRowTree(counts);
        _totalWrappedVisualRows = Math.Max(1, sum);
    }

    /// <summary>折叠前后可见行序列相同的前缀长度:该区间内已实测的行数可以直接沿用,
    /// 重新估算会丢弃实测修正并改变上方行的像素位置。</summary>
    private int StablePrefixLength(FoldVisibilityMap? previousMap, int[]? previousCounts, int total)
    {
        if (previousMap is null || previousCounts is null)
        {
            return 0;
        }

        var limit = Math.Min(total, previousCounts.Length);
        var stable = 0;
        while (stable < limit
            && previousCounts[stable] > 0
            && previousMap.VisualToDocumentLine(stable) == _visibilityMap.VisualToDocumentLine(stable))
        {
            stable++;
        }

        return stable;
    }

    /// <summary>
    /// Estimates how many visual rows a line occupies. Wide (CJK/full-width) glyphs count as two
    /// columns and tabs advance to the next four-column stop; guessing one column per char made the
    /// scrollbar and caret mapping drift on CJK text until every line had been measured.
    /// </summary>
    private int EstimateWrapCount(int docLine, double textVpWidth)
    {
        var len = Math.Min(_buffer.GetLineLength(docLine), MaxFormattedLineChars);
        if (len <= 0)
        {
            return 1;
        }

        var singleRow = len * _charWidth;
        if (singleRow <= textVpWidth)
        {
            return 1;
        }

        var span = _buffer.GetLineSpan(docLine);
        double width = 0;
        var columns = 0;
        for (var i = 0; i < span.Length; i++)
        {
            var ch = span[i];
            if (ch == '\t')
            {
                var advance = 4 - (columns % 4);
                columns += advance;
                width += advance * _charWidth;
            }
            else if (IsWideChar(ch))
            {
                columns += 2;
                width += 2 * _charWidth;
            }
            else
            {
                columns++;
                width += _charWidth;
            }
        }

        return Math.Max(1, (int)Math.Ceiling(width / textVpWidth));
    }

    private static bool IsWideChar(char ch) =>
        ch is >= 'ᄀ' and <= 'ᅟ'
            or >= '⺀' and <= '꓏'
            or >= '가' and <= '힣'
            or >= '豈' and <= '﫿'
            or >= '︰' and <= '﹏'
            or >= '＀' and <= '｠'
            or >= '￠' and <= '￦';

    private static int[] BuildRowTree(int[] counts)
    {
        var tree = new int[counts.Length + 1];
        for (var i = 0; i < counts.Length; i++)
        {
            AddRow(tree, i + 1, counts[i]);
        }

        return tree;
    }

    private static void AddRow(int[] tree, int oneBasedIndex, int delta)
    {
        for (var i = oneBasedIndex; i < tree.Length; i += i & -i)
        {
            tree[i] += delta;
        }
    }

    /// <summary>Rows occupied by visual lines [0, visualIdx).</summary>
    private int RowsBefore(int visualIdx)
    {
        var tree = _wrapRowTree;
        var counts = _wrapCounts;
        if (tree is null || counts is null)
        {
            return visualIdx;
        }

        var clamped = Math.Clamp(visualIdx, 0, counts.Length);
        var sum = 0;
        for (var i = clamped; i > 0; i -= i & -i)
        {
            sum += tree[i];
        }

        return sum;
    }

    /// <summary>Finds the visual line that owns the given absolute wrapped row (binary lifting on the row tree).</summary>
    private (int VisualIdx, int SubRow) ResolveWrappedRow(int row)
    {
        var tree = _wrapRowTree;
        var counts = _wrapCounts;
        if (tree is null || counts is null || counts.Length == 0)
        {
            return (0, 0);
        }

        var index = 0;
        var remaining = row;
        var bit = 1;
        while ((bit << 1) <= counts.Length)
        {
            bit <<= 1;
        }

        for (; bit > 0; bit >>= 1)
        {
            var next = index + bit;
            if (next <= counts.Length && tree[next] <= remaining)
            {
                index = next;
                remaining -= tree[next];
            }
        }

        var visual = Math.Clamp(index, 0, counts.Length - 1);
        return (visual, Math.Max(0, row - RowsBefore(visual)));
    }

    private void UpdateExactWrapCount(int docLine, int exactSubLines)
    {
        if (!_wordWrap || _wrapCounts is null || _wrapRowTree is null) return;
        var v = _visibilityMap.DocumentToVisualLine(docLine, out var isHidden);
        if (isHidden || v < 0 || v >= _wrapCounts.Length || _wrapCounts[v] == exactSubLines) return;

        var delta = exactSubLines - _wrapCounts[v];
        _wrapCounts[v] = exactSubLines;
        AddRow(_wrapRowTree, v + 1, delta);
        _totalWrappedVisualRows = Math.Max(1, _totalWrappedVisualRows + delta);

        // Corrections above the viewport move every visible row; compensate so the reading
        // position stays anchored instead of jumping while the user scrolls.
        if (v < GetVisibleVisualRange().FirstVisual)
        {
            _verticalOffset = Math.Max(0, _verticalOffset + (delta * _lineHeight));
        }

        UpdateScrollBars();
    }

    private double GetVisualLineTopDocY(int visualIdx)
    {
        if (!_wordWrap || _wrapCounts is null || visualIdx < 0 || visualIdx >= _wrapCounts.Length)
        {
            return visualIdx * _lineHeight;
        }

        return RowsBefore(visualIdx) * _lineHeight;
    }

    private (int VisualIdx, int DocLine, int SubLineIdx, double LineTopDocY) GetVisualLineAndSubLineAtY(double docY)
    {
        var total = _visibilityMap.VisibleLineCount;
        var row = Math.Max(0, (int)Math.Floor(docY / _lineHeight));

        if (!_wordWrap || _wrapCounts is null || _wrapRowTree is null)
        {
            var v = Math.Clamp(row, 0, Math.Max(0, total - 1));
            return (v, _visibilityMap.VisualToDocumentLine(v), 0, v * _lineHeight);
        }

        var clampedRow = Math.Clamp(row, 0, Math.Max(0, _totalWrappedVisualRows - 1));
        var (visual, subRow) = ResolveWrappedRow(clampedRow);
        var top = RowsBefore(visual) * _lineHeight;
        return (visual, _visibilityMap.VisualToDocumentLine(visual), subRow, top);
    }

    /// <summary>
    /// Lays out the visible wrapped lines before rendering so rows measured during this frame are
    /// reflected in the row index; otherwise the first block's start row would be computed from a
    /// stale estimate and the content would shift one frame later.
    /// </summary>
    private void PremeasureVisibleWrapLines()
    {
        if (!_wordWrap || _wrapCounts is null)
        {
            return;
        }

        var (first, last) = GetVisibleVisualRange();
        var total = _visibilityMap.VisibleLineCount;
        last = Math.Min(last + 2, total - 1);
        for (var v = first; v <= last; v++)
        {
            GetOrBuildLineLayout(_visibilityMap.VisualToDocumentLine(v));
        }
    }

    private void EnsureViewportTokenized(TimeSpan budget)
    {
        if (_tokenizer.IsPlainText() || _buffer.TextLength == 0)
        {
            return;
        }

        var (firstVisual, lastVisual) = GetVisibleVisualRange();
        var startDoc = _visibilityMap.VisualToDocumentLine(firstVisual);
        var endDoc = _visibilityMap.VisualToDocumentLine(Math.Min(_visibilityMap.VisibleLineCount - 1, lastVisual + 12));

        var exact = _tokenizer.EnsureRangeTokenized(startDoc, endDoc, budget);
        if (!exact)
        {
            ScheduleBackgroundCatchup(endDoc, startDoc, endDoc);
        }
    }

    private void ScheduleBackgroundCatchup(int targetLine, int visibleStart, int visibleEnd)
    {
        // A catch-up already heading at least as far as this request keeps running: cancelling
        // and restarting it on every frame (scroll/caret invalidation) would prevent a deep jump
        // in a large file from ever finishing.
        if (_catchupTask is { IsCompleted: false } && _catchupTargetLine >= targetLine)
        {
            return;
        }

        _catchupCts?.Cancel();
        _catchupCts?.Dispose();
        var cts = _catchupCts = new CancellationTokenSource();
        _catchupTargetLine = targetLine;
        var expectedGen = _tokenizer.Generation;

        _catchupTask = Task.Run(async () =>
        {
            var updated = await _tokenizer.CatchUpAsync(targetLine, visibleStart, visibleEnd, cts.Token).ConfigureAwait(false);
            if (!updated || cts.IsCancellationRequested) return;

            await Dispatcher.InvokeAsync(() =>
            {
                if (expectedGen == _tokenizer.Generation)
                {
                    InvalidateAllLineLayouts();
                    _surface.InvalidateVisual();
                }
            }, DispatcherPriority.Background);
        }, cts.Token);
    }

    private void SetVerticalOffset(double offset)
    {
        var totalRows = _wordWrap ? _totalWrappedVisualRows : _visibilityMap.VisibleLineCount;
        var maxOffset = Math.Max(0, totalRows * _lineHeight - _surface.ActualHeight);
        var clamped = Math.Clamp(offset, 0, maxOffset);
        if (_verticalOffset > maxOffset)
        {
            // 折叠可能让偏移暂时超过滚动条最大值(视口底部留白以保持上方文字不动)。
            // 此状态下的滚动不得瞬间把整页拉回新底部:向上滚动按输入逐步回落,
            // 向下滚动保持原位;低于最大值后恢复正常夹取。
            clamped = offset < _verticalOffset
                ? Math.Max(0, Math.Min(offset, _verticalOffset))
                : _verticalOffset;
        }

        if (Math.Abs(_verticalOffset - clamped) < 0.01) return;
        _verticalOffset = clamped;
        _foldOverscroll = clamped > maxOffset + 0.01;
        _verticalScrollBar.Value = clamped;
        EnsureViewportTokenized(ScrollTokenBudget);
        _surface.InvalidateVisual();
        ScrollChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetHorizontalOffset(double offset)
    {
        if (_wordWrap)
        {
            _horizontalOffset = 0;
            return;
        }

        var textVpWidth = Math.Max(1, _surface.ActualWidth - ComputeTextOriginX() - TextRightPadding);
        var maxOffset = Math.Max(0, _maxMeasuredLineWidth - textVpWidth);
        var clamped = Math.Clamp(offset, 0, maxOffset);
        if (Math.Abs(_horizontalOffset - clamped) < 0.01) return;
        _horizontalOffset = clamped;
        _horizontalScrollBar.Value = clamped;
        _surface.InvalidateVisual();
        ScrollChanged?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateScrollBars()
    {
        var vpHeight = Math.Max(0, _surface.ActualHeight);
        var totalRows = _wordWrap ? _totalWrappedVisualRows : _visibilityMap.VisibleLineCount;
        var extentHeight = totalRows * _lineHeight;
        var maxV = Math.Max(0, extentHeight - vpHeight);

        if (_verticalOffset > maxV)
        {
            if (!_foldOverscroll)
            {
                _verticalOffset = maxV;
            }
        }
        else
        {
            // 内容重新放得下时退出临时越界状态。
            _foldOverscroll = false;
        }

        _verticalScrollBar.Minimum = 0;
        _verticalScrollBar.Maximum = maxV;
        _verticalScrollBar.ViewportSize = vpHeight;
        _verticalScrollBar.LargeChange = Math.Max(_lineHeight, vpHeight - _lineHeight);
        _verticalScrollBar.SmallChange = _lineHeight;
        _verticalScrollBar.Value = Math.Min(_verticalOffset, maxV);
        _verticalScrollBar.Visibility = maxV > 0.5 ? Visibility.Visible : Visibility.Collapsed;

        if (_wordWrap)
        {
            _horizontalScrollBar.Visibility = Visibility.Collapsed;
            _horizontalOffset = 0;
        }
        else
        {
            var textVpWidth = Math.Max(0, _surface.ActualWidth - ComputeTextOriginX() - TextRightPadding);
            var maxH = Math.Max(0, _maxMeasuredLineWidth - textVpWidth);
            if (_horizontalOffset > maxH) _horizontalOffset = maxH;
            _horizontalScrollBar.Minimum = 0;
            _horizontalScrollBar.Maximum = maxH;
            _horizontalScrollBar.ViewportSize = textVpWidth;
            _horizontalScrollBar.LargeChange = Math.Max(_charWidth, textVpWidth * 0.8);
            _horizontalScrollBar.SmallChange = _charWidth * 3;
            _horizontalScrollBar.Value = _horizontalOffset;
            _horizontalScrollBar.Visibility = maxH > 0.5 ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void EnsureCaretHorizontallyVisible()
    {
        if (_wordWrap) return;
        var layout = GetOrBuildLineLayout(_caret.Line);
        if (layout.SubLines.Count == 0) return;

        var hit = new CharacterHit(Math.Clamp(_caret.Column - 1, 0, layout.FormattedCharLength), 0);
        var caretX = layout.SubLines[0].Line.GetDistanceFromCharacterHit(hit);
        var textVpWidth = Math.Max(_charWidth * 4, _surface.ActualWidth - ComputeTextOriginX() - TextRightPadding);

        if (caretX < _horizontalOffset)
        {
            SetHorizontalOffset(Math.Max(0, caretX - _charWidth * 4));
        }
        else if (caretX > _horizontalOffset + textVpWidth - _charWidth)
        {
            SetHorizontalOffset(caretX - textVpWidth + _charWidth * 4);
        }
    }

    /// <summary>Drops measured lines and recomputes wrapped-row bookkeeping after anything that
    /// changes the text viewport width (gutters, wrap, font).</summary>
    private void InvalidateLayoutMetrics()
    {
        _maxMeasuredLineWidth = 0;
        InvalidateAllLineLayouts();
        RebuildWrapEstimates();
        EnsureInitialMaxLineWidth();
        UpdateScrollBars();
        _blameTextCache.Clear();
    }

    private void EnsureInitialMaxLineWidth()
    {
        if (_wordWrap || _buffer.LineCount <= 0)
        {
            return;
        }

        var (longestLine, longestChars) = _buffer.GetLongestLine();
        if (longestChars <= 0)
        {
            return;
        }

        _maxMeasuredLineWidth = Math.Max(_maxMeasuredLineWidth, Math.Min(longestChars, MaxFormattedLineChars) * _charWidth);
        GetOrBuildLineLayout(longestLine);
    }

    private void InvalidateAllLineLayouts()
    {
        _tokenCacheVersion++;
        foreach (var entry in _lineLayoutCache.Values)
        {
            entry.Dispose();
        }

        _lineLayoutCache.Clear();
        _lineLayoutLru.Clear();
    }

    private CachedLineLayout GetOrBuildLineLayout(int docLine)
    {
        if (_lineLayoutCache.TryGetValue(docLine, out var existing))
        {
            return existing;
        }

        var slice = _buffer.GetLineSlice(docLine, MaxFormattedLineChars);
        var formattedLen = slice.Length;

        IReadOnlyList<ViewportTokenSpan> tokens = _tokenizer.GetLineTokens(docLine);
        if (tokens.Count == 0 && _externalSnapshot is not null &&
            _externalSnapshot.TokensByLine is { } byLine &&
            byLine.TryGetValue(docLine, out var extTokens))
        {
            tokens = ConvertExternalTokens(extTokens);
        }

        var dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var paragraphWidth = _wordWrap
            ? Math.Max(_charWidth * 8, _surface.ActualWidth - ComputeTextOriginX() - TextRightPadding)
            : 1_000_000d;

        var source = new LineTextSource(slice, tokens, this, LineForegroundOverrideProvider?.Invoke(docLine));
        var paraProps = new CodeParagraphProperties(GetTypeface(false, false), _fontSize, LineForegroundOverrideProvider?.Invoke(docLine) ?? _foregroundBrush, _charWidth * 4, _wordWrap);

        var textLines = new List<WrappedSubLine>(1);
        var pos = 0;
        double maxW = 0;
        while (pos < slice.Length || textLines.Count == 0)
        {
            var tl = _textFormatter.FormatLine(source, pos, paragraphWidth, paraProps, null);
            textLines.Add(new WrappedSubLine(tl, pos, tl.Length));
            maxW = Math.Max(maxW, tl.WidthIncludingTrailingWhitespace);
            pos += tl.Length;
            if (tl.Length <= 0 || !_wordWrap)
            {
                break;
            }
        }

        if (maxW > _maxMeasuredLineWidth)
        {
            _maxMeasuredLineWidth = maxW;
        }

        if (_wordWrap)
        {
            UpdateExactWrapCount(docLine, textLines.Count);
        }

        var layout = new CachedLineLayout(docLine, formattedLen, textLines);
        _lineLayoutCache[docLine] = layout;
        _lineLayoutLru.AddFirst(docLine);

        while (_lineLayoutCache.Count > MaxCachedLines && _lineLayoutLru.Last is { } last)
        {
            _lineLayoutLru.RemoveLast();
            if (_lineLayoutCache.Remove(last.Value, out var evicted))
            {
                evicted.Dispose();
            }
        }

        return layout;
    }

    private static ViewportTokenSpan[] ConvertExternalTokens(IReadOnlyList<CodeTokenSpan> spans)
    {
        if (spans.Count == 0)
        {
            return [];
        }

        var list = new List<ViewportTokenSpan>(spans.Count);
        for (var i = 0; i < spans.Count; i++)
        {
            var s = spans[i];
            var style = CodeScopePalette.Resolve(s.Scopes);
            if (style is null && s.Kind != CodeTokenKind.Plain)
            {
                style = new CodeScopeStyle(KindToBrushKey(s.Kind));
            }

            if (style is not null && s.Length > 0)
            {
                list.Add(new ViewportTokenSpan(s.Start, s.Length, style));
            }
        }

        return list.Count == 0 ? [] : list.ToArray();
    }

    private static string KindToBrushKey(CodeTokenKind kind) => kind switch
    {
        CodeTokenKind.Comment => "CodeTokenCommentBrush",
        CodeTokenKind.String => "CodeTokenStringBrush",
        CodeTokenKind.Number => "CodeTokenNumberBrush",
        CodeTokenKind.Keyword => "CodeTokenKeywordBrush",
        CodeTokenKind.Type => "CodeTokenTypeBrush",
        CodeTokenKind.Function => "CodeTokenFunctionBrush",
        CodeTokenKind.Tag => "CodeTokenTagBrush",
        CodeTokenKind.Attribute => "CodeTokenAttributeBrush",
        CodeTokenKind.Link => "CodeTokenLinkBrush",
        _ => "TextBrush",
    };

    private Typeface GetTypeface(bool bold, bool italic)
    {
        var key = (bold, italic);
        if (!_typefaceCache.TryGetValue(key, out var tf))
        {
            tf = new Typeface(
                _fontFamily,
                italic ? FontStyles.Italic : FontStyles.Normal,
                bold ? FontWeights.Bold : FontWeights.Normal,
                FontStretches.Normal);
            _typefaceCache[key] = tf;
        }

        return tf;
    }

    private Brush ResolveTokenBrush(string key)
    {
        if (!_tokenBrushCache.TryGetValue(key, out var brush))
        {
            brush = ResolveBrush(key) ?? _foregroundBrush;
            _tokenBrushCache[key] = brush;
        }

        return brush;
    }

    private Brush? ResolveBrush(string key) =>
        TryFindResource(key) as Brush ?? Application.Current?.TryFindResource(key) as Brush;

    private CodeTextPosition HitTestPoint(Point p)
    {
        var (_, docLine, subIdx, _) = GetVisualLineAndSubLineAtY(p.Y + _verticalOffset);
        var textOriginX = ComputeTextOriginX();
        var localX = Math.Max(0, p.X - textOriginX + _horizontalOffset);
        var layout = GetOrBuildLineLayout(docLine);
        if (layout.SubLines.Count == 0)
        {
            return new CodeTextPosition(docLine, 1);
        }

        var sub = layout.SubLines[Math.Clamp(subIdx, 0, layout.SubLines.Count - 1)];
        var charHit = sub.Line.GetCharacterHitFromDistance(localX);
        // CharacterHit indexes are absolute positions in the text source (the line was formatted
        // from StartCharIndex), so no per-row offset is added here.
        var col = charHit.FirstCharacterIndex + charHit.TrailingLength + 1;
        return _buffer.ClampPosition(docLine, col);
    }

    protected override void OnMouseWheel(MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            ZoomRequested?.Invoke(this, e.Delta > 0 ? 1 : -1);
            e.Handled = true;
            return;
        }

        // Scale with the wheel delta instead of only its sign: precision touchpads send small
        // deltas, and treating each as a full three-line jump makes scrolling feel jumpy.
        var notches = e.Delta / 120.0;
        if (Keyboard.Modifiers == ModifierKeys.Shift)
        {
            var deltaX = -notches * _charWidth * 6;
            SetHorizontalOffset(_horizontalOffset + deltaX);
            e.Handled = true;
            return;
        }

        var deltaY = -notches * _lineHeight * 3;
        _centerCaretOnResize = false;
        SetVerticalOffset(_verticalOffset + deltaY);
        e.Handled = true;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        var ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        var shift = (Keyboard.Modifiers & ModifierKeys.Shift) != 0;

        if (ctrl && e.Key == Key.C)
        {
            CopySelection();
            e.Handled = true;
            return;
        }

        if (ctrl && e.Key == Key.A)
        {
            SelectAll();
            e.Handled = true;
            return;
        }

        switch (e.Key)
        {
            case Key.Left:
                if (ctrl) MoveCaretWord(-1, shift);
                else MoveCaretHorizontal(-1, shift);
                e.Handled = true;
                break;
            case Key.Right:
                if (ctrl) MoveCaretWord(1, shift);
                else MoveCaretHorizontal(1, shift);
                e.Handled = true;
                break;
            case Key.Up:
                MoveCaretVertical(-1, shift);
                e.Handled = true;
                break;
            case Key.Down:
                MoveCaretVertical(1, shift);
                e.Handled = true;
                break;
            case Key.Home:
                if (ctrl)
                {
                    MoveCaret(new CodeTextPosition(1, 1), shift);
                }
                else
                {
                    // VS Code semantics: the first Home stops at the first non-whitespace column,
                    // a second Home moves to column 1.
                    var firstText = GetFirstNonWhitespaceColumn(_caret.Line);
                    if (firstText > _buffer.GetLineLength(_caret.Line))
                    {
                        // Whitespace-only line: there is no "first text column".
                        firstText = 1;
                    }

                    MoveCaret(new CodeTextPosition(_caret.Line, _caret.Column == firstText ? 1 : firstText), shift);
                }

                e.Handled = true;
                break;
            case Key.End:
                MoveCaret(
                    ctrl
                        ? new CodeTextPosition(_buffer.LineCount, _buffer.GetLineLength(_buffer.LineCount) + 1)
                        : new CodeTextPosition(_caret.Line, _buffer.GetLineLength(_caret.Line) + 1),
                    shift);
                e.Handled = true;
                break;
            case Key.PageUp:
                MoveCaretVertical(-Math.Max(1, (int)(_surface.ActualHeight / _lineHeight) - 1), shift);
                e.Handled = true;
                break;
            case Key.PageDown:
                MoveCaretVertical(Math.Max(1, (int)(_surface.ActualHeight / _lineHeight) - 1), shift);
                e.Handled = true;
                break;
        }
    }

    private void MoveCaretHorizontal(int delta, bool extendSelection)
    {
        if (delta < 0)
        {
            if (_caret.Column > 1)
            {
                MoveCaret(new CodeTextPosition(_caret.Line, _caret.Column - 1), extendSelection);
            }
            else if (_caret.Line > 1)
            {
                var prevLine = _caret.Line - 1;
                MoveCaret(new CodeTextPosition(prevLine, _buffer.GetLineLength(prevLine) + 1), extendSelection);
            }
        }
        else
        {
            var len = _buffer.GetLineLength(_caret.Line);
            if (_caret.Column <= len)
            {
                MoveCaret(new CodeTextPosition(_caret.Line, _caret.Column + 1), extendSelection);
            }
            else if (_caret.Line < _buffer.LineCount)
            {
                MoveCaret(new CodeTextPosition(_caret.Line + 1, 1), extendSelection);
            }
        }
    }

    private int GetFirstNonWhitespaceColumn(int line)
    {
        var span = _buffer.GetLineSpan(line);
        var index = 0;
        while (index < span.Length && char.IsWhiteSpace(span[index]))
        {
            index++;
        }

        return index + 1;
    }

    private void MoveCaretWord(int direction, bool extendSelection)
    {
        var line = _caret.Line;
        var span = _buffer.GetLineSpan(line);
        var index = Math.Clamp(_caret.Column - 1, 0, span.Length);

        if (direction < 0)
        {
            if (index == 0)
            {
                if (line > 1)
                {
                    var previousLength = _buffer.GetLineLength(line - 1);
                    MoveCaret(new CodeTextPosition(line - 1, previousLength + 1), extendSelection);
                }

                return;
            }

            index--;
            while (index > 0 && char.IsWhiteSpace(span[index]))
            {
                index--;
            }

            while (index > 0 && !char.IsWhiteSpace(span[index - 1]))
            {
                index--;
            }
        }
        else
        {
            if (index >= span.Length)
            {
                if (line < _buffer.LineCount)
                {
                    MoveCaret(new CodeTextPosition(line + 1, 1), extendSelection);
                }

                return;
            }

            while (index < span.Length && !char.IsWhiteSpace(span[index]))
            {
                index++;
            }

            while (index < span.Length && char.IsWhiteSpace(span[index]))
            {
                index++;
            }
        }

        MoveCaret(new CodeTextPosition(line, index + 1), extendSelection);
    }

    private void MoveCaretVertical(int visualDelta, bool extendSelection)
    {
        if (_wordWrap)
        {
            MoveWrappedCaretVertical(visualDelta, extendSelection);
            return;
        }

        var curVisual = _visibilityMap.DocumentToVisualLine(_caret.Line, out _);
        var nextVisual = Math.Clamp(curVisual + visualDelta, 0, _visibilityMap.VisibleLineCount - 1);
        var nextDoc = _visibilityMap.VisualToDocumentLine(nextVisual);
        MoveCaret(_buffer.ClampPosition(nextDoc, _caret.Column), extendSelection);
    }

    private void MoveWrappedCaretVertical(int visualDelta, bool extendSelection)
    {
        var layout = GetOrBuildLineLayout(_caret.Line);
        var caretIndex = _caret.Column - 1;
        var currentSub = FindSubLineIndex(layout, caretIndex);
        var currentRow = RowsBefore(_visibilityMap.DocumentToVisualLine(_caret.Line, out _)) + currentSub;
        var targetRow = Math.Clamp(currentRow + visualDelta, 0, Math.Max(0, _totalWrappedVisualRows - 1));
        var (targetVisual, targetSub) = ResolveWrappedRow(targetRow);
        var targetDocLine = _visibilityMap.VisualToDocumentLine(targetVisual);
        var targetLayout = GetOrBuildLineLayout(targetDocLine);
        if (targetLayout.SubLines.Count == 0)
        {
            MoveCaret(new CodeTextPosition(targetDocLine, 1), extendSelection);
            return;
        }

        var sub = targetLayout.SubLines[Math.Clamp(targetSub, 0, targetLayout.SubLines.Count - 1)];
        var desiredX = 0.0;
        if (layout.SubLines.Count > 0)
        {
            var current = layout.SubLines[Math.Clamp(currentSub, 0, layout.SubLines.Count - 1)];
            desiredX = current.Line.GetDistanceFromCharacterHit(new CharacterHit(
                Math.Clamp(caretIndex, current.StartCharIndex, current.StartCharIndex + current.CharLength), 0));
        }

        var hit = sub.Line.GetCharacterHitFromDistance(Math.Max(0, desiredX));
        // GetCharacterHitFromDistance reports absolute source positions too.
        var column = hit.FirstCharacterIndex + hit.TrailingLength + 1;
        MoveCaret(new CodeTextPosition(targetDocLine, column), extendSelection);
    }

    private static int FindSubLineIndex(CachedLineLayout layout, int zeroBasedCharIndex)
    {
        for (var i = 0; i < layout.SubLines.Count; i++)
        {
            var sub = layout.SubLines[i];
            // A caret exactly at a soft-wrap boundary belongs visually to the end of the previous
            // row (VS Code/WPF behavior), so prefer the earlier row.
            if (zeroBasedCharIndex < sub.StartCharIndex + sub.CharLength || i == layout.SubLines.Count - 1)
            {
                return i;
            }

            if (zeroBasedCharIndex == sub.StartCharIndex + sub.CharLength && i + 1 < layout.SubLines.Count)
            {
                return i;
            }
        }

        return 0;
    }

    private void MoveCaret(CodeTextPosition next, bool extendSelection)
    {
        _centerCaretOnResize = false;
        var prevCaret = _caret;
        var prevAnchor = _selectionAnchor;

        if (extendSelection)
        {
            _selectionAnchor ??= _caret;
        }
        else
        {
            _selectionAnchor = null;
        }

        _caret = _buffer.ClampPosition(next.Line, next.Column);

        var (caretTop, caretBottom) = GetCaretDocBounds(_caret);
        var vpHeight = Math.Max(_lineHeight, _surface.ActualHeight);
        if (caretTop < _verticalOffset)
        {
            SetVerticalOffset(caretTop);
        }
        else if (caretBottom > _verticalOffset + vpHeight)
        {
            SetVerticalOffset(caretBottom - vpHeight);
        }

        EnsureCaretHorizontallyVisible();
        _surface.InvalidateVisual();

        if (prevCaret != _caret) CaretPositionChanged?.Invoke(this, EventArgs.Empty);
        if (prevAnchor != _selectionAnchor || (extendSelection && prevCaret != _caret)) SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private (double Top, double Bottom) GetCaretDocBounds(CodeTextPosition caret)
    {
        var visualIndex = _visibilityMap.DocumentToVisualLine(caret.Line, out _);
        var top = GetVisualLineTopDocY(visualIndex);
        if (!_wordWrap)
        {
            return (top, top + _lineHeight);
        }

        var layout = GetOrBuildLineLayout(caret.Line);
        var sub = FindSubLineIndex(layout, Math.Max(0, caret.Column - 1));
        var subTop = top + (sub * _lineHeight);
        return (subTop, subTop + _lineHeight);
    }

    private void OnAutoScrollTick(object? sender, EventArgs e)
    {
        if (!_isDraggingSelection)
        {
            _autoScrollTimer.Stop();
            return;
        }

        if (_lastDragPoint.Y < 0)
        {
            SetVerticalOffset(_verticalOffset - _lineHeight * 2);
        }
        else if (_lastDragPoint.Y > _surface.ActualHeight)
        {
            SetVerticalOffset(_verticalOffset + _lineHeight * 2);
        }

        if (_isLineSelectionDrag)
        {
            var line = GetLineAtViewportY(Math.Clamp(_lastDragPoint.Y, 0, _surface.ActualHeight));
            if (line >= 1 && _selectionAnchor is { } lineAnchor)
            {
                SelectLineRange(lineAnchor.Line, line);
                CaretPositionChanged?.Invoke(this, EventArgs.Empty);
                SelectionChanged?.Invoke(this, EventArgs.Empty);
            }

            return;
        }

        var next = HitTestPoint(_lastDragPoint);
        if (next != _caret)
        {
            _caret = next;
            _surface.InvalidateVisual();
            CaretPositionChanged?.Invoke(this, EventArgs.Empty);
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private ContextMenu BuildContextMenu()
    {
        var menu = new ContextMenu();
        var copy = new MenuItem { Header = "复制", InputGestureText = "Ctrl+C" };
        copy.Click += (_, _) => CopySelection();
        var selectAll = new MenuItem { Header = "全选", InputGestureText = "Ctrl+A" };
        selectAll.Click += (_, _) => SelectAll();
        menu.Items.Add(copy);
        menu.Items.Add(selectAll);
        menu.Opened += (_, _) => copy.IsEnabled = HasSelection || _buffer.LineCount > 0;
        return menu;
    }

    private void RenderSurface(DrawingContext dc)
    {
        var width = _surface.ActualWidth;
        var height = _surface.ActualHeight;
        if (width <= 0 || height <= 0) return;

        if (Math.Abs(_lastRenderedHeight - height) > 0.5)
        {
            _lastRenderedHeight = height;
            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ViewportSizeChanged?.Invoke(this, EventArgs.Empty));
        }

        dc.DrawRectangle(_backgroundBrush, null, new Rect(0, 0, width, height));

        var dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var customGutterWidth = _customGutterWidth;
        var blameWidth = _blameWidth;
        var lineNumWidth = ComputeLineNumberGutterWidth();
        var foldWidth = ComputeFoldGutterWidth();
        var textOriginX = customGutterWidth + blameWidth + lineNumWidth + foldWidth + TextLeftPadding;
        var gutterEndX = customGutterWidth + blameWidth + lineNumWidth + foldWidth;

        EnsureViewportTokenized(ScrollTokenBudget);
        PremeasureVisibleWrapLines();
        var (firstVisual, lastVisual) = GetVisibleVisualRange();

        var (selStart, selEnd) = HasSelection
            ? (_selectionAnchor!.Value.CompareTo(_caret) <= 0 ? (_selectionAnchor.Value, _caret) : (_caret, _selectionAnchor.Value))
            : (new CodeTextPosition(0, 0), new CodeTextPosition(0, 0));

        // 1. Rulers
        if (_rulerColumns.Length > 0 && _rulerPen is { } rulerPen)
        {
            foreach (var col in _rulerColumns)
            {
                if (col <= 0) continue;
                var rx = Math.Floor(textOriginX + (col * _charWidth) - _horizontalOffset) + 0.5;
                if (rx > gutterEndX && rx < width)
                {
                    dc.DrawLine(rulerPen, new Point(rx, 0), new Point(rx, height));
                }
            }
        }

        // 2. Visible lines pass
        var prevMaxMeasuredWidth = _maxMeasuredLineWidth;
        var (startVisual, _, _, startLineDocY) = GetVisualLineAndSubLineAtY(_verticalOffset);
        var totalVisual = _visibilityMap.VisibleLineCount;
        var y = startLineDocY - _verticalOffset;
        var activeGuideColumn = _showIndentGuides ? GetActiveIndentGuideColumn() : 0;

        for (var v = startVisual; v < totalVisual; v++)
        {
            if (y > height) break;

            var docLine = _visibilityMap.VisualToDocumentLine(v);
            var isCaretLine = docLine == _caret.Line;
            var layout = GetOrBuildLineLayout(docLine);
            var subCount = Math.Max(1, layout.SubLines.Count);
            var blockHeight = subCount * _lineHeight;
            var caretSubLine = isCaretLine && layout.SubLines.Count > 0
                ? FindSubLineIndex(layout, Math.Max(0, _caret.Column - 1))
                : -1;

            if (y + blockHeight < 0)
            {
                y += blockHeight;
                continue;
            }

            // Custom line background (e.g. diff added/removed/hunk)
            if (LineBackgroundProvider?.Invoke(docLine) is { } lineBg)
            {
                dc.DrawRectangle(lineBg, null, new Rect(gutterEndX, y, Math.Max(0, width - gutterEndX), blockHeight));
            }

            // Current line highlight
            if (isCaretLine && _currentLineBrush != Brushes.Transparent)
            {
                dc.DrawRectangle(_currentLineBrush, null, new Rect(gutterEndX, y, Math.Max(0, width - gutterEndX), blockHeight));
            }

            // Indent guides
            if (_showIndentGuides && (_indentGuidePen is not null || _activeIndentGuidePen is not null))
            {
                DrawIndentGuides(dc, docLine, y, textOriginX, gutterEndX, blockHeight, activeGuideColumn);
            }

            for (var s = 0; s < layout.SubLines.Count; s++)
            {
                var sub = layout.SubLines[s];
                var subY = y + (s * _lineHeight);
                if (subY > height) break;
                if (subY + _lineHeight < 0) continue;

                // Custom highlights (e.g. intraline diff)
                if (_customHighlights is not null && _customHighlights.TryGetValue(docLine, out var customList))
                {
                    foreach (var (sCol, len, hBrush) in customList)
                    {
                        DrawSubLineRangeHighlight(dc, sub, sCol, len, subY, textOriginX, gutterEndX, hBrush);
                    }
                }

                // Search matches
                if (_searchByLine.TryGetValue(docLine, out var matchList))
                {
                    foreach (var (sCol, len, isActive) in matchList)
                    {
                        DrawSubLineRangeHighlight(dc, sub, sCol, len, subY, textOriginX, gutterEndX,
                            isActive ? _activeSearchMatchBrush : _searchMatchBrush);
                    }
                }

                // Selection highlight
                if (HasSelection && docLine >= selStart.Line && docLine <= selEnd.Line)
                {
                    var lineLen = _buffer.GetLineLength(docLine);
                    var cStart = docLine == selStart.Line ? selStart.Column : 1;
                    var cEnd = docLine == selEnd.Line ? selEnd.Column : lineLen + 1;
                    if (docLine < selEnd.Line && cEnd == lineLen + 1 && s == layout.SubLines.Count - 1)
                    {
                        var segStart = Math.Clamp(cStart - 1, sub.StartCharIndex, sub.StartCharIndex + sub.CharLength);
                        var x0 = textOriginX - _horizontalOffset + sub.Line.GetDistanceFromCharacterHit(
                            new CharacterHit(segStart, 0));
                        var x1 = textOriginX - _horizontalOffset + sub.Line.WidthIncludingTrailingWhitespace + (_charWidth * 0.6);
                        var clippedX0 = Math.Max(gutterEndX, x0);
                        if (x1 > clippedX0)
                        {
                            dc.DrawRectangle(_selectionBrush, null, new Rect(clippedX0, subY, x1 - clippedX0, _lineHeight));
                        }
                    }
                    else if (cEnd > cStart)
                    {
                        DrawSubLineRangeHighlight(dc, sub, cStart, cEnd - cStart, subY, textOriginX, gutterEndX, _selectionBrush);
                    }
                }

                // Text rendering. A clip is only needed while horizontally scrolled: at offset 0
                // text starts right of the gutter, and the surface's own ClipToBounds already
                // bounds the right edge. Allocating a RectangleGeometry per sub-line per frame was
                // measurable on large visible ranges.
                var needsGutterClip = _horizontalOffset > 0.5;
                if (needsGutterClip)
                {
                    dc.PushClip(new RectangleGeometry(new Rect(gutterEndX, subY, Math.Max(0, width - gutterEndX), _lineHeight)));
                }

                var textY = subY + Math.Max(0, (_lineHeight - sub.Line.Height) / 2.0);
                sub.Line.Draw(dc, new Point(textOriginX - _horizontalOffset, textY), InvertAxes.None);
                if (needsGutterClip)
                {
                    dc.Pop();
                }

                // Very long lines are formatted up to MaxFormattedLineChars; show a truncation
                // marker instead of silently ending the line at an arbitrary column.
                if (s == layout.SubLines.Count - 1 && layout.FormattedCharLength < _buffer.GetLineLength(docLine))
                {
                    var ellipsis = new FormattedText("…", TextCulture, FlowDirection.LeftToRight,
                        GetTypeface(false, false), _fontSize, _foregroundBrush, dip);
                    var ex = textOriginX - _horizontalOffset + sub.Line.WidthIncludingTrailingWhitespace + 2;
                    if (ex >= gutterEndX && ex + ellipsis.Width <= width)
                    {
                        dc.DrawText(ellipsis, new Point(ex, textY));
                    }
                }

                // Caret bar
                if (isCaretLine && IsKeyboardFocusWithin && s == caretSubLine)
                {
                    var caretIdx = _caret.Column - 1;
                    var cx = textOriginX - _horizontalOffset + sub.Line.GetDistanceFromCharacterHit(
                        new CharacterHit(Math.Clamp(caretIdx, sub.StartCharIndex, sub.StartCharIndex + sub.CharLength), 0));
                    if (cx >= gutterEndX && cx <= width)
                    {
                        dc.DrawRectangle(_caretBrush, null, new Rect(Math.Floor(cx), subY + 1, 1.5, _lineHeight - 2));
                    }
                }
            }

            // Custom gutter (e.g. diff line numbers + markers)
            if (customGutterWidth > 0)
            {
                CustomGutterRenderer?.Invoke(dc, docLine, y, _lineHeight, customGutterWidth);
            }

            // Blame gutter
            if (blameWidth > 0)
            {
                DrawBlameCell(dc, docLine, y, blameWidth, dip);
            }

            // Line number gutter (anchored on the first wrapped sub-line)
            if (_showLineNumbers && lineNumWidth > 0)
            {
                var displayNum = _lineNumbersRelative && !isCaretLine
                    ? Math.Abs(docLine - _caret.Line)
                    : (_globalLineStart + docLine - 1);
                var numberKey = (displayNum, isCaretLine);
                if (!_lineNumberCache.TryGetValue(numberKey, out var numText))
                {
                    if (_lineNumberCache.Count > 600)
                    {
                        _lineNumberCache.Clear();
                    }

                    numText = new FormattedText(
                        displayNum.ToString(CultureInfo.InvariantCulture),
                        CultureInfo.InvariantCulture,
                        FlowDirection.LeftToRight,
                        GetTypeface(false, false),
                        _fontSize,
                        isCaretLine ? _activeLineNumberBrush : _lineNumberBrush,
                        dip);
                    _lineNumberCache[numberKey] = numText;
                }

                var nx = customGutterWidth + blameWidth + lineNumWidth - LineNumberRightPadding - numText.Width;
                var ny = y + Math.Max(0, (_lineHeight - numText.Height) / 2.0);
                dc.DrawText(numText, new Point(nx, ny));
            }

            // Fold gutter chevron + collapsed-region marker after the folded line
            if (foldWidth > 0)
            {
                var region = FoldingRegions.FindStartVisibleAtLine(_foldRegions, docLine);
                if (region is not null && (region.IsCollapsed || _foldGutterRevealing))
                {
                    DrawFoldChevron(dc, customGutterWidth + blameWidth + lineNumWidth, y, foldWidth, region.IsCollapsed);
                    if (region.IsCollapsed && layout.SubLines.Count > 0)
                    {
                        var lastSub = layout.SubLines[^1];
                        var markerX = textOriginX - _horizontalOffset + lastSub.Line.WidthIncludingTrailingWhitespace + 4;
                        DrawCollapsedFoldMarker(dc, markerX, y, dip);
                    }
                }
            }

            y += blockHeight;
        }

        if (!_wordWrap && _maxMeasuredLineWidth > prevMaxMeasuredWidth && !_scrollBarSyncPending)
        {
            _scrollBarSyncPending = true;
            Dispatcher.BeginInvoke(() =>
            {
                _scrollBarSyncPending = false;
                UpdateScrollBars();
            }, DispatcherPriority.Loaded);
        }
    }

    private void DrawSubLineRangeHighlight(
        DrawingContext dc,
        WrappedSubLine sub,
        int oneBasedCol,
        int length,
        double y,
        double textOriginX,
        double gutterEndX,
        Brush brush)
    {
        if (brush == Brushes.Transparent || length <= 0) return;
        var reqStart = Math.Max(0, oneBasedCol - 1);
        var reqEnd = reqStart + length;
        var subEnd = sub.StartCharIndex + sub.CharLength;
        var interStart = Math.Max(sub.StartCharIndex, reqStart);
        var interEnd = Math.Min(subEnd, reqEnd);
        if (interEnd <= interStart) return;

        // CharacterHit indexes are absolute source positions; the intersection above is already
        // expressed in that space. Subtracting StartCharIndex here made continuation rows pass an
        // index below the line's cpFirst, which WPF throws on (cpFirst ... must be <= 0).
        var x0 = textOriginX - _horizontalOffset + sub.Line.GetDistanceFromCharacterHit(
            new CharacterHit(interStart, 0));
        var x1 = textOriginX - _horizontalOffset + sub.Line.GetDistanceFromCharacterHit(
            new CharacterHit(interEnd, 0));
        var clippedX0 = Math.Max(gutterEndX, x0);
        if (x1 > clippedX0)
        {
            dc.DrawRectangle(brush, null, new Rect(clippedX0, y, x1 - clippedX0, _lineHeight));
        }
    }

    private void DrawIndentGuides(DrawingContext dc, int docLine, double y, double textOriginX, double gutterEndX,
        double blockHeight, int activeGuideColumn)
    {
        var cols = CountLeadingIndentColumns(_buffer.GetLineSpan(docLine));
        if (cols < 4) return;
        for (var c = 4; c < cols; c += 4)
        {
            // The caret line's indentation level keeps its guide in the active color (VS Code).
            var pen = c == activeGuideColumn && _activeIndentGuidePen is not null
                ? _activeIndentGuidePen
                : _indentGuidePen;
            if (pen is null) continue;
            var gx = Math.Floor(textOriginX + (c * _charWidth) - _horizontalOffset) + 0.5;
            if (gx > gutterEndX)
            {
                dc.DrawLine(pen, new Point(gx, y), new Point(gx, y + blockHeight));
            }
        }
    }

    /// <summary>Leading whitespace width in columns (tabs expand to the next 4-column stop).</summary>
    private static int CountLeadingIndentColumns(ReadOnlySpan<char> line)
    {
        var cols = 0;
        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (ch == ' ') cols++;
            else if (ch == '\t') cols += 4 - (cols % 4);
            else break;
        }

        return cols;
    }

    /// <summary>Indentation guide column highlighted for the caret line; 0 disables highlighting.</summary>
    private int GetActiveIndentGuideColumn()
    {
        if (_buffer.LineCount == 0) return 0;
        var columns = CountLeadingIndentColumns(_buffer.GetLineSpan(_caret.Line));
        return columns >= 4 ? columns : 0;
    }

    private static Pen? CreatePen(Brush brush, double thickness)
    {
        if (brush == Brushes.Transparent) return null;
        var pen = new Pen(brush, thickness);
        pen.Freeze();
        return pen;
    }

    private static Pen? CreateFoldChevronPen(Brush brush)
    {
        if (brush == Brushes.Transparent) return null;
        var pen = new Pen(brush, 1.4)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
        };
        pen.Freeze();
        return pen;
    }

    private void DrawBlameCell(DrawingContext dc, int docLine, double y, double blameWidth, double dip)
    {
        string text;
        Brush brush;
        if (_blameLoading && (_blameAnnotations is null || _blameAnnotations.Count == 0))
        {
            if (docLine != 1) return;
            text = "读取 Blame…";
            brush = _blameForeground;
        }
        else if (_blameAnnotations is not null && docLine - 1 < _blameAnnotations.Count)
        {
            var ann = _blameAnnotations[docLine - 1];
            text = BlameAnnotationLayout.Format(ann, _blameNow);
            if (string.IsNullOrEmpty(text)) return;
            brush = ann.IsUncommitted ? _blameUncommittedForeground : _blameForeground;
        }
        else
        {
            return;
        }

        var ft = GetOrCreateBlameText(docLine, text, brush, blameWidth, dip);
        var by = y + Math.Max(0, (_lineHeight - ft.Height) / 2.0);
        dc.DrawText(ft, new Point(BlamePadding, by));
    }

    /// <summary>Blame 文本每帧渲染都会为可见行重建 FormattedText;按行缓存,文本/颜色/宽度/DPI
    /// 变化时才重建。注解批次或主题变化会清空缓存(见 UpdateBlame/RefreshTheme)。</summary>
    private FormattedText GetOrCreateBlameText(int docLine, string text, Brush brush, double blameWidth, double dip)
    {
        if (_blameTextCache.TryGetValue(docLine, out var cached)
            && cached.Text == text
            && ReferenceEquals(cached.Brush, brush)
            && cached.Width == blameWidth
            && cached.Dip == dip)
        {
            return cached.Layout;
        }

        var layout = new FormattedText(
            text,
            TextCulture,
            FlowDirection.LeftToRight,
            GetTypeface(false, false),
            Math.Max(10, _fontSize - 2),
            brush,
            dip)
        {
            MaxTextWidth = Math.Max(16, blameWidth - BlamePadding * 2),
            Trimming = TextTrimming.CharacterEllipsis,
            MaxLineCount = 1,
        };
        if (_blameTextCache.Count > 2048)
        {
            _blameTextCache.Clear();
        }

        _blameTextCache[docLine] = (text, brush, blameWidth, dip, layout);
        return layout;
    }

    /// <summary>VS Code-style pill after a folded line, so users can see that content is hidden
    /// without having to notice the small gutter chevron.</summary>
    private void DrawCollapsedFoldMarker(DrawingContext dc, double x, double y, double dip)
    {
        if (x < 0 || x > _surface.ActualWidth) return;
        var text = new FormattedText(
            "⋯",
            TextCulture,
            FlowDirection.LeftToRight,
            GetTypeface(false, false),
            Math.Max(10, _fontSize - 2),
            _foldChevronBrush,
            dip);
        var width = Math.Max(16, text.Width + 10);
        var rect = new Rect(Math.Floor(x), y + 2, width, Math.Max(12, _lineHeight - 4));
        dc.DrawRoundedRectangle(_foldHoverBgBrush, null, rect, 3, 3);
        dc.DrawText(text, new Point(rect.X + (rect.Width - text.Width) / 2, y + Math.Max(0, (_lineHeight - text.Height) / 2.0)));
    }

    private void DrawFoldChevron(DrawingContext dc, double x, double y, double width, bool isCollapsed)
    {
        var cx = x + width / 2.0;
        var cy = y + _lineHeight / 2.0;
        var geo = new StreamGeometry();
        using (var ctx = geo.Open())
        {
            if (isCollapsed)
            {
                // Chevron right (>)
                ctx.BeginFigure(new Point(cx - 2.5, cy - 4), false, false);
                ctx.LineTo(new Point(cx + 2, cy), true, false);
                ctx.LineTo(new Point(cx - 2.5, cy + 4), true, false);
            }
            else
            {
                // Chevron down (v)
                ctx.BeginFigure(new Point(cx - 4, cy - 2), false, false);
                ctx.LineTo(new Point(cx, cy + 2.5), true, false);
                ctx.LineTo(new Point(cx + 4, cy - 2), true, false);
            }
        }

        geo.Freeze();
        var pen = (_foldGutterRevealing ? _foldChevronHoverPen : _foldChevronPen) ?? _foldChevronPen;
        if (pen is null) return;
        dc.DrawGeometry(null, pen, geo);
    }

    private sealed class ViewportSurface : FrameworkElement
    {
        private readonly ReadOnlyCodeViewport _owner;

        public ViewportSurface(ReadOnlyCodeViewport owner)
        {
            _owner = owner;
            ClipToBounds = true;
            Cursor = Cursors.IBeam;
        }

        protected override void OnRenderSizeChanged(SizeChangedInfo sizeInfo)
        {
            base.OnRenderSizeChanged(sizeInfo);
            if (_owner._wordWrap && Math.Abs(sizeInfo.PreviousSize.Width - sizeInfo.NewSize.Width) > 0.5)
            {
                // 宽度变化会重算折行数:抓住视口顶端行,避免拖动分栏/开关大纲时正文上下跳动。
                var anchor = _owner.CaptureReadingAnchor();
                _owner.InvalidateAllLineLayouts();
                _owner.RebuildWrapEstimates();
                _owner.RestoreReadingAnchor(anchor);
            }

            _owner.UpdateScrollBars();
            if (_owner._centerCaretOnResize && _owner._surface.ActualHeight > 0)
            {
                // Chrome above/below the editor (find bar, go-to-line bar) can change the real
                // viewport height after a centered jump; keep the caret line centered at the
                // final height instead of leaving it off by half the height difference.
                var (top, bottom) = _owner.GetCaretDocBounds(_owner._caret);
                var height = Math.Max(_owner._lineHeight, _owner._surface.ActualHeight);
                _owner.SetVerticalOffset(Math.Max(0, top - (height - (bottom - top)) / 2.0));
            }

            _owner.EnsureViewportTokenized(ScrollTokenBudget);
            InvalidateVisual();
            _owner.ViewportSizeChanged?.Invoke(_owner, EventArgs.Empty);
            _owner.ScrollChanged?.Invoke(_owner, EventArgs.Empty);
        }

        protected override void OnRender(DrawingContext drawingContext)
        {
            _owner.RenderSurface(drawingContext);
        }

        protected override void OnMouseLeftButtonDown(MouseButtonEventArgs e)
        {
            _owner._centerCaretOnResize = false;
            _owner.Focus();
            var p = e.GetPosition(this);
            var customW = _owner._customGutterWidth;
            var blameW = _owner._blameWidth;
            var lineNumW = _owner.ComputeLineNumberGutterWidth();
            var foldW = _owner.ComputeFoldGutterWidth();
            var foldLeft = customW + blameW + lineNumW;
            var textLeft = foldLeft + foldW + TextLeftPadding;

            // Fold gutter click: resolve the row through the same wrapped-row mapping the renderer
            // uses (dividing raw pixels by line height is wrong once long lines wrap).
            if (foldW > 0 && p.X >= foldLeft && p.X < foldLeft + foldW)
            {
                var docLine = _owner.GetLineAtViewportY(p.Y);
                if (docLine >= 1)
                {
                    _owner.ToggleFoldAtLine(docLine);
                }

                e.Handled = true;
                return;
            }

            var prevCaret = _owner._caret;
            var prevAnchor = _owner._selectionAnchor;

            // Line-number / gutter click selects the whole line and dragging extends the selection
            // line by line (VS Code behavior); plain-text clicks keep character-level selection.
            if (p.X < textLeft)
            {
                var line = _owner.GetLineAtViewportY(p.Y);
                if (line < 1)
                {
                    e.Handled = true;
                    return;
                }

                if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0 && _owner._selectionAnchor is { } extendAnchor)
                {
                    _owner.SelectLineRange(extendAnchor.Line, line);
                }
                else
                {
                    _owner.SelectLineRange(line, line);
                    _owner._isDraggingSelection = true;
                    _owner._isLineSelectionDrag = true;
                    _owner._lastDragPoint = p;
                    CaptureMouse();
                    _owner._autoScrollTimer.Start();
                }

                InvalidateVisual();
                if (prevCaret != _owner._caret) _owner.CaretPositionChanged?.Invoke(_owner, EventArgs.Empty);
                if (prevAnchor != _owner._selectionAnchor || prevCaret != _owner._caret) _owner.SelectionChanged?.Invoke(_owner, EventArgs.Empty);
                e.Handled = true;
                return;
            }

            var pos = _owner.HitTestPoint(p);

            if (e.ClickCount >= 3)
            {
                _owner._selectionAnchor = new CodeTextPosition(pos.Line, 1);
                _owner._caret = new CodeTextPosition(pos.Line, _owner._buffer.GetLineLength(pos.Line) + 1);
            }
            else if (e.ClickCount == 2)
            {
                var (wStart, wEnd) = _owner._buffer.GetWordRangeAt(pos.Line, pos.Column);
                _owner._selectionAnchor = new CodeTextPosition(pos.Line, wStart);
                _owner._caret = new CodeTextPosition(pos.Line, wEnd);
            }
            else if ((Keyboard.Modifiers & ModifierKeys.Shift) != 0)
            {
                _owner._selectionAnchor ??= _owner._caret;
                _owner._caret = pos;
            }
            else
            {
                _owner._selectionAnchor = pos;
                _owner._caret = pos;
                _owner._isDraggingSelection = true;
                _owner._isLineSelectionDrag = false;
                _owner._lastDragPoint = p;
                CaptureMouse();
                _owner._autoScrollTimer.Start();
            }

            InvalidateVisual();
            if (prevCaret != _owner._caret) _owner.CaretPositionChanged?.Invoke(_owner, EventArgs.Empty);
            if (prevAnchor != _owner._selectionAnchor || prevCaret != _owner._caret) _owner.SelectionChanged?.Invoke(_owner, EventArgs.Empty);
            e.Handled = true;
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            var p = e.GetPosition(this);
            var customW = _owner._customGutterWidth;
            var blameW = _owner._blameWidth;
            var lineNumW = _owner.ComputeLineNumberGutterWidth();
            var foldW = _owner.ComputeFoldGutterWidth();
            var foldLeft = customW + blameW + lineNumW;

            var inFold = foldW > 0 && p.X >= foldLeft && p.X < foldLeft + foldW;
            if (_owner._foldGutterRevealing != inFold)
            {
                _owner._foldGutterRevealing = inFold;
                Cursor = inFold ? Cursors.Hand : Cursors.IBeam;
                InvalidateVisual();
            }

            if (_owner._isDraggingSelection)
            {
                _owner._lastDragPoint = p;
                if (_owner._isLineSelectionDrag)
                {
                    var line = _owner.GetLineAtViewportY(Math.Clamp(p.Y, 0, ActualHeight));
                    if (line >= 1 && _owner._selectionAnchor is { } anchor)
                    {
                        _owner.SelectLineRange(anchor.Line, line);
                        InvalidateVisual();
                        _owner.CaretPositionChanged?.Invoke(_owner, EventArgs.Empty);
                        _owner.SelectionChanged?.Invoke(_owner, EventArgs.Empty);
                    }

                    return;
                }

                var next = _owner.HitTestPoint(p);
                if (next != _owner._caret)
                {
                    _owner._caret = next;
                    InvalidateVisual();
                    _owner.CaretPositionChanged?.Invoke(_owner, EventArgs.Empty);
                    _owner.SelectionChanged?.Invoke(_owner, EventArgs.Empty);
                }
            }
        }

        protected override void OnMouseLeftButtonUp(MouseButtonEventArgs e)
        {
            if (_owner._isDraggingSelection)
            {
                _owner._isDraggingSelection = false;
                _owner._isLineSelectionDrag = false;
                _owner._autoScrollTimer.Stop();
                ReleaseMouseCapture();
                if (_owner._selectionAnchor == _owner._caret)
                {
                    _owner._selectionAnchor = null;
                    _owner.SelectionChanged?.Invoke(_owner, EventArgs.Empty);
                }
            }
        }

        protected override void OnMouseLeave(MouseEventArgs e)
        {
            if (_owner._foldGutterRevealing)
            {
                _owner._foldGutterRevealing = false;
                Cursor = Cursors.IBeam;
                InvalidateVisual();
            }
        }
    }

    private readonly record struct WrappedSubLine(TextLine Line, int StartCharIndex, int CharLength);

    private sealed class CachedLineLayout(int docLine, int formattedCharLength, List<WrappedSubLine> subLines) : IDisposable
    {
        public int DocLine { get; } = docLine;
        public int FormattedCharLength { get; } = formattedCharLength;
        public List<WrappedSubLine> SubLines { get; } = subLines;

        public void Dispose()
        {
            foreach (var s in SubLines)
            {
                s.Line.Dispose();
            }
        }
    }

    private sealed class LineTextSource(
        string lineText,
        IReadOnlyList<ViewportTokenSpan> tokens,
        ReadOnlyCodeViewport owner,
        Brush? foregroundOverride = null) : TextSource
    {
        private readonly CodeTextRunProperties _defaultProps = new(
            owner.GetTypeface(false, false),
            owner._fontSize,
            foregroundOverride ?? owner._foregroundBrush,
            underline: false);

        public override TextRun GetTextRun(int textSourceCharacterIndex)
        {
            if (textSourceCharacterIndex >= lineText.Length)
            {
                return new TextEndOfParagraph(1);
            }

            // Find token covering or starting after textSourceCharacterIndex
            for (var i = 0; i < tokens.Count; i++)
            {
                var tok = tokens[i];
                if (tok.Start + tok.Length <= textSourceCharacterIndex)
                {
                    continue;
                }

                if (tok.Start > textSourceCharacterIndex)
                {
                    var gapLen = Math.Min(tok.Start - textSourceCharacterIndex, lineText.Length - textSourceCharacterIndex);
                    return new TextCharacters(lineText, textSourceCharacterIndex, gapLen, _defaultProps);
                }

                var runLen = Math.Min(tok.Start + tok.Length - textSourceCharacterIndex, lineText.Length - textSourceCharacterIndex);
                var brush = owner.ResolveTokenBrush(tok.Style.BrushResourceKey);
                var tf = owner.GetTypeface(tok.Style.Bold, tok.Style.Italic);
                var props = new CodeTextRunProperties(tf, owner._fontSize, brush, tok.Style.Underline);
                return new TextCharacters(lineText, textSourceCharacterIndex, runLen, props);
            }

            return new TextCharacters(lineText, textSourceCharacterIndex, lineText.Length - textSourceCharacterIndex, _defaultProps);
        }

        public override TextSpan<CultureSpecificCharacterBufferRange> GetPrecedingText(int textSourceCharacterIndexLimit) =>
            new(0, new CultureSpecificCharacterBufferRange(TextCulture, new CharacterBufferRange(string.Empty, 0, 0)));

        public override int GetTextEffectCharacterIndexFromTextSourceCharacterIndex(int textSourceCharacterIndex) =>
            textSourceCharacterIndex;
    }

    private sealed class CodeTextRunProperties(Typeface typeface, double fontSize, Brush foregroundBrush, bool underline) : TextRunProperties
    {
        public override Typeface Typeface => typeface;
        public override double FontRenderingEmSize => fontSize;
        public override double FontHintingEmSize => fontSize;
        public override TextDecorationCollection? TextDecorations => underline ? System.Windows.TextDecorations.Underline : null;
        public override Brush ForegroundBrush => foregroundBrush;
        public override Brush? BackgroundBrush => null;
        public override CultureInfo CultureInfo => TextCulture;
        public override TextEffectCollection? TextEffects => null;
    }

    private sealed class CodeParagraphProperties(
        Typeface typeface,
        double fontSize,
        Brush foregroundBrush,
        double defaultTab,
        bool wordWrap) : TextParagraphProperties
    {
        private readonly CodeTextRunProperties _defaultProps = new(typeface, fontSize, foregroundBrush, false);

        public override FlowDirection FlowDirection => FlowDirection.LeftToRight;
        public override TextAlignment TextAlignment => TextAlignment.Left;
        public override double LineHeight => 0;
        public override bool FirstLineInParagraph => false;
        public override TextRunProperties DefaultTextRunProperties => _defaultProps;
        public override TextWrapping TextWrapping => wordWrap ? TextWrapping.Wrap : TextWrapping.NoWrap;
        public override TextMarkerProperties? TextMarkerProperties => null;
        public override double Indent => 0;
        public override double DefaultIncrementalTab => defaultTab;
    }
}
