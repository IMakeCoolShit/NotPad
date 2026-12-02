using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Media.Immutable;
using Avalonia.Media.TextFormatting;
using Avalonia.Threading;
using NotPad.Core;
using NotPad.Core.LargeFiles;
using NotPad.Core.Notes;
using NotPad.Core.Spelling;

namespace NotPad.Views.Controls;

/// <summary>
/// A text editor drawn directly over a <see cref="HugeTextDocument"/>: only the visible lines are
/// ever measured or drawn, so a file of any size scrolls and edits at a constant, tiny memory cost.
/// </summary>
/// <remarks>
/// The font is monospaced on purpose. With a fixed character width the map between a screen point and
/// a (line, column) is exact arithmetic, so caret placement, multi-line selection and horizontal
/// scrolling need no per-glyph measuring — which is what makes drawing a window onto a hundred-million
/// line file cheap. Every edit goes through the document, which keeps only changed lines in memory and
/// saves back to the same file with no temporary copy.
/// </remarks>
internal sealed class HugeEditor : Control
{
    private const int COPY_CHAR_LIMIT = 64 * 1024 * 1024;
    private const double TEXT_PADDING = 8;

    /// <summary>
    /// Past this many cells a line is drawn only where it shows, plus <see cref="LONG_LINE_DRAW_MARGIN_CELLS"/> either side.
    /// Text layout is linear in the string it is given, every frame, so drawing a multi-megabyte line (minified JSON, one
    /// long log entry) whole froze the window on every repaint.
    /// </summary>
    private const int LONG_LINE_DRAW_CELLS = 4096;
    private const int LONG_LINE_DRAW_MARGIN_CELLS = 64;
    private const double GUTTER_GAP = 12;

    /// <summary>Pixels a press may move before its release counts as a drag rather than a click.</summary>
    private const double CLICK_SLOP = 4;

    /// <summary>The function column's width, in ems of the editor font, so it scales with zoom.</summary>
    private const double FUNCTION_COLUMN_WIDTH_EM = 1.6;
    private const double FUNCTION_STRIP_WIDTH = 8;
    private const double FUNCTION_EDGE_WIDTH = 4;
    private const double PLACEHOLDER_RADIUS_SCALE = 0.14;
    private const string FUNCTION_EDGE_TIP = "Collapse the function column (Ctrl+Shift+E)";
    private const string FUNCTION_STRIP_TIP = "Show the function column (Ctrl+Shift+E)";

    /// <summary>A function glyph's size as a share of the smaller of the row height and the column width.</summary>
    private const double FUNCTION_GLYPH_SCALE = 0.55;

    /// <summary>A glyph's outline is its size divided by this (at least one pixel); so is the In for review dot's radius.</summary>
    private const double GLYPH_STROKE_DIVISOR = 8;

    /// <summary>The Done check's stroke and the Comment bars' height are the glyph size divided by this.</summary>
    private const double CHECK_STROKE_DIVISOR = 7;

    /// <summary>The Done check's thinnest stroke, so it stays readable at small sizes.</summary>
    private const double MIN_CHECK_STROKE = 1.2;

    /// <summary>The Comment bars sit this share of the glyph size above and below its centre.</summary>
    private const double COMMENT_BAR_OFFSET = 0.25;

    /// <summary>The lower Comment bar's length as a share of the glyph size.</summary>
    private const double COMMENT_SHORT_BAR = 0.65;

    /// <summary>Room per line, when sizing Copy with Functions' readable text, for the longest readable prefix.</summary>
    private const int READABLE_PREFIX_ALLOWANCE = 16;

    /// <summary>The name of Copy with Functions' private clipboard format; tests build the same format from it.</summary>
    internal const string LINE_FUNCTIONS_FORMAT_NAME = "NotPad.LineFunctions";

    private const string TODO_TIP_TICK = " — click to mark done, right-click for more";
    private const string TODO_TIP_UNTICK = " — click to mark not done, right-click for more";

    /// <summary>The status shown when a function changes while the column that shows it is hidden.</summary>
    internal const string FUNCTION_COLUMN_HIDDEN_MESSAGE = "Function column hidden — Ctrl+Shift+E to show";

    /// <summary>The spelling squiggle: one wave every this many pixels, this high either side, this far below the baseline.</summary>
    private const double SQUIGGLE_PERIOD = 4;
    private const double SQUIGGLE_AMPLITUDE = 1.5;
    private const double SQUIGGLE_BELOW_BASELINE = 2;
    private const double SQUIGGLE_THICKNESS = 1;

    private static readonly IImmutableSolidColorBrush _linkBrush = new ImmutableSolidColorBrush(Color.FromRgb(0x4F, 0xC1, 0xFF));

    /// <summary>Copy with Functions' private clipboard format: clean text plus functions (<see cref="LineFunctionClipboard"/>).</summary>
    private static readonly DataFormat<string> _lineFunctionsFormat = DataFormat.CreateStringApplicationFormat(LINE_FUNCTIONS_FORMAT_NAME);

    /// <summary>The Done check's three points (left, bottom, right), as shares of the glyph box from its top-left corner.</summary>
    private static readonly (double X, double Y)[] _checkPoints = [(0.22, 0.52), (0.42, 0.72), (0.78, 0.30)];

    private Typeface _typeface = new(new FontFamily(NotPad.Services.EditorLook.DEFAULT_FONT));

    /// <summary>Space above the text inside a row, so taller line spacing keeps the text centred.</summary>
    private double _textTop;

    /// <summary>The narrow margin left of the line numbers holding the fold arrows.</summary>
    private double _foldMarginWidth;

    private const string FOLD_COLLAPSED_ARROW = "▸";
    private const string FOLD_OPEN_ARROW = "▾";
    private const double FOLD_MARGIN_EM = 1.1;
    private readonly DispatcherTimer _caretBlink;
    private readonly Cursor _ibeamCursor = new(StandardCursorType.Ibeam);
    private readonly Cursor _handCursor = new(StandardCursorType.Hand);

    private IEditorDocument? _document;
    private SyntaxHighlighter? _highlighter;
    private readonly Dictionary<uint, IImmutableSolidColorBrush> _syntaxBrushes = [];

    private static readonly IImmutableSolidColorBrush _searchHighlightBrush = new ImmutableSolidColorBrush(Color.FromArgb(0x66, 0xF2, 0xC0, 0x4D));

    private FindPattern? _highlight;
    private ISpellChecker? _spell;
    private readonly EventHandler _spellChangedHandler;

