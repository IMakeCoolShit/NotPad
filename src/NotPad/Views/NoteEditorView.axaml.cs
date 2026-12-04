using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using NotPad.Core;
using NotPad.Core.LargeFiles;
using NotPad.Core.Notes;
using NotPad.Core.Spelling;
using NotPad.ViewModels;
using NotPad.Views.Controls;
using TextMateSharp.Registry;

namespace NotPad.Views;

/// <summary>
/// The one editor host for every tab. A normal note draws its in-memory document; a huge file draws the
/// same custom editor over a disk-backed document, with a one-time indexing overlay until it is ready.
/// The chrome — toolbar, find bar, status — is identical; only the search and save backends differ.
/// </summary>
/// <remarks>
/// One editor control for every tab, not one per tab. Switching tabs swaps the document the editor
/// draws over. This control lives for the process; its editor subscriptions are acquired once in the
/// constructor, and a huge tab's view-model subscriptions are taken and released per <see cref="ApplyTab"/>.
/// </remarks>
public partial class NoteEditorView : UserControl
{
    /// <summary>The TextMate registry, handed down from the shell so this view holds no services.</summary>
    public static readonly StyledProperty<IRegistryOptions?> RegistryProperty =
        AvaloniaProperty.Register<NoteEditorView, IRegistryOptions?>(nameof(Registry));

    /// <summary>The editor font size, driven by the View menu's zoom commands.</summary>
    public static readonly StyledProperty<int> EditorFontSizeProperty =
        AvaloniaProperty.Register<NoteEditorView, int>(
            nameof(EditorFontSize), defaultValue: AppConstants.DEFAULT_EDITOR_FONT_SIZE);

    /// <summary>Whether the gutter shows line numbers. Drives both a note and a huge file identically.</summary>
    public static readonly StyledProperty<bool> ShowLineNumbersProperty =
        AvaloniaProperty.Register<NoteEditorView, bool>(nameof(ShowLineNumbers));

    /// <summary>Whether the function column beside the line numbers is drawn. Notes only; a huge file never has one.</summary>
    public static readonly StyledProperty<bool> ShowFunctionColumnProperty =
        AvaloniaProperty.Register<NoteEditorView, bool>(nameof(ShowFunctionColumn), defaultValue: true);

    /// <summary>Kept for the View menu's toggle. The custom editor is always monospaced, so this is a no-op.</summary>
    public static readonly StyledProperty<bool> UseMonospaceFontProperty =
        AvaloniaProperty.Register<NoteEditorView, bool>(nameof(UseMonospaceFont));

    private NoteTabViewModel? _tab;
    private LargeFileViewModel? _hugeFile;          // the huge VM this view is subscribed to, or null
    private AttachmentsPanelViewModel? _attachments;
    private bool _documentReady;
    private (NoteTabViewModel Tab, EditorPlace Place)? _pendingPlace;              // Back to a tab whose document is not ready yet
    private (NoteTabViewModel Tab, long Line, int Column, int Length)? _pendingSelection;
    private bool _syncingScroll;
    private ISpellChecker? _spellChecker;
    private bool _spellingEnabled;
    private ISpellChecker? _activeSpellChecker;     // what the editor is squiggling with for this tab, or null

    /// <summary>Set by the shell: a file dropped on a fresh note's drop zone opens in that note.</summary>
    internal Func<string, Task>? OpenFileIntoNote { get; set; }

    /// <summary>Set by the shell: Ctrl+click on a web address, routed through the shell service.</summary>
    internal Action<Uri>? OpenWebAddress { get; set; }

    /// <summary>Set by the shell: a short message on the status strip.</summary>
    internal Action<string>? ShowStatus { get; set; }

    /// <summary>Set by the shell: false while an overlay owns the keyboard, so a tab change does not pull focus from it.</summary>
    internal Func<bool>? CanTakeFocus { get; set; }

    /// <summary>Set by the shell: the drop zone's Browse button.</summary>
    internal Func<Task>? BrowseForFile { get; set; }

