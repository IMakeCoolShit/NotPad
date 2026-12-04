using System.Globalization;
using Avalonia.Input;
using NotPad.Core;
using NotPad.Core.Notes;
using NotPad.Core.Services;
using NotPad.ViewModels;
using NotPad.Views.Controls;

namespace NotPad.Views;

public partial class NoteEditorView
{
    private const string DEFAULT_COMMENT_PREFIX = "// ";
    internal const string CONVERTED_FORMAT = "Converted {0} typed checkboxes to functions.";
    internal const string CONVERTED_ONE_MESSAGE = "Converted 1 typed checkbox to a function.";
    internal const string NOTHING_TO_CONVERT_MESSAGE = "No typed checkboxes in this note.";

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

    /// <summary>
    /// Turns a clipboard image or file into an attachment on this note and inserts <c>[name]</c> links at the caret.
    /// True when it handled the paste, so the editor skips its text paste. Normal notes only.
    /// </summary>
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

        var text = AttachmentLinkText.FormatLinks(names);
        Editor.Insert(text);
        return true;
    }

    private static string? LanguageIdOf(NoteTabViewModel? tab) => tab is { IsHugeFile: false } ? tab.LanguageId : null;

    private static string CommentPrefixFor(string? languageId) =>
        languageId != null && _commentPrefixes.TryGetValue(languageId, out var prefix) ? prefix : DEFAULT_COMMENT_PREFIX;
}