    /// <summary>Misspelt-word spans per line text, most recently used first (text-keyed, so an edit is a miss).</summary>
    private readonly Dictionary<string, LinkedListNode<(string Text, WordSpan[] Misspelt)>> _spellCache = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Text, WordSpan[] Misspelt)> _spellLru = new();
    private IPen? _spellPen;
    private IBrush? _spellPenBrush;
    private double _zoomAccumulator;
    private double _baseline = 12;
    private Func<string, bool>? _isAttachmentName;
    private Action<string, long?>? _openAttachment;
    private Action<Uri>? _openWebLink;
    private bool _listContinuation;
    private (long Line, int Start, int Length, string Name)? _pressedLink;
    private Point _linkPressPoint;
    private double _fontSize = 13;
    private bool _showLineNumbers = true;

    /// <summary>Whether this tab can carry line functions at all (notes, not huge or streamed files).</summary>
    private bool _functionColumnEnabled;

    /// <summary>The user's View &gt; Function Column choice; hiding draws nothing and keeps the functions.</summary>
    private bool _showFunctionColumn = true;

    /// <summary>The tooltip the column last set on this control, so moving off the column clears only its own.</summary>
    private string? _functionTip;

    /// <summary>Collapsed regions: each hides document lines (Header, Last]; the header stays visible. Sorted, non-overlapping.</summary>
    private readonly List<(long Header, long Last)> _folds = [];

    /// <summary>The document's line count when the folds were last right; an edit shifts them by the difference.</summary>
    private long _foldLineCount;
    private double _charWidth = 8;
    private double _lineHeight = 16;

    /// <summary>The editor font's text height (no line spacing), for lines with fonts of their own.</summary>
    private double _textHeight = 16;

    /// <summary>Bumped whenever the editor's own metrics change, which stales every cached line layout.</summary>
    private int _layoutVersion;

    /// <summary>The measured layout of each line that has fonts, keyed by its (immutable) format.</summary>
    private readonly ConditionalWeakTable<LineFormat, StyledLayout> _styledLayouts = [];
    private readonly Dictionary<string, Typeface> _typefaces = new(StringComparer.Ordinal);
    private readonly Dictionary<(Typeface Typeface, double Size), (double Baseline, double Height)> _fontMetrics = [];
    private double _gutterWidth = 48;
    private double _numbersWidth = 48;
    private double _functionColumnWidth;

    /// <summary>The thin strip drawn in place of a collapsed function column, so it is always there to click open.</summary>
    private double _functionStripWidth;

    /// <summary>A drag down the function column: the line it started on, or -1 when none is in progress.</summary>
    private long _functionDragStart = -1;
    private long _functionDragEnd = -1;
    private Point _functionPressPoint;

    /// <summary>The function glyphs' brushes, pens and diamond for the current theme and glyph size; null to rebuild.</summary>
    private FunctionGlyphCache? _glyphCache;

    /// <summary>The note whose changes this control follows, so edits made elsewhere (the Todos panel) repaint at once.</summary>
    private InMemoryDocument? _observedDocument;

    /// <summary>
    /// Set when the caret must be scrolled into view but the control has not been laid out yet (its
    /// Bounds are still empty, as on the first frame after a tab is shown with a restored caret). Doing
    /// the scroll maths against a zero viewport corrupts the offsets — the content ends up scrolled off
    /// screen — so it is deferred to the first Render, when the real size is known.
    /// </summary>
    private bool _pendingCaretReveal;

    private long _firstVisibleLine;
    private double _horizontalOffset;
    private long _caretLine;
    private int _caretColumn;
    private long _anchorLine;
    private int _anchorColumn;
    private bool _caretOn = true;
    private bool _selecting;

    public HugeEditor()
    {
        Focusable = true;
        ClipToBounds = true;
        Cursor = _ibeamCursor;

        _caretBlink = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(530) };
        _caretBlink.Tick += (_, _) =>
        {
            _caretOn = !_caretOn;
            InvalidateVisual();
        };

        _spellChangedHandler = (_, _) => Dispatcher.UIThread.Post(() =>
        {
            ClearSpellCache();
            InvalidateVisual();
        });

        AttachedToVisualTree += (_, _) =>
        {
            NotPad.Services.EditorLook.Changed += OnEditorLookChanged;
            MeasureFont();
            _caretBlink.Start();
            if (_spell != null)
            {
                _spell.Changed += _spellChangedHandler;
            }
        };
        ResourcesChanged += (_, _) =>
        {
            _glyphCache = null;
            InvalidateVisual();
        };   // a Settings background colour repaints at once
        ActualThemeVariantChanged += (_, _) =>
        {
            _glyphCache = null;   // the function glyphs take the new theme's brushes
            InvalidateVisual();   // repaint with the new theme's brushes
        };
        DetachedFromVisualTree += (_, _) =>
        {
            NotPad.Services.EditorLook.Changed -= OnEditorLookChanged;
            _caretBlink.Stop();
            if (_spell != null)
            {
                _spell.Changed -= _spellChangedHandler;   // the checker outlives the editor; don't let it pin this control
            }
        };

        // The caret only blinks while focused, so repaint when focus changes.
        GotFocus += (_, _) => InvalidateVisual();
        LostFocus += (_, _) => InvalidateVisual();
    }

    /// <summary>Raised after any edit, so the shell can mark the file modified.</summary>
    public event EventHandler? Edited;

    /// <summary>Raised on Ctrl+S.</summary>
    public event EventHandler? SaveRequested;

    /// <summary>Raised on Ctrl+F.</summary>
    public event EventHandler? SearchRequested;

    /// <summary>Raised when the visible window moves, so an external scrollbar can follow.</summary>
    public event EventHandler? ViewChanged;

    /// <summary>Raised whenever the caret or the selection moves, so the shell can show Ln/Col.</summary>
    public event EventHandler? CaretMoved;

    /// <summary>Raised on Ctrl+mouse wheel, once per notch: +1 to zoom in, -1 to zoom out. The wheel does not scroll then.</summary>
    public event EventHandler<int>? ZoomRequested;

    /// <summary>Raised after typed text (not paste, not a command) is inserted at the caret, with that text.</summary>
    /// <remarks>Committed text only: an IME composition in progress raises nothing until it is committed.</remarks>
    public event EventHandler<string>? TextTyped;

    /// <summary>Raised on a click in the function column, with the lines the menu should act on; the host opens the menu.</summary>
    public event EventHandler<FunctionMenuRequestEventArgs>? FunctionMenuRequested;

    /// <summary>The column's collapse edge or the collapsed strip was clicked: the host flips View > Function Column.</summary>
    public event EventHandler? FunctionColumnToggleRequested;

    /// <summary>
    /// Raised when a verb or an undo changed line functions while the column that shows them is hidden, so the host can
    /// say why nothing visible happened.
    /// </summary>
    public event EventHandler? HiddenFunctionsChanged;

    /// <summary>Where the editor reports a problem it recovers from by itself (a find-all pattern that timed out). Optional.</summary>
    internal ILogSink? Log { get; set; }

    /// <summary>
    /// Optional first crack at a paste. If set and it returns true, the built-in text paste is skipped —
    /// the host used it to turn a clipboard image/file into an attachment + link. Keeps this control free
    /// of any attachment or service dependency.
    /// </summary>
    public Func<Task<bool>>? PasteInterceptor { get; set; }

    /// <summary>Plain text was pasted; says whether the document was blank before, so the host can pick a language.</summary>
    public event EventHandler<PastedTextEventArgs>? TextPasted;

    /// <summary>True when the document holds nothing but whitespace (checked only for short documents).</summary>
    private bool IsDocumentBlank()
    {
        if (_document == null || _document.LineCount > 3)
        {
            return _document == null;
        }

        for (long i = 0; i < _document.LineCount; i++)
        {
            if (!string.IsNullOrWhiteSpace(_document.GetLine(i)))
            {
                return false;
            }
        }

        return true;
    }

    public long FirstVisibleLine => _firstVisibleLine;

    /// <summary>The document line at the top of the view (folds expanded).</summary>
    public long FirstVisibleDocumentLine => DisplayToDoc(_firstVisibleLine);

    public long TotalLines => VisibleLineCount;

    public int ViewportLines => Math.Max(1, (int)(Bounds.Height / _lineHeight));

    /// <summary>The caret's current (line, column), both zero-based.</summary>
    public (long Line, int Column) CaretPosition => (_caretLine, _caretColumn);

    /// <summary>True when text is selected.</summary>
    public bool HasSelection => _anchorLine != _caretLine || _anchorColumn != _caretColumn;

    /// <summary>The selection in document order (start &lt;= end).</summary>
    public (long StartLine, int StartColumn, long EndLine, int EndColumn) Selection => NormalisedSelection();

    /// <summary>
    /// The whole lines the selection (or caret) touches, applying the rule that a selection ending at
    /// column 0 of a later line does not include that line. For line-editing commands.
    /// </summary>
    public (long StartLine, long EndLine) SelectedLineRange
    {
        get
        {
            var (startLine, _, endLine, endColumn) = NormalisedSelection();
            var lastLine = endLine > startLine && endColumn == 0 ? endLine - 1 : endLine;
            return (startLine, lastLine);
        }
    }

    /// <summary>The editor's font size in points. Setting it re-measures the monospace face.</summary>
    public int FontSize
    {
        get => (int)Math.Round(_fontSize);
        set
        {
            var size = Math.Clamp(value, 6, 96);
            if (Math.Abs(size - _fontSize) < 0.5)
            {
                return;
            }

            _fontSize = size;
            MeasureFont();
            RecomputeGutter();
            InvalidateVisual();
        }
    }

    /// <summary>Whether the line-number gutter is drawn.</summary>
    public bool ShowLineNumbers
    {
        get => _showLineNumbers;
        set
        {
            if (_showLineNumbers == value)
            {
                return;
            }

            _showLineNumbers = value;
            RecomputeGutter();
            InvalidateVisual();
        }
    }

    /// <summary>The user's choice to show the function column (View &gt; Function Column). Hidden keeps every function.</summary>
    public bool ShowFunctionColumn
    {
        get => _showFunctionColumn;
        set
        {
            if (_showFunctionColumn == value)
            {
                return;
            }

            _showFunctionColumn = value;
            RecomputeGutter();
            InvalidateVisual();
        }
    }

    /// <summary>True when the function column is drawn: the tab supports functions, the user shows it, and a note is open.</summary>
    internal bool IsFunctionColumnVisible => _functionColumnEnabled && _showFunctionColumn && _document is InMemoryDocument;

    /// <summary>True when the column is hidden but this note supports functions, so the thin strip is drawn instead.</summary>
    internal bool IsFunctionColumnCollapsed => _functionColumnEnabled && !_showFunctionColumn && _document is InMemoryDocument;

    /// <summary>The gutter's full width (line numbers plus the function column), for tests.</summary>
    internal double GutterWidth => _gutterWidth;

    /// <summary>Where the function column starts, in control coordinates, for tests.</summary>
    internal double FunctionColumnLeft => _numbersWidth;

    /// <summary>Where the function column ends, in control coordinates, for tests.</summary>
    internal double FunctionColumnRight => _numbersWidth + _functionColumnWidth;

    /// <summary>The function column's tooltip text right now, for tests.</summary>
    internal string? FunctionTip => _functionTip;

    /// <summary>Binds the control to a document (or clears it). Resets the caret and the view.</summary>
    public void SetDocument(IEditorDocument? document)
    {
        if (_observedDocument != null)
        {
            _observedDocument.Changed -= OnObservedDocumentChanged;
            _observedDocument.FormatsLoaded -= OnObservedDocumentChanged;
        }

        _observedDocument = document as InMemoryDocument;
        if (_observedDocument != null)
        {
            _observedDocument.Changed += OnObservedDocumentChanged;
            _observedDocument.FormatsLoaded += OnObservedDocumentChanged;
        }

        _document = document;
        _rowPrefix = null;
        _firstVisibleLine = 0;
        _horizontalOffset = 0;
        _caretLine = _anchorLine = 0;
        _caretColumn = _anchorColumn = 0;
        _folds.Clear();
        _highlighter?.InvalidateFrom(0);
        MeasureFont();
        RecomputeGutter();
        InvalidateVisual();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Any change to the shown note, including one made elsewhere (the Todos panel's state menu or Add box): the gutter is
    /// re-measured and the view repainted now, not on the next caret blink. Cheap, so edits from here repeat it harmlessly.
    /// </summary>
    private void OnObservedDocumentChanged(object? sender, EventArgs e)
    {
        _rowPrefix = null;
        RecomputeGutter();
        InvalidateVisual();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Turns on syntax highlighting for a TextMate scope (or clears it when the scope is null).</summary>
    public void SetSyntax(TextMateSharp.Registry.IRegistryOptions? registryOptions, string? scopeName)
    {
        _highlighter = registryOptions == null ? null : SyntaxHighlighter.TryCreate(registryOptions, scopeName);
        InvalidateVisual();
    }

    /// <summary>
    /// Turns <c>[name]</c> spans that name an attachment into clickable links: <paramref name="isAttachmentName"/>
    /// decides which names are live (underlined), and <paramref name="openLink"/> opens one on a plain click,
    /// taking the parsed name and an optional moment in milliseconds. Pass nulls to disable links.
    /// </summary>
    public void SetAttachmentLinks(Func<string, bool>? isAttachmentName, Action<string, long?>? openLink)
    {
        _isAttachmentName = isAttachmentName;
        _openAttachment = openLink;
        InvalidateVisual();
    }

    /// <summary>Underlines web addresses and opens one on Ctrl+click. Pass null to disable.</summary>
    public void SetWebLinks(Action<Uri>? openWebLink)
    {
        _openWebLink = openWebLink;
        InvalidateVisual();
    }

    /// <summary>
    /// Whether this tab carries line functions: the column, the function verbs, Enter's function continuation and the
    /// Copy with Functions paste. False for huge and streamed files, which have none.
    /// </summary>
    public void SetFunctionColumn(bool enabled)
    {
        if (_functionColumnEnabled == enabled)
        {
            return;
        }

        _functionColumnEnabled = enabled;
        RecomputeGutter();
        InvalidateVisual();
    }

    /// <summary>
    /// Enter at the end of a bullet line starts the next item, and on an empty item ends the list
    /// (<see cref="ListEditing.Continue"/>); at the end of a To do, In progress or In for review line the new line takes
    /// the same function, and on a blank line with a function it clears the function. Off for huge files; Shift+Enter is
    /// always a plain break.
    /// </summary>
    public void SetListContinuation(bool enabled) => _listContinuation = enabled;

    /// <summary>
    /// Highlights every match of <paramref name="pattern"/> on the visible lines ("find all"). Pass null to
    /// clear. Only the visible window is scanned, so it is cheap on any file size. A regex that times out
    /// while drawing switches the highlight off rather than stalling every frame.
    /// </summary>
    public void SetSearchHighlight(FindPattern? pattern)
    {
        _highlight = pattern;
        InvalidateVisual();
    }

    /// <summary>The pattern "find all" is highlighting, or null.</summary>
    internal FindPattern? SearchHighlight => _highlight;

    /// <summary>
    /// Turns spelling squiggles on with <paramref name="checker"/>, or off with null. Only the visible lines of an
    /// in-memory document are checked (never a huge file), the first <see cref="AppConstants.MAX_SPELL_LINE_CHARS"/>
    /// chars of each, with results cached by line text.
    /// </summary>
    public void SetSpellChecker(ISpellChecker? checker)
    {
        if (ReferenceEquals(checker, _spell))
        {
            return;
        }

        if (_spell != null)
        {
            _spell.Changed -= _spellChangedHandler;
        }

        _spell = checker;
        if (_spell != null && VisualRoot != null)
        {
            _spell.Changed += _spellChangedHandler;
        }

        ClearSpellCache();
        InvalidateVisual();
    }

    /// <summary>
    /// The checkable word under <paramref name="point"/> (control coordinates), as a line and a span within it.
    /// False over the gutter, past the end of a line, or on a token spell check skips (a URL, an identifier).
    /// </summary>
    public bool TryGetWordAt(Point point, out int line, out int start, out int length)
    {
        line = start = length = 0;
        if (_document == null || _document.LineCount == 0 || point.X < _gutterWidth)
        {
            return false;
        }

        var (docLine, _) = PointToPosition(point);
        if (docLine > int.MaxValue)
        {
            return false;
        }

        var view = View(docLine);
        var text = view.Text;
        var rawCell = (point.X - _gutterWidth - TEXT_PADDING + _horizontalOffset) / _charWidth;
        var pointRow = RowWithinLine(Clamp(DisplayAtY(point.Y), 0, Math.Max(0, VisibleLineCount - 1)), docLine);
        var column = rawCell < 0 ? -1 : ColumnInRow(view, pointRow, rawCell, floor: true);
        if (column < 0 || column >= text.Length)
        {
            return false;
        }

        foreach (var word in SpellingTokenizer.Scan(text, AppConstants.MAX_SPELL_LINE_CHARS))
        {
            if (column >= word.Start && column < word.Start + word.Length)
            {
                (line, start, length) = ((int)docLine, word.Start, word.Length);
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Replaces <paramref name="length"/> chars at (<paramref name="line"/>, <paramref name="start"/>) with
    /// <paramref name="text"/> as one undo step, and puts the caret just after the new text.
    /// </summary>
    public void ReplaceRange(int line, int start, int length, string text)
    {
        if (_document == null || line < 0 || line >= _document.LineCount)
        {
            return;
        }

        var old = _document.GetLine(line);
        start = Math.Clamp(start, 0, old.Length);
        length = Math.Clamp(length, 0, old.Length - start);
        var suffix = old[(start + length)..];
        var parts = (old[..start] + text + suffix).ReplaceLineEndings("\n").Split('\n');

        // One splice of the line, so the whole replacement is a single undo step.
        _document.ReplaceLines(line, 1, parts);
        var caretLine = line + parts.Length - 1;
        var caretColumn = parts[^1].Length - suffix.Length;
        AfterStructuralEdit(caretLine, caretColumn, caretLine, caretColumn);
    }

    /// <summary>
    /// Replaces the text from (<paramref name="line"/>, <paramref name="startColumn"/>) up to the caret, plus
    /// <paramref name="extraAfterCaret"/> chars after it, with <paramref name="text"/>, as one undo step; the caret ends after the new text.
    /// </summary>
    /// <remarks>No-op when the caret is not on <paramref name="line"/> or is left of <paramref name="startColumn"/>.</remarks>
    public void ReplaceBeforeCaret(long line, int startColumn, int extraAfterCaret, string text)
    {
        if (_document == null || _caretLine != line || _caretColumn < startColumn || line > int.MaxValue)
        {
            return;
        }

        ReplaceRange((int)line, startColumn, _caretColumn - startColumn + extraAfterCaret, text);
    }

    /// <summary>The caret's rectangle in this control's coordinates, or null when the caret line is scrolled out of view.</summary>
    public Rect? GetCaretBounds()
    {
        if (_document == null || Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            return null;
        }

        if (TopOfDisplay(CaretRow) is not { } y)
        {
            return null;
        }

        var x = _gutterWidth + TEXT_PADDING - _horizontalOffset + CaretCellInRow * _charWidth;
        if (x < _gutterWidth || x > Bounds.Width)
        {
            return null;
        }

        return new Rect(x, y, 1, RowHeightOfDoc(_caretLine));
    }

    /// <summary>
    /// The functions of the lines a function verb acts on (see <see cref="SetLineFunctions"/>), for menu check marks.
    /// Empty when the tab has no functions.
    /// </summary>
    public IReadOnlyList<LineFunction> FunctionTargetFunctions()
    {
        if (!TryGetFunctionTargets(out var memory, out var start, out var end, out var skipBlank))
        {
            return [];
        }

        List<LineFunction> functions = [];
        for (var line = start; line <= end; line++)
        {
            if (!skipBlank || !string.IsNullOrWhiteSpace(memory.GetLine(line)))
            {
                functions.Add(memory.GetFunction(line));
            }
        }

        return functions;
    }

    /// <summary>
    /// Sets <paramref name="function"/> on the selected lines (or the caret line) as one undo step, keeping the selection.
    /// False, with no step, when nothing changes or the tab has no functions.
    /// </summary>
    /// <remarks>
    /// In a range of several lines, blank lines keep what they have when a function is set (a gap between items is not a
    /// todo), unless every line is blank; None clears every line. A selection ending at column 0 of a line leaves that line out.
    /// </remarks>
    public bool SetLineFunctions(LineFunction function)
    {
        if (!TryGetFunctionTargets(out var memory, out var start, out var end, out var skipBlank))
        {
            return false;
        }

        var functions = new LineFunction[end - start + 1];
        for (var line = start; line <= end; line++)
        {
            var keep = function != LineFunction.None && skipBlank && string.IsNullOrWhiteSpace(memory.GetLine(line));
            functions[line - start] = keep ? memory.GetFunction(line) : function;
        }

        if (!memory.SetFunctions(start, functions))
        {
            return false;
        }

        AfterFunctionChange();
        return true;
    }

    /// <summary>
    /// The font where the caret is, for the toolbar: with a selection, its first character's; without, what typing here
    /// would use. Default (both parts null) for the editor's own font or a document that cannot hold fonts.
    /// </summary>
    public FontSpec FontAtCaret()
    {
        if (_document is not InMemoryDocument memory)
        {
            return default;
        }

        var (startLine, startColumn, _, _) = NormalisedSelection();
        if (memory.GetFormat(startLine) is not { } format)
        {
            return default;
        }

        return HasSelection && startColumn < memory.GetLineLength(startLine)
            ? format.At(startColumn)
            : (LineFormats.Inherit(format, startColumn) ?? default).Over(format.Line);
    }

    /// <summary>True when the shown document can hold fonts (a note, not a huge file).</summary>
    public bool CanFormat => _document is InMemoryDocument;

    /// <summary>
    /// Sets <paramref name="font"/>'s parts (null parts stay as they are) on the selection, or without one on the caret's
    /// whole line, as one undo step. Lines the selection covers end to end get it as their line font, so text typed on them
    /// later has it too. False when nothing changed.
    /// </summary>
    public bool ApplyFont(FontSpec font) => ChangeFonts(
        (format, length) => LineFormats.ApplyLine(format, font, length),
        (format, from, to, length) => LineFormats.ApplyRange(format, from, to, font, length));

    /// <summary>Takes the fonts off the selection, or without one off the caret's whole line, as one undo step.</summary>
    public bool ClearFont() => ChangeFonts(
        (_, _) => null,
        LineFormats.ClearRange);

    private bool ChangeFonts(
        Func<LineFormat?, int, LineFormat?> wholeLine,
        Func<LineFormat?, int, int, int, LineFormat?> range)
    {
        if (_document is not InMemoryDocument memory)
        {
            return false;
        }

        var (startLine, startColumn, endLine, endColumn) = NormalisedSelection();
        if (!HasSelection)
        {
            endLine = startLine;
        }
        else if (endLine > startLine && endColumn == 0)
        {
            endLine--;   // a selection ending at column 0 leaves that line out
            endColumn = memory.GetLineLength(endLine);
        }

        var formats = new LineFormat?[endLine - startLine + 1];
        for (var line = startLine; line <= endLine; line++)
        {
            var length = memory.GetLineLength(line);
            var from = HasSelection && line == startLine ? startColumn : 0;
            var to = HasSelection && line == endLine ? endColumn : length;
            var old = memory.GetFormat(line);
            formats[line - startLine] = from == 0 && to == length ? wholeLine(old, length) : range(old, from, to, length);
        }

        if (!memory.SetFormats(startLine, formats))
        {
            return false;
        }

        _rowPrefix = null;
        EnsureCaretVisible();
        InvalidateVisual();
        CaretMoved?.Invoke(this, EventArgs.Empty);
        return true;
    }

    /// <summary>Ctrl+Enter, the quick tick: open lines go to Done, Done to None, others to To do (<see cref="LineFunctions.NextInCycle"/>), one undo step.</summary>
    public bool CycleLineFunctions() =>
        _functionColumnEnabled && SetLineFunctions(LineFunctions.NextInCycle(FunctionTargetFunctions()));

    /// <summary>
    /// Edit &gt; Convert Typed Checkboxes to Functions over the whole note (<see cref="TypedCheckboxConversion"/>), as one
    /// undo step. Returns how many lines were converted; 0 makes no step.
    /// </summary>
    public int ConvertTypedCheckboxes()
    {
        if (!_functionColumnEnabled || _document is not InMemoryDocument memory)
        {
            return 0;
        }

        var result = TypedCheckboxConversion.Convert(memory.Lines, memory.Functions);
        if (result == null)
        {
            return 0;
        }

        memory.ReplaceLines(result.FirstLine, result.Lines.Count, result.Lines, result.Functions);
        AfterStructuralEdit(_anchorLine, _anchorColumn, _caretLine, _caretColumn);
        ReportIfFunctionsHidden();
        return result.Converted;
    }

    /// <summary>
    /// Copy with Functions: the selection as readable text with prefixes for other apps, plus the private format a note
    /// pastes back with its functions. No-op without a selection or on a tab that has no functions.
    /// </summary>
    public void CopyWithFunctions() => _ = CopyWithFunctionsAsync();

    /// <summary>
    /// The lines a function verb acts on (the selected lines, or the caret line), and whether blank lines among them are
    /// skipped when a function is set: only in a range of several lines that has some text.
    /// </summary>
    private bool TryGetFunctionTargets(out InMemoryDocument memory, out int start, out int end, out bool skipBlank)
    {
        memory = null!;
        start = end = 0;
        skipBlank = false;
        if (!_functionColumnEnabled || _document is not InMemoryDocument document || document.LineCount == 0)
        {
            return false;
        }

        memory = document;
        var (startLine, endLine) = SelectedLineRange;
        start = (int)Clamp(startLine, 0, document.LineCount - 1);
        end = (int)Clamp(endLine, start, document.LineCount - 1);
        for (var line = start; end > start && line <= end && !skipBlank; line++)
        {
            skipBlank = !string.IsNullOrWhiteSpace(document.GetLine(line));
        }

        return true;
    }

    /// <summary>Repaints and reports a change to line functions alone: the text, caret and folds are untouched.</summary>
    private void AfterFunctionChange()
    {
        RestartCaret();
        Edited?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
        ReportIfFunctionsHidden();
    }

    /// <summary>Raises <see cref="HiddenFunctionsChanged"/> when the tab has functions but the user has hidden the column.</summary>
    private void ReportIfFunctionsHidden()
    {
        if (_functionColumnEnabled && !_showFunctionColumn && _document is InMemoryDocument)
        {
            HiddenFunctionsChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Undo or redo. A step that changed only line functions keeps the folds and the view, as setting it did; any other
    /// step re-reads the document.
    /// </summary>
    /// <summary>True when the document is code (C#, JavaScript...); auto-closing applies only then.</summary>
    public bool IsCodeLanguage { get; set; }

    private const string AUTO_OPENERS = "([{\"'`";
    private const string AUTO_CLOSERS = ")]}\"'`";

    /// <summary>
    /// Auto-closing: an opener with a selection wraps it; an opener before blank or a closer gets its pair with the caret
    /// between; a closer typed in front of the same closer steps over it. Quotes pair only when not straight after a letter or
    /// digit, so "don't" stays as typed. True when it handled the keystroke.
    /// </summary>
    private bool TryAutoClose(string typed)
    {
        if (!NotPad.Services.EditorLook.AutoClose || !IsCodeLanguage || _document is not InMemoryDocument || typed.Length != 1)
        {
            return false;
        }

        var ch = typed[0];
        var text = CaretLineText;
        var next = _caretColumn < text.Length ? text[_caretColumn] : '\0';
        var previous = _caretColumn > 0 && _caretColumn <= text.Length ? text[_caretColumn - 1] : '\0';
        var isQuote = ch is '"' or '\'' or '`';

        // Step over a closer that is already there.
        if (!HasSelection && AUTO_CLOSERS.Contains(ch) && next == ch && (!isQuote || previous != '\\'))
        {
            MoveCaret((_caretLine, _caretColumn + 1), extend: false);
            return true;
        }

        var openIndex = AUTO_OPENERS.IndexOf(ch);
        if (openIndex < 0)
        {
            return false;
        }

        var close = AUTO_CLOSERS[openIndex];
        if (HasSelection)
        {
            var (startLine, startCol, endLine, endCol) = NormalisedSelection();
            if (startLine != endLine)
            {
                return false;   // a multi-line selection is replaced as usual
            }

            var selected = text.Substring(startCol, endCol - startCol);
            InsertText(ch + selected + close);
            _anchorLine = _caretLine;
            _anchorColumn = startCol + 1;
            _caretColumn = startCol + 1 + selected.Length;
            InvalidateVisual();
            return true;
        }

        if (isQuote && (char.IsLetterOrDigit(previous) || previous == ch))
        {
            return false;
        }

        if (next != '\0' && !char.IsWhiteSpace(next) && !AUTO_CLOSERS.Contains(next) && next != ',' && next != ';')
        {
            return false;
        }

        InsertText(string.Concat(ch, close));
        MoveCaret((_caretLine, _caretColumn - 1), extend: false);
        return true;
    }

    private enum TypingKind
    {
        None,
        Insert,
        Backspace
    }

    /// <summary>How long a pause may be before the next keystroke starts a new undo step.</summary>
    private static readonly TimeSpan _typingPause = TimeSpan.FromSeconds(1.5);

    private TypingKind _typingKind;
    private long _typingLine = -1;
    private int _typingColumn = -1;
    private DateTime _typingAt;
    private char _typingLastChar;

    /// <summary>
    /// Before a keystroke edit: tells the document it is typing, and whether it continues the run before it (same kind, caret
    /// where the last keystroke left it, no long pause, and not a new word starting after a space).
    /// </summary>
    private void MarkTyping(TypingKind kind, string? text)
    {
        if (_document is not InMemoryDocument memory || HasSelection || (text != null && (text.Length != 1 || text[0] == '\n')))
        {
            _typingKind = TypingKind.None;
            return;
        }

        var continues = kind == _typingKind
            && _caretLine == _typingLine && _caretColumn == _typingColumn
            && DateTime.UtcNow - _typingAt < _typingPause
            && !(text != null && !char.IsWhiteSpace(text[0]) && char.IsWhiteSpace(_typingLastChar));
        memory.MarkNextEditAsTyping(continues);
    }

    private void NoteTyped(TypingKind kind, string? text)
    {
        (_document as InMemoryDocument)?.ClearTypingMark();
        _typingKind = kind;
        _typingLine = _caretLine;
        _typingColumn = _caretColumn;
        _typingAt = DateTime.UtcNow;
        _typingLastChar = text is { Length: > 0 } ? text[^1] : '\0';
    }

    private void UndoOrRedo(bool redo)
    {
        _typingKind = TypingKind.None;
        if (_document == null || !(redo ? _document.CanRedo : _document.CanUndo))
        {
            return;
        }

        if (redo)
        {
            _document.Redo();
        }
        else
        {
            _document.Undo();
        }

        if (_document is InMemoryDocument { LastChangeTouchedText: false })
        {
            AfterFunctionChange();
            return;
        }

        AfterExternalMutation();
    }

    /// <summary>Re-reads the document after its content changed under the caret (an in-place save).</summary>
    public void Refresh()
    {
        _folds.Clear();
        if (_document != null)
        {
            _caretLine = Clamp(_caretLine, 0, Math.Max(0, _document.LineCount - 1));
            _caretColumn = Math.Clamp(_caretColumn, 0, _document.GetLineLength(_caretLine));
            _anchorLine = _caretLine;
            _anchorColumn = _caretColumn;
        }

        _highlighter?.InvalidateFrom(0);
        RecomputeGutter();
        InvalidateVisual();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Scrolls so the given line is the first visible one.</summary>
    public void ScrollToLine(long line)
    {
        _firstVisibleLine = Clamp(line, 0, MaxFirstLine());
        InvalidateVisual();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// Puts the caret at a document position and the given document line at the top, without the usual caret reveal,
    /// so Back returns to the view the user left rather than to one scrolled around the caret. Both are clamped.
    /// </summary>
    /// <remarks>A line inside a fold maps to the fold's header. The vertical offset does not depend on the viewport, so
    /// this works before the first layout too; the pending reveal is cancelled so the first render does not undo it.</remarks>
    public void RestoreView(long caretLine, int caretColumn, long firstDocumentLine)
    {
        if (_document == null)
        {
            return;
        }

        var lastLine = Math.Max(0, _document.LineCount - 1);
        _caretLine = Clamp(caretLine, 0, lastLine);
        _caretColumn = Math.Clamp(caretColumn, 0, _document.GetLineLength(_caretLine));
        _anchorLine = _caretLine;
        _anchorColumn = _caretColumn;
        _pendingCaretReveal = false;
        _firstVisibleLine = Clamp(DocToDisplay(Clamp(firstDocumentLine, 0, lastLine)), 0, MaxFirstLine());
        _horizontalOffset = 0;
        RestartCaret();
        CaretMoved?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Places the caret, clears the selection, brings it into view and takes focus.</summary>
    public void MoveCaretTo(long line, int column)
    {
        if (_document == null)
        {
            return;
        }

        _caretLine = Clamp(line, 0, Math.Max(0, _document.LineCount - 1));
        _caretColumn = Math.Clamp(column, 0, _document.GetLineLength(_caretLine));
        _anchorLine = _caretLine;
        _anchorColumn = _caretColumn;
        EnsureCaretVisible();
        Focus();
        RestartCaret();
        CaretMoved?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    // --- public verbs (the host's menu/toolbar drive these) ---------------

    /// <summary>Inserts text at the caret, replacing any selection. One undo step.</summary>
    public void Insert(string text) => InsertText(text);

    /// <summary>
    /// Inserts text as one undo step whose undo and redo also run the given side effects, so an action
    /// bundled with the insert (moving a quick note into the text) reverses and replays together with it.
    /// In-memory notes only; a huge file can't carry the bundled action, so it falls back to a plain insert.
    /// </summary>
    public void InsertWithUndoHook(string text, Action onUndo, Action onRedo)
    {
        if (_document is not InMemoryDocument memory)
        {
            InsertText(text);
            return;
        }

        DeleteSelectionIfAny();
        var (line, column) = memory.InsertText(_caretLine, _caretColumn, text, onUndo, onRedo);
        _caretLine = _anchorLine = line;
        _caretColumn = _anchorColumn = column;
        AfterMutation();
    }

    /// <summary>Replaces the current selection (or inserts at the caret when there is none).</summary>
    public void ReplaceSelection(string text) => InsertText(text);

    /// <summary>Undoes the last edit.</summary>
    public void Undo() => UndoOrRedo(redo: false);

    /// <summary>Redoes the last undone edit.</summary>
    public void Redo() => UndoOrRedo(redo: true);

    /// <summary>Copies the selection, then deletes it.</summary>
    public void Cut() => _ = CopyAsync(cut: true);

    /// <summary>Copies the selection to the clipboard.</summary>
    public void Copy() => _ = CopyAsync(cut: false);

    /// <summary>Pastes clipboard text at the caret.</summary>
    public void Paste() => _ = PasteAsync();

    /// <summary>Indents the lines the selection touches.</summary>
    public void Indent() => IndentSelection(outdent: false);

    /// <summary>Outdents the lines the selection touches.</summary>
    public void Outdent() => IndentSelection(outdent: true);

    /// <summary>Sets the selection from an anchor to a caret, brings the caret into view and focuses.</summary>
    public void SetSelection(long anchorLine, int anchorColumn, long caretLine, int caretColumn)
    {
        if (_document == null)
        {
            return;
        }

        _anchorLine = Clamp(anchorLine, 0, Math.Max(0, _document.LineCount - 1));
        _anchorColumn = Math.Clamp(anchorColumn, 0, _document.GetLineLength(_anchorLine));
        _caretLine = Clamp(caretLine, 0, Math.Max(0, _document.LineCount - 1));
        _caretColumn = Math.Clamp(caretColumn, 0, _document.GetLineLength(_caretLine));
        EnsureCaretVisible();
        RestartCaret();
        CaretMoved?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    /// <summary>Selects whole lines from <paramref name="startLine"/> through <paramref name="endLine"/>.</summary>
    public void SelectLineRange(long startLine, long endLine)
    {
        if (_document == null)
        {
            return;
        }

        endLine = Clamp(endLine, 0, Math.Max(0, _document.LineCount - 1));
        SetSelection(startLine, 0, endLine, _document.GetLineLength(endLine));
    }

    /// <summary>The selected text, or null if it would exceed <paramref name="maxChars"/>.</summary>
    public string? GetSelectedText(int maxChars)
    {
        if (!HasSelection || _document == null)
        {
            return string.Empty;
        }

        var (sl, sc, el, ec) = NormalisedSelection();
        return _document.GetTextRange(sl, sc, el, ec, maxChars);
    }

    /// <summary>Maps a point in the control to the nearest (line, column).</summary>
    public (long Line, int Column) PositionFromPoint(Point point) => PointToPosition(point);

    // --- whole-line verbs (thin wrappers over LineOps, with the editor's own refresh) -------

    /// <summary>Moves the lines the selection touches up or down one line, keeping them selected.</summary>
    public void MoveSelectedLines(bool up)
    {
        if (_document == null)
        {
            return;
        }

        var (start, end) = SelectedLineRange;
        var (newStart, newEnd) = LineOps.MoveLines(_document, start, end, up);
        AfterStructuralEdit(newStart, 0, newEnd, _document.GetLineLength(newEnd));
    }

    /// <summary>Copies the selected lines directly below and selects the copy.</summary>
    public void DuplicateSelectedLines()
    {
        if (_document == null)
        {
            return;
        }

        var (start, end) = SelectedLineRange;
        var (copyStart, copyEnd) = LineOps.DuplicateLines(_document, start, end);
        AfterStructuralEdit(copyStart, 0, copyEnd, _document.GetLineLength(copyEnd));
    }

    /// <summary>Deletes the selected lines and puts the caret where they were.</summary>
    public void DeleteSelectedLines()
    {
        if (_document == null)
        {
            return;
        }

        var (start, end) = SelectedLineRange;
        var caret = LineOps.DeleteLines(_document, start, end);
        AfterStructuralEdit(caret, 0, caret, 0);
    }

    /// <summary>Joins the selected lines (or the caret line with the next) with one space.</summary>
    public void JoinSelectedLines()
    {
        if (_document == null)
        {
            return;
        }

        var (start, end) = SelectedLineRange;
        LineOps.JoinLines(_document, start, end);
        AfterStructuralEdit(start, 0, start, _document.GetLineLength(start));
    }

    /// <summary>Sorts the selected lines (or the whole document when one line is selected).</summary>
    public void SortSelectedLines()
    {
        if (_document == null)
        {
            return;
        }

        var (start, end) = SelectedLineRange;
        LineOps.SortLines(_document, start, end);
        AfterStructuralEdit(_anchorLine, _anchorColumn, _caretLine, _caretColumn);
    }

    /// <summary>Drops repeated lines from the selection (or the whole document when one line is selected).</summary>
    public int RemoveDuplicateSelectedLines()
    {
        if (_document == null)
        {
            return 0;
        }

        var (start, end) = SelectedLineRange;
        var removed = LineOps.RemoveDuplicateLines(_document, start, end);
        if (removed > 0)
        {
            var caretLine = Math.Min(_caretLine, _document.LineCount - 1);
            AfterStructuralEdit(caretLine, 0, caretLine, 0);
        }

        return removed;
    }

    /// <summary>Removes trailing whitespace from every line.</summary>
    public void TrimTrailingWhitespace()
    {
        if (_document == null)
        {
            return;
        }

        LineOps.TrimTrailingWhitespace(_document);
        AfterStructuralEdit(_anchorLine, _anchorColumn, _caretLine, _caretColumn);
    }

    /// <summary>Toggles a line-comment prefix on the selected lines.</summary>
    public void ToggleLineComment(string prefix)
    {
        if (_document == null)
        {
            return;
        }

        var (start, end) = SelectedLineRange;
        LineOps.ToggleLinePrefix(_document, start, end, prefix);
        AfterStructuralEdit(start, 0, end, _document.GetLineLength(end));
    }

    /// <summary>Rewrites the selection (or the word at the caret) in the given case.</summary>
    public void ChangeSelectionCase(LineOps.CaseMode mode)
    {
        if (_document == null)
        {
            return;
        }

        if (HasSelection)
        {
            var text = GetSelectedText(COPY_CHAR_LIMIT);
            if (text != null)
            {
                InsertText(LineOps.ChangeCase(text, mode));
            }

            return;
        }

        var lineText = _document.GetLine(_caretLine);
        var (start, length) = LineOps.WordAt(lineText, _caretColumn);
        if (length == 0)
        {
            return;
        }

        var word = lineText.Substring(start, length);
        _anchorLine = _caretLine;
        _anchorColumn = start;
        _caretColumn = start + length;
        InsertText(LineOps.ChangeCase(word, mode));
    }

    /// <summary>The half-open range of the word the column sits in or beside; empty when there is no word.</summary>
    internal static (int Start, int End) WordBoundsAt(string line, int column)
    {
        static bool IsWord(char c) => char.IsLetterOrDigit(c) || c == '_';

        var start = Math.Clamp(column, 0, line.Length);
        var end = start;
        while (start > 0 && IsWord(line[start - 1]))
        {
            start--;
        }

        while (end < line.Length && IsWord(line[end]))
        {
            end++;
        }

        return (start, end);
    }

    /// <summary>Renames <c>[oldName]</c> attachment links to <c>[newName]</c>. Returns how many changed.</summary>
    public int RenameAttachmentLinks(string oldName, string newName)
    {
        if (_document == null)
        {
            return 0;
        }

        var count = LineOps.RenameLinks(_document, oldName, newName);
        if (count > 0)
        {
            AfterStructuralEdit(_anchorLine, _anchorColumn, _caretLine, _caretColumn);
        }

        return count;
    }

    /// <summary>Repaints and reports an edit made straight on the document, placing the selection.</summary>
    private void AfterStructuralEdit(long anchorLine, int anchorColumn, long caretLine, int caretColumn)
    {
        if (_document != null)
        {
            _anchorLine = Clamp(anchorLine, 0, Math.Max(0, _document.LineCount - 1));
            _anchorColumn = Math.Clamp(anchorColumn, 0, _document.GetLineLength(_anchorLine));
            _caretLine = Clamp(caretLine, 0, Math.Max(0, _document.LineCount - 1));
            _caretColumn = Math.Clamp(caretColumn, 0, _document.GetLineLength(_caretLine));
        }

        _highlighter?.InvalidateFrom(0);
        RecomputeGutter();
        EnsureCaretVisible();
        RestartCaret();
        Edited?.Invoke(this, EventArgs.Empty);
        CaretMoved?.Invoke(this, EventArgs.Empty);
        ViewChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    private void MeasureFont()
    {
        if (!string.Equals(_typeface.FontFamily.Name, NotPad.Services.EditorLook.FontFamily, StringComparison.Ordinal))
        {
            _typeface = new Typeface(new FontFamily(NotPad.Services.EditorLook.FontFamily));
            _glyphCache = null;
        }

        var probe = new FormattedText("0000000000", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _typeface, _fontSize, Brushes.White);
        _charWidth = probe.Width / 10.0;
        _lineHeight = Math.Ceiling(probe.Height * NotPad.Services.EditorLook.LineSpacing);
        _textTop = Math.Floor((_lineHeight - probe.Height) / 2);
        _baseline = probe.Baseline;
        _textHeight = probe.Height;
        _layoutVersion++;
        _fontMetrics.Clear();
        _rowPrefix = null;
    }

    /// <summary>Cells a tab character spans up to: the indent size, so tab-indented files line up like space-indented ones.</summary>
    private static int TabCells => NotPad.Services.EditorLook.IndentSize;

    /// <summary>A line's text with its fonts: what every horizontal measurement needs.</summary>
    private readonly record struct LineView(string Text, LineFormat? Format);

    /// <summary>One stretch of a line in a single font, drawn as one piece at <c>X</c> (pixels from the text's start).</summary>
    private readonly record struct StyledSegment(int Start, int End, Typeface Typeface, double Size, double X);

    /// <summary>
    /// A line with fonts, measured: the x of every column (pixels from the text's start), its pieces, the row height
    /// that fits its largest font, and where its baseline sits in the row.
    /// </summary>
    private sealed record StyledLayout(string Text, int Version, double[] X, StyledSegment[] Segments, double Height, double BaselineY);

    private LineView View(long line) => _document == null || _document.LineCount == 0
        ? new LineView(string.Empty, null)
        : new LineView(_document.GetLine(line), (_document as InMemoryDocument)?.GetFormat(line));

    private LineView CaretView => View(_caretLine);

    /// <summary>True when some line of the note has a font, so rows can differ in height.</summary>
    private bool HasStyledLines => _document is InMemoryDocument { HasFormats: true };

    /// <summary>The on-screen cell of <paramref name="column"/>: a fractional count of editor-font character widths.</summary>
    private double CellOf(LineView view, int column)
    {
        if (view.Format == null)
        {
            return PlainCellOf(view.Text, column);
        }

        var x = LayoutOf(view).X;
        var end = Math.Clamp(column, 0, view.Text.Length);
        return (x[end] / _charWidth) + (column - end);
    }

    /// <summary>The column nearest <paramref name="cell"/> (or at/left of it with <paramref name="floor"/>).</summary>
    private int ColumnAtCell(LineView view, double cell, bool floor = false)
    {
        if (view.Format == null)
        {
            return PlainColumnAtCell(view.Text, cell, floor);
        }

        var x = LayoutOf(view).X;
        var target = cell * _charWidth;
        var lo = 0;
        var hi = view.Text.Length;
        while (lo < hi)
        {
            var mid = (lo + hi + 1) / 2;
            if (x[mid] <= target)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        if (floor || lo >= view.Text.Length)
        {
            return lo;
        }

        return target - x[lo] < x[lo + 1] - target ? lo : lo + 1;
    }

    /// <summary>The font's typeface and pixel size: an unset family is the editor's, sizes scale with the zoom.</summary>
    private (Typeface Typeface, double Size) Resolve(FontSpec font)
    {
        var typeface = _typeface;
        if (!string.IsNullOrEmpty(font.Family) && !_typefaces.TryGetValue(font.Family, out typeface))
        {
            typeface = new Typeface(new FontFamily(font.Family));
            _typefaces[font.Family] = typeface;
        }

        var size = font.Size is { } points ? points / AppConstants.DEFAULT_EDITOR_FONT_SIZE * _fontSize : _fontSize;
        return (typeface, size);
    }

    private (double Baseline, double Height) MetricsOf(Typeface typeface, double size)
    {
        if (!_fontMetrics.TryGetValue((typeface, size), out var metrics))
        {
            var probe = new FormattedText("0", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, size, Brushes.White);
            metrics = (probe.Baseline, probe.Height);
            _fontMetrics[(typeface, size)] = metrics;
        }

        return metrics;
    }

    /// <summary>Segments longer than this are measured as evenly spaced, so a huge styled line never costs quadratic time.</summary>
    private const int MAX_MEASURED_SEGMENT = 4000;

    /// <summary>Measures a line with fonts (cached per format, text and editor metrics).</summary>
    private StyledLayout LayoutOf(LineView view)
    {
        var format = view.Format!;
        var text = view.Text;
        if (_styledLayouts.TryGetValue(format, out var cached) && cached.Version == _layoutVersion
            && (ReferenceEquals(cached.Text, text) || string.Equals(cached.Text, text, StringComparison.Ordinal)))
        {
            return cached;
        }

        var x = new double[text.Length + 1];
        var segments = new List<StyledSegment>();
        var ascent = _baseline;
        var descent = _textHeight - _baseline;

        // The line's own font sets the row even with no text on it, so an empty heading line is already tall.
        var (lineTypeface, lineSize) = Resolve(format.Line);
        var lineMetrics = MetricsOf(lineTypeface, lineSize);
        ascent = Math.Max(ascent, lineMetrics.Baseline);
        descent = Math.Max(descent, lineMetrics.Height - lineMetrics.Baseline);

        var at = 0.0;
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '\t')
            {
                var stop = TabCells * _charWidth;
                at = (Math.Floor((at / stop) + 1e-9) + 1) * stop;
                x[++i] = at;
                continue;
            }

            var font = format.At(i);
            var end = i + 1;
            while (end < text.Length && text[end] != '\t' && format.At(end) == font)
            {
                end++;
            }

            var (typeface, size) = Resolve(font);
            using (var layout = new TextLayout(text.Substring(i, end - i), typeface, size, null))
            {
                var width = layout.WidthIncludingTrailingWhitespace;
                for (var k = i + 1; k < end; k++)
                {
                    x[k] = end - i > MAX_MEASURED_SEGMENT
                        ? at + (width * (k - i) / (end - i))
                        : at + layout.HitTestTextPosition(k - i).X;
                }

                x[end] = at + width;
            }

            var metrics = MetricsOf(typeface, size);
            ascent = Math.Max(ascent, metrics.Baseline);
            descent = Math.Max(descent, metrics.Height - metrics.Baseline);
            segments.Add(new StyledSegment(i, end, typeface, size, at));
            at = x[end];
            i = end;
        }

        var content = ascent + descent;
        var height = Math.Max(_lineHeight, Math.Ceiling(content * NotPad.Services.EditorLook.LineSpacing));
        var result = new StyledLayout(text, _layoutVersion, x, [.. segments], height, Math.Floor((height - content) / 2) + ascent);
        _styledLayouts.AddOrUpdate(format, result);
        return result;
    }

    /// <summary>The height of a document line's rows: the editor's, or taller for a line with a bigger font.</summary>
    private double RowHeightOfDoc(long docLine)
    {
        if (_document is InMemoryDocument { HasFormats: true } memory && memory.GetFormat(docLine) is { } format)
        {
            return LayoutOf(new LineView(memory.GetLine(docLine), format)).Height;
        }

        return _lineHeight;
    }

    /// <summary>The display row at <paramref name="y"/> (control coordinates); not clamped to the document.</summary>
    private long DisplayAtY(double y)
    {
        if (!HasStyledLines || y <= 0)
        {
            return _firstVisibleLine + (long)(y / _lineHeight);
        }

        var count = VisibleLineCount;
        var display = _firstVisibleLine;
        var top = 0.0;
        while (true)
        {
            var height = display < count ? RowHeightOfDoc(DisplayToDoc(display)) : _lineHeight;
            if (y < top + height)
            {
                return display;
            }

            top += height;
            display++;
        }
    }

    /// <summary>The top of display row <paramref name="display"/> in the view, or null when it is not on screen.</summary>
    private double? TopOfDisplay(long display)
    {
        if (display < _firstVisibleLine)
        {
            return null;
        }

        if (!HasStyledLines)
        {
            var plainTop = (display - _firstVisibleLine) * _lineHeight;
            return plainTop < Bounds.Height ? plainTop : null;
        }

        var top = 0.0;
        for (var row = _firstVisibleLine; row < display; row++)
        {
            top += RowHeightOfDoc(DisplayToDoc(row));
            if (top >= Bounds.Height)
            {
                return null;
            }
        }

        return top;
    }

    /// <summary>
    /// The cells of a plain line worth drawing: all of them for an ordinary line, and for a very long one only those
    /// between the gutter and the right edge (with a margin), given where the row is drawn and how far it is shifted.
    /// </summary>
    private (int Start, int End) VisibleCellWindow(int cells, double textLeft, double shiftX)
    {
        if (cells <= LONG_LINE_DRAW_CELLS || _charWidth <= 0)
        {
            return (0, cells);
        }

        var first = (int)Math.Floor((_gutterWidth - textLeft + shiftX) / _charWidth) - LONG_LINE_DRAW_MARGIN_CELLS;
        var last = (int)Math.Ceiling((Bounds.Width - textLeft + shiftX) / _charWidth) + LONG_LINE_DRAW_MARGIN_CELLS;
        var start = Math.Clamp(first, 0, cells);
        return (start, Math.Clamp(last, start, cells));
    }

    /// <summary>The on-screen cell of <paramref name="column"/> in plain <paramref name="text"/>: tabs advance to the next tab stop.</summary>
    private static int PlainCellOf(string text, int column)
    {
        var end = Math.Min(column, text.Length);
        if (text.IndexOf('\t', 0, end) < 0)
        {
            return column;
        }

        var cell = 0;
        for (var i = 0; i < end; i++)
        {
            cell = text[i] == '\t' ? cell + TabCells - (cell % TabCells) : cell + 1;
        }

        return cell + (column - end);
    }

    /// <summary>The column whose cell is nearest <paramref name="cell"/> (or at/left of it with <paramref name="floor"/>), plain text.</summary>
    private static int PlainColumnAtCell(string text, double cell, bool floor = false)
    {
        if (text.IndexOf('\t') < 0)
        {
            var plain = floor ? (int)Math.Floor(cell) : (int)Math.Round(cell);
            return Math.Clamp(plain, 0, text.Length);
        }

        var at = 0;
        for (var i = 0; i < text.Length; i++)
        {
            var next = text[i] == '\t' ? at + TabCells - (at % TabCells) : at + 1;
            if (cell < next)
            {
                return floor || cell < (at + next) / 2.0 ? i : i + 1;
            }

            at = next;
        }

        return text.Length;
    }

    /// <summary>The line as drawn: tabs become spaces to their tab stop, so string index = cell.</summary>
    private static string ExpandTabs(string text)
    {
        if (text.IndexOf('\t') < 0)
        {
            return text;
        }

        var builder = new StringBuilder(text.Length + 16);
        foreach (var ch in text)
        {
            if (ch == '\t')
            {
                builder.Append(' ', TabCells - (builder.Length % TabCells));
            }
            else
            {
                builder.Append(ch);
            }
        }

        return builder.ToString();
    }

    /// <summary>The caret line's text, for cell maths; empty without a document.</summary>
    private string CaretLineText => _document == null || _document.LineCount == 0 ? string.Empty : _document.GetLine(_caretLine);

    private void OnEditorLookChanged(object? sender, EventArgs e)
    {
        MeasureFont();
        RecomputeGutter();
        EnsureCaretVisible();
        InvalidateVisual();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>
    /// The gutter is the line numbers, then the function column. The column lives inside <see cref="_gutterWidth"/>, so
    /// everything that measures from the gutter's edge (hit-testing, the caret, scrolling) stays right without knowing it.
    /// </summary>
    private void RecomputeGutter()
    {
        _rowPrefix = null;
        if (_showLineNumbers)
        {
            var digits = Math.Max(2, (_document?.LineCount ?? 0).ToString(CultureInfo.InvariantCulture).Length);
            _numbersWidth = digits * _charWidth + GUTTER_GAP * 2;
        }
        else
        {
            _numbersWidth = 0;
        }

        // The fold arrows sit in their own margin at the far left, inside the numbers' width.
        _foldMarginWidth = _document is InMemoryDocument ? Math.Ceiling(_fontSize * FOLD_MARGIN_EM) : 0;
        _numbersWidth += _foldMarginWidth;

        _functionColumnWidth = IsFunctionColumnVisible ? Math.Ceiling(_fontSize * FUNCTION_COLUMN_WIDTH_EM) : 0;
        _functionStripWidth = IsFunctionColumnCollapsed ? FUNCTION_STRIP_WIDTH : 0;
        var width = _numbersWidth + _functionColumnWidth + _functionStripWidth;
        _gutterWidth = width > 0 ? width : TEXT_PADDING;
    }

    public override void Render(DrawingContext context)
    {
        var background = ResolveBrush("EditorBackgroundBrush", Color.FromRgb(0x1e, 0x1e, 0x1e));
        var foreground = ResolveBrush("EditorForegroundBrush", Colors.Gainsboro);
        var lineNumberBrush = ResolveBrush("LineNumberBrush", Color.FromRgb(0x80, 0x80, 0x80));
        var selectionBrush = ResolveBrush("EditorSelectionBrush", Color.FromArgb(0x66, 0x3a, 0x6e, 0xa5));
        var gutterBackground = ResolveBrush("PanelBackgroundBrush", Color.FromRgb(0x25, 0x25, 0x25));
        var markBrush = ResolveBrush("FaintForegroundBrush", Color.FromRgb(0x5C, 0x62, 0x70));
        IBrush[]? functionTextBrushes = null;
        var glyphs = IsFunctionColumnVisible && _document is InMemoryDocument { FunctionCount: > 0 }
            ? FunctionGlyphs(gutterBackground)
            : null;

        context.FillRectangle(background, new Rect(Bounds.Size));
        context.FillRectangle(gutterBackground, new Rect(0, 0, _gutterWidth, Bounds.Height));
        var placeholderPen = DrawFunctionColumnChrome(context, markBrush);

        if (_document == null || _document.LineCount == 0)
        {
            DrawCaretIfEmpty(context, foreground);
            return;
        }

        // A caret restore that arrived before the control had a size gets its scroll now, with the real
        // viewport in hand, so the note opens showing its content rather than a scrolled-off sliver.
        // The offsets move now so this frame draws the caret's lines, but ViewChanged is posted: its listeners (the
        // scroll bar) change properties, and invalidating a visual inside the render pass throws.
        if (_pendingCaretReveal && Bounds.Width > 0 && Bounds.Height > 0)
        {
            _pendingCaretReveal = false;
            ScrollCaretIntoView();
            Dispatcher.UIThread.Post(() => ViewChanged?.Invoke(this, EventArgs.Empty));
        }

        var textLeft = _gutterWidth + TEXT_PADDING - _horizontalOffset;
        var visible = ViewportLines + 1;
        var (selStartLine, selStartCol, selEndLine, selEndCol) = NormalisedSelection();
        var hasSelection = selStartLine != selEndLine || selStartCol != selEndCol;
        var bracketPair = hasSelection ? null : FindBracketPair();
        var bracketPen = bracketPair == null ? null : new Pen(lineNumberBrush, 1);

        // The first visible line is a display index; map it to a document line, then walk visible lines
        // (skipping collapsed regions) as we draw down the viewport.
        var firstDoc = DisplayToDoc(_firstVisibleLine);

        // Tokenise the visible lines once, so each is drawn with syntax colours from the cache below.
        var lastVisible = Math.Min(firstDoc + visible, _document.LineCount - 1);
        _highlighter?.EnsureRange(firstDoc, lastVisible, _document.GetLine);

        // Squiggles: in-memory notes only, never a huge file, and only once the dictionary is ready.
        var spellOn = _spell is { IsReady: true } && _document is InMemoryDocument;

        var docLine = firstDoc;
        var subStart = RowWithinLine(_firstVisibleLine, firstDoc);
        var rowTop = 0.0;
        while (rowTop < Bounds.Height)
        {
            var lineIndex = docLine;
            if (lineIndex >= _document.LineCount)
            {
                break;
            }

            var view = View(lineIndex);
            var styled = view.Format != null ? LayoutOf(view) : null;
            var rowHeight = styled?.Height ?? _lineHeight;
            var rowStarts = RowStarts(view);
            for (var sub = Math.Min(subStart, rowStarts.Length - 1); sub < rowStarts.Length && rowTop < Bounds.Height; sub++, rowTop += rowHeight)
            {
            var y = rowTop + _textTop;
            var text = view.Text;
            var firstRowOfLine = sub == 0;

            // Gutter text sits on the line's baseline, which a bigger font on the line moves down.
            double GutterY(FormattedText gutterText) => styled == null ? y : rowTop + styled.BaselineY - gutterText.Baseline;

            // A wrapped row is the line's text viewed through a window: shifted left by the row's start, clipped at its end.
            var shiftX = IsWrapping ? CellOf(view, rowStarts[sub]) * _charWidth : 0;
            var rowRight = IsWrapping && sub + 1 < rowStarts.Length
                ? textLeft + ((CellOf(view, rowStarts[sub + 1]) - CellOf(view, rowStarts[sub])) * _charWidth)
                : Bounds.Width;
            var foldEnd = FoldEndAt(lineIndex);

            // The caret's line gets a faint band (not while selecting, where the selection says enough).
            if (NotPad.Services.EditorLook.HighlightCurrentLine && !hasSelection && lineIndex == _caretLine)
            {
                context.FillRectangle(CurrentLineBrush(), new Rect(_gutterWidth, rowTop, Math.Max(0, Bounds.Width - _gutterWidth), rowHeight));
            }

            // Fold arrows: a right arrow on a collapsed region (click opens it), a down arrow on the first line of a
            // multi-line selection (click collapses it).
            if (_foldMarginWidth > 0 && firstRowOfLine)
            {
                var arrow = foldEnd >= 0 ? FOLD_COLLAPSED_ARROW
                    : hasSelection && lineIndex == selStartLine && selEndLine > selStartLine ? FOLD_OPEN_ARROW
                    : null;
                if (arrow != null)
                {
                    var arrowText = new FormattedText(arrow, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _typeface, _fontSize, foldEnd >= 0 ? foreground : lineNumberBrush);
                    context.DrawText(arrowText, new Point((_foldMarginWidth - arrowText.Width) / 2, GutterY(arrowText)));
                }
            }

            DrawingContext.PushedState? rowClip = IsWrapping ? context.PushClip(new Rect(textLeft, rowTop, Math.Max(0, rowRight - textLeft), rowHeight)) : null;
            DrawingContext.PushedState? rowShift = IsWrapping ? context.PushTransform(Matrix.CreateTranslation(-shiftX, 0)) : null;
            if (hasSelection && lineIndex >= selStartLine && lineIndex <= selEndLine)
            {
                var from = lineIndex == selStartLine ? selStartCol : 0;
                var to = lineIndex == selEndLine ? selEndCol : text.Length;
                var extendNewline = lineIndex < selEndLine ? 0.4 : 0.0;   // show the line break as selected
                var x0 = textLeft + CellOf(view, from) * _charWidth;
                var width = (CellOf(view, to) - CellOf(view, from) + extendNewline) * _charWidth;
                context.FillRectangle(selectionBrush, new Rect(x0, rowTop, Math.Max(width, 1), rowHeight));
            }

            // The bracket at the caret and its partner get a thin box.
            if (bracketPair is { } pair)
            {
                foreach (var (bracketLine, bracketColumn) in new[] { pair.Open, pair.Close })
                {
                    if (bracketLine == lineIndex)
                    {
                        var bx = textLeft + CellOf(view, bracketColumn) * _charWidth;
                        var bw = (CellOf(view, bracketColumn + 1) - CellOf(view, bracketColumn)) * _charWidth;
                        context.DrawRectangle(null, bracketPen!, new Rect(bx + 0.5, rowTop + 0.5, Math.Max(1, bw - 1), rowHeight - 1));
                    }
                }
            }

            // "Find all": highlight every match of the search pattern on this visible line.
            if (_highlight != null && text.Length > 0)
            {
                DrawSearchHighlight(context, view, textLeft, rowTop, rowHeight);
            }

            rowShift?.Dispose();
            rowClip?.Dispose();

            if (_showLineNumbers && firstRowOfLine)
            {
                var number = new FormattedText((lineIndex + 1).ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _typeface, _fontSize, lineNumberBrush);
                context.DrawText(number, new Point(_numbersWidth - GUTTER_GAP - number.Width, GutterY(number)));
            }

            if (placeholderPen != null && firstRowOfLine && _document is InMemoryDocument memory)
            {
                var function = memory.GetFunction(lineIndex);
                if (_functionDragStart >= 0 && _functionDragEnd >= 0
                    && lineIndex >= Math.Min(_functionDragStart, _functionDragEnd) && lineIndex <= Math.Max(_functionDragStart, _functionDragEnd))
                {
                    context.FillRectangle(selectionBrush, new Rect(_numbersWidth, rowTop, _functionColumnWidth, rowHeight));
                }

                if (function == LineFunction.None || glyphs == null)
                {
                    // Every line shows the column is there: a faint hollow dot where a function would go.
                    var radius = Math.Max(1.5, _functionColumnWidth * PLACEHOLDER_RADIUS_SCALE);
                    context.DrawEllipse(null, placeholderPen, new Point(_numbersWidth + _functionColumnWidth / 2, rowTop + rowHeight / 2), radius, radius);
                }
                else
                {
                    DrawFunctionGlyph(context, function, rowTop + ((rowHeight - _lineHeight) / 2), glyphs);
                }
            }

            rowClip = IsWrapping ? context.PushClip(new Rect(textLeft, rowTop, Math.Max(0, rowRight - textLeft), rowHeight)) : null;
            rowShift = IsWrapping ? context.PushTransform(Matrix.CreateTranslation(-shiftX, 0)) : null;
            if (text.Length > 0)
            {
                // A line with a function carries that function's colour in its text, whether or not the column shows.
                var lineBrush = foreground;
                var lineFunction = _functionColumnEnabled && _document is InMemoryDocument functionDocument
                    ? functionDocument.GetFunction(lineIndex)
                    : LineFunction.None;
                if (lineFunction != LineFunction.None)
                {
                    functionTextBrushes ??= FunctionTextBrushes();
                    lineBrush = functionTextBrushes[(int)lineFunction];
                }

                // Colours and underlines, in document columns: syntax, then links over it.
                var spans = new List<(int Start, int Length, IBrush Brush, bool Underline)>();

                // Syntax colours for a code-language note (plain text notes have no highlighter).
                if (_highlighter != null)
                {
                    foreach (var run in _highlighter.Runs(lineIndex))
                    {
                        if (run.Start < text.Length)
                        {
                            spans.Add((run.Start, Math.Min(run.Length, text.Length - run.Start), SyntaxBrush(run.Color), false));
                        }
                    }
                }

                // A [name] that points at a real attachment is drawn as a link.
                if (_isAttachmentName != null)
                {
                    foreach (var (start, length, name) in AttachmentLink.Scan(text))
                    {
                        if (start < text.Length && _isAttachmentName(name))
                        {
                            spans.Add((start, Math.Min(length, text.Length - start), _linkBrush, true));
                        }
                    }
                }

                if (_openWebLink != null && text.Contains('.', StringComparison.Ordinal))
                {
                    foreach (var (start, length, _) in WebLink.Scan(text))
                    {
                        spans.Add((start, length, _linkBrush, true));
                    }
                }

                if (styled == null)
                {
                    var drawn = ExpandTabs(text);
                    var tabbed = !ReferenceEquals(drawn, text);

                    // The drawn string is in cells (tabs expanded), so a long line is cut to the cells on screen.
                    var (windowStart, windowEnd) = VisibleCellWindow(drawn.Length, textLeft, shiftX);
                    var shown = windowStart == 0 && windowEnd == drawn.Length ? drawn : drawn[windowStart..windowEnd];
                    var formatted = new FormattedText(shown, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _typeface, _fontSize, lineBrush);
                    if (lineFunction == LineFunction.Done)
                    {
                        formatted.SetTextDecorations(TextDecorations.Strikethrough);
                    }

                    foreach (var (start, length, brush, underline) in spans)
                    {
                        var spanStart = tabbed ? PlainCellOf(text, start) : start;
                        var spanEnd = tabbed ? PlainCellOf(text, start + length) : start + length;
                        var from = Math.Max(spanStart, windowStart) - windowStart;
                        var to = Math.Min(spanEnd, windowEnd) - windowStart;
                        if (to <= from)
                        {
                            continue;
                        }

                        formatted.SetForegroundBrush(brush, from, to - from);
                        if (underline)
                        {
                            formatted.SetTextDecorations(TextDecorations.Underline, from, to - from);
                        }
                    }

                    context.DrawText(formatted, new Point(textLeft + (windowStart * _charWidth), y));
                }
                else
                {
                    // A line with fonts is drawn piece by piece, each in its font, all on the line's baseline.
                    foreach (var segment in styled.Segments)
                    {
                        if (textLeft + segment.X > Bounds.Width + shiftX)
                        {
                            break;
                        }

                        var piece = new FormattedText(
                            text.Substring(segment.Start, segment.End - segment.Start),
                            CultureInfo.InvariantCulture,
                            FlowDirection.LeftToRight,
                            segment.Typeface,
                            segment.Size,
                            lineBrush);
                        if (lineFunction == LineFunction.Done)
                        {
                            piece.SetTextDecorations(TextDecorations.Strikethrough);
                        }

                        foreach (var (start, length, brush, underline) in spans)
                        {
                            var from = Math.Max(start, segment.Start);
                            var to = Math.Min(start + length, segment.End);
                            if (to > from)
                            {
                                piece.SetForegroundBrush(brush, from - segment.Start, to - from);
                                if (underline)
                                {
                                    piece.SetTextDecorations(TextDecorations.Underline, from - segment.Start, to - from);
                                }
                            }
                        }

                        context.DrawText(piece, new Point(textLeft + segment.X, rowTop + styled.BaselineY - piece.Baseline));
                    }
                }

                if (spellOn)
                {
                    DrawSpellingErrors(context, view, textLeft, rowTop, rowHeight, styled?.BaselineY ?? (_textTop + _baseline));
                }
            }

            // A collapsed region's header shows a marker and a count of the hidden lines.
            if (foldEnd >= 0)
            {
                var marker = string.Create(CultureInfo.InvariantCulture, $"  ▸ {foldEnd - lineIndex:N0} lines");
                var markerText = new FormattedText(marker, CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _typeface, _fontSize, markBrush);
                context.DrawText(markerText, new Point(textLeft + CellOf(view, text.Length) * _charWidth, GutterY(markerText)));
            }

            rowShift?.Dispose();
            rowClip?.Dispose();
            }

            subStart = 0;
            docLine = NextVisibleDoc(docLine);
        }

        DrawCaret(context, foreground, textLeft);
    }

    /// <summary>
    /// Draws what shows the function column is there: its border lines (the right one is the collapse edge) when shown,
    /// or the thin strip with a chevron when collapsed. Returns the pen for the per-line placeholder dots, or null when the
    /// column is not drawn.
    /// </summary>
    private Pen? DrawFunctionColumnChrome(DrawingContext context, IBrush markBrush)
    {
        if (IsFunctionColumnCollapsed)
        {
            var strip = new Rect(_numbersWidth, 0, _functionStripWidth, Bounds.Height);
            context.FillRectangle(new SolidColorBrush(Colors.Gray, 0.18), strip);
            context.DrawLine(new Pen(markBrush, 1), new Point(strip.Right - 0.5, 0), new Point(strip.Right - 0.5, Bounds.Height));
            var chevron = new FormattedText("›", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, _typeface, _fontSize, markBrush);
            context.DrawText(chevron, new Point(strip.X + (strip.Width - chevron.Width) / 2, 2));
            return null;
        }

        if (!IsFunctionColumnVisible)
        {
            return null;
        }

        var pen = new Pen(markBrush, 1);
        var left = _numbersWidth + 0.5;
        var right = _numbersWidth + _functionColumnWidth - 0.5;
        context.FillRectangle(new SolidColorBrush(Colors.Gray, 0.08), new Rect(_numbersWidth, 0, _functionColumnWidth, Bounds.Height));
        if (_numbersWidth > 0)
        {
            context.DrawLine(pen, new Point(left, 0), new Point(left, Bounds.Height));
        }

        context.DrawLine(pen, new Point(right, 0), new Point(right, Bounds.Height));
        return pen;
    }

    /// <summary>True over the collapsed strip, or over the shown column's right edge (its collapse handle).</summary>
    private bool IsOverFunctionToggle(Point point) =>
        (IsFunctionColumnCollapsed && point.X >= _numbersWidth && point.X < _numbersWidth + _functionStripWidth)
        || (IsFunctionColumnVisible && point.X >= _numbersWidth + _functionColumnWidth - FUNCTION_EDGE_WIDTH && point.X < _numbersWidth + _functionColumnWidth);

    /// <summary>The line under <paramref name="point"/> for a column drag, clamped to the document.</summary>
    private long FunctionDragLineAt(Point point)
    {
        if (_document == null || _document.LineCount == 0)
        {
            return -1;
        }

        var display = Math.Clamp(DisplayAtY(point.Y), 0, Math.Max(0, VisibleLineCount - 1));
        return DisplayToDoc(display);
    }

    /// <summary>
    /// The cached brushes, pens and diamond for the function glyphs, rebuilt when the theme or the glyph size changes.
    /// The brushes are the theme's, with the Dark theme's values as fallbacks.
    /// </summary>
    /// <summary>Each function's colour, index = function value; used for the glyphs and the line's text.</summary>
    private IBrush[] FunctionTextBrushes()
    {
        var brushes = new IBrush[(int)LineFunction.Note + 1];
        brushes[(int)LineFunction.ToDo] = ResolveBrush("FunctionToDoBrush", Color.FromRgb(0x5E, 0xA0, 0xFF));
        brushes[(int)LineFunction.InProgress] = ResolveBrush("FunctionInProgressBrush", Color.FromRgb(0xE2, 0xB9, 0x3B));
        brushes[(int)LineFunction.InReview] = ResolveBrush("FunctionInReviewBrush", Color.FromRgb(0xC5, 0x86, 0xC0));
        brushes[(int)LineFunction.Done] = ResolveBrush("FunctionDoneBrush", Color.FromRgb(0x4E, 0xC2, 0x7A));
        brushes[(int)LineFunction.Comment] = ResolveBrush("FunctionCommentBrush", Color.FromRgb(0x8A, 0x90, 0x9C));
        brushes[(int)LineFunction.Note] = ResolveBrush("FunctionNoteBrush", Color.FromRgb(0xE8, 0x8B, 0x4A));
        return brushes;
    }

    private FunctionGlyphCache FunctionGlyphs(IBrush columnBackground)
    {
        var size = Math.Min(_lineHeight, _functionColumnWidth) * FUNCTION_GLYPH_SCALE;
        if (_glyphCache is { } cached && cached.Size == size)
        {
            return cached;
        }

        var brushes = FunctionTextBrushes();

        var stroke = Math.Max(1, size / GLYPH_STROKE_DIVISOR);
        var pens = new IPen[brushes.Length];
        for (var i = 1; i < brushes.Length; i++)
        {
            pens[i] = new Pen(brushes[i], stroke);
        }

        // The check is cut out in the column's own colour, so it reads as a hole in the filled square.
        var checkPen = new Pen(columnBackground, Math.Max(MIN_CHECK_STROKE, size / CHECK_STROKE_DIVISOR));

        // Built once around (0, 0) and drawn under a translation.
        var diamond = new StreamGeometry();
        using (var figure = diamond.Open())
        {
            figure.BeginFigure(new Point(0, -size / 2), isFilled: false);
            figure.LineTo(new Point(size / 2, 0));
            figure.LineTo(new Point(0, size / 2));
            figure.LineTo(new Point(-size / 2, 0));
            figure.EndFigure(isClosed: true);
        }

        _glyphCache = new FunctionGlyphCache(size, brushes, pens, checkPen, diamond);
        return _glyphCache;
    }

    /// <summary>
    /// One function's glyph, centred in the column on the row at <paramref name="y"/>. Vector shapes, not font glyphs, so
    /// they look the same with any font: To do a hollow square, In progress half filled, In for review a diamond with a
    /// dot, Done a filled square with a check cut out in the column's colour, Comment two short bars.
    /// </summary>
    private void DrawFunctionGlyph(DrawingContext context, LineFunction function, double y, FunctionGlyphCache glyphs)
    {
        if (function == LineFunction.None || (int)function >= glyphs.Brushes.Length)
        {
            return;
        }

        var brush = glyphs.Brushes[(int)function];
        var pen = glyphs.Pens[(int)function];
        var size = glyphs.Size;
        var centreX = _numbersWidth + _functionColumnWidth / 2;
        var centreY = y + _lineHeight / 2;
        var box = new Rect(centreX - size / 2, centreY - size / 2, size, size);

        switch (function)
        {
            case LineFunction.ToDo:
                context.DrawRectangle(null, pen, box);
                break;
            case LineFunction.InProgress:
                context.FillRectangle(brush, new Rect(box.X, box.Y, box.Width / 2, box.Height));
                context.DrawRectangle(null, pen, box);
                break;
            case LineFunction.InReview:
                using (context.PushTransform(Matrix.CreateTranslation(centreX, centreY)))
                {
                    context.DrawGeometry(null, pen, glyphs.Diamond);
                }

                var dot = size / GLYPH_STROKE_DIVISOR;
                context.DrawEllipse(brush, null, new Point(centreX, centreY), dot, dot);
                break;
            case LineFunction.Done:
                context.FillRectangle(brush, box);
                var (leftX, leftY) = _checkPoints[0];
                var (bottomX, bottomY) = _checkPoints[1];
                var (rightX, rightY) = _checkPoints[2];
                var bottom = new Point(box.X + size * bottomX, box.Y + size * bottomY);
                context.DrawLine(glyphs.CheckPen, new Point(box.X + size * leftX, box.Y + size * leftY), bottom);
                context.DrawLine(glyphs.CheckPen, bottom, new Point(box.X + size * rightX, box.Y + size * rightY));
                break;
            case LineFunction.Note:
                context.DrawEllipse(brush, null, new Point(centreX, centreY), size / 2, size / 2);
                break;
            case LineFunction.Comment:
                var barHeight = Math.Max(1, size / CHECK_STROKE_DIVISOR);
                context.FillRectangle(brush, new Rect(box.X, centreY - size * COMMENT_BAR_OFFSET, size, barHeight));
                context.FillRectangle(brush, new Rect(box.X, centreY + size * COMMENT_BAR_OFFSET - barHeight, size * COMMENT_SHORT_BAR, barHeight));
                break;
        }
    }

    /// <summary>The function glyphs' drawing resources for one theme and glyph size; pen index = function value.</summary>
    private sealed record FunctionGlyphCache(double Size, IBrush[] Brushes, IPen[] Pens, IPen CheckPen, Geometry Diamond);

    private void DrawSearchHighlight(DrawingContext context, LineView view, double textLeft, double y, double rowHeight)
    {
        try
        {
            foreach (var hit in _highlight!.Matches(view.Text))
            {
                var hx = textLeft + CellOf(view, hit.Column) * _charWidth;
                var hw = (CellOf(view, hit.Column + hit.Length) - CellOf(view, hit.Column)) * _charWidth;
                context.FillRectangle(_searchHighlightBrush, new Rect(hx, y, hw, rowHeight));
            }
        }
        catch (RegexMatchTimeoutException)
        {
            // Drop the pattern so the next frame doesn't pay the timeout again; find next/previous still work.
            _highlight = null;
            Log?.Warn("HugeEditor - highlight stopped - Reason=timeout");
        }
    }

    /// <summary>Squiggles the misspelt words of one visible line, skipping any inside a web address or attachment link.</summary>
    private void DrawSpellingErrors(DrawingContext context, LineView view, double textLeft, double rowTop, double rowHeight, double baselineY)
    {
        var text = view.Text;
        var misspelt = MisspeltSpans(text);
        if (misspelt.Length == 0)
        {
            return;
        }

        var brush = ResolveBrush("SpellErrorBrush", Color.FromRgb(0xE5, 0x48, 0x4D));
        if (_spellPen == null || !ReferenceEquals(brush, _spellPenBrush))
        {
            _spellPenBrush = brush;
            _spellPen = new Pen(brush, SQUIGGLE_THICKNESS);
        }

        var links = LinkSpans(text);
        var waveY = rowTop + Math.Min(baselineY + SQUIGGLE_BELOW_BASELINE, rowHeight - SQUIGGLE_AMPLITUDE);
        foreach (var word in misspelt)
        {
            if (OverlapsAny(word, links))
            {
                continue;
            }

            var x0 = textLeft + CellOf(view, word.Start) * _charWidth;
            var x1 = textLeft + CellOf(view, word.Start + word.Length) * _charWidth;
            if (x1 < _gutterWidth || x0 > Bounds.Width)
            {
                continue;
            }

            var geometry = new StreamGeometry();
            using (var figure = geometry.Open())
            {
                figure.BeginFigure(new Point(x0, waveY), isFilled: false);
                var up = true;
                for (var x = x0 + SQUIGGLE_PERIOD / 2; x <= x1 + 0.01; x += SQUIGGLE_PERIOD / 2)
                {
                    figure.LineTo(new Point(x, waveY + (up ? -SQUIGGLE_AMPLITUDE : SQUIGGLE_AMPLITUDE)));
                    up = !up;
                }

                figure.EndFigure(isClosed: false);
            }

            context.DrawGeometry(null, _spellPen, geometry);
        }
    }

    /// <summary>The misspelt words of a line, from the LRU cache or by asking the checker (and caching the answer).</summary>
    private WordSpan[] MisspeltSpans(string text)
    {
        // Key on at most the checked prefix: hashing a megabyte-long line every frame would cost more than the check.
        var key = text.Length <= AppConstants.MAX_SPELL_LINE_CHARS ? text : text[..AppConstants.MAX_SPELL_LINE_CHARS];
        if (_spellCache.TryGetValue(key, out var node))
        {
            _spellLru.Remove(node);
            _spellLru.AddFirst(node);
            return node.Value.Misspelt;
        }

        List<WordSpan>? misspelt = null;
        foreach (var word in SpellingTokenizer.Scan(key, AppConstants.MAX_SPELL_LINE_CHARS))
        {
            if (!_spell!.IsCorrect(key.AsSpan(word.Start, word.Length)))
            {
                (misspelt ??= []).Add(word);
            }
        }

        WordSpan[] result = misspelt == null ? [] : [.. misspelt];
        _spellCache[key] = _spellLru.AddFirst((key, result));
        if (_spellCache.Count > AppConstants.SPELL_LINE_CACHE_SIZE)
        {
            var oldest = _spellLru.Last!;
            _spellLru.RemoveLast();
            _spellCache.Remove(oldest.Value.Text);
        }

        return result;
    }

    /// <summary>Every web address and <c>[attachment]</c> on the line, as (start, length).</summary>
    private static List<(int Start, int Length)> LinkSpans(string text)
    {
        List<(int Start, int Length)> spans = [];
        if (text.Contains('.', StringComparison.Ordinal))
        {
            foreach (var (start, length, _) in WebLink.Scan(text))
            {
                spans.Add((start, length));
            }
        }

        if (text.Contains('[', StringComparison.Ordinal))
        {
            foreach (var (start, length, _) in AttachmentLink.Scan(text))
            {
                spans.Add((start, length));
            }
        }

        return spans;
    }

    private static bool OverlapsAny(WordSpan word, List<(int Start, int Length)> spans)
    {
        foreach (var (start, length) in spans)
        {
            if (word.Start < start + length && start < word.Start + word.Length)
            {
                return true;
            }
        }

        return false;
    }

    private void ClearSpellCache()
    {
        _spellCache.Clear();
        _spellLru.Clear();
    }

    private IImmutableSolidColorBrush SyntaxBrush(Color color)
    {
        var key = color.ToUInt32();
        if (!_syntaxBrushes.TryGetValue(key, out var brush))
        {
            brush = new ImmutableSolidColorBrush(color);
            _syntaxBrushes[key] = brush;
        }

        return brush;
    }

    private void DrawCaret(DrawingContext context, IBrush brush, double textLeft)
    {
        if (!IsFocused || !_caretOn)
        {
            return;
        }

        if (TopOfDisplay(CaretRow) is not { } y)
        {
            return;
        }

        var x = textLeft + CaretCellInRow * _charWidth;
        context.DrawLine(new Pen(brush, 1.5), new Point(x, y + 1), new Point(x, y + RowHeightOfDoc(_caretLine) - 1));
    }

    private void DrawCaretIfEmpty(DrawingContext context, IBrush brush)
    {
        if (IsFocused && _caretOn)
        {
            var x = _gutterWidth + TEXT_PADDING;
            context.DrawLine(new Pen(brush, 1.5), new Point(x, 1), new Point(x, _lineHeight - 1));
        }
    }

    // --- input ------------------------------------------------------------

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        if (_document != null && e.GetCurrentPoint(this).Properties.IsRightButtonPressed && IsOverFunctionColumn(e.GetPosition(this)))
        {
            // The context menu's Line Function then acts on the row that was right-clicked, not on the caret's line.
            TargetFunctionRow(e.GetPosition(this));
            return;
        }

        if (_document == null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            return;   // only the left button moves the caret / starts a selection
        }

        Focus();
        if (_foldMarginWidth > 0 && e.GetPosition(this).X < _foldMarginWidth && OnFoldMarginPressed(e.GetPosition(this)))
        {
            e.Handled = true;
            return;
        }

        if (IsOverFunctionToggle(e.GetPosition(this)))
        {
            FunctionColumnToggleRequested?.Invoke(this, EventArgs.Empty);
            e.Handled = true;
            return;
        }

        if (IsOverFunctionColumn(e.GetPosition(this)))
        {
            if (e.ClickCount == 1)
            {
                // A press starts a possible drag; the release decides between one line's menu and the dragged range's.
                _functionPressPoint = e.GetPosition(this);
                _functionDragStart = FunctionDragLineAt(_functionPressPoint);
                _functionDragEnd = -1;
                e.Pointer.Capture(this);
            }

            e.Handled = true;   // never a text selection, and a double click does not select a word
            return;
        }

        var (line, column) = PointToPosition(e.GetPosition(this));

        // A click on a collapsed region's "▸ N lines" marker (anywhere past the header's text) opens it.
        if (e.ClickCount == 1 && FoldEndAt(line) >= 0
            && e.GetPosition(this).X > _gutterWidth + TEXT_PADDING - _horizontalOffset + ((CellOf(View(line), _document!.GetLineLength(line)) - RowShiftCells(View(line), RowStarts(View(line)).Length - 1)) * _charWidth)
            && ExpandFoldAt(line))
        {
            e.Handled = true;
            return;
        }

        if (e.ClickCount == 1 && IsCtrlOnly(e.KeyModifiers) && WebLinkAt(line, column) is { } webUri)
        {
            _openWebLink!(webUri);
            e.Handled = true;
            return;
        }

        // Double-click selects the word under the pointer; triple-click selects the whole line.
        // These are the ordinary text-editor gestures a plain editor must have.
        if (e.ClickCount == 2)
        {
            var text = _document.GetLine(line);
            var (wordStart, wordEnd) = WordBoundsAt(text, column);
            _anchorLine = line;
            _anchorColumn = wordStart;
            _caretLine = line;
            _caretColumn = wordEnd;
            _pressedLink = null;
            RestartCaret();
            CaretMoved?.Invoke(this, EventArgs.Empty);
            InvalidateVisual();
            return;
        }

        if (e.ClickCount >= 3)
        {
            _anchorLine = line;
            _anchorColumn = 0;
            _caretLine = line;
            _caretColumn = _document.GetLineLength(line);
            _pressedLink = null;
            RestartCaret();
            CaretMoved?.Invoke(this, EventArgs.Empty);
            InvalidateVisual();
            return;
        }

        // Remember a link pressed here; a plain click (no drag) that releases on it opens it.
        _pressedLink = LinkAt(line, column);
        _linkPressPoint = e.GetPosition(this);

        var extend = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        _caretLine = line;
        _caretColumn = column;
        if (!extend)
        {
            _anchorLine = line;
            _anchorColumn = column;
        }

        _selecting = true;
        e.Pointer.Capture(this);
        RestartCaret();
        CaretMoved?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        if (_document == null)
        {
            return;
        }

        if (_functionDragStart >= 0)
        {
            var dragPoint = e.GetPosition(this);
            var dragLine = FunctionDragLineAt(dragPoint);
            if (dragLine >= 0 && (dragLine != _functionDragStart || _functionDragEnd >= 0))
            {
                _functionDragEnd = dragLine;
                if (dragPoint.Y < 0 || dragPoint.Y > Bounds.Height)
                {
                    // Past the edge: scroll so the drag can reach lines off screen.
                    _caretLine = dragLine;
                    _caretColumn = 0;
                    EnsureCaretVisible();
                }

                InvalidateVisual();
            }

            return;
        }

        if (!_selecting)
        {
            // Not dragging: show the hand over the function column and over a live link, so they read as clickable.
            var point = e.GetPosition(this);
            if (IsOverFunctionToggle(point))
            {
                Cursor = _handCursor;
                SetFunctionTip(IsFunctionColumnCollapsed ? FUNCTION_STRIP_TIP : FUNCTION_EDGE_TIP);
                return;
            }

            if (IsOverFunctionColumn(point))
            {
                Cursor = _handCursor;
                SetFunctionTip(FunctionTipAt(point));
                return;
            }

            SetFunctionTip(null);
            var (hoverLine, hoverColumn) = PointToPosition(point);
            var overLink = LinkAt(hoverLine, hoverColumn) != null
                || (IsCtrlOnly(e.KeyModifiers) && WebLinkAt(hoverLine, hoverColumn) != null);
            Cursor = overLink ? _handCursor : _ibeamCursor;
            return;
        }

        var (line, column) = PointToPosition(e.GetPosition(this));
        _caretLine = line;
        _caretColumn = column;
        EnsureCaretVisible();
        CaretMoved?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _selecting = false;   // capture stolen mid-drag: stop tracking so the caret doesn't chase the cursor
        if (_functionDragStart >= 0)
        {
            _functionDragStart = -1;
            _functionDragEnd = -1;
            InvalidateVisual();
        }
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        _selecting = false;

        if (_functionDragStart >= 0)
        {
            var start = _functionDragStart;
            var end = _functionDragEnd;
            _functionDragStart = -1;
            _functionDragEnd = -1;
            e.Pointer.Capture(null);
            if (end < 0 || end == start)
            {
                // A plain click: a todo's mark ticks it; any other line gets the one-line (or selection) menu.
                if (!ToggleTodoAt(_functionPressPoint))
                {
                    OnFunctionColumnPressed(_functionPressPoint);
                }
            }
            else
            {
                // A drag: select the dragged lines whole, then open the menu, whose choice applies to all of them.
                var first = Math.Min(start, end);
                var last = Math.Max(start, end);
                _anchorLine = first;
                _anchorColumn = 0;
                _caretLine = last;
                _caretColumn = _document?.GetLineLength(last) ?? 0;
                RestartCaret();
                CaretMoved?.Invoke(this, EventArgs.Empty);
                FunctionMenuRequested?.Invoke(this, new FunctionMenuRequestEventArgs(first, last, e.GetPosition(this)));
            }

            InvalidateVisual();
            e.Handled = true;
            return;
        }

        e.Pointer.Capture(null);

        var pressed = _pressedLink;
        _pressedLink = null;
        if (pressed == null || _document == null || _openAttachment == null)
        {
            return;
        }

        // A drag that began on a link is a text selection, not a click.
        var delta = e.GetPosition(this) - _linkPressPoint;
        if (Math.Abs(delta.X) > CLICK_SLOP || Math.Abs(delta.Y) > CLICK_SLOP)
        {
            return;
        }

        var (line, column) = PointToPosition(e.GetPosition(this));
        if (LinkAt(line, column) is not { } link || link.Line != pressed.Value.Line || link.Start != pressed.Value.Start)
        {
            return;
        }

        var (name, positionMs) = AttachmentLink.ParseLink(link.Name);
        _openAttachment(name, positionMs);
        e.Handled = true;
    }

    private static bool IsCtrlOnly(KeyModifiers modifiers) =>
        modifiers.HasFlag(KeyModifiers.Control) && !modifiers.HasFlag(KeyModifiers.Alt) && !modifiers.HasFlag(KeyModifiers.Shift);

    /// <summary>The web address at a (line, column) as an openable URI, or null.</summary>
    private Uri? WebLinkAt(long line, int column)
    {
        if (_document == null || _openWebLink == null || line < 0 || line >= _document.LineCount)
        {
            return null;
        }

        var url = WebLink.At(_document.GetLine(line), column);
        return url == null ? null : WebLink.ToUri(url);
    }

    /// <summary>True when <paramref name="point"/> is inside the drawn function column.</summary>
    private bool IsOverFunctionColumn(Point point) =>
        IsFunctionColumnVisible && point.X >= _numbersWidth && point.X < _numbersWidth + _functionColumnWidth;

    /// <summary>The document line drawn at <paramref name="point"/>'s row, or -1 below the last line.</summary>
    private long DocumentLineAtRow(Point point)
    {
        if (_document == null || point.Y < 0)
        {
            return -1;
        }

        var display = DisplayAtY(point.Y);
        return display < VisibleLineCount ? DisplayToDoc(display) : -1;
    }

    /// <summary>
    /// A click in the function column: the menu targets the selected lines when the click is inside the selection, else
    /// the clicked line, where the caret goes. The host opens the menu; nothing here starts a selection.
    /// </summary>
    private void OnFunctionColumnPressed(Point point)
    {
        if (TargetFunctionRow(point) is { } target)
        {
            FunctionMenuRequested?.Invoke(this, new FunctionMenuRequestEventArgs(target.Start, target.End, point));
        }
    }

    /// <summary>
    /// A click on a todo's mark: ticks it Done, or a Done one back to To do, as one undo step. Inside a selection every todo
    /// line in it follows (all Done go back to To do, else all go Done); other lines keep their function. False when the
    /// clicked row is not a todo, so the caller opens the menu instead. Right-click still offers every function.
    /// </summary>
    private bool ToggleTodoAt(Point point)
    {
        var line = DocumentLineAtRow(point);
        if (line < 0 || _document is not InMemoryDocument memory || !LineFunctions.IsTodoState(memory.GetFunction(line)))
        {
            return false;
        }

        if (TargetFunctionRow(point) is not { } target)
        {
            return false;
        }

        var count = (int)(target.End - target.Start + 1);
        var functions = new LineFunction[count];
        var allDone = true;
        for (var i = 0; i < count; i++)
        {
            functions[i] = memory.GetFunction(target.Start + i);
            allDone &= !LineFunctions.IsTodoState(functions[i]) || functions[i] == LineFunction.Done;
        }

        for (var i = 0; i < count; i++)
        {
            if (LineFunctions.IsTodoState(functions[i]))
            {
                functions[i] = allDone ? LineFunction.ToDo : LineFunction.Done;
            }
        }

        if (memory.SetFunctions(target.Start, functions))
        {
            AfterFunctionChange();
        }

        return true;
    }

    /// <summary>
    /// Makes the row at <paramref name="point"/> the function verbs' target: the selected lines when the row is inside the
    /// selection, else that line, where the caret goes. Null below the last line, where there is nothing to set.
    /// </summary>
    private (long Start, long End)? TargetFunctionRow(Point point)
    {
        var line = DocumentLineAtRow(point);
        if (line < 0)
        {
            return null;
        }

        var (start, end) = SelectedLineRange;
        if (HasSelection && line >= start && line <= end)
        {
            return (start, end);
        }

        SetCaret(line, 0);
        RestartCaret();
        CaretMoved?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
        return (line, line);
    }

    /// <summary>The name of the function on the row under <paramref name="point"/>, or null when it has none.</summary>
    private string? FunctionTipAt(Point point)
    {
        var line = DocumentLineAtRow(point);
        if (line < 0 || _document is not InMemoryDocument memory)
        {
            return null;
        }

        var function = memory.GetFunction(line);
        return function switch
        {
            LineFunction.None => null,
            LineFunction.Done => LineFunctions.DisplayName(function) + TODO_TIP_UNTICK,
            _ when LineFunctions.IsTodoState(function) => LineFunctions.DisplayName(function) + TODO_TIP_TICK,
            _ => LineFunctions.DisplayName(function)
        };
    }

    /// <summary>Shows <paramref name="tip"/> as this control's tooltip, or clears a tip the column set; never another owner's.</summary>
    private void SetFunctionTip(string? tip)
    {
        if (string.Equals(tip, _functionTip, StringComparison.Ordinal))
        {
            return;
        }

        _functionTip = tip;
        ToolTip.SetTip(this, tip);
    }


    /// <summary>The live attachment link at a (line, column), or null.</summary>
    private (long Line, int Start, int Length, string Name)? LinkAt(long line, int column)
    {
        if (_document == null || _isAttachmentName == null || line < 0 || line >= _document.LineCount)
        {
            return null;
        }

        var text = _document.GetLine(line);
        foreach (var (start, length, name) in AttachmentLink.Scan(text))
        {
            if (column >= start && column < start + length && _isAttachmentName(name))
            {
                return (line, start, length, name);
            }
        }

        return null;
    }

    private double _wheelRemainder;

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (e.KeyModifiers.HasFlag(KeyModifiers.Control))
        {
            RaiseZoomSteps(e.Delta.Y);
            e.Handled = true;   // Ctrl+wheel zooms; it never scrolls
            return;
        }

        if (_document == null)
        {
            return;
        }

        var horizontal = e.KeyModifiers.HasFlag(KeyModifiers.Shift) ? e.Delta.Y : e.Delta.X;
        if (horizontal != 0 && !IsWrapping)
        {
            _horizontalOffset = Math.Max(0, _horizontalOffset - horizontal * _charWidth * 3);
        }

        if (!e.KeyModifiers.HasFlag(KeyModifiers.Shift) && e.Delta.Y != 0)
        {
            // A touchpad sends small fractional steps: keep the remainder so slow scrolling still moves.
            _wheelRemainder += e.Delta.Y * 3;
            var lines = (long)Math.Truncate(_wheelRemainder);
            _wheelRemainder -= lines;
            if (lines != 0)
            {
                _firstVisibleLine = Clamp(_firstVisibleLine - lines, 0, MaxFirstLine());
                ViewChanged?.Invoke(this, EventArgs.Empty);
            }
        }

        e.Handled = true;
        InvalidateVisual();
    }

    /// <summary>
    /// Turns wheel deltas into whole zoom steps. A mouse notch is 1.0; a precision touchpad sends fractions, which
    /// add up until they make a notch. Reversing direction drops the partial amount, so the first notch back counts.
    /// </summary>
    private void RaiseZoomSteps(double deltaY)
    {
        if (deltaY == 0)
        {
            return;
        }

        if (Math.Sign(deltaY) != Math.Sign(_zoomAccumulator))
        {
            _zoomAccumulator = 0;
        }

        _zoomAccumulator += deltaY;
        while (Math.Abs(_zoomAccumulator) >= AppConstants.WHEEL_ZOOM_NOTCH)
        {
            var step = Math.Sign(_zoomAccumulator);
            _zoomAccumulator -= step * AppConstants.WHEEL_ZOOM_NOTCH;
            ZoomRequested?.Invoke(this, step);
        }
    }

    protected override void OnTextInput(TextInputEventArgs e)
    {
        base.OnTextInput(e);
        if (_document == null || string.IsNullOrEmpty(e.Text))
        {
            return;
        }

        // Enter and Tab are already handled in OnKeyDown; some backends also deliver them here as control
        // text, which would insert them a second time. Drop a purely-control-character text event.
        if (e.Text.All(char.IsControl))
        {
            e.Handled = true;
            return;
        }

        if (TryAutoClose(e.Text))
        {
            e.Handled = true;
            TextTyped?.Invoke(this, e.Text);
            return;
        }

        // A closing brace typed on a line of only spaces takes it back one indent level, to line up with its opener.
        if (NotPad.Services.EditorLook.AutoIndent && e.Text is "}" or "]" && !HasSelection && _caretColumn > 0)
        {
            var line = _document.GetLine(_caretLine);
            if (_caretColumn <= line.Length && line.AsSpan(0, _caretColumn).IndexOfAnyExcept(' ') < 0)
            {
                var size = NotPad.Services.EditorLook.IndentSize;
                _anchorLine = _caretLine;
                _anchorColumn = Math.Max(0, _caretColumn - 1 - ((_caretColumn - 1) % size));
            }
        }

        MarkTyping(TypingKind.Insert, e.Text);
        InsertText(e.Text);
        NoteTyped(TypingKind.Insert, e.Text);
        e.Handled = true;
        TextTyped?.Invoke(this, e.Text);
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (_document == null)
        {
            return;
        }

        // Ctrl, but NOT AltGr (= Ctrl+Alt): on European layouts AltGr composes characters (e.g. @, €), and
        // treating those as Ctrl shortcuts would swallow the keystroke and break text entry.
        var ctrl = e.KeyModifiers.HasFlag(KeyModifiers.Control) && !e.KeyModifiers.HasFlag(KeyModifiers.Alt);
        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);

        switch (e.Key)
        {
            case Key.S when ctrl: SaveRequested?.Invoke(this, EventArgs.Empty); e.Handled = true; return;
            case Key.F when ctrl: SearchRequested?.Invoke(this, EventArgs.Empty); e.Handled = true; return;
            case Key.A when ctrl: SelectAll(); e.Handled = true; return;
            case Key.C when ctrl: _ = CopyAsync(cut: false); e.Handled = true; return;
            case Key.X when ctrl: _ = CopyAsync(cut: true); e.Handled = true; return;
            case Key.V when ctrl: _ = PasteAsync(); e.Handled = true; return;
            case Key.Z when ctrl && shift: UndoOrRedo(redo: true); e.Handled = true; return;   // Ctrl+Shift+Z redo (common alt)
            case Key.Z when ctrl: UndoOrRedo(redo: false); e.Handled = true; return;
            case Key.Y when ctrl: UndoOrRedo(redo: true); e.Handled = true; return;
        }

        switch (e.Key)
        {
            case Key.Left: MoveCaret(ctrl ? WordLeft() : (_caretLine, _caretColumn - 1), shift, wrapLine: true); break;
            case Key.Right: MoveCaret(ctrl ? WordRight() : (_caretLine, _caretColumn + 1), shift, wrapLine: true); break;
            case Key.Up when ctrl: ScrollLines(-1); break;
            case Key.Down when ctrl: ScrollLines(1); break;
            case Key.Up: MoveVertically(-1, shift); break;
            case Key.Down: MoveVertically(1, shift); break;
            case Key.Home: MoveCaret(ctrl ? (0L, 0) : (_caretLine, SmartHomeColumn()), shift); break;
            case Key.End: MoveCaret(ctrl ? (_document.LineCount - 1, _document.GetLineLength(_document.LineCount - 1)) : (_caretLine, _document.GetLineLength(_caretLine)), shift); break;
            case Key.PageUp: MoveVertically(-ViewportLines, shift); break;
            case Key.PageDown: MoveVertically(ViewportLines, shift); break;
            case Key.Back when ctrl && !HasSelection: DeleteTo(WordLeft()); break;
            case Key.Back:
                MarkTyping(TypingKind.Backspace, null);
                Backspace();
                NoteTyped(TypingKind.Backspace, null);
                break;
            case Key.Delete when shift && !ctrl: _ = CopyAsync(cut: true); break;
            case Key.Delete when ctrl && !HasSelection: DeleteTo(WordRight()); break;
            case Key.Delete: DeleteForward(); break;
            case Key.Insert when ctrl && !shift: _ = CopyAsync(cut: false); break;
            case Key.Insert when shift && !ctrl: _ = PasteAsync(); break;
            case Key.Escape when HasSelection: MoveCaret((_caretLine, _caretColumn), extend: false); break;
            case Key.Enter when !ctrl && !shift: InsertNewLine(); break;
            case Key.Enter: InsertText("\n"); break;
            case Key.Tab when shift: IndentSelection(outdent: true); break;
            case Key.Tab when SelectionSpansLines(): IndentSelection(outdent: false); break;
            case Key.Tab: InsertText(new string(' ', NotPad.Services.EditorLook.IndentSize - (_caretColumn % NotPad.Services.EditorLook.IndentSize))); break;
            default: return;
        }

        e.Handled = true;
    }

    // --- editing ----------------------------------------------------------

    /// <summary>The cell Up/Down aim for, kept across short lines so the caret comes back to where it was; -1 when unset.</summary>
    private double _stickyCell = -1;

    /// <summary>Up/Down/PageUp/PageDown by <paramref name="lines"/> visible lines, keeping the column across short lines.</summary>
    private void MoveVertically(long lines, bool extend)
    {
        if (_document == null || _document.LineCount == 0)
        {
            return;
        }

        var cell = _stickyCell >= 0 ? _stickyCell : CaretCellInRow;
        var display = CaretRow + lines;
        var lastDisplay = Math.Max(0, VisibleLineCount - 1);
        if (display < 0)
        {
            MoveCaret((0L, 0), extend);   // past the top: start of the document
            return;
        }

        if (display > lastDisplay)
        {
            var last = _document.LineCount - 1;
            MoveCaret((last, _document.GetLineLength(last)), extend);   // past the bottom: end of the document
            return;
        }

        var line = DisplayToDoc(display);
        MoveCaret((line, ColumnInRow(View(line), RowWithinLine(display, line), cell)), extend);
        _stickyCell = cell;
    }

    /// <summary>Home: the first non-blank character, or column 0 when already there (or the line is all blank).</summary>
    private int SmartHomeColumn()
    {
        var text = CaretLineText;
        var indent = 0;
        while (indent < text.Length && (text[indent] == ' ' || text[indent] == '\t'))
        {
            indent++;
        }

        return _caretColumn == indent || indent == text.Length ? 0 : indent;
    }

    private const int BRACKET_SCAN_LINES = 2000;

    /// <summary>
    /// The bracket next to the caret (after it first, then before it) and its partner, or null. Counts nesting of the same
    /// bracket kind over at most <see cref="BRACKET_SCAN_LINES"/> lines; it does not know about strings or comments.
    /// </summary>
    private ((long Line, int Column) Open, (long Line, int Column) Close)? FindBracketPair()
    {
        if (_document == null || _document.LineCount == 0 || _document is not InMemoryDocument)
        {
            return null;
        }

        var text = CaretLineText;
        foreach (var column in new[] { _caretColumn, _caretColumn - 1 })
        {
            if (column < 0 || column >= text.Length)
            {
                continue;
            }

            var ch = text[column];
            var openIndex = "([{".IndexOf(ch);
            var closeIndex = ")]}".IndexOf(ch);
            if (openIndex >= 0 && ScanBracket(_caretLine, column, ch, ")]}"[openIndex], forward: true) is { } close)
            {
                return ((_caretLine, column), close);
            }

            if (closeIndex >= 0 && ScanBracket(_caretLine, column, ch, "([{"[closeIndex], forward: false) is { } open)
            {
                return (open, (_caretLine, column));
            }
        }

        return null;
    }

    private (long Line, int Column)? ScanBracket(long line, int column, char self, char partner, bool forward)
    {
        var depth = 0;
        var step = forward ? 1 : -1;
        for (var scanned = 0; scanned < BRACKET_SCAN_LINES && line >= 0 && line < _document!.LineCount; scanned++)
        {
            var text = _document.GetLine(line);
            var start = scanned == 0 ? column : forward ? 0 : text.Length - 1;
            for (var i = start; i >= 0 && i < text.Length; i += step)
            {
                if (text[i] == self)
                {
                    depth++;
                }
                else if (text[i] == partner && --depth == 0)
                {
                    return (line, i);
                }
            }

            line += step;
        }

        return null;
    }

    /// <summary>Scrolls the view by whole lines without moving the caret (Ctrl+Up/Down).</summary>
    private void ScrollLines(long lines)
    {
        _firstVisibleLine = Clamp(_firstVisibleLine + lines, 0, MaxFirstLine());
        InvalidateVisual();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Deletes from the caret to <paramref name="target"/> as one step (Ctrl+Backspace, Ctrl+Delete).</summary>
    private void DeleteTo((long Line, int Column) target)
    {
        if (target.Line == _caretLine && target.Column == _caretColumn)
        {
            return;
        }

        _anchorLine = target.Line;
        _anchorColumn = target.Column;
        DeleteSelectionIfAny();
        AfterMutation();
    }

    private void InsertText(string text)
    {
        DeleteSelectionIfAny();
        var (line, column) = _document!.InsertText(_caretLine, _caretColumn, text);
        _caretLine = _anchorLine = line;
        _caretColumn = _anchorColumn = column;
        AfterMutation();
    }

    /// <summary>
    /// Enter: at the end of a line with a function, continues it (To do, In progress, In for review) or, on a blank line,
    /// clears it; at the end of a bullet line, continues or ends the list; otherwise a plain break. Each is one undo step.
    /// </summary>
    private void InsertNewLine()
    {
        if (!_listContinuation || HasSelection || _caretColumn != _document!.GetLineLength(_caretLine))
        {
            if (TrySplitBrackets())
            {
                return;
            }

            InsertText("\n" + AutoIndentFor());
            return;
        }

        if (TryContinueFunction())
        {
            return;
        }

        if (ListEditing.Continue(_document.GetLine(_caretLine)) is { } continuation)
        {
            if (continuation.EndsList)
            {
                _document.ReplaceLines(_caretLine, 1, [string.Empty]);
                SetCaret(_caretLine, 0);
                AfterMutation();
                return;
            }

            InsertText(continuation.InsertText);
            return;
        }

        InsertText("\n" + AutoIndentFor());
    }

    /// <summary>
    /// Enter between an opening bracket and its closer (<c>{|}</c>): the closer goes to its own line at the outer indent and
    /// the caret to an indented line between them.
    /// </summary>
    private bool TrySplitBrackets()
    {
        if (!NotPad.Services.EditorLook.AutoIndent || !IsCodeLanguage || HasSelection || _document == null)
        {
            return false;
        }

        var text = _document.GetLine(_caretLine);
        if (_caretColumn <= 0 || _caretColumn >= text.Length)
        {
            return false;
        }

        var open = text[_caretColumn - 1];
        var close = text[_caretColumn];
        if (!((open == '{' && close == '}') || (open == '[' && close == ']') || (open == '(' && close == ')')))
        {
            return false;
        }

        var inner = AutoIndentFor();
        var indent = 0;
        while (indent < text.Length && (text[indent] == ' ' || text[indent] == '\t'))
        {
            indent++;
        }

        var outer = text[..indent];
        InsertText("\n" + inner + "\n" + outer);
        MoveCaret((_caretLine - 1, inner.Length), extend: false);
        return true;
    }

    /// <summary>
    /// The indentation a new line starts with: the current line's leading spaces (up to the caret), plus one level when the
    /// text before the caret ends with an opening brace or bracket. Empty when auto-indent is off or there is a selection.
    /// </summary>
    private string AutoIndentFor()
    {
        if (!NotPad.Services.EditorLook.AutoIndent || _document == null || HasSelection)
        {
            return string.Empty;
        }

        var line = _document.GetLine(_caretLine);
        var upTo = Math.Min(_caretColumn, line.Length);
        var indent = 0;
        while (indent < upTo && (line[indent] == ' ' || line[indent] == '\t'))
        {
            indent++;
        }

        var before = line[..upTo].TrimEnd();
        var extra = IsCodeLanguage && before.Length > 0 && before[^1] is '{' or '[' or '(' ? new string(' ', NotPad.Services.EditorLook.IndentSize) : string.Empty;
        return line[..indent] + extra;
    }

    /// <summary>Enter at the end of a line that has a function (the caller checked the caret); false to fall back.</summary>
    /// <remarks>
    /// A blank line's function is cleared with no new line, which is how an empty item ends a run of todos. An open todo
    /// state carries on to the new line, which also gets the bullet when the line is a bullet item; an empty bullet item
    /// ends the list and drops the function, in one step. Done and Comment do not carry on. While the column is hidden
    /// none of this applies: Enter must not act on functions the user cannot see, so it is the plain or bullet break.
    /// </remarks>
    private bool TryContinueFunction()
    {
        if (!IsFunctionColumnVisible || _document is not InMemoryDocument memory)
        {
            return false;
        }

        var function = memory.GetFunction(_caretLine);
        if (function == LineFunction.None)
        {
            return false;
        }

        var text = memory.GetLine(_caretLine);
        if (string.IsNullOrWhiteSpace(text))
        {
            memory.SetFunctions(_caretLine, [LineFunction.None]);
            AfterFunctionChange();
            return true;
        }

        if (!LineFunctions.ContinuesOnEnter(function))
        {
            return false;
        }

        var continuation = ListEditing.Continue(text);
        if (continuation is { EndsList: true })
        {
            memory.ReplaceLines(_caretLine, 1, [string.Empty], [LineFunction.None]);
            SetCaret(_caretLine, 0);
            AfterMutation();
            return true;
        }

        var next = continuation is { } bullet ? bullet.InsertText.TrimStart('\n') : string.Empty;
        memory.ReplaceLines(_caretLine, 1, [text, next], [function, function]);
        SetCaret(_caretLine + 1, next.Length);
        AfterMutation();
        return true;
    }

    private void Backspace()
    {
        if (HasSelection)
        {
            DeleteSelectionIfAny();
            AfterMutation();
            return;
        }

        if (_caretColumn > 0)
        {
            // In the leading spaces, Backspace takes off one indent level (back to the previous tab stop).
            var text = _document!.GetLine(_caretLine);
            var from = _caretColumn - 1;
            var to = _caretColumn;
            if (NotPad.Services.EditorLook.AutoClose && IsCodeLanguage && _caretColumn < text.Length)
            {
                var pairIndex = AUTO_OPENERS.IndexOf(text[_caretColumn - 1]);
                if (pairIndex >= 0 && text[_caretColumn] == AUTO_CLOSERS[pairIndex])
                {
                    to = _caretColumn + 1;   // Backspace inside an empty pair removes both halves
                }
            }

            if (_caretColumn <= text.Length && text.AsSpan(0, _caretColumn).IndexOfAnyExcept(' ') < 0)
            {
                from = Math.Max(0, _caretColumn - 1 - ((_caretColumn - 1) % NotPad.Services.EditorLook.IndentSize));
            }

            var (l, c) = _document.DeleteRange(_caretLine, from, _caretLine, to);
            SetCaret(l, c);
        }
        else if (_caretLine > 0)
        {
            var prevLen = _document!.GetLineLength(_caretLine - 1);
            var (l, c) = _document.DeleteRange(_caretLine - 1, prevLen, _caretLine, 0);
            SetCaret(l, c);
        }
        else
        {
            return;
        }

        AfterMutation();
    }

    private void DeleteForward()
    {
        if (HasSelection)
        {
            DeleteSelectionIfAny();
            AfterMutation();
            return;
        }

        var lineLen = _document!.GetLineLength(_caretLine);
        if (_caretColumn < lineLen)
        {
            var (l, c) = _document.DeleteRange(_caretLine, _caretColumn, _caretLine, _caretColumn + 1);
            SetCaret(l, c);
        }
        else if (_caretLine + 1 < _document.LineCount)
        {
            var (l, c) = _document.DeleteRange(_caretLine, _caretColumn, _caretLine + 1, 0);
            SetCaret(l, c);
        }
        else
        {
            return;
        }

        AfterMutation();
    }

    private void DeleteSelectionIfAny()
    {
        if (!HasSelection)
        {
            return;
        }

        var (sl, sc, el, ec) = NormalisedSelection();
        var (l, c) = _document!.DeleteRange(sl, sc, el, ec);
        SetCaret(l, c);
    }

    private async Task CopyAsync(bool cut)
    {
        if (!HasSelection || _document == null)
        {
            return;
        }

        var (sl, sc, el, ec) = NormalisedSelection();
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null)
        {
            return;
        }

        if (_functionColumnEnabled && _document is InMemoryDocument { FunctionCount: > 0 } memory
            && BuildFunctionCopy(memory, sl, sc, el, ec, LineFunctionClipboard.TodoPrefixOf) is { } withTodos)
        {
            if (cut)
            {
                DeleteSelectionIfAny();
                AfterMutation();
            }

            await WriteFunctionCopyAsync(clipboard, withTodos.Readable, withTodos.Payload);
            return;
        }

        var text = _document.GetTextRange(sl, sc, el, ec, COPY_CHAR_LIMIT);
        if (text == null)
        {
            return;
        }

        // For a cut, delete the selection BEFORE awaiting the clipboard: awaiting first would let input
        // arriving during the write shift the selection (deleting the wrong range), and a clipboard failure
        // would skip the delete entirely — a silent Ctrl+X that copies nothing and removes nothing.
        if (cut)
        {
            DeleteSelectionIfAny();
            AfterMutation();
        }

        try
        {
            await clipboard.SetTextAsync(text);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // The clipboard is often momentarily locked by another app. The edit (for a cut) already
            // happened; there is nothing to roll back, so this is best-effort.
        }
    }

    /// <summary>Copy with Functions: puts the readable text and the private payload on the clipboard in one write.</summary>
    /// <remarks>
    /// The private format is written here, beside Copy's own direct clipboard use, rather than through the shell's
    /// clipboard service: the control never sees that service, and nothing else needs the format. The selection's length
    /// is measured first (no copies), so the limit refuses before anything is built and both builders are sized once.
    /// </remarks>
    private async Task CopyWithFunctionsAsync()
    {
        if (!HasSelection || !_functionColumnEnabled || _document is not InMemoryDocument memory)
        {
            return;
        }

        var (sl, sc, el, ec) = NormalisedSelection();
        if (BuildFunctionCopy(memory, sl, sc, el, ec, LineFunctionClipboard.PrefixOf) is not { } copy)
        {
            return;   // as Copy: past the limit nothing is copied
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard != null)
        {
            await WriteFunctionCopyAsync(clipboard, copy.Readable, copy.Payload);
        }
    }

    /// <summary>
    /// The selection as readable text (each line led by <paramref name="prefixOf"/> its function) and the private payload
    /// (clean text plus functions). Null past the copy limit, measured before anything is built.
    /// </summary>
    private static (string Readable, string Payload)? BuildFunctionCopy(
        InMemoryDocument memory, long sl, int sc, long el, int ec, Func<LineFunction, string> prefixOf)
    {
        long length = 0;
        for (var line = sl; line <= el; line++)
        {
            var lineLength = memory.GetLineLength(line);
            var from = line == sl ? Math.Min(sc, lineLength) : 0;
            var to = line == el ? Math.Clamp(ec, from, lineLength) : lineLength;
            length += to - from + 1;
            if (length > COPY_CHAR_LIMIT)
            {
                return null;
            }
        }

        // One pass: the clean fragments (for the payload and its hashes) and the readable text, prefixes included.
        var count = (int)(el - sl + 1);
        List<string> fragments = new(count);
        List<LineFunction> functions = new(count);
        StringBuilder readable = new((int)Math.Min(length + (long)count * READABLE_PREFIX_ALLOWANCE, Array.MaxLength));
        for (var line = sl; line <= el; line++)
        {
            var text = memory.GetLine(line);
            var from = line == sl ? Math.Min(sc, text.Length) : 0;
            var to = line == el ? Math.Clamp(ec, from, text.Length) : text.Length;
            var fragment = text[from..to];

            // A line that gives only its line break (the first selected from its end, the last only up to its start)
            // gives no function: nothing of its text is copied.
            var breakOnly = el > sl && ((line == el && ec == 0) || (line == sl && from >= text.Length));
            var function = breakOnly ? LineFunction.None : memory.GetFunction(line);
            fragments.Add(fragment);
            functions.Add(function);
            if (line > sl)
            {
                readable.Append('\n');
            }

            readable.Append(prefixOf(function)).Append(fragment);
        }

        return (readable.ToString(), LineFunctionClipboard.ToPayload(fragments, functions));
    }

    /// <summary>Puts readable text and the private payload on the clipboard in one write. Best-effort, as Copy.</summary>
    private async Task WriteFunctionCopyAsync(IClipboard clipboard, string readable, string payload)
    {
        DataTransfer transfer = new();
        transfer.Add(DataTransferItem.CreateText(readable));
        transfer.Add(DataTransferItem.Create(_lineFunctionsFormat, payload));
        try
        {
            await clipboard.SetDataAsync(transfer);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // Best-effort, as Copy: the clipboard is often momentarily locked by another app.
            Log?.Warn($"HugeEditor - copy with functions failed - Reason={exception.GetType().Name}");
        }
    }

    private async Task PasteAsync()
    {
        // The host may claim the paste first (e.g. an image/file on the clipboard becomes an attachment
        // and a [name] link). If it handles it, skip the plain text paste.
        if (PasteInterceptor != null && await PasteInterceptor())
        {
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard == null)
        {
            return;
        }

        // One clipboard request: the formats it lists decide whether the private payload is read at all.
        IAsyncDataTransfer? data;
        try
        {
            data = await clipboard.TryGetDataAsync();
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A locked or odd clipboard: there is nothing to paste this time.
            Log?.Warn($"HugeEditor - clipboard unreadable - Reason={exception.GetType().Name}");
            return;
        }

        if (data == null)
        {
            return;
        }

        using (data)
        {
            // Copy with Functions: a note gets the clean text with its functions; anywhere without functions, the clean text.
            var payload = await ReadLineFunctionsPayloadAsync(data);
            if (_document != null && LineFunctionClipboard.TryParse(payload, out var fragments, out var functions))
            {
                PasteWithFunctions(fragments, functions);
                return;
            }

            var text = await data.TryGetTextAsync();
            if (!string.IsNullOrEmpty(text) && _document != null)
            {
                var wasBlank = IsDocumentBlank();
                InsertText(text);
                TextPasted?.Invoke(this, new PastedTextEventArgs(text, wasBlank));
            }
        }
    }

    /// <summary>
    /// Inserts lines with their functions over the selection (or at the caret), as one undo step, by the same rules as a
    /// paste of Copy with Functions. A tab without functions gets the plain text.
    /// </summary>
    public void InsertWithFunctions(string[] lines, LineFunction[] functions) => PasteWithFunctions(lines, functions);

    /// <summary>
    /// Pastes Copy with Functions' fragments over the selection, as one undo step. A single fragment pasted inside a line
    /// (text kept before or after it) keeps that line's function, unless the line has none: a word does not retag a line.
    /// </summary>
    private void PasteWithFunctions(string[] fragments, LineFunction[] functions)
    {
        if (!_functionColumnEnabled || _document is not InMemoryDocument memory)
        {
            InsertText(string.Join('\n', fragments));
            return;
        }

        var (sl, sc, el, ec) = NormalisedSelection();
        if (fragments.Length == 1)
        {
            var first = memory.GetLine(sl);
            var last = memory.GetLine(el);
            var host = !string.IsNullOrWhiteSpace(first[..Math.Min(sc, first.Length)]) ? memory.GetFunction(sl) : LineFunction.None;
            if (host == LineFunction.None && !string.IsNullOrWhiteSpace(last[Math.Min(ec, last.Length)..]))
            {
                host = memory.GetFunction(el);
            }

            if (host != LineFunction.None)
            {
                functions = [host];
            }
        }

        var (line, column) = memory.ReplaceRange(sl, sc, el, ec, fragments, functions);
        SetCaret(line, column);
        AfterMutation();
    }

    /// <summary>Reads Copy with Functions' private format when the clipboard lists it, or null when absent or unreadable.</summary>
    private async Task<string?> ReadLineFunctionsPayloadAsync(IAsyncDataTransfer data)
    {
        try
        {
            return data.Contains(_lineFunctionsFormat) ? await data.TryGetValueAsync(_lineFunctionsFormat) : null;
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A locked or odd clipboard: the ordinary text paste still runs.
            Log?.Warn($"HugeEditor - line functions payload unreadable - Reason={exception.GetType().Name}");
            return null;
        }
    }

    /// <summary>Selects the whole document.</summary>
    public void SelectAll()
    {
        if (_document == null || _document.LineCount == 0)
        {
            return;
        }

        _anchorLine = 0;
        _anchorColumn = 0;
        _caretLine = _document.LineCount - 1;
        _caretColumn = _document.GetLineLength(_caretLine);
        CaretMoved?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    // --- caret / selection helpers ---------------------------------------

    private (long Line, int Column) WordLeft()
    {
        if (_caretColumn == 0)
        {
            return (_caretLine, _caretColumn - 1);   // will roll to previous line end
        }

        var text = _document!.GetLine(_caretLine);
        var i = Math.Min(_caretColumn, text.Length) - 1;
        while (i > 0 && char.IsWhiteSpace(text[i - 1]))
        {
            i--;
        }

        while (i > 0 && !char.IsWhiteSpace(text[i - 1]))
        {
            i--;
        }

        return (_caretLine, i);
    }

    private (long Line, int Column) WordRight()
    {
        var text = _document!.GetLine(_caretLine);
        if (_caretColumn >= text.Length)
        {
            return (_caretLine, _caretColumn + 1);   // will roll to next line start
        }

        var i = _caretColumn;
        while (i < text.Length && !char.IsWhiteSpace(text[i]))
        {
            i++;
        }

        while (i < text.Length && char.IsWhiteSpace(text[i]))
        {
            i++;
        }

        return (_caretLine, i);
    }

    /// <param name="wrapLine">
    /// Only horizontal motion (Left/Right) may roll onto the previous/next line when it runs off an end.
    /// Vertical motion (Up/Down/PageUp/PageDown) must NOT roll — otherwise, moving from a long line onto a
    /// shorter one whose length the caret column exceeds would skip a line and jump to column 0. It falls
    /// through to the clamp below instead, keeping the caret on the target line at its end.
    /// </param>
    private void MoveCaret((long Line, int Column) target, bool extend, bool wrapLine = false)
    {
        if (_document == null)
        {
            return;
        }

        var (line, column) = target;

        if (wrapLine && column < 0)
        {
            if (line > 0)
            {
                line -= 1;
                column = _document.GetLineLength(line);
            }
            else
            {
                column = 0;
            }
        }
        else if (wrapLine && line >= 0 && line < _document.LineCount && column > _document.GetLineLength(line))
        {
            if (line + 1 < _document.LineCount)
            {
                line += 1;
                column = 0;
            }
            else
            {
                column = _document.GetLineLength(line);
            }
        }

        line = Clamp(line, 0, Math.Max(0, _document.LineCount - 1));
        if (IsHidden(line))
        {
            line = SkipHidden(line, forward: line >= _caretLine);   // never land the caret on a collapsed line
        }

        _caretLine = line;
        _caretColumn = Math.Clamp(column, 0, _document.GetLineLength(_caretLine));
        _stickyCell = -1;   // MoveVertically sets it again after this call

        if (!extend)
        {
            _anchorLine = _caretLine;
            _anchorColumn = _caretColumn;
        }

        EnsureCaretVisible();
        RestartCaret();
        CaretMoved?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    private void SetCaret(long line, int column)
    {
        _caretLine = _anchorLine = line;
        _caretColumn = _anchorColumn = column;
    }

    private bool SelectionSpansLines()
    {
        if (_document == null || !HasSelection)
        {
            return false;
        }

        var (startLine, _, endLine, _) = NormalisedSelection();
        return endLine > startLine;
    }

    /// <summary>Indents or outdents the lines the selection touches, keeping them selected.</summary>
    private void IndentSelection(bool outdent)
    {
        if (_document == null)
        {
            return;
        }

        var (startLine, _, endLine, endColumn) = NormalisedSelection();

        // A selection that ends at the very start of a line does not include that line.
        var lastLine = endLine > startLine && endColumn == 0 ? endLine - 1 : endLine;

        if (outdent)
        {
            _document.OutdentLines(startLine, lastLine, NotPad.Services.EditorLook.IndentSize);
        }
        else
        {
            _document.IndentLines(startLine, lastLine, new string(' ', NotPad.Services.EditorLook.IndentSize));
        }

        _anchorLine = startLine;
        _anchorColumn = 0;
        _caretLine = lastLine;
        _caretColumn = _document.GetLineLength(lastLine);
        AfterMutation();
    }

    private (long StartLine, int StartCol, long EndLine, int EndCol) NormalisedSelection()
    {
        if (_anchorLine < _caretLine || (_anchorLine == _caretLine && _anchorColumn <= _caretColumn))
        {
            return (_anchorLine, _anchorColumn, _caretLine, _caretColumn);
        }

        return (_caretLine, _caretColumn, _anchorLine, _anchorColumn);
    }

    private void AfterMutation()
    {
        _stickyCell = -1;
        // An edit shifts line numbers: folds below it move with their lines, a fold the edit touched opens.
        ShiftFoldsAfterEdit();

        // Lines above the caret are unchanged; re-tokenise from the caret down.
        _highlighter?.InvalidateFrom(Math.Min(_caretLine, _anchorLine));
        RecomputeGutter();
        EnsureCaretVisible();
        RestartCaret();
        Edited?.Invoke(this, EventArgs.Empty);
        CaretMoved?.Invoke(this, EventArgs.Empty);
        ViewChanged?.Invoke(this, EventArgs.Empty);
        InvalidateVisual();
    }

    private void AfterExternalMutation()
    {
        if (_document != null)
        {
            _caretLine = Clamp(_caretLine, 0, Math.Max(0, _document.LineCount - 1));
            _caretColumn = Math.Clamp(_caretColumn, 0, _document.GetLineLength(_caretLine));
            _anchorLine = _caretLine;
            _anchorColumn = _caretColumn;
        }

        AfterMutation();
    }

    private void EnsureCaretVisible()
    {
        // Before the first layout the viewport is empty; scrolling against it drives the offsets to
        // nonsense (the note opens showing a sliver of one line). Defer to the first Render.
        if (Bounds.Width <= 0 || Bounds.Height <= 0)
        {
            _pendingCaretReveal = true;
            return;
        }

        ScrollCaretIntoView();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>Moves the offsets so the caret is on screen, without telling anyone (see <see cref="Render"/>).</summary>
    private void ScrollCaretIntoView()
    {
        var caretDisplay = CaretRow;
        if (caretDisplay < _firstVisibleLine)
        {
            _firstVisibleLine = caretDisplay;
        }
        else if (!HasStyledLines)
        {
            if (caretDisplay >= _firstVisibleLine + ViewportLines)
            {
                _firstVisibleLine = Math.Max(0, caretDisplay - ViewportLines + 1);
            }
        }
        else if (TopOfDisplay(caretDisplay) is not { } top || top + RowHeightOfDoc(_caretLine) > Bounds.Height)
        {
            // Rows differ in height: walk up from the caret's row while the rows above still fit.
            var first = caretDisplay;
            var used = RowHeightOfDoc(_caretLine);
            while (first > 0)
            {
                var above = RowHeightOfDoc(DisplayToDoc(first - 1));
                if (used + above > Bounds.Height)
                {
                    break;
                }

                used += above;
                first--;
            }

            _firstVisibleLine = first;
        }

        if (IsWrapping)
        {
            _horizontalOffset = 0;   // wrapped text never scrolls sideways
            return;
        }

        var caretX = CellOf(CaretView, _caretColumn) * _charWidth;
        var viewWidth = Math.Max(0, Bounds.Width - _gutterWidth - TEXT_PADDING * 2);
        if (caretX - _horizontalOffset < 0)
        {
            _horizontalOffset = caretX;
        }
        else if (caretX - _horizontalOffset > viewWidth)
        {
            _horizontalOffset = caretX - viewWidth;
        }
    }

    private (long Line, int Column) PointToPosition(Point point)
    {
        if (_document == null || _document.LineCount == 0)
        {
            return (0, 0);
        }

        var display = Clamp(DisplayAtY(point.Y), 0, Math.Max(0, VisibleLineCount - 1));
        var line = DisplayToDoc(display);
        line = Clamp(line, 0, _document.LineCount - 1);
        var rawCell = Math.Max(0, (point.X - _gutterWidth - TEXT_PADDING + _horizontalOffset) / _charWidth);
        return (line, ColumnInRow(View(line), RowWithinLine(display, line), rawCell));
    }

    private long MaxFirstLine() => Math.Max(0, VisibleLineCount - 1);

    // --- folding (display is the sequence of visible lines; caret stays on a real, never-hidden line) ---

    /// <summary>Total number of visible lines (document lines minus the collapsed ones).</summary>
    private long VisibleLineCount => IsWrapping ? RowPrefix()[^1] : (_document?.LineCount ?? 0) - TotalHidden();

    private long TotalHidden()
    {
        long hidden = 0;
        foreach (var (header, last) in _folds)
        {
            hidden += last - header;
        }

        return hidden;
    }

    private long HiddenBefore(long docLine)
    {
        long hidden = 0;
        foreach (var (header, last) in _folds)
        {
            if (header >= docLine)
            {
                break;
            }

            hidden += Math.Min(last, docLine - 1) - header;
        }

        return hidden;
    }

    private bool IsHidden(long docLine)
    {
        foreach (var (header, last) in _folds)
        {
            if (docLine > header && docLine <= last)
            {
                return true;
            }

            if (header >= docLine)
            {
                break;
            }
        }

        return false;
    }

    /// <summary>If a fold starts on <paramref name="docLine"/>, the last hidden line; otherwise -1.</summary>
    private long FoldEndAt(long docLine)
    {
        foreach (var (header, last) in _folds)
        {
            if (header == docLine)
            {
                return last;
            }

            if (header > docLine)
            {
                break;
            }
        }

        return -1;
    }

    private long NextVisibleDoc(long docLine)
    {
        var end = FoldEndAt(docLine);
        return end >= 0 ? end + 1 : docLine + 1;
    }

    private long PrevVisibleDoc(long docLine)
    {
        var line = docLine - 1;
        while (line >= 0 && IsHidden(line))
        {
            line--;
        }

        return Math.Max(0, line);
    }

    // --- word wrap (display rows: a wrapped line takes several; a hidden line none) ---

    private static readonly int[] _singleRow = [0];
    private bool _wordWrap;
    private long[]? _rowPrefix;
    private int _rowPrefixCells = -1;

    /// <summary>Soft-wraps long lines at the window's width, breaking after spaces where it can. Notes only, not huge files.</summary>
    public bool WordWrap
    {
        get => _wordWrap;
        set
        {
            if (_wordWrap == value)
            {
                return;
            }

            var top = _document == null ? 0 : FirstVisibleDocumentLine;
            _wordWrap = value;
            _rowPrefix = null;
            _horizontalOffset = 0;
            _firstVisibleLine = _document == null ? 0 : Clamp(DocToDisplay(top), 0, MaxFirstLine());
            EnsureCaretVisible();
            InvalidateVisual();
            ViewChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private bool IsWrapping => _wordWrap && _document is InMemoryDocument;

    /// <summary>Cells one row holds: the text area's width. Before layout, effectively unlimited.</summary>
    private int WrapCells => Bounds.Width <= 0 || _charWidth <= 0
        ? int.MaxValue / 4
        : Math.Max(10, (int)Math.Floor((Bounds.Width - _gutterWidth - (TEXT_PADDING * 2)) / _charWidth));

    /// <summary>The column each row of <paramref name="view"/> starts at; one row when not wrapping or when it fits.</summary>
    private int[] RowStarts(LineView view)
    {
        var text = view.Text;
        var width = WrapCells;
        if (!IsWrapping || text.Length == 0 || (view.Format == null && text.Length <= width && text.IndexOf('\t') < 0))
        {
            return _singleRow;
        }

        var xs = view.Format == null ? null : LayoutOf(view).X;
        List<int> starts = [0];
        var rowStart = 0;
        var rowStartCell = 0.0;
        var cell = 0.0;
        var lastBreak = -1;
        for (var i = 0; i < text.Length; i++)
        {
            var next = xs != null ? xs[i + 1] / _charWidth
                : text[i] == '\t' ? cell + TabCells - (cell % TabCells) : cell + 1;
            if (next - rowStartCell > width && i > rowStart)
            {
                // Break after the last space in the row when there is one, else mid-word.
                var breakAt = lastBreak > rowStart ? lastBreak : i;
                starts.Add(breakAt);
                rowStart = breakAt;
                rowStartCell = CellOf(view, breakAt);
                lastBreak = -1;
            }

            if (text[i] is ' ' or '\t')
            {
                lastBreak = i + 1;
            }

            cell = next;
        }

        return [.. starts];
    }

    /// <summary>Row index where each document line starts (hidden lines take none); built on demand, dropped on any change.</summary>
    private long[] RowPrefix()
    {
        var count = _document?.LineCount ?? 0;
        var cells = WrapCells;
        if (_rowPrefix != null && _rowPrefixCells == cells && _rowPrefix.Length == count + 1)
        {
            return _rowPrefix;
        }

        var prefix = new long[count + 1];
        for (long i = 0; i < count; i++)
        {
            prefix[i + 1] = prefix[i] + (IsHidden(i) ? 0 : RowStarts(View(i)).Length);
        }

        _rowPrefix = prefix;
        _rowPrefixCells = cells;
        return prefix;
    }

    /// <summary>Which row of its line <paramref name="column"/> is on (0 when not wrapping).</summary>
    private int SubRowOf(LineView view, int column)
    {
        if (!IsWrapping)
        {
            return 0;
        }

        var starts = RowStarts(view);
        var row = 0;
        for (var i = 1; i < starts.Length && starts[i] <= column; i++)
        {
            row = i;
        }

        return row;
    }

    /// <summary>The first cell of row <paramref name="row"/> of <paramref name="view"/> (0 when not wrapping).</summary>
    private double RowShiftCells(LineView view, int row) =>
        IsWrapping && row > 0 ? CellOf(view, RowStarts(view)[Math.Min(row, RowStarts(view).Length - 1)]) : 0;

    /// <summary>The display row the caret is on.</summary>
    private long CaretRow => DocToDisplay(_caretLine) + SubRowOf(CaretView, _caretColumn);

    /// <summary>The caret's cell within its row.</summary>
    private double CaretCellInRow
    {
        get
        {
            var view = CaretView;
            return CellOf(view, _caretColumn) - RowShiftCells(view, SubRowOf(view, _caretColumn));
        }
    }

    /// <summary>The column at cell <paramref name="cell"/> of row <paramref name="row"/>, kept inside that row.</summary>
    private int ColumnInRow(LineView view, int row, double cell, bool floor = false)
    {
        if (!IsWrapping)
        {
            return ColumnAtCell(view, cell, floor);
        }

        var starts = RowStarts(view);
        row = Math.Clamp(row, 0, starts.Length - 1);
        var column = ColumnAtCell(view, cell + CellOf(view, starts[row]), floor);
        if (row + 1 < starts.Length)
        {
            column = Math.Min(column, Math.Max(starts[row], starts[row + 1] - 1));
        }

        return Math.Max(column, starts[row]);
    }

    /// <summary>The row of its line that display row <paramref name="display"/> is, for line <paramref name="docLine"/>.</summary>
    private int RowWithinLine(long display, long docLine) =>
        IsWrapping ? (int)Math.Max(0, display - DocToDisplay(docLine)) : 0;

    /// <summary>The document line shown at a given visible (display) index.</summary>
    private long DisplayToDoc(long display)
    {
        if (IsWrapping)
        {
            var prefix = RowPrefix();
            var lo = 0L;
            long hi = Math.Max(0, prefix.Length - 2);
            while (lo < hi)
            {
                var mid = (lo + hi + 1) / 2;
                if (prefix[mid] <= display)
                {
                    lo = mid;
                }
                else
                {
                    hi = mid - 1;
                }
            }

            return IsHidden(lo) ? PrevVisibleDoc(lo) : lo;
        }

        long doc = display;
        foreach (var (header, last) in _folds)
        {
            if (doc > header)
            {
                doc += last - header;
            }
        }

        return doc;
    }

    private long DocToDisplay(long docLine) => IsWrapping
        ? RowPrefix()[Clamp(docLine, 0, _document!.LineCount)]
        : docLine - HiddenBefore(docLine);

    private long SkipHidden(long docLine, bool forward)
    {
        if (!IsHidden(docLine))
        {
            return docLine;
        }

        if (forward)
        {
            foreach (var (header, last) in _folds)
            {
                if (docLine > header && docLine <= last)
                {
                    return Math.Min(last + 1, Math.Max(0, (_document?.LineCount ?? 1) - 1));
                }
            }

            return docLine;
        }

        return PrevVisibleDoc(docLine);
    }

    /// <summary>Collapses the lines the selection touches under their first line.</summary>
    public void CollapseSelection()
    {
        if (_document == null)
        {
            return;
        }

        var (start, end) = SelectedLineRange;
        AddFold(start, end);
    }

    /// <summary>Expands the fold on (or containing) the caret line.</summary>
    public void ExpandAtCaret()
    {
        for (var i = 0; i < _folds.Count; i++)
        {
            if (_caretLine >= _folds[i].Header && _caretLine <= _folds[i].Last)
            {
                _folds.RemoveAt(i);
                AfterFoldsChanged();
                return;
            }
        }
    }

    /// <summary>Expands every collapsed region.</summary>
    public void UnfoldAll()
    {
        if (_folds.Count > 0)
        {
            _folds.Clear();
            AfterFoldsChanged();
        }
    }

    private void AddFold(long header, long last)
    {
        if (last <= header || _document == null)
        {
            return;   // need at least one line to hide
        }

        // Drop any existing folds that overlap the new range, then insert in order.
        _folds.RemoveAll(f => !(f.Last < header || f.Header > last));
        var index = _folds.FindIndex(f => f.Header > header);
        if (index < 0)
        {
            _folds.Add((header, last));
        }
        else
        {
            _folds.Insert(index, (header, last));
        }

        // The caret must not sit on a now-hidden line.
        if (IsHidden(_caretLine))
        {
            _caretLine = _anchorLine = header;
            _caretColumn = _anchorColumn = 0;
        }

        AfterFoldsChanged();
    }

    /// <summary>True when the caret line is a collapsed region's first line or inside one.</summary>
    public bool HasFoldAtCaret => _folds.Exists(fold => _caretLine >= fold.Header && _caretLine <= fold.Last);

    /// <summary>True when any region is collapsed.</summary>
    public bool HasFolds => _folds.Count > 0;

    /// <summary>True when the selection covers more than one line, so it can be collapsed.</summary>
    public bool CanCollapseSelection => _document != null && SelectedLineRange.StartLine < SelectedLineRange.EndLine;

    /// <summary>
    /// Moves the folds after an edit. The caret ends an edit at the end of what was inserted (or where text was deleted), so the
    /// changed lines are the <c>delta</c> lines just above it (inserted) or the ones that followed it (deleted). Folds wholly before
    /// the change stay, folds wholly after move by the difference, and a fold the change touched is opened.
    /// </summary>
    private void ShiftFoldsAfterEdit()
    {
        _rowPrefix = null;
        var count = _document?.LineCount ?? 0;
        var delta = count - _foldLineCount;
        _foldLineCount = count;
        if (_folds.Count == 0 || delta == 0)
        {
            return;
        }

        // In the old numbering, the edit replaced lines [from, to].
        var from = delta > 0 ? _caretLine - delta : _caretLine;
        var to = delta > 0 ? _caretLine - delta : _caretLine - delta;
        for (var i = _folds.Count - 1; i >= 0; i--)
        {
            var (header, last) = _folds[i];
            if (last < from)
            {
                continue;
            }

            if (header > to)
            {
                _folds[i] = (header + delta, last + delta);
                continue;
            }

            _folds.RemoveAt(i);
        }

        _folds.RemoveAll(fold => fold.Header < 0 || fold.Last >= count || fold.Last <= fold.Header);
    }

    /// <summary>A click in the fold margin: opens a collapsed region, or collapses the selection from its first line.</summary>
    private bool OnFoldMarginPressed(Point point)
    {
        if (_document == null || _document.LineCount == 0)
        {
            return false;
        }

        var display = Clamp(DisplayAtY(point.Y), 0, Math.Max(0, VisibleLineCount - 1));
        var line = DisplayToDoc(display);
        if (ExpandFoldAt(line))
        {
            return true;
        }

        var (start, end) = SelectedLineRange;
        if (HasSelection && end > start && line == start)
        {
            CollapseSelection();
            return true;
        }

        return false;
    }

    private IBrush? _currentLineBrush;
    private ThemeVariant? _currentLineTheme;

    /// <summary>The current-line band: the theme's <c>EditorCurrentLineBrush</c>, else a faint tint.</summary>
    private IBrush CurrentLineBrush()
    {
        if (_currentLineBrush != null && _currentLineTheme == ActualThemeVariant)
        {
            return _currentLineBrush;
        }

        _currentLineTheme = ActualThemeVariant;
        _currentLineBrush = this.TryFindResource("EditorCurrentLineBrush", ActualThemeVariant, out var value) && value is IBrush brush
            ? brush
            : new SolidColorBrush(ActualThemeVariant == ThemeVariant.Dark ? Color.FromArgb(0x14, 0xFF, 0xFF, 0xFF) : Color.FromArgb(0x0D, 0x00, 0x00, 0x00));
        return _currentLineBrush;
    }

    /// <summary>Opens the region whose first line is <paramref name="header"/>; false when there is none.</summary>
    private bool ExpandFoldAt(long header)
    {
        var index = _folds.FindIndex(fold => fold.Header == header);
        if (index < 0)
        {
            return false;
        }

        _folds.RemoveAt(index);
        AfterFoldsChanged();
        return true;
    }

    private void AfterFoldsChanged()
    {
        _rowPrefix = null;
        _foldLineCount = _document?.LineCount ?? 0;
        _firstVisibleLine = Clamp(_firstVisibleLine, 0, MaxFirstLine());
        EnsureCaretVisible();
        InvalidateVisual();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RestartCaret()
    {
        _caretOn = true;
        _caretBlink.Stop();
        _caretBlink.Start();
    }

    private static long Clamp(long value, long min, long max) => value < min ? min : value > max ? max : value;

    private IBrush ResolveBrush(string key, Color fallback)
    {
        // Resolve against the control's actual light/dark variant. The plain TryFindResource(key) is not
        // theme-aware and would always return the first (Dark) entry from the theme dictionaries.
        if (this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush)
        {
            return brush;
        }

        return new SolidColorBrush(fallback);
    }
}

/// <summary>What <see cref="HugeEditor.TextPasted"/> reports.</summary>
internal sealed class PastedTextEventArgs(string text, bool documentWasBlank) : EventArgs
{
    public string Text => text;

    public bool DocumentWasBlank => documentWasBlank;
}