    /// <summary>Set by the shell: Ctrl+S saves the tab (to its file, the database, or in place for a huge file).</summary>
    internal Func<Task>? SaveRequested { get; set; }

    /// <summary>Set by the shell: Ctrl+mouse wheel in the editor, +1 to zoom in and -1 to zoom out (one call per notch).</summary>
    internal Action<int>? ZoomRequested { get; set; }

    /// <summary>Set by the shell: the spell checker. Squiggles show only when <see cref="SpellingEnabled"/> and the tab is prose.</summary>
    internal ISpellChecker? SpellChecker
    {
        get => _spellChecker;
        set
        {
            _spellChecker = value;
            ApplySpelling();
        }
    }

    /// <summary>Set by the shell: the global "Check spelling" toggle. Changing it re-applies to the current tab.</summary>
    internal bool SpellingEnabled
    {
        get => _spellingEnabled;
        set
        {
            _spellingEnabled = value;
            ApplySpelling();
        }
    }

    /// <summary>What the editor is checking the current tab with, or null when spelling does not apply to it.</summary>
    internal ISpellChecker? ActiveSpellChecker => _activeSpellChecker;

    /// <summary>Set by the shell: where the editor logs a problem it recovered from by itself. Optional.</summary>
    internal ILogSink? Log
    {
        get => Editor.Log;
        set => Editor.Log = value;
    }

    public NoteEditorView()
    {
        InitializeComponent();

        DataContextChanged += OnDataContextChanged;

        Editor.CaretMoved += OnEditorCaretMoved;
        Editor.Edited += OnEditorEdited;
        Editor.ViewChanged += (_, _) => SyncScrollBar();
        Editor.SaveRequested += (_, _) => _ = SaveRequested?.Invoke();
        Editor.SearchRequested += (_, _) => OpenFindBar(replace: false);
        Editor.ZoomRequested += (_, step) => ZoomRequested?.Invoke(step);
        Editor.ContextRequested += OnEditorContextRequested;
        Editor.FunctionMenuRequested += OnFunctionMenuRequested;
        Editor.FunctionColumnToggleRequested += (_, _) => ToggleFunctionColumn?.Invoke();
        Editor.HiddenFunctionsChanged += (_, _) => ShowStatus?.Invoke(HugeEditor.FUNCTION_COLUMN_HIDDEN_MESSAGE);

        Editor.AddHandler(KeyDownEvent, OnEditorTunnelKeyDown, RoutingStrategies.Tunnel);
        Editor.PasteInterceptor = HandleEditorPasteAsync;
        Editor.TextPasted += OnEditorTextPasted;
        VScroll.Scroll += OnScrollBarScrolled;

        FindBox.KeyDown += OnFindBoxKeyDown;
        ReplaceBox.KeyDown += OnFindBoxKeyDown;
        FindNextButton.Click += (_, _) => _ = FindAsync(forward: true);
        FindPrevButton.Click += (_, _) => _ = FindAsync(forward: false);
        ReplaceButton.Click += (_, _) => _ = ReplaceOneAsync();
        ReplaceAllButton.Click += (_, _) => _ = ReplaceAllAsync();
        FindCloseButton.Click += (_, _) => CloseFindBar();
        FindBox.TextChanged += (_, _) => OnFindQueryChanged();
        MatchCaseCheck.IsCheckedChanged += (_, _) => OnFindQueryChanged();
        WholeWordCheck.IsCheckedChanged += (_, _) => OnFindQueryChanged();
        RegexCheck.IsCheckedChanged += (_, _) => OnFindQueryChanged();
        FromLineBox.TextChanged += (_, _) => _ = UpdateCountAsync();
        ToLineBox.TextChanged += (_, _) => _ = UpdateCountAsync();

        DropZone.AddHandler(DragDrop.DragEnterEvent, OnZoneDragOver, RoutingStrategies.Bubble, handledEventsToo: true);
        DropZone.AddHandler(DragDrop.DragOverEvent, OnZoneDragOver, RoutingStrategies.Bubble, handledEventsToo: true);
        DropZone.AddHandler(DragDrop.DropEvent, OnZoneDropAsync, RoutingStrategies.Bubble, handledEventsToo: true);
        BrowseButton.Click += OnBrowseClickAsync;

        DragDrop.SetAllowDrop(Editor, true);
        Editor.AddHandler(DragDrop.DragEnterEvent, OnEditorDragOver, RoutingStrategies.Bubble, handledEventsToo: true);
        Editor.AddHandler(DragDrop.DragOverEvent, OnEditorDragOver, RoutingStrategies.Bubble, handledEventsToo: true);
        Editor.AddHandler(DragDrop.DropEvent, OnEditorDropAsync, RoutingStrategies.Bubble, handledEventsToo: true);

        ApplyTab(null);
    }

