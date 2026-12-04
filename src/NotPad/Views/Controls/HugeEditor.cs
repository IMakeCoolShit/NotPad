using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using NotPad.Core;
using NotPad.Core.LargeFiles;
using NotPad.Core.Notes;

namespace NotPad.Views.Controls;

/// <summary>
/// A text editor drawn directly over an <see cref="IEditorDocument"/> (a note or a <see cref="HugeTextDocument"/>):
/// only the visible lines are ever measured or drawn, so a file of any size scrolls and edits at a constant memory cost.
/// </summary>
/// <remarks>
/// Plain lines use the monospaced editor font, so mapping a point to a (line, column) is arithmetic; only note lines
/// that carry fonts of their own are measured (<see cref="LayoutOf"/>). The class is split by concern across the
/// <c>HugeEditor.*.cs</c> partial files.
/// </remarks>
internal sealed partial class HugeEditor : Control
{
    private const double TEXT_PADDING = 8;

    private readonly DispatcherTimer _caretBlink;
    private readonly Cursor _ibeamCursor = new(StandardCursorType.Ibeam);
    private readonly Cursor _handCursor = new(StandardCursorType.Hand);
    private IEditorDocument? _document;
    private SyntaxHighlighter? _highlighter;
    private FindPattern? _highlight;
    private Func<string, bool>? _isAttachmentName;
    private Action<string, long?>? _openAttachment;
    private Action<Uri>? _openWebLink;
    private bool _listContinuation;
    private bool _showLineNumbers = true;

    /// <summary>The note whose changes this control follows, so edits made elsewhere (the Todos panel) repaint at once.</summary>
    private InMemoryDocument? _observedDocument;

    /// <summary>
    /// A caret reveal requested before the first layout. Scrolling against an empty viewport corrupts the offsets, so
    /// the first Render does it once the real size is known.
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
            InvalidateVisual();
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

    /// <summary>Where the editor reports a problem it recovers from by itself (a find-all pattern that timed out). Optional.</summary>
    internal ILogSink? Log { get; set; }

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

    /// <summary>Binds the control to a document (or clears it). Resets the caret and the view.</summary>
    public void SetDocument(IEditorDocument? document)
    {
        if (_observedDocument != null)
        {
            _observedDocument.Changed -= OnObservedDocumentChanged;
            _observedDocument.FormatsLoaded -= OnObservedDocumentChanged;
            _observedDocument.Reloaded -= OnObservedDocumentReloaded;
        }

        _observedDocument = document as InMemoryDocument;
        if (_observedDocument != null)
        {
            _observedDocument.Changed += OnObservedDocumentChanged;
            _observedDocument.FormatsLoaded += OnObservedDocumentChanged;
            _observedDocument.Reloaded += OnObservedDocumentReloaded;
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
        // A change made elsewhere can shorten the note under the caret; the editor's own edits place it again afterwards.
        if (_document != null)
        {
            _caretLine = Clamp(_caretLine, 0, Math.Max(0, _document.LineCount - 1));
            _caretColumn = Math.Clamp(_caretColumn, 0, _document.GetLineLength(_caretLine));
            _anchorLine = Clamp(_anchorLine, 0, Math.Max(0, _document.LineCount - 1));
            _anchorColumn = Math.Clamp(_anchorColumn, 0, _document.GetLineLength(_anchorLine));
        }

        SyncFoldsAfterOutsideChange();
        _rowPrefix = null;
        RecomputeGutter();
        InvalidateVisual();
        ViewChanged?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>The shown note was reloaded with new text: the caret, selection and folds pointed into the old.</summary>
    private void OnObservedDocumentReloaded(object? sender, EventArgs e)
    {
        Refresh();
        CaretMoved?.Invoke(this, EventArgs.Empty);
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

    /// <summary>True when the document is code (C#, JavaScript...); auto-closing applies only then.</summary>
    public bool IsCodeLanguage { get; set; }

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

    private void RestartCaret()
    {
        _caretOn = true;
        _caretBlink.Stop();
        _caretBlink.Start();
    }

    private static long Clamp(long value, long min, long max) => value < min ? min : value > max ? max : value;

    private IBrush ResolveBrush(string key, Color fallback)
    {
        // The plain TryFindResource(key) is not theme-aware and always returns the Dark entry.
        if (this.TryFindResource(key, ActualThemeVariant, out var value) && value is IBrush brush)
        {
            return brush;
        }

        return new SolidColorBrush(fallback);
    }
}
