using Nornia.Core.Models;
using Nornia.Desktop.Code;
using Nornia.Desktop.Services;
using Nornia.Desktop.ViewModels;
using Nornia.Desktop.Views.Controls;
using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;

namespace Nornia.Desktop.Views;

/// <summary>
/// Read-only diff renderer built on <see cref="ReadOnlyCodeViewport"/>: renders inline or
/// synchronized side-by-side diffs with custom diff gutters, line/intraline highlights,
/// semantic syntax tokens, overview rulers, hunk hover actions and sticky hunk headers.
/// </summary>
public partial class DiffDocumentView : UserControl
{
    private const double HunkActionGutterWidth = 22;
    private const double NarrowInlineWidth = 700;

    private DiffTab? _tab;
    private IReadOnlyList<DiffRenderLine> _inlineLines = [];
    private IReadOnlyList<DiffRenderLine> _oldLines = [];
    private IReadOnlyList<DiffRenderLine> _newLines = [];
    private IReadOnlyList<DiffRenderLine> _sideChangeMask = [];
    private DiffHighlightProjection.DiffHighlightSource? _highlightSource;
    private CancellationTokenSource? _presentationCts;
    private int _presentationVersion;

    private ReadOnlyCodeViewport _positionedEditor;
    private DiffHunkBlock? _hoverBlock;
    private ReadOnlyCodeViewport? _hoverViewport;
    private bool _syncingScroll;
    private bool _hasExpectedSideOffsets;
    private double _expectedOldVertical;
    private double _expectedOldHorizontal;
    private double _expectedNewVertical;
    private double _expectedNewHorizontal;
    private bool _initialSideSyncScheduled;
    private bool _rebuildScheduled;
    private bool _positionedFirstChange;
    private bool? _lastLayoutInline;
    private DiffDisplayMap? _inlineMap;
    private DiffDisplayMap? _sideMap;
    private DiffScrollState? _pendingScrollRestore;
    private double? _pendingScrollRatio;

    // Sticky hunk header state. Header indexes are cached per rebuild so scrolling never scans
    // the whole line model backwards, and the raw header texts survive the collapsed-context
    // projection (which empties the metadata row's text).
    private List<int> _hunkHeaderIndexes = [];
    private string[] _rawHunkHeaderTexts = [];
    private int _lastStickyHeaderIndex = -1;
    private bool _stickyDirty = true;

    private DispatcherTimer? _diffFindDebounceTimer;
    private IReadOnlyList<DiffSearchMatch> _diffFindMatches = [];
    private List<TextSearchMatch> _inlineFindMatches = [];
    private List<TextSearchMatch> _oldFindMatches = [];
    private List<TextSearchMatch> _newFindMatches = [];
    private int _inlineFindActive = -1;
    private int _oldFindActive = -1;
    private int _newFindActive = -1;

    private Brush _addedBgBrush = Brushes.Transparent;
    private Brush _removedBgBrush = Brushes.Transparent;
    private Brush _headerBgBrush = Brushes.Transparent;
    private Brush _modifiedBgBrush = Brushes.Transparent;
    private Brush _placeholderBgBrush = Brushes.Transparent;
    private Brush _placeholderShadowBrush = Brushes.Transparent;
    private Brush _addedIntralineBrush = Brushes.Transparent;
    private Brush _removedIntralineBrush = Brushes.Transparent;
    private Brush _numberBrush = Brushes.Gray;
    private Brush _activeNumberBrush = Brushes.White;
    private Brush _addedNumberBrush = Brushes.LightGreen;
    private Brush _removedNumberBrush = Brushes.IndianRed;
    private Brush _headerFgBrush = Brushes.Gray;
    private Brush _collapsedContextBrush = Brushes.Gray;
    private Brush _borderBrush = Brushes.Transparent;
    private readonly Dictionary<(string Text, Brush Brush, double Size, double Dip), FormattedText> _gutterTextCache = [];
    private Typeface? _gutterTypeface;
    private FontFamily? _gutterTypefaceFamily;

    internal Func<ReadOnlyCodeViewport, Point>? PointerPositionOverride;

    private readonly record struct DiffHunkBlock(
        int HunkIndex,
        int? AnchorOldLine,
        int? AnchorNewLine,
        int BlockStart,
        int BlockEnd);

    private sealed record DiffScrollState(double VerticalOffset, double HorizontalOffset, int ChangeIndex);

    private enum DiffNumberMode { Both, OldOnly, NewOnly }

    public DiffDocumentView()
    {
        InitializeComponent();
        _positionedEditor = InlineEditor;

        ConfigureEditor(InlineEditor, DiffNumberMode.Both, () => _inlineLines);
        ConfigureEditor(OldEditor, DiffNumberMode.OldOnly, () => _oldLines);
        ConfigureEditor(NewEditor, DiffNumberMode.NewOnly, () => _newLines);

        DataContextChanged += OnDataContextChanged;
        PreviewKeyDown += OnReadingPreviewKeyDown;
        // 查找浮层宽度跟随编辑区(左右各让出 12/28),窄分栏下输入框与按钮折行而不越界。
        SizeChanged += (_, _) => UpdateFindHostWidth();
        // 深路径顶栏超出可用宽度时滚到右端,文件名、来源与增删统计保持可见。
        DiffHeaderScroller.LayoutUpdated += (_, _) => UpdateDiffHeaderScroll();

        OverviewCanvas.SizeChanged += (_, _) => RedrawOverview();
        OverviewCanvas.MouseLeftButtonDown += OnOverviewMouseDown;
        OldOverviewCanvas.SizeChanged += (_, _) => RedrawSideOverviews();
        OldOverviewCanvas.MouseLeftButtonDown += OnSideOverviewMouseDown;
        NewOverviewCanvas.SizeChanged += (_, _) => RedrawSideOverviews();
        NewOverviewCanvas.MouseLeftButtonDown += OnSideOverviewMouseDown;

        InlinePane.PreviewMouseLeftButtonDown += OnDiffPanePreviewMouseDown;
        SideBySidePane.PreviewMouseLeftButtonDown += OnDiffPanePreviewMouseDown;
        InlinePane.PreviewMouseMove += OnDiffPaneMouseMove;
        SideBySidePane.PreviewMouseMove += OnDiffPaneMouseMove;
        InlinePane.MouseLeave += (_, _) => HideHunkActionBars();
        SideBySidePane.MouseLeave += (_, _) => HideHunkActionBars();

        // The overview ruler is a document-level map (it has no viewport indicator), so it does
        // not change while scrolling. Rebuilding thousands of rectangles per wheel tick was the
        // main source of scroll jank in large diffs.
        InlineEditor.ScrollChanged += (_, _) => UpdateDiffSticky();
        OldEditor.ScrollChanged += (_, _) => OnSideEditorScrollChanged(OldEditor);
        NewEditor.ScrollChanged += (_, _) => OnSideEditorScrollChanged(NewEditor);

        ApplyEditorTheme();

        Loaded += (_, _) =>
        {
            ThemeEvents.ThemeChanged += OnThemeChanged;
            UpdateLayoutMode();
            UpdateFindHostWidth();
            UpdateDiffHeaderScroll();
            ScheduleInitialSideScrollSync();
            if (_tab is not null && !TryApplyCachedPresentation())
            {
                _ = ApplyPresentationAsync();
            }
        };
        Unloaded += (_, _) => ThemeEvents.ThemeChanged -= OnThemeChanged;
        Unloaded += (_, _) => CancelPresentation();
        Unloaded += (_, _) => StopDiffFindDebounce();
        SizeChanged += (_, _) =>
        {
            UpdateLayoutMode();
            ScheduleInitialSideScrollSync();
        };
    }

    private void ConfigureEditor(ReadOnlyCodeViewport editor, DiffNumberMode mode, Func<IReadOnlyList<DiffRenderLine>> linesProvider)
    {
        editor.LineBackgroundProvider = docLine => GetLineBackground(linesProvider(), docLine);
        editor.LineForegroundOverrideProvider = docLine => GetLineForegroundOverride(linesProvider(), docLine);
        editor.CustomGutterRenderer = (dc, docLine, y, lineHeight, gutterWidth) =>
            DrawDiffGutter(dc, editor, linesProvider(), mode, docLine, y, lineHeight, gutterWidth);
        editor.CaretPositionChanged += (_, _) =>
        {
            editor.InvalidateViewport();
            UpdateDiffPosition(editor);
        };
        editor.PreviewGotKeyboardFocus += (_, _) => _positionedEditor = editor;
        editor.ZoomRequested += (_, delta) =>
        {
            if (_tab is not null)
            {
                _tab.EditorFontSize = Math.Clamp(_tab.EditorFontSize + delta, 8, 28);
            }
        };
        editor.ContextMenu = BuildDiffContextMenu(editor);
    }