    public IRegistryOptions? Registry
    {
        get => GetValue(RegistryProperty);
        set => SetValue(RegistryProperty, value);
    }

    /// <summary>The panel whose tiles a <c>[name]</c> in the text can point at.</summary>
    internal AttachmentsPanelViewModel? Attachments
    {
        get => _attachments;
        set
        {
            if (_attachments != null)
            {
                _attachments.Items.CollectionChanged -= OnAttachmentItemsChanged;
                _attachments.AttachmentRenamed -= OnAttachmentRenamed;
            }

            _attachments = value;

            if (_attachments != null)
            {
                _attachments.Items.CollectionChanged += OnAttachmentItemsChanged;
                _attachments.AttachmentRenamed += OnAttachmentRenamed;
            }

            Editor.InvalidateVisual();
        }
    }

    public int EditorFontSize
    {
        get => GetValue(EditorFontSizeProperty);
        set => SetValue(EditorFontSizeProperty, value);
    }

    public bool ShowLineNumbers
    {
        get => GetValue(ShowLineNumbersProperty);
        set => SetValue(ShowLineNumbersProperty, value);
    }

    /// <summary>Flips View > Function Column; called when the column's collapse edge or collapsed strip is clicked.</summary>
    public Action? ToggleFunctionColumn { get; set; }

    public bool ShowFunctionColumn
    {
        get => GetValue(ShowFunctionColumnProperty);
        set => SetValue(ShowFunctionColumnProperty, value);
    }

    public bool UseMonospaceFont
    {
        get => GetValue(UseMonospaceFontProperty);
        set => SetValue(UseMonospaceFontProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);

        if (change.Property == RegistryProperty)
        {
            Editor.SetSyntax(Registry, ScopeNameOf(_tab));
        }
        else if (change.Property == EditorFontSizeProperty)
        {
            Editor.FontSize = EditorFontSize;
        }
        else if (change.Property == ShowLineNumbersProperty)
        {
            Editor.ShowLineNumbers = ShowLineNumbers;
        }
        else if (change.Property == ShowFunctionColumnProperty)
        {
            Editor.ShowFunctionColumn = ShowFunctionColumn;
        }
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        FocusEditorIfReady();
    }

    /// <summary>True when the function verbs (Toggle Todo, Convert, the Line Function menu) can act on the shown tab.</summary>
    internal bool CanUseLineFunctions => _tab is { SupportsLineFunctions: true } && _documentReady && CanEdit;

    /// <summary>True when Copy with Functions has something to copy: a selection in a tab that has functions.</summary>
    internal bool CanCopyWithFunctions => _tab is { SupportsLineFunctions: true } && _documentReady && Editor.HasSelection;

    /// <summary>Moves the caret to a one-based line and focuses the editor.</summary>
    internal void GoToLine(int line) => GoToPosition(line, 1);

    /// <summary>Moves the caret to a one-based line and column, both clamped, and focuses the editor.</summary>
    internal void GoToPosition(int line, int column)
    {
        if (_tab == null || !_documentReady)
        {
            return;
        }

        var target = Math.Clamp((long)line, 1, Math.Max(1, Editor.TotalLines)) - 1;
        Editor.MoveCaretTo(target, Math.Max(0, column - 1));
        FocusEditor();
    }

