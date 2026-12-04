using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Spelling;
using TextMateSharp.Registry;

namespace NotPad.ViewModels;

internal sealed partial class MainWindowViewModel
{
    internal const string HISTORY_UNAVAILABLE_MESSAGE = "Version history is not kept for a file shown straight from disk.";

    /// <summary>The spell checker the editor squiggles with. Set by the composition root; null leaves text unchecked.</summary>
    [ObservableProperty]
    public partial ISpellChecker? Spelling { get; set; }

    /// <summary>The global "Check spelling" preference. Each note can still opt out on its own.</summary>
    [ObservableProperty]
    public partial bool IsSpellingEnabled { get; set; }

    /// <summary>Version history is kept for notes, not for a file shown straight from disk.</summary>
    public bool CanShowHistory => SelectedTab?.CanShowHistory == true;

    /// <summary>Per-note spell checking applies to prose (plain text, Markdown) in the ordinary editor.</summary>
    public bool CanToggleSpellCheck => SelectedTab is { IsHugeFile: false } tab && ProseLanguages.IsProse(tab.LanguageId);

    /// <summary>Every language the View menu offers, from the TextMate corpus.</summary>
    /// <remarks>
    /// Built once, in the constructor. The corpus does not change while the app is running, and
    /// rebuilding several hundred menu items on every tab switch would be visible.
    /// </remarks>
    public IReadOnlyList<MenuChoiceViewModel> Languages { get; }

    /// <summary>The grammar registry the editor control needs. Passed through, never used here.</summary>
    public IRegistryOptions TextMateRegistry => _languages.Registry;

    [ObservableProperty]
    public partial int EditorFontSize { get; set; } = AppConstants.DEFAULT_EDITOR_FONT_SIZE;

    /// <summary>Line numbers in the editor gutter. Off by default; this is a notepad, not an IDE.</summary>
    [ObservableProperty]
    public partial bool ShowLineNumbers { get; set; }

    /// <summary>The function column beside the line numbers (To do, Done...). Shown by default; hiding it keeps the functions.</summary>
    [ObservableProperty]
    public partial bool ShowFunctionColumn { get; set; } = true;

    /// <summary>The monospace face instead of the writing face. Off by default, for the same reason.</summary>
    [ObservableProperty]
    public partial bool UseMonospaceFont { get; set; }

    /// <summary>Ctrl+Shift+H: the selected note's kept versions, a diff against its text, and restore.</summary>
    /// <remarks>Always runs, so the chord on a huge or file-backed tab says why there is no history; the menus bind <see cref="CanShowHistory"/>.</remarks>
    [RelayCommand]
    private Task ShowHistoryAsync() => ExecuteGuardedAsync(
        () => ShowHistoryForAsync(SelectedTab),
        nameof(ShowHistoryAsync));

    private async Task ShowHistoryForAsync(NoteTabViewModel? tab)
    {
        var view = View;
        if (tab == null || view == null)
        {
            return;
        }

        if (!tab.CanShowHistory)
        {
            StatusBar.ShowTransientMessage(HISTORY_UNAVAILABLE_MESSAGE);
            return;
        }

        // The typing so far is in the row, so the newest text the diff and a restore see is what is on screen.
        await tab.FlushAsync(CancellationToken.None);

        HistoryViewModel history = new(
            tab.Id, tab.Title, _notes, _noteRows, this, _clipboard, StatusBar.ShowTransientMessage, Dialogs, Log);
        try
        {
            await history.LoadAsync(CancellationToken.None);
            await view.ShowHistoryAsync(history);
        }
        catch
        {
            // The window disposes it on close; on this path no window ever took it.
            history.Dispose();
            throw;
        }
    }

