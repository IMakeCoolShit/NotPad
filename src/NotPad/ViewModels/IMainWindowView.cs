using NotPad.Models;

namespace NotPad.ViewModels;

/// <summary>An action that only the editor control itself can carry out.</summary>
/// <remarks>
/// Undo, clipboard and search all operate on the caret, the selection and the undo stack, none of
/// which a ViewModel has a view onto. Routing them as an enum through one seam keeps nine menu
/// commands from each needing their own hole in the abstraction.
/// </remarks>
internal enum EditorAction
{
    Undo,
    Redo,
    Cut,
    Copy,
    Paste,
    SelectAll,
    Find,
    Replace,
    Focus,
    CollapseSelection,
    ExpandAtCaret,
    UnfoldAll,
    IndentLines,
    OutdentLines,
    ToggleComment,
    MoveLinesUp,
    MoveLinesDown,
    DuplicateLines,
    DeleteLines,
    JoinLines,
    SortLines,
    RemoveDuplicateLines,
    Uppercase,
    Lowercase,
    TitleCase,
    TrimTrailingWhitespace,
    InsertDateTime,
    /// <summary>Ctrl+Enter, the quick tick: open states go to Done, Done to None, anything else to To do.</summary>
    ToggleTodo,
    /// <summary>Turns typed <c>- [ ]</c> / <c>- [x]</c> lines into To do / Done line functions, as one undo step.</summary>
    ConvertTypedCheckboxes,
    /// <summary>Copies the selection as readable prefixed text plus the private format a note pastes back with functions.</summary>
    CopyWithFunctions
}

/// <summary>The window operations the shell ViewModel cannot express as a binding.</summary>
/// <remarks>
/// <para>
/// Minimising for a capture, opening a second top-level window and driving the editor's undo
/// stack are genuinely view actions: there is no property whose value makes them happen. The rule
/// that a ViewModel never touches a <c>Window</c> still holds, because what it touches is this —
/// a handful of methods with no Avalonia types in their signatures, implemented by the code-behind
/// that already owns the window.
/// </para>
/// <para>
/// Every member tolerates being called when the window is gone. Shutdown races are real: a
/// capture in flight when the user closes the app will call <see cref="RestoreFromCapture"/> on a
/// window that no longer exists.
/// </para>
/// </remarks>
internal interface IMainWindowView
{
    /// <summary>True when the status strip is somewhere the user can actually read it.</summary>
    /// <remarks>
    /// A capture started by a system-wide hotkey finishes with the window minimised, behind another
    /// application, or simply unfocused, and a six-second transient message has expired long before
    /// the user looks. This is what decides whether a result is said once or left on screen. Like
    /// every other member here it tolerates being called when the window is gone, and answers false.
    /// </remarks>
    public bool IsStatusVisibleToUser { get; }

    /// <summary>Minimises the shell so it is not in the shot, unless it is already out of the way.</summary>
    public void MinimiseForCapture();

    /// <summary>Restores what this capture hid, and re-activates only if this capture took the focus.</summary>
    public void RestoreFromCapture();

    public Task<RegionSelection> SelectCaptureRegionAsync();

    public void ShowRecordingIndicator(Func<Task> stopAsync);

    public void UpdateRecordingIndicator(RecordingIndicatorState state);

    public void HideRecordingIndicator();

    /// <summary>Shows the single reused viewer window, bringing it forward if it is already open.</summary>
    public Task ShowViewerAsync(ViewerWindowViewModel viewer);

    /// <summary>Shows the modal settings dialog.</summary>
    public void ShowSettings(SettingsViewModel settings);

    /// <summary>Tells an open viewer that an attachment was deleted. A no-op when none is open.</summary>
    public Task NotifyViewerAttachmentRemovedAsync(Guid attachmentId);

    /// <summary>The viewer window's placement, or null when it has never been opened.</summary>
    /// <remarks>
    /// The plan's own decision record mitigates "a second top-level may open in an awkward position
    /// on some tiling window managers" by persisting these bounds. The key existed on
    /// <c>AppConstants</c> with no reader and no writer.
    /// </remarks>
    public WindowBounds? ReadViewerBounds();

    /// <summary>Places the viewer window before it is first shown. Ignores unusable bounds.</summary>
    public void ApplyViewerBounds(WindowBounds bounds);

    /// <summary>Performs one editor verb on the control that currently hosts the document.</summary>
    public void InvokeEditorAction(EditorAction action);

    /// <summary>Puts the caret at the start of a line, clamped to the document. One-based.</summary>
    public void GoToLine(int line);

    /// <summary>Puts the caret at a one-based line and column, both clamped. Call after the target tab is selected.</summary>
    public void GoToPosition(int lineOneBased, int columnOneBased);

    /// <summary>Inserts text at the caret, replacing any selection, as one undo step. A no-op when no tab can be edited.</summary>
    public void InsertTextAtCaret(string text);

    /// <summary>
    /// As <see cref="InsertTextAtCaret(string)"/>, with <paramref name="encodedFunctions"/> (the LineFunctionCodec value
    /// for <paramref name="text"/>) on the inserted lines, as one undo step. Null is a plain insert.
    /// </summary>
    public void InsertTextAtCaret(string text, string? encodedFunctions);

    /// <summary>The active editor's caret and first visible line, or null when no text editor is showing.</summary>
    public EditorPlace? ReadEditorPlace();

    /// <summary>Puts the caret and scroll position back; clamps to the document.</summary>
    public void RestoreEditorPlace(EditorPlace place);

    /// <summary>Selects <paramref name="length"/> chars at zero-based line/column, scrolls it into view, focuses the editor.</summary>
    public void SelectInLine(long line, int column, int length);

    /// <summary>Shows the floating quick-note box, or hides it if it is up.</summary>
    public void ToggleQuickCapture(QuickCaptureViewModel capture);

    /// <summary>Shows the box; with <paramref name="rememberForeground"/>, focus goes back to the previous window after a send.</summary>
    public void ShowQuickCapture(QuickCaptureViewModel capture, bool rememberForeground);

    /// <summary>Builds the box's window without showing it, so the first press is instant.</summary>
    public void PrewarmQuickCapture(QuickCaptureViewModel capture);

    /// <summary>Brings the shell back from the tray (or from minimised) and activates it.</summary>
    public void ShowFromTray();

    /// <summary>Moves quick notes into the editor at the caret as one undoable step.</summary>
    public Task InsertQuickNotesAsync(IReadOnlyList<Guid> quickNoteIds);

    /// <summary>The window's current placement, for persistence.</summary>
    public WindowBounds ReadBounds();

    /// <summary>Puts the window back where it was. Ignores bounds that are not usable.</summary>
    public void ApplyBounds(WindowBounds bounds);

    /// <summary>Starts a normal close, exactly as the title-bar button would.</summary>
    public void RequestClose();

    /// <summary>Closes through the normal pipeline, then starts a fresh copy of the application.</summary>
    public void RestartApplication();

    /// <summary>
    /// Shows a note's version history as a dialog over the shell; completes when it closes. The window disposes the
    /// view model. Completes at once (and disposes it) when the shell is closing.
    /// </summary>
    public Task ShowHistoryAsync(HistoryViewModel history);
}