    /// <summary>The caret and first visible document line, or null when no document is showing.</summary>
    internal EditorPlace? ReadPlace()
    {
        if (_tab == null || !_documentReady)
        {
            return null;
        }

        var (line, column) = Editor.CaretPosition;
        return new EditorPlace(line, column, Editor.FirstVisibleDocumentLine);
    }

    /// <summary>Puts the caret and scroll position back, clamped; applied when the document is ready if it is not yet.</summary>
    internal void RestorePlace(EditorPlace place)
    {
        if (_tab == null)
        {
            return;
        }

        if (!_documentReady)
        {
            _pendingSelection = null;
            _pendingPlace = (_tab, place);
            return;
        }

        Editor.RestoreView(place.CaretLine, place.CaretColumn, place.FirstVisibleLine);
        FocusEditor();
    }

    /// <summary>Selects <paramref name="length"/> characters at a zero-based line and column, scrolls them into view and focuses.</summary>
    internal void SelectInLine(long line, int column, int length)
    {
        if (_tab == null)
        {
            return;
        }

        if (!_documentReady)
        {
            _pendingPlace = null;
            _pendingSelection = (_tab, line, column, length);
            return;
        }

        var start = Math.Max(0, column);
        Editor.SetSelection(line, start, line, start + Math.Max(0, length));
        FocusEditor();
    }

    /// <summary>Inserts text at the caret, replacing any selection, as one undo step. A no-op when the tab cannot be edited.</summary>
    internal void InsertTextAtCaret(string text)
    {
        if (!CanEdit || string.IsNullOrEmpty(text))
        {
            return;
        }

        Editor.Insert(text);
        FocusEditor();
    }

    /// <summary>
    /// As <see cref="InsertTextAtCaret(string)"/>, with <paramref name="encodedFunctions"/> (the
    /// <see cref="LineFunctionCodec"/> value for <paramref name="text"/>) put on the inserted lines. Null, or a value
    /// that decodes to nothing, is a plain insert.
    /// </summary>
    internal void InsertTextAtCaret(string text, string? encodedFunctions)
    {
        if (!CanEdit || string.IsNullOrEmpty(text))
        {
            return;
        }

        var lines = LineFunctionCodec.SplitLines(text);
        if (LineFunctionCodec.Decode(encodedFunctions, lines, out _) is not { } functions)
        {
            InsertTextAtCaret(text);
            return;
        }

        Editor.InsertWithFunctions(lines, functions);
        FocusEditor();
    }

    // --- tab wiring -------------------------------------------------------

    private void OnDataContextChanged(object? sender, EventArgs e) => ApplyTab(DataContext as NoteTabViewModel);