    private ContextMenu BuildDiffContextMenu(ReadOnlyCodeViewport editor)
    {
        var menu = new ContextMenu();
        var copy = new MenuItem { Header = "复制", InputGestureText = "Ctrl+C" };
        copy.Click += (_, _) => editor.CopySelection();
        var selectAll = new MenuItem { Header = "全选", InputGestureText = "Ctrl+A" };
        selectAll.Click += (_, _) => editor.SelectAll();
        var sep = new Separator();
        var copyAll = new MenuItem { Header = "复制全部（统一 Diff）" };
        copyAll.Click += (_, _) => _tab?.CopyAllDiffLinesCommand.Execute(null);
        var openInCode = new MenuItem { Header = "在代码标签页打开文件" };
        openInCode.Click += (_, _) => _tab?.OpenInCodeCommand.Execute(null);

        menu.Items.Add(copy);
        menu.Items.Add(selectAll);
        menu.Items.Add(sep);
        menu.Items.Add(copyAll);
        menu.Items.Add(openInCode);
        menu.Opened += (_, _) =>
        {
            copy.IsEnabled = editor.HasSelection || editor.LineCount > 0;
            OnDiffContextMenuOpening(editor, menu);
        };
        return menu;
    }

    private bool EffectiveInline()
    {
        if (_tab is null) return true;
        return _tab.IsInlineDiff
            || (!_tab.IsLayoutManuallySelected && _tab.ShouldAutoUseInlineForWidth(ActualWidth));
    }

    private void UpdateLayoutMode()
    {
        var inline = EffectiveInline();
        var layoutChanged = _lastLayoutInline != inline;
        _lastLayoutInline = inline;
        if (InlinePane is not null) InlinePane.Visibility = inline ? Visibility.Visible : Visibility.Collapsed;
        if (SideBySidePane is not null) SideBySidePane.Visibility = inline ? Visibility.Collapsed : Visibility.Visible;
        UpdateDiffSticky();

        // Match coordinates belong to the visible layout; switching inline <-> side-by-side must
        // re-scan the newly visible panes. Resizing alone keeps the same layout and must not
        // re-scan the whole diff on every size tick.
        if (layoutChanged)
        {
            if (_tab is { IsLoaded: true })
            {
                RebuildDocuments();
            }

            if (_tab is { IsFindBarOpen: true })
            {
                RefreshDiffFind();
            }
        }
    }

    /// <summary>查找浮层宽度:编辑区宽度减去左右外边距(12 + 28),上限 460。
    /// 窄分栏下浮层随宽度收缩,输入框与按钮在 WrapPanel 内折行。</summary>
    private void UpdateFindHostWidth()
    {
        var available = ActualWidth - 40;
        if (!double.IsFinite(available) || available <= 0)
        {
            return;
        }

        DiffFindHost.Width = Math.Clamp(available, 96, 460);
    }

    /// <summary>顶栏内容宽于可用区域时滚动到右端:裁掉左侧较早的路径段,
    /// 保留文件名、diff 来源与增删统计;能完整显示时回到左端。</summary>
    private void UpdateDiffHeaderScroll()
    {
        // 键盘在顶栏路径段间移动时由 BringIntoView 决定可见段,不再强制滚到右端。
        if (DiffHeaderScroller.IsKeyboardFocusWithin)
        {
            return;
        }

        var target = DiffHeaderScroller.ScrollableWidth > 0.5 ? DiffHeaderScroller.ScrollableWidth : 0;
        if (Math.Abs(DiffHeaderScroller.HorizontalOffset - target) > 0.5)
        {
            DiffHeaderScroller.ScrollToHorizontalOffset(target);
        }
    }

    private void UpdateDiffPosition(ReadOnlyCodeViewport editor)
    {
        if (_tab is null || editor.CaretLine <= 0) return;
        _tab.CaretPositionText = $"Ln {editor.CaretLine}, Col {editor.CaretColumn}";
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.OldValue is DiffTab oldTab)
        {
            oldTab.DiffLines.CollectionChanged -= OnDiffLinesChanged;
            oldTab.SideBySideRows.CollectionChanged -= OnSideBySideRowsChanged;
            oldTab.PropertyChanged -= OnTabPropertyChanged;
            oldTab.ChangeNavigationRequested -= OnChangeNavigationRequested;
            oldTab.FindStepRequested -= OnFindStepRequested;
            oldTab.FindSelectionSeeder = null;
        }

        _tab = e.NewValue as DiffTab;
        _inlineMap = null;
        _sideMap = null;
        _positionedFirstChange = false;
        _pendingScrollRestore = null;
        HideHunkActionBars();
        CancelPresentation();

