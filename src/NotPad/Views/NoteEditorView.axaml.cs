using System.ComponentModel;
using System.Globalization;
using System.Text.RegularExpressions;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using NotPad.Core;
using NotPad.Core.Services;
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
/// <b>One editor control for every tab, not one per tab.</b> Switching tabs swaps the document the editor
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

    /// <summary>The in-process format an attachment tile drags as: its display name.</summary>
    internal static readonly DataFormat<string> AttachmentNameFormat =
        DataFormat.CreateStringApplicationFormat("NotPad.AttachmentName");

    /// <summary>Between display names when several tiles are dragged at once.</summary>
    internal const string DRAG_NAME_SEPARATOR = "\n";

    private const string LINK_OPEN = "[";

    /// <summary>Said when quick notes cannot go into this tab, instead of the insert silently doing nothing.</summary>
    internal const string QUICK_NOTE_HUGE_FILE_MESSAGE = "Can't insert here: this tab is a large file opened read-only for edits.";

    internal const string QUICK_NOTE_NOT_READY_MESSAGE = "Can't insert here yet: the note is still loading.";
    private const string LINK_CLOSE = "]";
    private const string LINK_SEPARATOR = " ";
    private const string DEFAULT_COMMENT_PREFIX = "// ";
    internal const string COPY_WITH_FUNCTIONS_HEADER = "Copy with Functions";
    internal const string COLLAPSE_REGION_HEADER = "Collapse Region";
    internal const string EXPAND_REGION_HEADER = "Expand Region";
    internal const string UNFOLD_ALL_HEADER = "Expand All Regions";
    internal const string LINE_FUNCTION_HEADER = "Line Function";
    internal const string NO_FUNCTION_HEADER = "None";
    internal const string FUNCTIONS_UNAVAILABLE_TIP = "Line functions are not available for a file this large.";
    internal const string CONVERTED_FORMAT = "Converted {0} typed checkboxes to functions.";
    internal const string CONVERTED_ONE_MESSAGE = "Converted 1 typed checkbox to a function.";
    internal const string NOTHING_TO_CONVERT_MESSAGE = "No typed checkboxes in this note.";
    private const string WHOLE_WORD_TIP = "Match whole words only";
    private const string REGEX_TIP = "Regular expression; $1 in Replace inserts group 1";
    private const string PATTERNS_OFF_TIP = "Regex and whole word are off for very large files: they are searched as a byte stream.";
    private const string TOO_SLOW_MESSAGE = "Pattern too slow: stopped.";
    private const string INVALID_PATTERN_PREFIX = "Invalid pattern: ";
    private const string FIND_ERROR_CLASS = "findError";
    private const string NOTE_SPELL_CHECK_HEADER = "Check spelling for this note";
    private const string NOTE_SPELL_CHECK_FAILED_MESSAGE = "Spell checking for this note could not be changed.";
    private const string FINDING_SUGGESTIONS_HEADER = "Finding suggestions…";
    private const string ADD_TO_DICTIONARY_HEADER = "Add to dictionary";
    private const string NO_SUGGESTIONS_HEADER = "No suggestions";
    private const string SUGGESTION_STALE_MESSAGE = "The text changed; nothing was replaced.";
    private const string ADD_WORD_FAILED_MESSAGE = "Couldn't add the word to the dictionary.";

    /// <summary>The line-comment marker per language id; everything unlisted comments C-style.</summary>
    private static readonly Dictionary<string, string> _commentPrefixes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["python"] = "# ",
        ["shellscript"] = "# ",
        ["yaml"] = "# ",
        ["ruby"] = "# ",
        ["perl"] = "# ",
        ["powershell"] = "# ",
        ["r"] = "# ",
        ["makefile"] = "# ",
        ["dockerfile"] = "# ",
        ["toml"] = "# ",
        ["ini"] = "; ",
        ["coffeescript"] = "# ",
        ["elixir"] = "# ",
        ["sql"] = "-- ",
        ["lua"] = "-- ",
        ["haskell"] = "-- ",
        ["clojure"] = "; ",
        ["lisp"] = "; ",
        ["bat"] = "REM ",
        ["vb"] = "' ",
        ["plaintext"] = "// "
    };

    /// <summary>Keys the editor answers before its own key handling runs, via a tunnel handler.</summary>
    private static readonly Dictionary<(Key Key, KeyModifiers Modifiers), EditorAction> _shortcuts = new()
    {
        [(Key.OemQuestion, KeyModifiers.Control)] = EditorAction.ToggleComment,
        [(Key.OemOpenBrackets, KeyModifiers.Control | KeyModifiers.Shift)] = EditorAction.CollapseSelection,
        [(Key.OemCloseBrackets, KeyModifiers.Control | KeyModifiers.Shift)] = EditorAction.ExpandAtCaret,
        [(Key.Up, KeyModifiers.Alt)] = EditorAction.MoveLinesUp,
        [(Key.Down, KeyModifiers.Alt)] = EditorAction.MoveLinesDown,
        [(Key.D, KeyModifiers.Control)] = EditorAction.DuplicateLines,
        [(Key.K, KeyModifiers.Control | KeyModifiers.Shift)] = EditorAction.DeleteLines,
        [(Key.J, KeyModifiers.Control)] = EditorAction.JoinLines,
        [(Key.U, KeyModifiers.Control | KeyModifiers.Shift)] = EditorAction.Uppercase,
        [(Key.U, KeyModifiers.Control)] = EditorAction.Lowercase,
        [(Key.F5, KeyModifiers.None)] = EditorAction.InsertDateTime,
        [(Key.H, KeyModifiers.Control)] = EditorAction.Replace,

        // Here rather than in the window's key bindings, or the editor's own Enter would insert a line break first.
        [(Key.Enter, KeyModifiers.Control)] = EditorAction.ToggleTodo
    };

    private NoteTabViewModel? _tab;
    private LargeFileViewModel? _hugeFile;          // the huge VM this view is subscribed to, or null
    private AttachmentsPanelViewModel? _attachments;
    private bool _documentReady;
    private (NoteTabViewModel Tab, EditorPlace Place)? _pendingPlace;              // Back to a tab whose document is not ready yet
    private (NoteTabViewModel Tab, long Line, int Column, int Length)? _pendingSelection;
    private bool _syncingScroll;
    private CancellationTokenSource? _searchCts;
    private ISpellChecker? _spellChecker;
    private bool _spellingEnabled;
    private ISpellChecker? _activeSpellChecker;     // what the editor is squiggling with for this tab, or null
    private CancellationTokenSource? _suggestCts;

    /// <summary>Quick-note ids whose move into the text is in flight, so a double-trigger can't insert twice.</summary>
    private readonly HashSet<Guid> _quickNotesInserting = [];

    /// <summary>The quick notes panel, for drops that move a jot into the text.</summary>
    internal QuickNotesPanelViewModel? QuickNotes { get; set; }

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

    /// <summary>Performs one editor verb on behalf of a menu command.</summary>
    internal void Invoke(EditorAction action)
    {
        switch (action)
        {
            case EditorAction.Undo: Editor.Undo(); break;
            case EditorAction.Redo: Editor.Redo(); break;
            case EditorAction.Cut when CanEdit: Editor.Cut(); break;
            case EditorAction.Copy: Editor.Copy(); break;
            case EditorAction.Paste when CanEdit: Editor.Paste(); break;
            case EditorAction.SelectAll: Editor.SelectAll(); break;
            case EditorAction.Find: OpenFindBar(replace: false); break;
            case EditorAction.Replace: OpenFindBar(replace: true); break;
            case EditorAction.Focus: FocusEditor(); break;
            case EditorAction.CollapseSelection: Editor.CollapseSelection(); break;
            case EditorAction.ExpandAtCaret: Editor.ExpandAtCaret(); break;
            case EditorAction.UnfoldAll: Editor.UnfoldAll(); break;
            case EditorAction.IndentLines when CanEdit: Editor.Indent(); break;
            case EditorAction.OutdentLines when CanEdit: Editor.Outdent(); break;
            case EditorAction.ToggleComment when CanEdit: Editor.ToggleLineComment(CommentPrefixFor(LanguageIdOf(_tab))); break;
            case EditorAction.MoveLinesUp when CanEdit: Editor.MoveSelectedLines(up: true); break;
            case EditorAction.MoveLinesDown when CanEdit: Editor.MoveSelectedLines(up: false); break;
            case EditorAction.DuplicateLines when CanEdit: Editor.DuplicateSelectedLines(); break;
            case EditorAction.DeleteLines when CanEdit: Editor.DeleteSelectedLines(); break;
            case EditorAction.JoinLines when CanEdit: Editor.JoinSelectedLines(); break;
            case EditorAction.SortLines or EditorAction.RemoveDuplicateLines when CanEdit && _tab is { IsHugeFile: true }:
                _tab.HugeFile?.SetStatus("Sorting and removing duplicates hold every line in memory; not available for large files.");
                break;
            case EditorAction.SortLines when CanEdit: Editor.SortSelectedLines(); break;
            case EditorAction.RemoveDuplicateLines when CanEdit:
                var removed = Editor.RemoveDuplicateSelectedLines();
                ShowStatus?.Invoke(removed == 0
                    ? "No duplicate lines."
                    : string.Create(CultureInfo.InvariantCulture, $"Removed {removed:N0} duplicate line(s). Ctrl+Z brings them back."));
                break;
            case EditorAction.Uppercase when CanEdit: Editor.ChangeSelectionCase(LineOps.CaseMode.Upper); break;
            case EditorAction.Lowercase when CanEdit: Editor.ChangeSelectionCase(LineOps.CaseMode.Lower); break;
            case EditorAction.TitleCase when CanEdit: Editor.ChangeSelectionCase(LineOps.CaseMode.Title); break;
            case EditorAction.TrimTrailingWhitespace when CanEdit && _tab is { IsHugeFile: true }:
                _tab.HugeFile?.SetStatus("Trim runs over the whole file; not available for large files.");
                break;
            case EditorAction.TrimTrailingWhitespace when CanEdit: Editor.TrimTrailingWhitespace(); break;
            case EditorAction.InsertDateTime when CanEdit: Editor.ReplaceSelection(DateTimeStamp.Now()); break;
            case EditorAction.ToggleTodo when CanEdit && _tab is { SupportsLineFunctions: true }: Editor.CycleLineFunctions(); break;
            case EditorAction.ConvertTypedCheckboxes when CanEdit && _tab is { SupportsLineFunctions: true }: ConvertTypedCheckboxesAndReport(); break;
            case EditorAction.CopyWithFunctions when _tab is { SupportsLineFunctions: true }: Editor.CopyWithFunctions(); break;
            default: break;
        }
    }

    /// <summary>
    /// Edit &gt; Convert Typed Checkboxes to Functions, with its count as one status line. With the column hidden, the
    /// same line says how to show it, since the converted lines lose their visible markers.
    /// </summary>
    private void ConvertTypedCheckboxesAndReport()
    {
        var converted = Editor.ConvertTypedCheckboxes();
        var message = converted switch
        {
            0 => NOTHING_TO_CONVERT_MESSAGE,
            1 => CONVERTED_ONE_MESSAGE,
            _ => string.Format(CultureInfo.InvariantCulture, CONVERTED_FORMAT, converted)
        };
        ShowStatus?.Invoke(converted > 0 && !ShowFunctionColumn ? message + " " + HugeEditor.FUNCTION_COLUMN_HIDDEN_MESSAGE : message);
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

    // --- huge-file view model wiring --------------------------------------

    private void OnHugeDocumentChanged(IEditorDocument? document)
    {
        Editor.SetDocument(document);
        _documentReady = document != null;
        if (_documentReady)
        {
            ApplyPendingPlace();
        }

        IndexingOverlay.IsVisible = false;
        IndexingFailure.IsVisible = false;
        SyncScrollBar();
        FocusEditorIfReady();
    }

    private void OnHugeViewInvalidated()
    {
        Editor.Refresh();
        SyncScrollBar();
    }

    private void OnHugeScrollToLine(long line, int column) =>
        Dispatcher.UIThread.Post(() => Editor.MoveCaretTo(line, column), DispatcherPriority.Background);

    private void OnHugePropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_tab is not { IsHugeFile: true } tab || tab.HugeFile is not { } huge)
        {
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(LargeFileViewModel.IsIndexing):
                IndexingOverlay.IsVisible = huge.IsIndexing && !_documentReady && !huge.HasFailure;
                break;
            case nameof(LargeFileViewModel.FailureText):
            case nameof(LargeFileViewModel.HasFailure):
                IndexingFailure.Text = huge.FailureText ?? string.Empty;
                IndexingFailure.IsVisible = huge.HasFailure;
                if (huge.HasFailure)
                {
                    IndexingOverlay.IsVisible = false;
                }

                break;
            case nameof(LargeFileViewModel.StatusText):
                tab.NotifyEditorStatusChanged();
                break;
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

    // --- find bar ---------------------------------------------------------

    private void OpenFindBar(bool replace)
    {
        if (_tab == null || !_documentReady)
        {
            return;
        }

        FindBar.IsVisible = true;
        ReplaceBox.IsVisible = replace;
        ReplaceButton.IsVisible = replace;
        ReplaceAllButton.IsVisible = replace;
        ApplyPatternAvailability();

        var selected = Editor.GetSelectedText(4096);
        if (!string.IsNullOrEmpty(selected) && !selected.Contains('\n'))
        {
            FindBox.Text = selected;
        }

        Editor.SetSearchHighlight(TryGetPattern(out var pattern) ? pattern : null);   // find all: highlight matches
        _ = UpdateCountAsync();
        var focusTarget = replace ? ReplaceBox : FindBox;
        Dispatcher.UIThread.Post(() => focusTarget.Focus(), DispatcherPriority.Loaded);
    }

    private void CloseFindBar()
    {
        FindBar.IsVisible = false;
        Editor.SetSearchHighlight(null);
    }

    /// <summary>The find options from the three checkboxes.</summary>
    private FindOptions CurrentOptions() =>
        new(MatchCaseCheck.IsChecked == true, WholeWordCheck.IsChecked == true, RegexCheck.IsChecked == true);

    /// <summary>
    /// Whole word and Regex need the in-memory search; a huge file is searched as a byte stream, so its tab
    /// unticks and disables both, and says why on hover.
    /// </summary>
    private void ApplyPatternAvailability()
    {
        var supported = _tab?.Search.SupportsPatterns ?? true;
        if (!supported)
        {
            WholeWordCheck.IsChecked = false;
            RegexCheck.IsChecked = false;
        }

        WholeWordCheck.IsEnabled = supported;
        RegexCheck.IsEnabled = supported;
        ToolTip.SetTip(WholeWordCheck, supported ? WHOLE_WORD_TIP : PATTERNS_OFF_TIP);
        ToolTip.SetTip(RegexCheck, supported ? REGEX_TIP : PATTERNS_OFF_TIP);
    }

    /// <summary>
    /// Validates the query against the current options. True with a pattern to search with, or true with null
    /// for an empty query (nothing to do). False for an invalid pattern, after showing why in the bar.
    /// </summary>
    private bool TryGetPattern(out FindPattern? pattern)
    {
        if (FindPattern.TryCreate(FindBox.Text ?? string.Empty, CurrentOptions(), out pattern, out var error) || error == null)
        {
            return true;
        }

        ShowFindInfo(INVALID_PATTERN_PREFIX + error, isError: true);
        return false;
    }

    private void ShowFindInfo(string text, bool isError = false)
    {
        FindInfo.Text = text;
        FindInfo.Classes.Set(FIND_ERROR_CLASS, isError);
    }

    /// <summary>The current find/replace scope: the explicit From/To line inputs, or the whole document.</summary>
    private SearchScope CurrentScope()
    {
        var doc = _tab?.EditorDocument;
        var lineCount = doc?.LineCount ?? 0;
        if (lineCount == 0)
        {
            return SearchScope.All;
        }

        // "Between line X and Y" — one-based inputs; either may be blank (open-ended).
        var hasFrom = int.TryParse(FromLineBox.Text?.Trim(), out var from);
        var hasTo = int.TryParse(ToLineBox.Text?.Trim(), out var to);
        if (!hasFrom && !hasTo)
        {
            return SearchScope.All;
        }

        long start = hasFrom ? Math.Clamp((long)from, 1L, lineCount) - 1 : 0;
        long end = hasTo ? Math.Clamp((long)to, 1L, lineCount) - 1 : lineCount - 1;
        if (end < start)
        {
            (start, end) = (end, start);
        }

        return SearchScope.Range(start, end);
    }

    private void OnFindBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            e.Handled = true;
            _ = FindAsync(forward: e.KeyModifiers != KeyModifiers.Shift);
        }
        else if (e.Key == Key.Escape)
        {
            e.Handled = true;
            CloseFindBar();
            FocusEditor();
        }
        else if (e.Key == Key.H && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            OpenFindBar(replace: true);
        }
    }

    private async Task FindAsync(bool forward)
    {
        var query = FindBox.Text;
        if (_tab == null || !_documentReady || string.IsNullOrEmpty(query) || !TryGetPattern(out _))
        {
            return;
        }

        var search = _tab.Search;
        if (search.IsDiskBacked && search.HasUnsavedEdits)
        {
            ShowFindInfo("Save (Ctrl+S) to search this large file.");
            return;
        }

        var scope = CurrentScope();
        var selection = Editor.Selection;
        var (fromLine, fromColumn) = forward
            ? (selection.EndLine, selection.EndColumn)
            : (selection.StartLine, selection.StartColumn);

        _searchCts?.Cancel();
        _searchCts = new CancellationTokenSource();
        var token = _searchCts.Token;

        if (search.IsDiskBacked)
        {
            ShowFindInfo("Searching...");
        }

        try
        {
            var hit = await search.FindAsync(query, fromLine, fromColumn, forward, CurrentOptions(), scope, token);
            if (hit is { } h)
            {
                Editor.SetSelection(h.Line, h.Column, h.Line, h.Column + h.Length);
            }

            await UpdateCountAsync(token);
        }
        catch (OperationCanceledException)
        {
        }
        catch (RegexMatchTimeoutException)
        {
            ShowFindInfo(TOO_SLOW_MESSAGE, isError: true);
        }
    }

    /// <summary>
    /// Replaces the selection when it is exactly one match (re-checked against the pattern, so a stale
    /// selection is never replaced), then moves to the next match. In regex mode <c>$1</c> inserts group 1.
    /// </summary>
    private async Task ReplaceOneAsync()
    {
        var query = FindBox.Text;
        if (!CanEdit || _tab == null || string.IsNullOrEmpty(query) || !TryGetPattern(out var pattern) || pattern == null)
        {
            return;
        }

        var search = _tab.Search;
        if (search.IsDiskBacked)
        {
            // A huge file replaces on disk in one pass; a single in-place replace of a selection is not
            // offered. Route the button to Replace All (whole document).
            await ReplaceAllAsync();
            return;
        }

        var (startLine, startColumn, endLine, endColumn) = Editor.Selection;
        if (startLine == endLine && endColumn > startColumn && startLine <= int.MaxValue && _tab.EditorDocument is { } document)
        {
            try
            {
                var length = endColumn - startColumn;
                var replacement = pattern.Expand(document.GetLine(startLine), startColumn, length, ReplaceBox.Text ?? string.Empty);
                if (replacement != null)
                {
                    Editor.ReplaceRange((int)startLine, startColumn, length, replacement);   // one undo step
                }
            }
            catch (RegexMatchTimeoutException)
            {
                ShowFindInfo(TOO_SLOW_MESSAGE, isError: true);
                return;
            }
        }

        await FindAsync(forward: true);
    }

    private async Task ReplaceAllAsync()
    {
        var query = FindBox.Text;
        if (!CanEdit || _tab == null || string.IsNullOrEmpty(query) || !TryGetPattern(out _))
        {
            return;
        }

        var search = _tab.Search;
        if (search.IsDiskBacked && search.HasUnsavedEdits)
        {
            ShowFindInfo("Save (Ctrl+S) to replace in this large file.");
            return;
        }

        var scope = CurrentScope();
        if (!scope.WholeDocument && !search.SupportsRangeReplace)
        {
            ShowFindInfo("Replace in range isn't available for large files - use Replace all.");
            return;
        }

        _searchCts?.Cancel();
        _searchCts = new CancellationTokenSource();
        var token = _searchCts.Token;
        if (search.IsDiskBacked)
        {
            ShowFindInfo("Replacing...");
        }

        try
        {
            var count = await search.ReplaceAllAsync(query, ReplaceBox.Text ?? string.Empty, CurrentOptions(), scope, token);
            if (count < 0)
            {
                ShowFindInfo("Replace in range isn't available for large files - use Replace all.");
                return;
            }

            Editor.Refresh();
            ShowFindInfo(string.Create(CultureInfo.InvariantCulture, $"{count} replaced"));
        }
        catch (OperationCanceledException)
        {
        }
        catch (RegexMatchTimeoutException)
        {
            ShowFindInfo(TOO_SLOW_MESSAGE, isError: true);   // nothing was replaced
        }
    }

    private void OnFindQueryChanged()
    {
        var valid = TryGetPattern(out var pattern);
        if (FindBar.IsVisible)
        {
            Editor.SetSearchHighlight(valid ? pattern : null);
        }

        if (valid)
        {
            _ = UpdateCountAsync();
        }
    }

    private Task UpdateCountAsync() => UpdateCountAsync(CancellationToken.None);

    private async Task UpdateCountAsync(CancellationToken cancellationToken)
    {
        var query = FindBox.Text;
        if (_tab == null || !_documentReady || string.IsNullOrEmpty(query))
        {
            ShowFindInfo(string.Empty);
            return;
        }

        if (!TryGetPattern(out _))
        {
            return;   // the invalid-pattern message is showing
        }

        var search = _tab.Search;
        if (search.IsDiskBacked && search.HasUnsavedEdits)
        {
            return;   // the save-first hint is already shown
        }

        var scope = CurrentScope();
        try
        {
            if (search.IsDiskBacked)
            {
                ShowFindInfo("Counting...");
            }

            var count = await search.CountAsync(query, CurrentOptions(), scope, cancellationToken);
            ShowFindInfo(scope.WholeDocument
                ? string.Create(CultureInfo.InvariantCulture, $"{count:N0} matches")
                : string.Create(CultureInfo.InvariantCulture, $"{count:N0} in selection"));
        }
        catch (OperationCanceledException)
        {
        }
        catch (RegexMatchTimeoutException)
        {
            ShowFindInfo(TOO_SLOW_MESSAGE, isError: true);
        }
    }

    // --- spelling ---------------------------------------------------------

    /// <summary>
    /// Points the editor's squiggles at the spell checker when spelling is on, the tab is a normal note and its
    /// language is prose; otherwise turns them off.
    /// </summary>
    private void ApplySpelling()
    {
        var tab = _tab;
        // SpellCheckEffective is the note's own switch, a prose language and not a huge file.
        _activeSpellChecker = _spellingEnabled && _spellChecker != null && tab is { SpellCheckEffective: true }
            ? _spellChecker
            : null;
        Editor.SetSpellChecker(_activeSpellChecker);
    }

    /// <summary>
    /// The editor's right-click (or menu-key) menu: spelling suggestions for a misspelt word under the pointer,
    /// then Cut, Copy, Copy with Functions, Paste, Line Function and Select All. A right-click
    /// outside the selection first moves the caret there.
    /// </summary>
    private void OnEditorContextRequested(object? sender, ContextRequestedEventArgs e)
    {
        var menu = BuildContextMenu(e.TryGetPosition(Editor, out var point) ? point : null);
        if (menu != null)
        {
            e.Handled = true;
            menu.Open(Editor);
        }
    }

    /// <summary>
    /// The editor's context menu for a right-click at <paramref name="point"/> (null for the menu key), or null when
    /// no document is showing. Separate from opening it so its items can be checked.
    /// </summary>
    internal ContextMenu? BuildContextMenu(Point? point)
    {
        if (_tab == null || !_documentReady)
        {
            return null;
        }

        var menu = new ContextMenu();
        if (point is { } at)
        {
            MoveCaretUnlessInsideSelection(at);
            AddSpellingItems(menu, at);
        }

        menu.Items.Add(EditMenuItem("Cut", EditorAction.Cut, CanEdit));
        menu.Items.Add(EditMenuItem("Copy", EditorAction.Copy, true));
        var copyWithFunctions = EditMenuItem(COPY_WITH_FUNCTIONS_HEADER, EditorAction.CopyWithFunctions, Editor.HasSelection && _tab.SupportsLineFunctions);
        if (!_tab.SupportsLineFunctions)
        {
            ToolTip.SetTip(copyWithFunctions, FUNCTIONS_UNAVAILABLE_TIP);
            ToolTip.SetShowOnDisabled(copyWithFunctions, true);
        }

        menu.Items.Add(copyWithFunctions);
        menu.Items.Add(EditMenuItem("Paste", EditorAction.Paste, CanEdit));
        menu.Items.Add(new Separator());

        menu.Items.Add(BuildLineFunctionItem(_tab));
        menu.Items.Add(new Separator());
        menu.Items.Add(EditMenuItem(COLLAPSE_REGION_HEADER, EditorAction.CollapseSelection, Editor.CanCollapseSelection));
        if (Editor.HasFoldAtCaret)
        {
            menu.Items.Add(EditMenuItem(EXPAND_REGION_HEADER, EditorAction.ExpandAtCaret, true));
        }

        if (Editor.HasFolds)
        {
            menu.Items.Add(EditMenuItem(UNFOLD_ALL_HEADER, EditorAction.UnfoldAll, true));
        }

        menu.Items.Add(new Separator());
        menu.Items.Add(EditMenuItem("Select All", EditorAction.SelectAll, true));
        AddNoteSpellCheckItem(menu, _tab);
        return menu;
    }

    /// <summary>The note's own "check spelling" switch, offered where spelling applies at all: prose in the ordinary editor.</summary>
    private void AddNoteSpellCheckItem(ContextMenu menu, NoteTabViewModel tab)
    {
        if (tab.IsHugeFile || !ProseLanguages.IsProse(tab.LanguageId))
        {
            return;
        }

        var item = new MenuItem
        {
            Header = NOTE_SPELL_CHECK_HEADER,
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = tab.SpellCheck
        };
        item.Click += (_, _) => _ = ToggleNoteSpellCheckAsync(tab);
        menu.Items.Add(new Separator());
        menu.Items.Add(item);
    }

    private async Task ToggleNoteSpellCheckAsync(NoteTabViewModel tab)
    {
        try
        {
            await tab.ApplySpellCheckAsync(!tab.SpellCheck, CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            // A click handler has nowhere to throw to; the setting is simply not changed.
            Log?.Warn($"NoteEditorView - spell check switch failed - NoteId={tab.Id} Reason={exception.GetType().Name}");
            ShowStatus?.Invoke(NOTE_SPELL_CHECK_FAILED_MESSAGE);
        }
    }

    private void MoveCaretUnlessInsideSelection(Point point)
    {
        var (line, column) = Editor.PositionFromPoint(point);
        var (startLine, startColumn, endLine, endColumn) = Editor.Selection;
        var inside = Editor.HasSelection
            && (line > startLine || (line == startLine && column >= startColumn))
            && (line < endLine || (line == endLine && column <= endColumn));
        if (!inside)
        {
            Editor.SetSelection(line, column, line, column);
        }
    }

    /// <summary>
    /// For a misspelt word under the pointer: a placeholder that becomes the suggestions once they arrive, then
    /// "Add to dictionary" and a separator. The menu opens at once; suggestions never block the UI thread.
    /// </summary>
    private void AddSpellingItems(ContextMenu menu, Point point)
    {
        var checker = _activeSpellChecker;
        if (checker == null || !CanEdit || _tab?.EditorDocument is not { } document
            || !Editor.TryGetWordAt(point, out var line, out var start, out var length))
        {
            return;
        }

        var word = document.GetLine(line).Substring(start, length);
        if (checker.IsCorrect(word))
        {
            return;
        }

        var pending = new MenuItem { Header = FINDING_SUGGESTIONS_HEADER, IsEnabled = false };
        var add = new MenuItem { Header = ADD_TO_DICTIONARY_HEADER };
        add.Click += (_, _) => _ = AddToDictionaryAsync(checker, word);
        menu.Items.Add(pending);
        menu.Items.Add(add);
        menu.Items.Add(new Separator());
        _ = FillSuggestionsAsync(menu, pending, checker, word, line, start);
    }

    private async Task FillSuggestionsAsync(ContextMenu menu, MenuItem pending, ISpellChecker checker, string word, int line, int start)
    {
        _suggestCts?.Cancel();
        _suggestCts = new CancellationTokenSource();
        var token = _suggestCts.Token;

        var suggestions = await checker.SuggestAsync(word, token);
        if (token.IsCancellationRequested)
        {
            return;
        }

        if (suggestions.Count == 0)
        {
            pending.Header = NO_SUGGESTIONS_HEADER;
            return;
        }

        var index = menu.Items.IndexOf(pending);
        if (index < 0)
        {
            return;
        }

        menu.Items.RemoveAt(index);
        foreach (var suggestion in suggestions)
        {
            var item = new MenuItem { Header = suggestion };
            item.Click += (_, _) => ReplaceWord(word, line, start, suggestion);
            menu.Items.Insert(index++, item);
        }
    }

    /// <summary>Replaces the word with a suggestion, as one undo step, only if the word is still where it was.</summary>
    private void ReplaceWord(string word, int line, int start, string suggestion)
    {
        if (!CanEdit || _tab?.EditorDocument is not { } document || line >= document.LineCount)
        {
            return;
        }

        var text = document.GetLine(line);
        if (start + word.Length > text.Length || string.CompareOrdinal(text, start, word, 0, word.Length) != 0)
        {
            ShowStatus?.Invoke(SUGGESTION_STALE_MESSAGE);
            return;
        }

        Editor.ReplaceRange(line, start, word.Length, suggestion);
        FocusEditor();
    }

    private async Task AddToDictionaryAsync(ISpellChecker checker, string word)
    {
        if (!await checker.AddToUserDictionaryAsync(word))
        {
            ShowStatus?.Invoke(ADD_WORD_FAILED_MESSAGE);
        }
    }

    /// <summary>
    /// The context menu's "Line Function" submenu: the functions, a separator and None, acting on the selected lines (or
    /// the caret line). Disabled, with a tooltip saying why, on a tab that has no functions.
    /// </summary>
    private MenuItem BuildLineFunctionItem(NoteTabViewModel tab)
    {
        var enabled = CanEdit && tab.SupportsLineFunctions;
        var item = new MenuItem { Header = LINE_FUNCTION_HEADER, IsEnabled = enabled };
        if (!tab.SupportsLineFunctions)
        {
            ToolTip.SetTip(item, FUNCTIONS_UNAVAILABLE_TIP);
            ToolTip.SetShowOnDisabled(item, true);
        }

        if (enabled)
        {
            AddFunctionItems(item.Items);
        }

        return item;
    }

    /// <summary>
    /// The function editor menu opened by a click in the function column, or null when no note that has functions is
    /// showing. Separate from opening it so its items can be checked. Built per open, so it reads the current selection.
    /// </summary>
    internal ContextMenu? BuildFunctionMenu()
    {
        if (_tab is not { SupportsLineFunctions: true } || !CanEdit)
        {
            return null;
        }

        var menu = new ContextMenu();
        AddFunctionItems(menu.Items);
        return menu;
    }

    private void OnFunctionMenuRequested(object? sender, FunctionMenuRequestEventArgs e) => BuildFunctionMenu()?.Open(Editor);

    /// <summary>One radio item per function, a separator, then None; each checked when every target line has it.</summary>
    private void AddFunctionItems(ItemCollection items)
    {
        var current = Editor.FunctionTargetFunctions();
        foreach (var function in LineFunctions.MenuOrder)
        {
            items.Add(FunctionItem(LineFunctions.DisplayName(function), function, current));
        }

        items.Add(new Separator());
        items.Add(FunctionItem(NO_FUNCTION_HEADER, LineFunction.None, current));
    }

    private MenuItem FunctionItem(string header, LineFunction function, IReadOnlyList<LineFunction> current)
    {
        var item = new MenuItem
        {
            Header = header,
            ToggleType = MenuItemToggleType.Radio,
            IsChecked = current.Count > 0 && current.All(existing => existing == function)
        };
        item.Click += (_, _) =>
        {
            Editor.SetLineFunctions(function);
            FocusEditor();
        };
        return item;
    }

    /// <summary>A context-menu item for <paramref name="action"/>, showing its editor shortcut when it has one.</summary>
    private MenuItem EditMenuItem(string header, EditorAction action, bool enabled)
    {
        var item = new MenuItem { Header = header, IsEnabled = enabled, InputGesture = ShortcutFor(action) };
        item.Click += (_, _) => Invoke(action);
        return item;
    }

    /// <summary>The key in <see cref="_shortcuts"/> for <paramref name="action"/>, or null; so menus and keys never disagree.</summary>
    private static KeyGesture? ShortcutFor(EditorAction action)
    {
        foreach (var ((key, modifiers), mapped) in _shortcuts)
        {
            if (mapped == action)
            {
                return new KeyGesture(key, modifiers);
            }
        }

        return null;
    }

    // --- keyboard ---------------------------------------------------------

    private void OnEditorTunnelKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && FindBar.IsVisible)
        {
            e.Handled = true;
            CloseFindBar();
            return;
        }

        // The todo shortcut does not apply where there are no functions: the editor keeps its own meaning for the key
        // there (Ctrl+Enter: a line break). A streamed file has no functions either.
        if (CanEdit
            && _shortcuts.TryGetValue((e.Key, e.KeyModifiers), out var action)
            && (action != EditorAction.ToggleTodo || _tab is { SupportsLineFunctions: true }))
        {
            e.Handled = true;
            Invoke(action);
        }
    }

    /// <summary>
    /// Turns a clipboard image or file into an attachment on this note and inserts <c>[name]</c> links at
    /// the caret. Returns true when it handled the paste (so the editor skips its text paste), false to
    /// fall back to text. Normal notes only — a huge file cannot carry attachments.
    /// </summary>
    /// <summary>
    /// Code pasted into an empty plain-text note switches the note to that language, so it gets its colours at once.
    /// A note that already has text keeps its language: a snippet inside prose must not recolour the prose.
    /// </summary>
    private void OnEditorTextPasted(object? sender, PastedTextEventArgs e)
    {
        if (!e.DocumentWasBlank || _tab is not { IsHugeFile: false } tab
            || !string.Equals(tab.LanguageId, AppConstants.DEFAULT_LANGUAGE_ID, StringComparison.Ordinal))
        {
            return;
        }

        if (CodeLanguageDetector.Detect(e.Text) is { } languageId)
        {
            _ = ApplyDetectedLanguageAsync(tab, languageId);
        }
    }

    private async Task ApplyDetectedLanguageAsync(NoteTabViewModel tab, string languageId)
    {
        try
        {
            await tab.ApplyLanguageAsync(languageId);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            Log?.Warn($"NoteEditorView - detected language not applied - Language={languageId} Error={exception.Message}");
        }
    }

    private async Task<bool> HandleEditorPasteAsync()
    {
        if (!CanEdit || _tab is not { IsHugeFile: false } || _attachments == null)
        {
            return false;
        }

        var names = await _attachments.PasteAttachmentsFromClipboardAsync();
        if (names.Count == 0)
        {
            return false;   // nothing attachable on the clipboard; let the text paste run
        }

        var text = string.Join(LINK_SEPARATOR, names.Select(name => LINK_OPEN + name + LINK_CLOSE));
        Editor.Insert(text);
        return true;
    }

    // --- web links ---------------------------------------------------------

    private void OpenWebLink(Uri uri) => OpenWebAddress?.Invoke(uri);

    // --- attachment links (normal notes only) -----------------------------

    private bool IsAttachmentName(string inner) => FindAttachment(AttachmentLink.ParseLink(inner).Name) != null;

    private void OpenAttachmentLink(string name, long? positionMs)
    {
        var item = FindAttachment(name);
        if (item != null && _attachments != null)
        {
            _ = _attachments.OpenLinkedAttachmentAsync(item.Id, positionMs);
        }
    }

    private AttachmentItemViewModel? FindAttachment(string name) =>
        _attachments?.Items.FirstOrDefault(item => string.Equals(item.DisplayName, name, StringComparison.Ordinal));

    private void OnAttachmentItemsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e) =>
        Editor.InvalidateVisual();

    private void OnAttachmentRenamed(object? sender, AttachmentRenamedEventArgs e)
    {
        if (_tab == null || _tab.IsHugeFile || _tab.Id != e.NoteId)
        {
            return;
        }

        Editor.RenameAttachmentLinks(e.OldName, e.NewName);
    }

    // --- drag and drop ----------------------------------------------------

    private static void OnZoneDragOver(object? sender, DragEventArgs e)
    {
        if (GetDroppedLocalPaths(e).Count == 0)
        {
            return;
        }

        e.DragEffects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private async void OnZoneDropAsync(object? sender, DragEventArgs e)
    {
        var paths = GetDroppedLocalPaths(e);
        var open = OpenFileIntoNote;
        if (paths.Count == 0 || open == null)
        {
            return;
        }

        e.Handled = true;
        await open(paths[0]);
    }

    private async void OnBrowseClickAsync(object? sender, RoutedEventArgs e)
    {
        var browse = BrowseForFile;
        if (browse != null)
        {
            await browse();
        }
    }

    private void OnEditorDragOver(object? sender, DragEventArgs e)
    {
        if (!CanEdit || _tab is { IsHugeFile: true })
        {
            return;   // no attachment/quick-note drops onto a huge file
        }

        if (QuickNotesPanelView.ReadDraggedIds(e).Count > 0)
        {
            e.DragEffects = DragDropEffects.Move;
            e.Handled = true;
            return;
        }

        if (GetDroppedImageNames(e).Count == 0)
        {
            return;
        }

        e.DragEffects = DragDropEffects.Link;
        e.Handled = true;
    }

    private async void OnEditorDropAsync(object? sender, DragEventArgs e)
    {
        if (!CanEdit || _tab is { IsHugeFile: true })
        {
            return;
        }

        var names = GetDroppedImageNames(e);
        var quickNoteIds = QuickNotesPanelView.ReadDraggedIds(e);
        if (names.Count == 0 && quickNoteIds.Count == 0)
        {
            return;
        }

        e.Handled = true;

        var (line, column) = Editor.PositionFromPoint(e.GetPosition(Editor));

        if (quickNoteIds.Count > 0)
        {
            await InsertQuickNotesAtAsync(line, column, quickNoteIds);
            return;
        }

        var paths = GetDroppedLocalPaths(e);
        if (paths.Count > 0 && _attachments != null)
        {
            names = [.. await _attachments.LinkDroppedPathsAsync(paths)];
            if (names.Count == 0)
            {
                return;
            }
        }

        var text = string.Join(LINK_SEPARATOR, names.Select(name => LINK_OPEN + name + LINK_CLOSE));
        Editor.MoveCaretTo(line, column);
        Editor.Insert(text);
        FocusEditor();
    }

    private static List<string> GetDroppedLocalPaths(DragEventArgs e)
    {
        var files = e.DataTransfer.TryGetFiles();
        if (files == null)
        {
            return [];
        }

        List<string> paths = [];
        foreach (var file in files)
        {
            var path = file.TryGetLocalPath();
            if (!string.IsNullOrEmpty(path) && File.Exists(path))
            {
                paths.Add(path);
            }
        }

        return paths;
    }

    private static List<string> GetDroppedImageNames(DragEventArgs e)
    {
        var attachmentName = e.DataTransfer.TryGetValue(AttachmentNameFormat);
        if (!string.IsNullOrEmpty(attachmentName))
        {
            return attachmentName
                .Split(DRAG_NAME_SEPARATOR, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
        }

        var files = e.DataTransfer.TryGetFiles();
        if (files == null)
        {
            return [];
        }

        return files
            .Select(file => file.Name)
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .ToList();
    }

    // --- quick notes ------------------------------------------------------

    internal Task InsertQuickNotesAtCaretAsync(IReadOnlyList<Guid> quickNoteIds)
    {
        var (line, column) = Editor.CaretPosition;
        return InsertQuickNotesAtAsync(line, column, quickNoteIds);
    }

    private async Task InsertQuickNotesAtAsync(long line, int column, IReadOnlyList<Guid> quickNoteIds)
    {
        var quickNotes = QuickNotes;
        if (quickNotes == null || quickNoteIds.Count == 0)
        {
            return;
        }

        if (!CanEdit || _tab is not { IsHugeFile: false } tab)
        {
            ShowStatus?.Invoke(_tab is { IsHugeFile: true } ? QUICK_NOTE_HUGE_FILE_MESSAGE : QUICK_NOTE_NOT_READY_MESSAGE);
            return;
        }

        // Drop ids whose move is already in flight, so a double-trigger (double-click, or a click racing a
        // drop) can't insert the same jots twice while removing their cards once.
        List<Guid> ids = [];
        foreach (var id in quickNoteIds)
        {
            if (_quickNotesInserting.Add(id))
            {
                ids.Add(id);
            }
        }

        if (ids.Count == 0)
        {
            return;
        }

        try
        {
            var block = quickNotes.BuildInsertText(ids);
            if (block.Length == 0)
            {
                return;
            }

            // Capture the jot models BEFORE removing anything, so undo can restore the exact cards/rows.
            var removedModels = quickNotes.ModelsFor(ids);

            var document = tab.EditorDocument;
            column = Math.Clamp(column, 0, document.GetLineLength(line));
            var needsLeadingBreak = column > 0;
            var needsTrailingBreak = column < document.GetLineLength(line);
            var text = (needsLeadingBreak ? "\n" : string.Empty) + block + (needsTrailingBreak ? "\n" : string.Empty);

            // Remove the cards/rows FIRST, then insert synchronously with no await in between: the undo hook
            // only exists after the insert, so there is no window in which a Ctrl+Z can race the removal.
            await quickNotes.RemoveInsertedAsync(ids);

            try
            {
                // One undo step: its undo brings the cards/rows back, its redo removes them again.
                Editor.MoveCaretTo(line, column);
                Editor.InsertWithUndoHook(
                    text,
                    onUndo: () => quickNotes.RestoreForUndo(removedModels),
                    onRedo: () => quickNotes.RemoveForRedo(ids));
            }
            catch
            {
                // The insert failed after the rows were removed — bring the jots back so none are lost.
                quickNotes.RestoreForUndo(removedModels);
                throw;
            }

            FocusEditor();
        }
        finally
        {
            foreach (var id in ids)
            {
                _quickNotesInserting.Remove(id);
            }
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

    private static string? LanguageIdOf(NoteTabViewModel? tab) => tab is { IsHugeFile: false } ? tab.LanguageId : null;

    private static string CommentPrefixFor(string? languageId) =>
        languageId != null && _commentPrefixes.TryGetValue(languageId, out var prefix) ? prefix : DEFAULT_COMMENT_PREFIX;
}