    private void ApplyTab(NoteTabViewModel? tab)
    {
        if (_hugeFile != null)
        {
            _hugeFile.DocumentChanged -= OnHugeDocumentChanged;
            _hugeFile.ViewInvalidated -= OnHugeViewInvalidated;
            _hugeFile.ScrollToLineRequested -= OnHugeScrollToLine;
            _hugeFile.PropertyChanged -= OnHugePropertyChanged;
            _hugeFile = null;
        }

        if (_tab != null)
        {
            _tab.PropertyChanged -= OnTabPropertyChanged;
        }

        _tab = tab;
        _documentReady = false;
        _searchCts?.Cancel();
        CloseFindBar();
        IndexingOverlay.IsVisible = false;
        IndexingFailure.IsVisible = false;

        if (tab == null)
        {
            Editor.SetDocument(null);
            EditorArea.IsVisible = false;
            EmptyHint.IsVisible = true;
        }
        else if (tab.IsHugeFile)
        {
            EditorArea.IsVisible = true;
            EmptyHint.IsVisible = false;

            Editor.SetSyntax(Registry, tab.HugeFile!.ScopeName);
            Editor.SetAttachmentLinks(null, null);   // no attachment links, task marks or spelling over a huge file
            Editor.SetFunctionColumn(false);
            Editor.SetListContinuation(false);
            Editor.SetWebLinks(OpenWebLink);
            Editor.FontSize = EditorFontSize;
            Editor.ShowLineNumbers = ShowLineNumbers;
            Editor.ShowFunctionColumn = ShowFunctionColumn;

            _hugeFile = tab.HugeFile;
            _hugeFile.DocumentChanged += OnHugeDocumentChanged;
            _hugeFile.ViewInvalidated += OnHugeViewInvalidated;
            _hugeFile.ScrollToLineRequested += OnHugeScrollToLine;
            _hugeFile.PropertyChanged += OnHugePropertyChanged;

            if (tab.HugeFile.Document != null)
            {
                Editor.SetDocument(tab.HugeFile.Document);
                _documentReady = true;
                ApplyPendingPlace();
            }
            else if (tab.HugeFile.HasFailure)
            {
                Editor.SetDocument(null);
                IndexingFailure.Text = tab.HugeFile.FailureText ?? string.Empty;
                IndexingFailure.IsVisible = true;
            }
            else
            {
                Editor.SetDocument(null);
                IndexingOverlay.IsVisible = true;
            }
        }
        else
        {
            EditorArea.IsVisible = true;
            EmptyHint.IsVisible = false;

            ApplyNoteLanguage(tab);
            Editor.SetAttachmentLinks(IsAttachmentName, OpenAttachmentLink);
            Editor.SetFunctionColumn(tab.SupportsLineFunctions);
            Editor.SetListContinuation(true);
            Editor.SetWebLinks(OpenWebLink);
            Editor.FontSize = EditorFontSize;
            Editor.ShowLineNumbers = ShowLineNumbers;
            Editor.ShowFunctionColumn = ShowFunctionColumn;
            Editor.SetDocument(tab.EditorDocument);
            Editor.WordWrap = tab.WordWrap;

            if (tab.EditorDocument is InMemoryDocument memory)
            {
                var (line, column) = memory.OffsetToPosition(tab.CaretOffset);
                Editor.MoveCaretTo(line, column);
            }

            _documentReady = true;
            ApplyPendingPlace();
            tab.PropertyChanged += OnTabPropertyChanged;
        }

        ApplySpelling();
        ApplyPatternAvailability();
        UpdateFreshNoteLayout();
        SyncScrollBar();
        FocusEditorIfReady();
    }

