using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using NotPad.Core.Notes;
using NotPad.Core.Spelling;
using NotPad.ViewModels;
using NotPad.Views.Controls;

namespace NotPad.Views;

public partial class NoteEditorView
{
    internal const string COPY_WITH_FUNCTIONS_HEADER = "Copy with Functions";
    internal const string COLLAPSE_REGION_HEADER = "Collapse Region";
    internal const string EXPAND_REGION_HEADER = "Expand Region";
    internal const string UNFOLD_ALL_HEADER = "Expand All Regions";
    internal const string LINE_FUNCTION_HEADER = "Line Function";
    internal const string NO_FUNCTION_HEADER = "None";
    internal const string FUNCTIONS_UNAVAILABLE_TIP = "Line functions are not available for a file this large.";

    private const string NOTE_SPELL_CHECK_HEADER = "Check spelling for this note";
    private const string NOTE_SPELL_CHECK_FAILED_MESSAGE = "Spell checking for this note could not be changed.";
    private const string FINDING_SUGGESTIONS_HEADER = "Finding suggestions…";
    private const string ADD_TO_DICTIONARY_HEADER = "Add to dictionary";
    private const string NO_SUGGESTIONS_HEADER = "No suggestions";
    private const string SUGGESTION_STALE_MESSAGE = "The text changed; nothing was replaced.";
    private const string ADD_WORD_FAILED_MESSAGE = "Couldn't add the word to the dictionary.";

    private CancellationTokenSource? _suggestCts;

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
}