    /// <summary>View &gt; Check Spelling: this note's own switch, kept with the note.</summary>
    [RelayCommand]
    private Task ToggleSpellCheckAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var tab = SelectedTab;
            if (tab != null && CanToggleSpellCheck)
            {
                await tab.ApplySpellCheckAsync(!tab.SpellCheck, CancellationToken.None);
            }
        },
        nameof(ToggleSpellCheckAsync));

    /// <summary>The menu commands that depend on what the selected tab is.</summary>
    private void NotifySelectedTabCapabilities()
    {
        OnPropertyChanged(nameof(CanShowHistory));
        OnPropertyChanged(nameof(CanToggleSpellCheck));
    }

    /// <summary>Ctrl+click on a web address in a note.</summary>
    public void OpenWebAddress(Uri address)
    {
        if (!_shell.TryOpenWebAddress(address, out var refusalReason))
        {
            StatusBar.ShowTransientMessage(refusalReason ?? "The address could not be opened.");
        }
    }

    /// <summary>Asks for a line number and puts the caret there. Nonsense answers are ignored.</summary>
    [RelayCommand]
    private Task GoToLineAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var tab = SelectedTab;
            if (tab == null)
            {
                return;
            }

            var answer = await Dialogs.PromptTextAsync(
                "Go to line",
                string.Create(CultureInfo.InvariantCulture, $"Line number (1 to {tab.EditorDocument.LineCount})"),
                tab.CaretLine.ToString(CultureInfo.InvariantCulture));

            if (int.TryParse(answer?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var line))
            {
                View?.GoToLine(line);
            }
        },
        nameof(GoToLineAsync));

    [RelayCommand]
    private void RunEditorAction(string? action)
    {
        if (Enum.TryParse<EditorAction>(action, ignoreCase: true, out var parsed))
        {
            View?.InvokeEditorAction(parsed);
        }
    }

    [RelayCommand]
    private Task ToggleWordWrapAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var tab = SelectedTab;
            if (tab != null)
            {
                await tab.ApplyWordWrapAsync(!tab.WordWrap, CancellationToken.None);
            }
        },
        nameof(ToggleWordWrapAsync));

    [RelayCommand]
    private Task SetLanguageAsync(string? languageId) => ExecuteGuardedAsync(
        async () =>
        {
            var tab = SelectedTab;
            if (tab == null || string.IsNullOrEmpty(languageId))
            {
                return;
            }

            await tab.ApplyLanguageAsync(languageId, CancellationToken.None);
            await RefreshNotesAsync(CancellationToken.None);
        },
        nameof(SetLanguageAsync));

    [RelayCommand]
    private Task ZoomInAsync() => ChangeFontSizeAsync(EditorFontSize + 1);

    [RelayCommand]
    private Task ZoomOutAsync() => ChangeFontSizeAsync(EditorFontSize - 1);

    [RelayCommand]
    private Task ResetZoomAsync() => ChangeFontSizeAsync(AppConstants.DEFAULT_EDITOR_FONT_SIZE);

    [RelayCommand]
    private Task ToggleLineNumbersAsync() => ExecuteGuardedAsync(
        async () =>
        {
            ShowLineNumbers = !ShowLineNumbers;
            await _appMeta.SetAsync(AppConstants.META_KEY_EDITOR_LINE_NUMBERS, ShowLineNumbers ? "1" : "0", CancellationToken.None);
        },
        nameof(ToggleLineNumbersAsync));

    [RelayCommand]
    private Task ToggleFunctionColumnAsync() => ExecuteGuardedAsync(
        async () =>
        {
            ShowFunctionColumn = !ShowFunctionColumn;
            await _appMeta.SetAsync(AppConstants.META_KEY_EDITOR_FUNCTION_COLUMN, ShowFunctionColumn ? "1" : "0", CancellationToken.None);
        },
        nameof(ToggleFunctionColumnAsync));

    [RelayCommand]
    private Task ToggleMonospaceFontAsync() => ExecuteGuardedAsync(
        async () =>
        {
            UseMonospaceFont = !UseMonospaceFont;
            await _appMeta.SetAsync(AppConstants.META_KEY_EDITOR_MONOSPACE, UseMonospaceFont ? "1" : "0", CancellationToken.None);
        },
        nameof(ToggleMonospaceFontAsync));

    private Task ChangeFontSizeAsync(int size) => ExecuteGuardedAsync(
        async () =>
        {
            var clamped = Math.Clamp(size, AppConstants.MIN_EDITOR_FONT_SIZE, AppConstants.MAX_EDITOR_FONT_SIZE);
            if (clamped == EditorFontSize)
            {
                return;
            }

            EditorFontSize = clamped;
            await _appMeta.SetAsync(
                AppConstants.META_KEY_EDITOR_FONT_SIZE,
                clamped.ToString(CultureInfo.InvariantCulture),
                CancellationToken.None);
        },
        nameof(ChangeFontSizeAsync));
}