    private void OnTabPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_tab == null)
        {
            return;
        }

        if (e.PropertyName == nameof(NoteTabViewModel.ScopeName))
        {
            if (_tab.IsHugeFile)
            {
                Editor.SetSyntax(Registry, _tab.HugeFile?.ScopeName);
            }
            else
            {
                ApplyNoteLanguage(_tab);
            }

            ApplySpelling();
        }
        else if (e.PropertyName is nameof(NoteTabViewModel.LanguageId) or nameof(NoteTabViewModel.SpellCheckEffective))
        {
            ApplySpelling();   // plain text and Markdown are checked, code is not, and a note can opt out
        }
        else if (e.PropertyName == nameof(NoteTabViewModel.WordWrap))
        {
            Editor.WordWrap = _tab.WordWrap;
        }
        else if (e.PropertyName == nameof(NoteTabViewModel.SupportsLineFunctions))
        {
            Editor.SetFunctionColumn(_tab.SupportsLineFunctions);   // a streamed file has no functions
        }
        else if (e.PropertyName is nameof(NoteTabViewModel.LinkedFilePath)
                 or nameof(NoteTabViewModel.IsStreaming)
                 or nameof(NoteTabViewModel.HasBeenTyped)
                 or nameof(NoteTabViewModel.StreamingText))
        {
            UpdateFreshNoteLayout();
        }
    }

    /// <summary>
    /// A fresh note (empty, unlinked, never typed in) keeps the top fifth for typing and offers the rest
    /// as a place to drop an existing file. Text, a link, a file — or being a huge file — retires it.
    /// </summary>
    private void UpdateFreshNoteLayout()
    {
        var tab = _tab;
        var fresh = tab != null && !tab.IsHugeFile && tab.LinkedFilePath == null
            && !tab.IsStreaming && !tab.HasBeenTyped && tab.ContentLength == 0;

        Grid.SetRowSpan(EditorArea, fresh ? 1 : 2);
        DropZone.IsVisible = fresh;

        var streaming = tab is { IsStreaming: true };
        StreamingBanner.IsVisible = streaming;
        StreamingText.Text = tab?.StreamingText ?? string.Empty;
    }

    private void OnEditorEdited(object? sender, EventArgs e)
    {
        if (_tab is { IsHugeFile: true } tab)
        {
            tab.HugeFile?.MarkModified();   // huge dirty tracking follows the document's own state
        }

        if (DropZone.IsVisible)
        {
            UpdateFreshNoteLayout();
        }

        SyncScrollBar();
    }

    private bool CanEdit => _tab is { IsStreaming: false } && _documentReady;

    // --- caret / scrollbar ------------------------------------------------

    private void OnEditorCaretMoved(object? sender, EventArgs e)
    {
        if (_tab == null)
        {
            return;
        }

        var (line, col) = Editor.CaretPosition;
        _tab.CaretLine = (int)line + 1;
        _tab.CaretColumn = col + 1;
        if (!_tab.IsHugeFile && _tab.EditorDocument is InMemoryDocument memory)
        {
            _tab.CaretOffset = memory.PositionToOffset(line, col);   // an offset is meaningless for a huge file
        }
    }

    private void SyncScrollBar()
    {
        _syncingScroll = true;
        var total = Editor.TotalLines;
        var viewport = Editor.ViewportLines;
        VScroll.Maximum = Math.Max(0, total - 1);
        VScroll.ViewportSize = viewport;
        VScroll.LargeChange = viewport;
        VScroll.Value = Editor.FirstVisibleLine;
        _syncingScroll = false;

        if (_tab is { IsHugeFile: true } tab)
        {
            tab.HugeFile?.SetActiveLine(Editor.FirstVisibleLine);   // search starts near the viewport
        }
    }

    private void OnScrollBarScrolled(object? sender, ScrollEventArgs e)
    {
        if (!_syncingScroll)
        {
            Editor.ScrollToLine((long)VScroll.Value);
        }
    }

    // --- helpers ----------------------------------------------------------

    /// <summary>A place or selection asked for before this tab's document was ready, applied instead of the tab's own caret.</summary>
    private void ApplyPendingPlace()
    {
        var place = _pendingPlace;
        var selection = _pendingSelection;
        _pendingPlace = null;
        _pendingSelection = null;

        if (place is { } pendingPlace && ReferenceEquals(pendingPlace.Tab, _tab))
        {
            RestorePlace(pendingPlace.Place);
        }
        else if (selection is { } pendingSelection && ReferenceEquals(pendingSelection.Tab, _tab))
        {
            SelectInLine(pendingSelection.Line, pendingSelection.Column, pendingSelection.Length);
        }
    }

    private void FocusEditorIfReady()
    {
        if (_tab == null || TopLevel.GetTopLevel(this) == null)
        {
            return;
        }

        FocusEditor();
    }

    private void FocusEditor() =>
        Dispatcher.UIThread.Post(
            () =>
            {
                if (CanTakeFocus?.Invoke() != false)
                {
                    Editor.Focus();
                }
            },
            DispatcherPriority.Loaded);

    /// <summary>
    /// Plain-text notes get no grammar and render as-is; a code note gets its TextMate grammar for
    /// syntax highlighting.
    /// </summary>
    private void ApplyNoteLanguage(NoteTabViewModel tab)
    {
        var language = tab.LanguageId;
        var plain = string.IsNullOrEmpty(language)
            || string.Equals(language, AppConstants.DEFAULT_LANGUAGE_ID, StringComparison.OrdinalIgnoreCase);

        Editor.SetSyntax(Registry, plain ? null : tab.ScopeName);

        // Brackets and quotes close themselves in code only: in prose they would get in the way of apostrophes.
        Editor.IsCodeLanguage = !plain && !ProseLanguages.IsProse(language);
    }

    private static string? ScopeNameOf(NoteTabViewModel? tab) =>
        tab == null ? null : tab.IsHugeFile ? tab.HugeFile?.ScopeName : tab.ScopeName;
}