        if (_tab is not null)
        {
            _tab.DiffLines.CollectionChanged += OnDiffLinesChanged;
            _tab.SideBySideRows.CollectionChanged += OnSideBySideRowsChanged;
            _tab.PropertyChanged += OnTabPropertyChanged;
            _tab.ChangeNavigationRequested += OnChangeNavigationRequested;
            _tab.FindStepRequested += OnFindStepRequested;
            // The command platform routes F3/Ctrl+F to the tab's commands; the view supplies the
            // selected text as the seed and owns the actual match/step behavior.
            _tab.FindSelectionSeeder = () => _positionedEditor.SelectedText is { Length: > 0 } text
                ? text
                : null;
            UpdateEditorFonts();
            _ = _tab.LoadAsync();
            RebuildDocuments();
            UpdateLayoutMode();
        }
    }

    private void UpdateEditorFonts()
    {
        var size = _tab?.EditorFontSize > 0 ? _tab.EditorFontSize : 14.0;
        InlineEditor.EditorFontSize = size;
        OldEditor.EditorFontSize = size;
        NewEditor.EditorFontSize = size;
        _gutterTextCache.Clear();
        UpdateGutterWidths();
        _stickyDirty = true;
        UpdateDiffSticky();
    }

    private void OnChangeNavigationRequested(object? sender, int blockIndex) => JumpToChange(blockIndex);

    private void OnDiffLinesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            _inlineMap = null;
            _sideMap = null;
        }

        ScheduleRebuild();
    }

    private void OnSideBySideRowsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            _inlineMap = null;
            _sideMap = null;
        }

        ScheduleRebuild();
    }

    private void OnTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_tab is null) return;

        switch (e.PropertyName)
        {
            case nameof(DiffTab.IsContextCollapsed):
                // Folding context changes the line count, so a raw pixel offset would land
                // somewhere unrelated. Preserve the relative reading position instead.
                CaptureScrollRatio();
                RebuildDocuments();
                UpdateLayoutMode();
                break;
            case nameof(DiffTab.IsLoaded) or nameof(DiffTab.DiffMode):
                if (e.PropertyName == nameof(DiffTab.IsLoaded))
                {
                    if (!_tab.IsLoaded && _tab.HasDiff)
                    {
                        _pendingScrollRestore = CaptureDiffScrollState(-1);
                    }
                    else if (_tab.IsLoaded && _pendingScrollRestore is not null)
                    {
                        _ = Dispatcher.InvokeAsync(RestorePendingScrollState, DispatcherPriority.ApplicationIdle);
                    }
                }

                if (e.PropertyName == nameof(DiffTab.DiffMode))
                {
                    CaptureScrollRatio();
                }

                ScheduleRebuild();
                UpdateLayoutMode();
                break;
            case nameof(DiffTab.EditorFontSize):
                UpdateEditorFonts();
                break;
            case nameof(DiffTab.ShowIntralineChanges):
                ApplyIntralineHighlights();
                break;
            case nameof(DiffTab.IsFindBarOpen):
                if (_tab.IsFindBarOpen)
                {
                    RefreshDiffFind();
                    FocusDiffFindBox();
                }
                else
                {
                    ClearDiffFind();
                }
                break;
            case nameof(DiffTab.FindFocusRequest):
                FocusDiffFindBox();
                break;
            case nameof(DiffTab.FindText):
            case nameof(DiffTab.FindCaseSensitive):
            case nameof(DiffTab.FindWholeWord):
            case nameof(DiffTab.FindUseRegex):
                ScheduleDiffFind();
                break;
            case nameof(DiffTab.ShowOverviewRuler):
                RedrawOverview();
                RedrawSideOverviews();
                break;
        }
    }

    private void ScheduleRebuild()
    {
        if (_rebuildScheduled) return;
        _rebuildScheduled = true;
        Dispatcher.BeginInvoke(() =>
        {
            _rebuildScheduled = false;
            RebuildDocuments();
        }, DispatcherPriority.Background);
    }

    private void RebuildDocuments()
    {
        if (_tab is null) return;

        var rawInline = DiffDocumentBuilders.BuildInline(_tab.DiffLines);
        _highlightSource = DiffHighlightProjection.BuildSource(rawInline);
        _rawHunkHeaderTexts = rawInline
            .Where(line => line.Kind == GitDiffLineKind.HunkHeader)
            .Select(line => line.Text)
            .ToArray();

        (IReadOnlyList<DiffRenderLine> Old, IReadOnlyList<DiffRenderLine> New) sideBySide = _tab.IsSideBySideDiff
            ? DiffDocumentBuilders.BuildSideBySide(_tab.SideBySideRows)
            : ([], []);
        var sideCollapseSource = _tab.IsSideBySideDiff
            ? DiffDocumentBuilders.BuildSideBySideCollapseSource(sideBySide.Old, sideBySide.New)
            : [];

        if (_tab.IsLoaded)
        {
            _inlineMap ??= new DiffDisplayMap(rawInline, collapseContext: _tab.IsContextCollapsed);
            _inlineMap.SetCollapseContext(_tab.IsContextCollapsed);
            if (_tab.IsSideBySideDiff)
            {
                _sideMap ??= new DiffDisplayMap(sideCollapseSource, collapseContext: _tab.IsContextCollapsed, includeHunkHeaders: false);
                _sideMap.SetCollapseContext(_tab.IsContextCollapsed);
            }
            else
            {
                _sideMap = null;
            }
        }

        var inlineMap = _inlineMap ?? new DiffDisplayMap(rawInline, collapseContext: _tab.IsContextCollapsed);
        var sideMap = _tab.IsSideBySideDiff
            ? _sideMap ?? new DiffDisplayMap(sideCollapseSource, collapseContext: _tab.IsContextCollapsed, includeHunkHeaders: false)
            : new DiffDisplayMap([], collapseContext: _tab.IsContextCollapsed, includeHunkHeaders: false);

        if (_tab.IsContextCollapsed)
        {
            _inlineLines = inlineMap.Lines.Select(line => line.ToRenderLine(hideHunkHeader: true)).ToArray();
            _oldLines = sideMap.Lines.Select(line => line.ToRenderLine(sideBySide.Old)).ToArray();
            _newLines = sideMap.Lines.Select(line => line.ToRenderLine(sideBySide.New)).ToArray();
        }
        else
        {
            _inlineLines = rawInline;
            _oldLines = sideBySide.Old;
            _newLines = sideBySide.New;
        }

        _sideChangeMask = DiffDocumentBuilders.BuildSideBySideChangeMask(_oldLines, _newLines);
        _hunkHeaderIndexes = [];
        for (var i = 0; i < _inlineLines.Count; i++)
        {
            if (_inlineLines[i].Kind == GitDiffLineKind.HunkHeader)
            {
                _hunkHeaderIndexes.Add(i);
            }
        }

        _stickyDirty = true;
        _lastStickyHeaderIndex = -1;

        if (EffectiveInline())
        {
            SetEditorDocument(InlineEditor, _inlineLines);
            SetEditorDocument(OldEditor, []);
            SetEditorDocument(NewEditor, []);
        }
        else
        {
            SetEditorDocument(InlineEditor, []);
            SetEditorDocument(OldEditor, _oldLines);
            SetEditorDocument(NewEditor, _newLines);
        }

        UpdateGutterWidths();
        ApplyIntralineHighlights();
        if (!TryApplyCachedPresentation())
        {
            _ = ApplyPresentationAsync();
        }

        RedrawOverview();
        RedrawSideOverviews();
        UpdateDiffSticky();
        RefreshDiffFind();

        if (_tab.IsLoaded && _tab.ChangeCount > 0 && !_positionedFirstChange)
        {
            _positionedFirstChange = true;
            JumpToChange(0);
        }

        ApplyPendingScrollRatio();
        ScheduleInitialSideScrollSync();
    }

    private static void SetEditorDocument(ReadOnlyCodeViewport editor, IReadOnlyList<DiffRenderLine> lines)
    {
        var text = lines.Count == 0 ? string.Empty : string.Join("\n", lines.Select(line => line.Text));
        if (editor.Buffer.Text != text)
        {
            // Keep the viewport's built-in tokenizer in PlainText mode: diff panes contain
            // hunk headers (@@ ... @@), interleaved -/+ lines, and collapsed placeholders that
            // would corrupt TextMate state. Syntax tokens come exclusively from
            // ApplyPresentationAsync via DiffHighlightProjection + SetPresentationSnapshot.
            editor.SetDocument(text, CodeFileType.PlainText(), resetScroll: false);
        }
    }

    private void UpdateGutterWidths()
    {
        InlineEditor.CustomGutterWidth = ComputeGutterWidth(_inlineLines, DiffNumberMode.Both, InlineEditor.CharWidth);
        OldEditor.CustomGutterWidth = ComputeGutterWidth(_oldLines, DiffNumberMode.OldOnly, OldEditor.CharWidth);
        NewEditor.CustomGutterWidth = ComputeGutterWidth(_newLines, DiffNumberMode.NewOnly, NewEditor.CharWidth);
    }

    private static double ComputeGutterWidth(IReadOnlyList<DiffRenderLine> lines, DiffNumberMode mode, double charWidth)
    {
        var maxOld = 1;
        var maxNew = 1;
        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].OldLineNumber is { } o) maxOld = Math.Max(maxOld, o);
            if (lines[i].NewLineNumber is { } n) maxNew = Math.Max(maxNew, n);
        }

        var oldDigits = Math.Max(2, maxOld.ToString(CultureInfo.InvariantCulture).Length);
        var newDigits = Math.Max(2, maxNew.ToString(CultureInfo.InvariantCulture).Length);
        var signWidth = charWidth + 18;

        return mode == DiffNumberMode.Both
            ? HunkActionGutterWidth + (oldDigits * charWidth) + (newDigits * charWidth) + signWidth + 16
            : HunkActionGutterWidth + ((mode == DiffNumberMode.OldOnly ? oldDigits : newDigits) * charWidth) + signWidth;
    }

    private void ApplyIntralineHighlights()
    {
        var show = _tab?.ShowIntralineChanges == true;
        InlineEditor.SetCustomHighlights(show ? BuildIntralineMap(_inlineLines) : null);
        OldEditor.SetCustomHighlights(show ? BuildIntralineMap(_oldLines) : null);
        NewEditor.SetCustomHighlights(show ? BuildIntralineMap(_newLines) : null);
    }

    private Dictionary<int, List<(int StartCol, int Length, Brush Brush)>> BuildIntralineMap(IReadOnlyList<DiffRenderLine> lines)
    {
        var map = new Dictionary<int, List<(int, int, Brush)>>();
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (line.Kind is not (GitDiffLineKind.Added or GitDiffLineKind.Removed)) continue;
            if (line.IntralineChanges is not { Count: > 0 } ranges) continue;

            var brush = line.Kind == GitDiffLineKind.Removed ? _removedIntralineBrush : _addedIntralineBrush;
            if (brush == Brushes.Transparent) continue;

            var list = new List<(int, int, Brush)>(ranges.Count);
            foreach (var r in ranges)
            {
                if (r.Length > 0)
                {
                    list.Add((r.Start + 1, r.Length, brush));
                }
            }

            if (list.Count > 0)
            {
                map[i + 1] = list;
            }
        }

        return map;
    }

    private Brush? GetLineBackground(IReadOnlyList<DiffRenderLine> lines, int docLine)
    {
        var idx = docLine - 1;
        if (idx < 0 || idx >= lines.Count) return null;
        var line = lines[idx];

        if (line.Kind == GitDiffLineKind.Added)
        {
            return (line.IntralineChanges is null || line.IntralineChanges.Count == 0) && _tab?.ShowIntralineChanges == true && _addedIntralineBrush != Brushes.Transparent
                ? _addedIntralineBrush
                : _addedBgBrush;
        }

        if (line.Kind == GitDiffLineKind.Removed)
        {
            return (line.IntralineChanges is null || line.IntralineChanges.Count == 0) && _tab?.ShowIntralineChanges == true && _removedIntralineBrush != Brushes.Transparent
                ? _removedIntralineBrush
                : _removedBgBrush;
        }

        if (line.Kind == GitDiffLineKind.HunkHeader) return _headerBgBrush;
        if (line.IsModified) return _modifiedBgBrush;

        if (!line.IsCollapsedContext && DiffDocumentBuilders.IsPlaceholderLine(line))
        {
            return line.IsSideBySidePlaceholder ? _placeholderShadowBrush : _placeholderBgBrush;
        }

        return null;
    }

    private Brush? GetLineForegroundOverride(IReadOnlyList<DiffRenderLine> lines, int docLine)
    {
        var idx = docLine - 1;
        if (idx < 0 || idx >= lines.Count) return null;
        var line = lines[idx];
        if (line.Kind == GitDiffLineKind.HunkHeader) return _headerFgBrush;
        if (line.IsCollapsedContext) return _collapsedContextBrush;
        return null;
    }

    private void DrawDiffGutter(
        DrawingContext dc,
        ReadOnlyCodeViewport editor,
        IReadOnlyList<DiffRenderLine> lines,
        DiffNumberMode mode,
        int docLine,
        double y,
        double lineHeight,
        double gutterWidth)
    {
        var idx = docLine - 1;
        if (idx < 0 || idx >= lines.Count) return;

        var line = lines[idx];
        var dip = VisualTreeHelper.GetDpi(this).PixelsPerDip;
        var fontSize = editor.EditorFontSize;
        var typeface = GetGutterTypeface(editor.EditorFontFamily);

        var brush = docLine == editor.CaretLine
            ? _activeNumberBrush
            : line.Kind switch
            {
                GitDiffLineKind.HunkHeader => _headerFgBrush,
                GitDiffLineKind.Added => _addedNumberBrush,
                GitDiffLineKind.Removed => _removedNumberBrush,
                _ => _numberBrush,
            };

        if (line.IsCollapsedContext)
        {
            var dots = GetGutterText("…", _collapsedContextBrush, fontSize, typeface, dip);
            dc.DrawText(dots, new Point(Math.Max(HunkActionGutterWidth, gutterWidth - dots.Width - 16), y + Math.Max(0, (lineHeight - dots.Height) / 2.0)));
            return;
        }

        var oldText = line.OldLineNumber?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        var newText = line.NewLineNumber?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;

        if (mode == DiffNumberMode.Both)
        {
            var numArea = gutterWidth - HunkActionGutterWidth - 20;
            var half = numArea / 2.0;
            if (!string.IsNullOrEmpty(oldText))
            {
                var ft = GetGutterText(oldText, brush, fontSize, typeface, dip);
                dc.DrawText(ft, new Point(HunkActionGutterWidth + half - ft.Width - 4, y + Math.Max(0, (lineHeight - ft.Height) / 2.0)));
            }

            if (!string.IsNullOrEmpty(newText))
            {
                var ft = GetGutterText(newText, brush, fontSize, typeface, dip);
                dc.DrawText(ft, new Point(HunkActionGutterWidth + numArea - ft.Width - 4, y + Math.Max(0, (lineHeight - ft.Height) / 2.0)));
            }
        }
        else
        {
            var numText = mode == DiffNumberMode.OldOnly ? oldText : newText;
            if (!string.IsNullOrEmpty(numText))
            {
                var ft = GetGutterText(numText, brush, fontSize, typeface, dip);
                dc.DrawText(ft, new Point(Math.Max(HunkActionGutterWidth, gutterWidth - ft.Width - 18), y + Math.Max(0, (lineHeight - ft.Height) / 2.0)));
            }
        }

        var marker = line.Kind switch
        {
            GitDiffLineKind.Added => "+",
            GitDiffLineKind.Removed => "-",
            _ => string.Empty,
        };
        if (!string.IsNullOrEmpty(marker))
        {
            var mft = GetGutterText(marker, brush, fontSize, typeface, dip);
            dc.DrawText(mft, new Point(gutterWidth - 14, y + Math.Max(0, (lineHeight - mft.Height) / 2.0)));
        }
    }

    private Typeface GetGutterTypeface(FontFamily family)
    {
        if (_gutterTypeface is null || !Equals(_gutterTypefaceFamily, family))
        {
            _gutterTypeface = new Typeface(family, FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
            _gutterTypefaceFamily = family;
            _gutterTextCache.Clear();
        }

        return _gutterTypeface;
    }

    private FormattedText GetGutterText(string text, Brush brush, double fontSize, Typeface typeface, double dip)
    {
        var key = (text, brush, fontSize, dip);
        if (!_gutterTextCache.TryGetValue(key, out var formatted))
        {
            if (_gutterTextCache.Count > 512)
            {
                _gutterTextCache.Clear();
            }

            formatted = new FormattedText(text, CultureInfo.InvariantCulture, FlowDirection.LeftToRight,
                typeface, fontSize, brush, dip);
            _gutterTextCache[key] = formatted;
        }

        return formatted;
    }

    // ===== Presentation (TextMate tokens) =====

    private void CancelPresentation()
    {
        _presentationCts?.Cancel();
        _presentationCts?.Dispose();
        _presentationCts = null;
    }

    private bool TryApplyCachedPresentation()
    {
        if (_tab?.HighlightCache is not { } cached || _highlightSource is null)
        {
            return false;
        }

        CancelPresentation();
        var version = ++_presentationVersion;
        var effectiveSource = DiffHighlightProjection.WithFullTexts(_highlightSource, cached.FullNewText, cached.FullOldText);
        PublishPaneTokens(version, cached.NewTokensByLine, cached.OldTokensByLine, effectiveSource);
        return true;
    }

    private void PublishPaneTokens(
        int version,
        IReadOnlyDictionary<int, IReadOnlyList<CodeTokenSpan>> newByLine,
        IReadOnlyDictionary<int, IReadOnlyList<CodeTokenSpan>> oldByLine,
        DiffHighlightProjection.DiffHighlightSource effectiveSource)
    {
        if (_tab is null) return;
        if (EffectiveInline())
        {
            var byLine = DiffHighlightProjection.BuildPaneTokens(_inlineLines, newByLine, oldByLine, effectiveSource);
            InlineEditor.SetPresentationSnapshot(new CodePresentationSnapshot(version, [], [], [], [], byLine, null));
        }
        else
        {
            var oldMap = DiffHighlightProjection.BuildPaneTokens(_oldLines, newByLine, oldByLine, effectiveSource);
            var newMap = DiffHighlightProjection.BuildPaneTokens(_newLines, newByLine, oldByLine, effectiveSource);
            OldEditor.SetPresentationSnapshot(new CodePresentationSnapshot(version, [], [], [], [], oldMap, null));
            NewEditor.SetPresentationSnapshot(new CodePresentationSnapshot(version, [], [], [], [], newMap, null));
        }
    }

    private async Task ApplyPresentationAsync()
    {
        if (_tab is null || _highlightSource is null) return;
        if (_inlineLines.Count == 0 && _oldLines.Count == 0 && _newLines.Count == 0) return;
        CancelPresentation();
        var cts = _presentationCts = new CancellationTokenSource();
        var version = ++_presentationVersion;
        var hunkSource = _highlightSource;

        try
        {
            var (fullOldText, fullNewText) = await _tab.TryLoadFullHighlightTextsAsync(cancellationToken: cts.Token);
            if (cts.IsCancellationRequested || version != _presentationVersion || _tab is null) return;

            var effectiveSource = DiffHighlightProjection.WithFullTexts(hunkSource, fullNewText, fullOldText);
            var fileType = CodeFileTypeRegistry.Instance.FromPath(_tab.Path);
            var newTask = string.IsNullOrEmpty(effectiveSource.NewText)
                ? Task.FromResult(CodePresentationSnapshot.Empty(version))
                : CodePresentationService.Instance.AnalyzeTokensAsync(effectiveSource.NewText, fileType, version, cancellationToken: cts.Token);
            var oldTask = string.IsNullOrEmpty(effectiveSource.OldText)
                ? Task.FromResult(CodePresentationSnapshot.Empty(version))
                : CodePresentationService.Instance.AnalyzeTokensAsync(effectiveSource.OldText, fileType, version, cancellationToken: cts.Token);

            await Task.WhenAll(newTask, oldTask);
            if (cts.IsCancellationRequested || version != _presentationVersion || _tab is null) return;

            var newByLine = newTask.Result.TokensByLine ?? new Dictionary<int, IReadOnlyList<CodeTokenSpan>>();
            var oldByLine = oldTask.Result.TokensByLine ?? new Dictionary<int, IReadOnlyList<CodeTokenSpan>>();
            PublishPaneTokens(version, newByLine, oldByLine, effectiveSource);
        }
        catch (OperationCanceledException)
        {
        }
    }

    // ===== Scroll Sync & Navigation =====

    private void OnSideEditorScrollChanged(ReadOnlyCodeViewport source)
    {
        if (IsExpectedSideOffset(source) || _syncingScroll || _tab is null || _tab.IsInlineDiff || !_tab.SynchronizeScrolling)
        {
            return;
        }

        SynchronizeSideEditors(source);
    }

    private void ScheduleInitialSideScrollSync()
    {
        if (_initialSideSyncScheduled || !IsLoaded || _tab is null || !_tab.IsSideBySideDiff || EffectiveInline())
        {
            return;
        }

        _initialSideSyncScheduled = true;
        Dispatcher.BeginInvoke(() =>
        {
            _initialSideSyncScheduled = false;
            if (_tab is null || !_tab.IsSideBySideDiff || EffectiveInline()) return;
            SynchronizeSideEditors(OldEditor);
        }, DispatcherPriority.Render);
    }

    private void SynchronizeSideEditors(ReadOnlyCodeViewport source)
    {
        if (_syncingScroll) return;
        var target = ReferenceEquals(source, OldEditor) ? NewEditor : OldEditor;

        _syncingScroll = true;
        try
        {
            var vp = ScrollProgress(source.VerticalOffset, source.ExtentHeight - source.ViewportHeight);
            var hp = ScrollProgress(source.HorizontalOffset, source.ExtentWidth - source.ViewportWidth);

            target.ScrollToHorizontalOffset(hp * MaxScroll(target.ExtentWidth, target.ViewportWidth));
            target.ScrollToVerticalOffset(vp * MaxScroll(target.ExtentHeight, target.ViewportHeight));
        }
        finally
        {
            _syncingScroll = false;
            _expectedOldHorizontal = OldEditor.HorizontalOffset;
            _expectedOldVertical = OldEditor.VerticalOffset;
            _expectedNewHorizontal = NewEditor.HorizontalOffset;
            _expectedNewVertical = NewEditor.VerticalOffset;
            _hasExpectedSideOffsets = true;
        }
    }

    private bool IsExpectedSideOffset(ReadOnlyCodeViewport source)
    {
        if (!_hasExpectedSideOffsets) return false;
        var expH = ReferenceEquals(source, OldEditor) ? _expectedOldHorizontal : _expectedNewHorizontal;
        var expV = ReferenceEquals(source, OldEditor) ? _expectedOldVertical : _expectedNewVertical;
        return Math.Abs(source.HorizontalOffset - expH) <= 0.01 && Math.Abs(source.VerticalOffset - expV) <= 0.01;
    }

    private static double MaxScroll(double extent, double viewport) =>
        double.IsFinite(extent) && double.IsFinite(viewport) ? Math.Max(0, extent - viewport) : 0;

    private static double ScrollProgress(double offset, double maximum) =>
        !double.IsFinite(offset) || !double.IsFinite(maximum) || maximum <= 0.01 ? 0 : Math.Clamp(offset / maximum, 0, 1);

    private void JumpToChange(int blockIndex)
    {
        if (!EffectiveInline())
        {
            var (sideStart, _) = DiffDocumentBuilders.BlockAtIndex(_sideChangeMask, blockIndex);
            if (sideStart < 0) return;
            var sideLine = sideStart + 1;
            OldEditor.JumpToPosition(sideLine, 1, centerVertically: true);
            NewEditor.JumpToPosition(sideLine, 1, centerVertically: true);
            return;
        }

        var (start, _) = DiffDocumentBuilders.BlockAtIndex(_inlineLines, blockIndex);
        if (start < 0) return;
        InlineEditor.JumpToPosition(start + 1, 1, centerVertically: true);
    }

    /// <summary>Records the current scroll progress (0..1) of the visible editor so a rebuild that
    /// changes the line count (context collapse, layout switch) can restore an equivalent spot.</summary>
    private void CaptureScrollRatio()
    {
        var editor = _lastLayoutInline == false ? OldEditor : InlineEditor;
        var maximum = MaxScroll(editor.ExtentHeight, editor.ViewportHeight);
        _pendingScrollRatio = maximum > 0.5 ? Math.Clamp(editor.VerticalOffset / maximum, 0, 1) : null;
    }

    private void ApplyPendingScrollRatio()
    {
        if (_pendingScrollRatio is not { } ratio)
        {
            return;
        }

        _pendingScrollRatio = null;
        var editor = EffectiveInline() ? InlineEditor : OldEditor;
        var maximum = MaxScroll(editor.ExtentHeight, editor.ViewportHeight);
        editor.ScrollToVerticalOffset(ratio * maximum);
        if (!EffectiveInline())
        {
            NewEditor.ScrollToVerticalOffset(ratio * MaxScroll(NewEditor.ExtentHeight, NewEditor.ViewportHeight));
        }
    }

    private DiffScrollState CaptureDiffScrollState(int changeIndex)
    {
        var editor = EffectiveInline() ? InlineEditor : OldEditor;
        return new DiffScrollState(editor.VerticalOffset, editor.HorizontalOffset, changeIndex);
    }

    private void RestorePendingScrollState()
    {
        if (_pendingScrollRestore is not { } state) return;
        _pendingScrollRestore = null;
        if (EffectiveInline())
        {
            InlineEditor.ScrollToVerticalOffset(state.VerticalOffset);
            InlineEditor.ScrollToHorizontalOffset(state.HorizontalOffset);
        }
        else
        {
            OldEditor.ScrollToVerticalOffset(state.VerticalOffset);
            OldEditor.ScrollToHorizontalOffset(state.HorizontalOffset);
            NewEditor.ScrollToVerticalOffset(state.VerticalOffset);
            NewEditor.ScrollToHorizontalOffset(state.HorizontalOffset);
        }
    }

    // ===== Context Expand & Hunk Actions =====

    private void OnDiffPanePreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.Handled) return;

        ReadOnlyCodeViewport? editor;
        if (ReferenceEquals(sender, InlinePane))
        {
            if (InlineHunkActionBar.IsMouseOver || OverviewCanvas.IsMouseOver) return;
            editor = InlineEditor;
        }
        else if (ReferenceEquals(sender, SideBySidePane))
        {
            if (SideHunkActionBar.IsMouseOver || OldOverviewCanvas.IsMouseOver || NewOverviewCanvas.IsMouseOver) return;
            var ptr = e.GetPosition(SideBySidePane);
            var oldOrigin = OldEditor.TransformToAncestor(SideBySidePane).Transform(new Point(0, 0));
            var newOrigin = NewEditor.TransformToAncestor(SideBySidePane).Transform(new Point(0, 0));
            var oldBounds = new Rect(oldOrigin, new Size(OldEditor.ActualWidth, OldEditor.ActualHeight));
            var newBounds = new Rect(newOrigin, new Size(NewEditor.ActualWidth, NewEditor.ActualHeight));
            editor = oldBounds.Contains(ptr) ? OldEditor : newBounds.Contains(ptr) ? NewEditor : null;
        }
        else
        {
            return;
        }

        if (editor is null) return;
        var docLine = editor.GetLineAtViewportY(e.GetPosition(editor).Y);
        if (docLine < 1) return;

        var displayIndex = docLine - 1;
        var lines = ReferenceEquals(editor, InlineEditor) ? _inlineLines : ReferenceEquals(editor, OldEditor) ? _oldLines : _newLines;
        if (displayIndex < 0 || displayIndex >= lines.Count || !lines[displayIndex].IsCollapsedContext) return;

        var map = ReferenceEquals(editor, InlineEditor) ? _inlineMap : _sideMap;
        if (map is not null && map.ExpandAtDisplayIndex(displayIndex))
        {
            RebuildDocuments();
            e.Handled = true;
        }
    }

    private void OnDiffPaneMouseMove(object sender, MouseEventArgs e)
    {
        if (_tab is null)
        {
            HideHunkActionBars();
            return;
        }

        if (ReferenceEquals(sender, InlinePane))
        {
            if (InlineHunkActionBar.IsMouseOver) return;
            UpdateHunkHover(InlineEditor, InlineHunkActionBar, InlineHunkActionCanvas,
                InlineRestoreHunkButton, InlineStageHunkButton, InlineUnstageHunkButton);
            return;
        }

        if (ReferenceEquals(sender, SideBySidePane))
        {
            if (SideHunkActionBar.IsMouseOver) return;
            var pointer = PointerPositionOverride is not null
                ? PointerPositionOverride(NewEditor) + (Vector)NewEditor.TransformToVisual(SideBySidePane).Transform(new Point(0, 0))
                : e.GetPosition(SideBySidePane);
            var oldOrigin = OldEditor.TransformToAncestor(SideBySidePane).Transform(new Point(0, 0));
            var newOrigin = NewEditor.TransformToAncestor(SideBySidePane).Transform(new Point(0, 0));
            var oldBounds = new Rect(oldOrigin, new Size(OldEditor.ActualWidth, OldEditor.ActualHeight));
            var newBounds = new Rect(newOrigin, new Size(NewEditor.ActualWidth, NewEditor.ActualHeight));

            var target = oldBounds.Contains(pointer) ? OldEditor : newBounds.Contains(pointer) ? NewEditor : null;
            if (target is null)
            {
                HideHunkActionBars();
                return;
            }

            UpdateHunkHover(target, SideHunkActionBar, SideHunkActionCanvas,
                SideRestoreHunkButton, SideStageHunkButton, SideUnstageHunkButton);
        }
    }

    private void UpdateHunkHover(
        ReadOnlyCodeViewport editor,
        FrameworkElement bar,
        Canvas hostCanvas,
        Button restoreButton,
        Button stageButton,
        Button unstageButton)
    {
        if (!TryResolveHoveredHunk(editor, out var block, out var bounds))
        {
            bar.Visibility = Visibility.Collapsed;
            _hoverBlock = null;
            _hoverViewport = null;
            return;
        }

        _hoverBlock = block;
        _hoverViewport = editor;

        restoreButton.Visibility = _tab?.CanApplyHunk(block.HunkIndex, GitHunkOperation.Restore) == true ? Visibility.Visible : Visibility.Collapsed;
        stageButton.Visibility = _tab?.CanApplyHunk(block.HunkIndex, GitHunkOperation.Stage) == true ? Visibility.Visible : Visibility.Collapsed;
        unstageButton.Visibility = _tab?.CanApplyHunk(block.HunkIndex, GitHunkOperation.Unstage) == true ? Visibility.Visible : Visibility.Collapsed;

        var origin = editor.TransformToVisual(hostCanvas).Transform(new Point(0, 0));
        bar.Visibility = Visibility.Visible;
        if (bar.ActualHeight <= 0)
        {
            bar.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        }

        var barHeight = bar.ActualHeight > 0 ? bar.ActualHeight : bar.DesiredSize.Height;
        var centeredTop = Math.Max(2, ((bounds?.Top ?? 0) + (bounds?.Bottom ?? barHeight) - barHeight) / 2.0);
        Canvas.SetLeft(bar, origin.X + (ReferenceEquals(editor, InlineEditor) ? 2 : 2.5));
        Canvas.SetTop(bar, origin.Y + centeredTop);
    }

    private bool TryResolveHoveredHunk(ReadOnlyCodeViewport editor, out DiffHunkBlock block, out (double Top, double Bottom)? bounds)
    {
        block = default;
        bounds = null;
        var pt = PointerPositionOverride is { } probe ? probe(editor) : Mouse.GetPosition(editor);
        var docLine = editor.GetLineAtViewportY(pt.Y);
        if (docLine < 1) return false;

        var displayIndex = docLine - 1;
        var inline = ReferenceEquals(editor, InlineEditor);
        var lines = inline ? _inlineLines : ReferenceEquals(editor, OldEditor) ? _oldLines : _newLines;
        if (displayIndex < 0 || displayIndex >= lines.Count || lines[displayIndex].HunkIndex < 0) return false;

        if (!TryResolveHunkBlock(editor, lines[displayIndex].HunkIndex, displayIndex, out block, out var blockStart))
        {
            return false;
        }

        bounds = editor.GetLineRangeViewportBounds(blockStart + 1, block.BlockEnd + 1);
        return _tab?.CanApplyHunk(block.HunkIndex, GitHunkOperation.Stage) == true
            || _tab?.CanApplyHunk(block.HunkIndex, GitHunkOperation.Unstage) == true
            || _tab?.CanApplyHunk(block.HunkIndex, GitHunkOperation.Restore) == true;
    }

    private bool TryResolveHunkBlock(ReadOnlyCodeViewport editor, int hunkIndex, int displayIndex, out DiffHunkBlock block, out int blockStart)
    {
        block = default;
        blockStart = -1;

        var inline = ReferenceEquals(editor, InlineEditor);
        var lines = inline ? _inlineLines : ReferenceEquals(editor, OldEditor) ? _oldLines : _newLines;
        if (displayIndex < 0 || displayIndex >= lines.Count || lines[displayIndex].HunkIndex < 0) return false;

        var blockLines = lines;
        if (!inline && !lines[displayIndex].IsChange)
        {
            var other = ReferenceEquals(editor, OldEditor) ? _newLines : _oldLines;
            if (other.Count > displayIndex && other[displayIndex].IsChange)
            {
                blockLines = other;
            }
        }

        var anchor = FindHunkAnchorLine(blockLines, hunkIndex, displayIndex);
        if (anchor < 0 || blockLines[anchor].HunkIndex != hunkIndex) return false;

        var (start, end) = ExpandChangeBlock(blockLines, anchor);
        var anchorLine = blockLines[start];
        block = new DiffHunkBlock(hunkIndex, anchorLine.OldLineNumber, anchorLine.NewLineNumber, start, end);
        blockStart = start;
        return true;
    }

    private static int FindHunkAnchorLine(IReadOnlyList<DiffRenderLine> lines, int hunkIndex, int fallback)
    {
        for (var up = fallback; up >= 0; up--)
        {
            if (lines[up].HunkIndex != hunkIndex) break;
            if (lines[up].IsChange) return up;
        }

        for (var down = fallback + 1; down < lines.Count; down++)
        {
            if (lines[down].HunkIndex != hunkIndex) break;
            if (lines[down].IsChange) return down;
        }

        return fallback;
    }

    private static (int Start, int End) ExpandChangeBlock(IReadOnlyList<DiffRenderLine> lines, int anchorIndex)
    {
        var hunkIndex = lines[anchorIndex].HunkIndex;
        var start = anchorIndex;
        while (start > 0 && lines[start - 1].IsChange && lines[start - 1].HunkIndex == hunkIndex) start--;
        var end = anchorIndex;
        while (end + 1 < lines.Count && lines[end + 1].IsChange && lines[end + 1].HunkIndex == hunkIndex) end++;
        return (start, end);
    }

    private void HideHunkActionBars()
    {
        InlineHunkActionBar.Visibility = Visibility.Collapsed;
        SideHunkActionBar.Visibility = Visibility.Collapsed;
        _hoverBlock = null;
        _hoverViewport = null;
    }

    private void OnDiffContextMenuOpening(ReadOnlyCodeViewport editor, ContextMenu menu)
    {
        foreach (var item in menu.Items.OfType<FrameworkElement>().Where(item => Equals(item.Tag, "diff-hunk-action")).ToArray())
        {
            menu.Items.Remove(item);
        }

        var docLine = editor.GetLineAtViewportY(Mouse.GetPosition(editor).Y);
        var displayIndex = docLine >= 1 ? docLine - 1 : -1;
        var lines = ReferenceEquals(editor, InlineEditor) ? _inlineLines : ReferenceEquals(editor, OldEditor) ? _oldLines : _newLines;
        var hunkIndex = displayIndex >= 0 && displayIndex < lines.Count ? lines[displayIndex].HunkIndex : -1;

        if (_tab is null || hunkIndex < 0 || !TryResolveHunkBlock(editor, hunkIndex, displayIndex, out var block, out _))
        {
            return;
        }

        var insertAt = 0;
        if (_tab.CanApplyHunk(block.HunkIndex, GitHunkOperation.Stage))
        {
            var mi = new MenuItem { Header = "暂存当前 Diff 块", Tag = "diff-hunk-action" };
            mi.Click += (_, _) => _ = ApplyBlockOperationAsync(block, GitHunkOperation.Stage);
            menu.Items.Insert(insertAt++, mi);
        }

        if (_tab.CanApplyHunk(block.HunkIndex, GitHunkOperation.Unstage))
        {
            var mi = new MenuItem { Header = "取消暂存当前 Diff 块", Tag = "diff-hunk-action" };
            mi.Click += (_, _) => _ = ApplyBlockOperationAsync(block, GitHunkOperation.Unstage);
            menu.Items.Insert(insertAt++, mi);
        }

        if (_tab.CanApplyHunk(block.HunkIndex, GitHunkOperation.Restore))
        {
            var mi = new MenuItem { Header = "还原当前 Diff 块", Tag = "diff-hunk-action" };
            mi.Click += (_, _) => _ = ApplyBlockOperationAsync(block, GitHunkOperation.Restore);
            menu.Items.Insert(insertAt++, mi);
        }

        if (insertAt > 0)
        {
            menu.Items.Insert(insertAt, new Separator { Tag = "diff-hunk-action" });
        }
    }

    private async Task ApplyBlockOperationAsync(DiffHunkBlock block, GitHunkOperation operation)
    {
        if (_tab is null) return;
        HideHunkActionBars();
        await _tab.ApplyHunkBlockAsync(block.HunkIndex, block.AnchorOldLine, block.AnchorNewLine, operation);
    }

    private void InlineRestoreHunk_Click(object sender, RoutedEventArgs e)
    {
        if (_hoverBlock is { } block) _ = ApplyBlockOperationAsync(block, GitHunkOperation.Restore);
    }

    private void InlineStageHunk_Click(object sender, RoutedEventArgs e)
    {
        if (_hoverBlock is { } block) _ = ApplyBlockOperationAsync(block, GitHunkOperation.Stage);
    }

    private void InlineUnstageHunk_Click(object sender, RoutedEventArgs e)
    {
        if (_hoverBlock is { } block) _ = ApplyBlockOperationAsync(block, GitHunkOperation.Unstage);
    }

    private void SideRestoreHunk_Click(object sender, RoutedEventArgs e)
    {
        if (_hoverBlock is { } block) _ = ApplyBlockOperationAsync(block, GitHunkOperation.Restore);
    }

    private void SideStageHunk_Click(object sender, RoutedEventArgs e)
    {
        if (_hoverBlock is { } block) _ = ApplyBlockOperationAsync(block, GitHunkOperation.Stage);
    }

    private void SideUnstageHunk_Click(object sender, RoutedEventArgs e)
    {
        if (_hoverBlock is { } block) _ = ApplyBlockOperationAsync(block, GitHunkOperation.Unstage);
    }

    // ===== Overview Rulers & Sticky =====

    private void RedrawOverview() => DrawOverviewCanvas(OverviewCanvas, _inlineLines);

    private void RedrawSideOverviews()
    {
        DrawOverviewCanvas(OldOverviewCanvas, _oldLines);
        DrawOverviewCanvas(NewOverviewCanvas, _newLines);
    }

    private void DrawOverviewCanvas(Canvas canvas, IReadOnlyList<DiffRenderLine> lines)
    {
        canvas.Children.Clear();
        var height = canvas.ActualHeight;
        var width = canvas.ActualWidth;
        if (height <= 0 || width <= 0 || lines.Count == 0) return;

        var total = lines.Count;
        var addedBrush = Brush("DiffAddedTextBrush") ?? Brushes.Green;
        var removedBrush = Brush("DiffRemovedTextBrush") ?? Brushes.Red;
        var rowHeight = Math.Max(2.0, height / total);

        // One geometry per color with contiguous runs merged: a diff with thousands of changed
        // lines used to allocate one Rectangle UIElement per line on every redraw.
        AddOverviewRuns(canvas, lines, GitDiffLineKind.Added, addedBrush, total, height, width, rowHeight);
        AddOverviewRuns(canvas, lines, GitDiffLineKind.Removed, removedBrush, total, height, width, rowHeight);
    }

    private static void AddOverviewRuns(
        Canvas canvas,
        IReadOnlyList<DiffRenderLine> lines,
        GitDiffLineKind kind,
        Brush brush,
        int total,
        double height,
        double width,
        double rowHeight)
    {
        StreamGeometry? geometry = null;
        StreamGeometryContext? context = null;
        var runStart = -1;

        void Flush(int endExclusive)
        {
            if (runStart < 0)
            {
                return;
            }

            geometry ??= new StreamGeometry();
            context ??= geometry.Open();
            var y = (runStart / (double)total) * height;
            var runHeight = Math.Max(rowHeight, ((endExclusive - runStart) / (double)total) * height);
            context.BeginFigure(new Point(0, Math.Clamp(y, 0, Math.Max(0, height - rowHeight))), true, true);
            context.LineTo(new Point(width, Math.Clamp(y, 0, Math.Max(0, height - rowHeight))), false, false);
            context.LineTo(new Point(width, Math.Clamp(y + runHeight, 0, height)), false, false);
            context.LineTo(new Point(0, Math.Clamp(y + runHeight, 0, height)), false, false);
            runStart = -1;
        }

        for (var i = 0; i < lines.Count; i++)
        {
            if (lines[i].Kind == kind)
            {
                if (runStart < 0)
                {
                    runStart = i;
                }
            }
            else
            {
                Flush(i);
            }
        }

        Flush(lines.Count);
        if (geometry is null || context is null)
        {
            return;
        }

        context.Close();
        geometry.Freeze();
        canvas.Children.Add(new Path { Data = geometry, Fill = brush });
    }

    private void OnOverviewMouseDown(object sender, MouseButtonEventArgs e) =>
        JumpFromOverview(OverviewCanvas, _inlineLines, InlineEditor, e.GetPosition(OverviewCanvas).Y);

    private void OnSideOverviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        var canvas = ReferenceEquals(sender, OldOverviewCanvas) ? OldOverviewCanvas : NewOverviewCanvas;
        var lines = ReferenceEquals(canvas, OldOverviewCanvas) ? _oldLines : _newLines;
        var editor = ReferenceEquals(canvas, OldOverviewCanvas) ? OldEditor : NewEditor;
        JumpFromOverview(canvas, lines, editor, e.GetPosition(canvas).Y);
    }

    private static void JumpFromOverview(Canvas canvas, IReadOnlyList<DiffRenderLine> lines, ReadOnlyCodeViewport editor, double y)
    {
        if (canvas.ActualHeight <= 0 || lines.Count == 0) return;
        var ratio = Math.Clamp(y / canvas.ActualHeight, 0, 1);
        var line = Math.Clamp((int)Math.Floor(ratio * lines.Count) + 1, 1, lines.Count);
        editor.JumpToPosition(line, 1, centerVertically: true);
    }

    private void UpdateDiffSticky()
    {
        if (_tab is null || !EffectiveInline() || _inlineLines.Count == 0 || InlineEditor.VerticalOffset <= InlineEditor.LineHeight * 0.5)
        {
            DiffStickyHost.Visibility = Visibility.Collapsed;
            DiffStickyRows.Children.Clear();
            _lastStickyHeaderIndex = -1;
            return;
        }

        var topLine = Math.Clamp((int)Math.Floor(InlineEditor.VerticalOffset / InlineEditor.LineHeight) + 1, 1, _inlineLines.Count);

        // Last hunk header strictly above the top line. Binary search over the cached header
        // indexes: scanning backwards through the line model on every wheel tick made scrolling
        // inside a large hunk cost O(lines above the viewport).
        var headerOrdinal = -1;
        var lo = 0;
        var hi = _hunkHeaderIndexes.Count - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) / 2);
            if (_hunkHeaderIndexes[mid] + 1 < topLine)
            {
                headerOrdinal = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (headerOrdinal < 0)
        {
            DiffStickyHost.Visibility = Visibility.Collapsed;
            DiffStickyRows.Children.Clear();
            _lastStickyHeaderIndex = -1;
            return;
        }

        var headerIndex = _hunkHeaderIndexes[headerOrdinal];
        DiffStickyHost.Visibility = Visibility.Visible;
        if (!_stickyDirty && _lastStickyHeaderIndex == headerIndex && DiffStickyRows.Children.Count > 0)
        {
            return;
        }

        _lastStickyHeaderIndex = headerIndex;
        _stickyDirty = false;
        DiffStickyRows.Children.Clear();
        var text = headerOrdinal < _rawHunkHeaderTexts.Length
            ? _rawHunkHeaderTexts[headerOrdinal]
            : _inlineLines[headerIndex].Text;
        var tb = new TextBlock
        {
            Text = text,
            FontFamily = InlineEditor.EditorFontFamily,
            FontSize = Math.Max(10, InlineEditor.EditorFontSize - 1),
            Foreground = _headerFgBrush,
            Padding = new Thickness(12, 2, 8, 2),
            Cursor = Cursors.Hand,
            TextTrimming = TextTrimming.CharacterEllipsis,
        };
        var targetLine = headerIndex + 1;
        tb.MouseLeftButtonDown += (_, args) =>
        {
            InlineEditor.JumpToPosition(targetLine, 1, centerVertically: false);
            args.Handled = true;
        };
        DiffStickyRows.Children.Add(tb);
    }

    // ===== Diff Find Bar =====

    /// <summary>Defers focus until the find overlay's visibility binding has been applied
    /// (DataBind/Render run before Input), so the caret actually lands in the box.</summary>
    private void FocusDiffFindBox()
    {
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Input, new Action(() =>
        {
            if (DiffFindBox.IsVisible)
            {
                DiffFindBox.Focus();
                DiffFindBox.SelectAll();
            }
        }));
    }

    private void ScheduleDiffFind()
    {
        if (_diffFindDebounceTimer is null)
        {
            _diffFindDebounceTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(150) };
            _diffFindDebounceTimer.Tick += (_, _) =>
            {
                _diffFindDebounceTimer.Stop();
                RefreshDiffFind();
            };
        }

        _diffFindDebounceTimer.Stop();
        _diffFindDebounceTimer.Start();
    }

    private void StopDiffFindDebounce() => _diffFindDebounceTimer?.Stop();

    private void RefreshDiffFind()
    {
        if (_tab is null || !_tab.IsFindBarOpen || string.IsNullOrEmpty(_tab.FindText))
        {
            ClearDiffFind();
            return;
        }

        // Validate a regular expression before scanning so the find bar can show the compiler
        // error (same behavior as the file reading find widget).
        var options = _tab.FindOptions;
        var regexError = options.UseRegex
            ? TextSearchService.GetRegexError(_tab.FindText, options.CaseSensitive)
            : null;
        if (regexError is not null)
        {
            ClearDiffFind();
            _tab.FindErrorMessage = regexError;
            return;
        }

        _tab.FindErrorMessage = string.Empty;

        // Search the line model of the panes that are actually visible. The previous code searched
        // InlineEditor's buffer unconditionally, which is empty in side-by-side mode — find showed
        // zero matches and stepping did nothing.
        if (EffectiveInline())
        {
            var inlineMatches = DiffTextSearch.SearchLines(
                _inlineLines, DiffSearchPane.Inline, _tab.FindText, TextSearchService.Instance, options);
            _inlineFindMatches = ToEditorMatches(InlineEditor, inlineMatches);
            _oldFindMatches = [];
            _newFindMatches = [];
            _diffFindMatches = inlineMatches;
        }
        else
        {
            var oldMatches = DiffTextSearch.SearchLines(
                _oldLines, DiffSearchPane.Old, _tab.FindText, TextSearchService.Instance, options);
            var newMatches = DiffTextSearch.SearchLines(
                _newLines, DiffSearchPane.New, _tab.FindText, TextSearchService.Instance, options);
            _inlineFindMatches = [];
            _oldFindMatches = ToEditorMatches(OldEditor, oldMatches);
            _newFindMatches = ToEditorMatches(NewEditor, newMatches);
            _diffFindMatches = DiffTextSearch.MergeSideBySide(oldMatches, newMatches);
        }

        _tab.FindCount = _diffFindMatches.Count;
        _tab.FindIndex = _diffFindMatches.Count > 0 ? 0 : -1;
        SetFindHighlightsForCurrentMatch();
    }

    private static List<TextSearchMatch> ToEditorMatches(ReadOnlyCodeViewport editor, IReadOnlyList<DiffSearchMatch> matches)
    {
        var result = new List<TextSearchMatch>(matches.Count);
        foreach (var match in matches)
        {
            var line = Math.Clamp(match.LineIndex + 1, 1, editor.LineCount);
            var offset = editor.Buffer.GetLineStartOffset(line) + match.Column;
            result.Add(new TextSearchMatch(match.Length, offset, line));
        }

        return result;
    }

    private void ClearDiffFind()
    {
        _diffFindMatches = [];
        _inlineFindMatches = [];
        _oldFindMatches = [];
        _newFindMatches = [];
        _inlineFindActive = -1;
        _oldFindActive = -1;
        _newFindActive = -1;
        if (_tab is not null)
        {
            _tab.FindCount = 0;
            _tab.FindIndex = -1;
            _tab.FindErrorMessage = string.Empty;
        }

        InlineEditor.ClearSearchMarkers();
        OldEditor.ClearSearchMarkers();
        NewEditor.ClearSearchMarkers();
    }

    private void SetFindHighlightsForCurrentMatch()
    {
        _inlineFindActive = -1;
        _oldFindActive = -1;
        _newFindActive = -1;
        if (_tab is { FindIndex: >= 0 } tab && tab.FindIndex < _diffFindMatches.Count)
        {
            var match = _diffFindMatches[tab.FindIndex];
            switch (match.Pane)
            {
                case DiffSearchPane.Old:
                    _oldFindActive = _oldFindMatches.FindIndex(m =>
                        m.Line == match.LineIndex + 1 && m.Offset == OldEditor.Buffer.GetLineStartOffset(match.LineIndex + 1) + match.Column);
                    break;
                case DiffSearchPane.New:
                    _newFindActive = _newFindMatches.FindIndex(m =>
                        m.Line == match.LineIndex + 1 && m.Offset == NewEditor.Buffer.GetLineStartOffset(match.LineIndex + 1) + match.Column);
                    break;
                default:
                    _inlineFindActive = tab.FindIndex;
                    break;
            }
        }

        InlineEditor.SetSearchMatches(_inlineFindMatches, _inlineFindActive);
        OldEditor.SetSearchMatches(_oldFindMatches, _oldFindActive);
        NewEditor.SetSearchMatches(_newFindMatches, _newFindActive);
    }

    private void OnFindStepRequested(int step) => StepDiffFind(step);

    private void StepDiffFind(int delta)
    {
        if (_diffFindMatches.Count == 0 || _tab is null) return;
        var index = DiffTextSearch.Step(_tab.FindIndex, _diffFindMatches.Count, delta);
        _tab.FindIndex = index;
        SetFindHighlightsForCurrentMatch();

        var match = _diffFindMatches[index];
        var line = match.LineIndex + 1;
        var column = match.Column + 1;
        var editor = match.Pane switch
        {
            DiffSearchPane.Old => OldEditor,
            DiffSearchPane.New => NewEditor,
            _ => InlineEditor,
        };

        editor.JumpToPosition(line, column, centerVertically: true);
        if (!EffectiveInline())
        {
            // Keep the aligned row visible on the other side as well.
            var counterpart = ReferenceEquals(editor, OldEditor) ? NewEditor : OldEditor;
            counterpart.JumpToPosition(Math.Clamp(line, 1, counterpart.LineCount), 1, centerVertically: true);
            _positionedEditor = editor;
        }
    }

    private void ToggleFindBar_Click(object sender, RoutedEventArgs e)
    {
        if (_tab is null) return;
        _tab.IsFindBarOpen = !_tab.IsFindBarOpen;
    }

    private void DiffFindPrevious_Click(object sender, RoutedEventArgs e) => StepDiffFind(-1);
    private void DiffFindNext_Click(object sender, RoutedEventArgs e) => StepDiffFind(+1);

    private void DiffFindBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            StepDiffFind((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : +1);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _tab is not null)
        {
            _tab.IsFindBarOpen = false;
            e.Handled = true;
        }
    }

    private void OnReadingPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_tab is null) return;
        if (e.Key == Key.F && (Keyboard.Modifiers & ModifierKeys.Control) != 0)
        {
            // Route through the tab command so a current selection seeds the find box.
            _tab.OpenDiffFindBarCommand.Execute(null);
            FocusDiffFindBox();
            e.Handled = true;
        }
        else if (e.Key == Key.F3 && _tab.IsFindBarOpen)
        {
            StepDiffFind((Keyboard.Modifiers & ModifierKeys.Shift) != 0 ? -1 : +1);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _tab.IsFindBarOpen)
        {
            _tab.IsFindBarOpen = false;
            _positionedEditor.Focus();
            e.Handled = true;
        }
    }

    // ===== Theme =====

    private void OnThemeChanged(object? sender, AppTheme theme)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(ApplyEditorTheme);
            return;
        }

        ApplyEditorTheme();
    }

    private void ApplyEditorTheme()
    {
        _addedBgBrush = Brush("DiffAddedBackgroundBrush") ?? Brushes.Transparent;
        _removedBgBrush = Brush("DiffRemovedBackgroundBrush") ?? Brushes.Transparent;
        _headerBgBrush = Brush("DiffHunkHeaderBackgroundBrush") ?? Brushes.Transparent;
        _modifiedBgBrush = Brush("DiffModifiedBackgroundBrush") ?? Brushes.Transparent;
        _placeholderBgBrush = Brush("DiffPlaceholderBackgroundBrush") ?? Brushes.Transparent;
        _placeholderShadowBrush = CreatePlaceholderShadowBrush();
        _addedIntralineBrush = Brush("DiffAddedIntralineBrush") ?? Brushes.Transparent;
        _removedIntralineBrush = Brush("DiffRemovedIntralineBrush") ?? Brushes.Transparent;
        _numberBrush = Brush("CodeLineNumberBrush") ?? Brushes.Gray;
        _activeNumberBrush = Brush("CodeLineNumberActiveBrush") ?? Brushes.White;
        _addedNumberBrush = Brush("DiffAddedTextBrush") ?? _numberBrush;
        _removedNumberBrush = Brush("DiffRemovedTextBrush") ?? _numberBrush;
        _headerFgBrush = Brush("DiffHunkHeaderForegroundBrush") ?? Brushes.Gray;
        _collapsedContextBrush = Brush("MutedTextBrush") ?? Brushes.Gray;
        _borderBrush = Brush("DiffEditorBorderBrush") ?? Brushes.Transparent;
        _gutterTextCache.Clear();

        InlineEditor.RefreshTheme();
        OldEditor.RefreshTheme();
        NewEditor.RefreshTheme();
        ApplyIntralineHighlights();
        RedrawOverview();
        RedrawSideOverviews();
        _stickyDirty = true;
        UpdateDiffSticky();
    }

    private DrawingBrush CreatePlaceholderShadowBrush()
    {
        var stroke = new Pen(Brush("DiffPlaceholderForegroundBrush") ?? Brushes.Gray, 1) { StartLineCap = PenLineCap.Square, EndLineCap = PenLineCap.Square };
        stroke.Freeze();
        var group = new DrawingGroup();
        group.Children.Add(new GeometryDrawing(Brush("DiffPlaceholderBackgroundBrush") ?? Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 8, 8))));
        group.Children.Add(new GeometryDrawing(null, stroke, new LineGeometry(new Point(0, 8), new Point(8, 0))));
        group.Freeze();
        return new DrawingBrush(group) { TileMode = TileMode.Tile, Viewport = new Rect(0, 0, 8, 8), ViewportUnits = BrushMappingMode.Absolute };
    }

    private Brush? Brush(string key) => TryFindResource(key) as Brush ?? Application.Current?.TryFindResource(key) as Brush;
}
