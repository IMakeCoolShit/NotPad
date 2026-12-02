using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Notes;
using NotPad.Core.Services;
using NotPad.Services;

namespace NotPad.ViewModels;

/// <summary>The version history of one note: its kept versions, a diff of one against the current text, and restore.</summary>
/// <remarks>
/// <para>
/// <b>The current text is the open tab's buffer when there is one</b>, so the diff shows what the user sees,
/// unsaved typing included. A closed note is compared with its stored row.
/// </para>
/// <para>
/// <b>Restore never loses the current text.</b> An open tab is flushed first, so its typing is in the row; the
/// service then keeps that text as a <c>BeforeRestore</c> version and replaces it only if the row still carries
/// the timestamp this window expected. Anything else (a sync import, another copy of the app) is
/// <see cref="RewriteOutcome.Stale"/>: nothing is written, and the list is refreshed.
/// </para>
/// <para>
/// <b>A file-linked note is restored through its tab, never the store.</b> Its text belongs to the file, so the
/// version goes into the open buffer as one undoable edit: the tab shows unsaved changes against the file and the
/// close prompts. A linked note that is not open is refused; it has to be opened first.
/// </para>
/// <para>
/// The diff runs on the pool, one at a time: picking another version cancels the previous one, and a result that
/// arrives late is dropped by a generation check.
/// </para>
/// </remarks>
internal sealed partial class HistoryViewModel(
    Guid noteId,
    string noteTitle,
    INoteService notes,
    INoteRepository noteRows,
    INoteWriter writer,
    IClipboardService clipboard,
    Action<string> showStatus,
    IDialogService dialogs,
    ILogSink log) : ViewModelBase(dialogs, log), IDisposable
{
    internal const string NOTHING_TO_CHANGE_MESSAGE = "That version is the same as the current text.";
    internal const string STALE_MESSAGE = "The note changed while history was open; the list is refreshed.";
    internal const string MISSING_MESSAGE = "That note no longer exists.";
    internal const string UNAVAILABLE_MESSAGE = "History is not kept for a note shown straight from a large file.";
    internal const string TAB_BUSY_MESSAGE = "That note is still loading; try again when it has finished.";
    internal const string TOO_LARGE_TEXT = "Too large to compare; you can still restore or copy it.";
    internal static readonly string EmptyMessage = string.Create(
        CultureInfo.InvariantCulture,
        $"No earlier versions yet. A version is kept when you come back to a note after {AppConstants.NOTE_VERSION_INTERVAL_MINUTES} minutes, and before any restore, sync import or reload.");

    private const string RESTORE_CONFIRM_TITLE = "Restore this version?";
    private const string RESTORE_CONFIRM_BUTTON = "Restore";

    /// <summary>A run of unchanged lines longer than this is collapsed when "Only changes" is on.</summary>
    internal const int COLLAPSE_RUN_LINES = 6;

    /// <summary>Unchanged lines kept either side of a collapsed run.</summary>
    internal const int CONTEXT_LINES = 3;

    private CancellationTokenSource? _diffCancellation;
    private int _diffGeneration;
    private LineDiffResult? _diff;
    private string? _selectedContent;
    private bool _disposed;

    /// <summary>Raised when the window should close (a restore applied, or the note is gone).</summary>
    public event EventHandler? CloseRequested;

    public Guid NoteId => noteId;

    public string WindowTitle => $"Version history - {noteTitle}";

    public ObservableCollection<HistoryVersionItemViewModel> Versions { get; } = [];

    [ObservableProperty]
    public partial HistoryVersionItemViewModel? SelectedVersion { get; set; }

    /// <summary>A version is selected, so Restore and Copy apply (bound to their <c>IsEnabled</c>).</summary>
    public bool HasSelection => SelectedVersion != null;

    /// <summary>The rows of the diff, replaced whole (never edited row by row) so a long diff is one notification.</summary>
    [ObservableProperty]
    public partial IReadOnlyList<DiffLineViewModel> DiffLines { get; set; } = [];

    /// <summary>Collapse long unchanged runs to a few lines of context either side.</summary>
    [ObservableProperty]
    public partial bool OnlyChanges { get; set; } = true;

    [ObservableProperty]
    public partial bool IsTooLarge { get; set; }

    [ObservableProperty]
    public partial bool IsLoading { get; set; }

    [ObservableProperty]
    public partial bool HasLoaded { get; set; }

    /// <summary>The last outcome worth saying inside the window (also sent to the status bar).</summary>
    [ObservableProperty]
    public partial string StatusMessage { get; set; } = string.Empty;

    public bool HasVersions => Versions.Count > 0;

    public bool ShowEmpty => HasLoaded && !HasVersions;

    public string EmptyText => EmptyMessage;

    public string TooLargeText => TOO_LARGE_TEXT;

    /// <summary>Lists the versions, newest first, and selects the newest.</summary>
    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        var versions = await notes.ListVersionsAsync(noteId, cancellationToken);
        Versions.Clear();
        foreach (var version in versions)
        {
            Versions.Add(new HistoryVersionItemViewModel(version));
        }

        HasLoaded = true;
        OnPropertyChanged(nameof(HasVersions));
        OnPropertyChanged(nameof(ShowEmpty));
        SelectedVersion = Versions.Count > 0 ? Versions[0] : null;
        if (SelectedVersion == null)
        {
            DiffLines = [];
            IsTooLarge = false;
        }
    }

    /// <summary>The diff for the current selection, once it has been computed (for callers that need to wait on it).</summary>
    internal Task? PendingDiff { get; private set; }

    public void Dispose()
    {
        _disposed = true;
        _diffCancellation?.Cancel();
        _diffCancellation?.Dispose();
        _diffCancellation = null;
    }

    partial void OnSelectedVersionChanged(HistoryVersionItemViewModel? value)
    {
        OnPropertyChanged(nameof(HasSelection));
        _selectedContent = null;
        _diff = null;
        if (value != null && !_disposed)
        {
            PendingDiff = ExecuteGuardedAsync(() => ComputeDiffAsync(value), nameof(ComputeDiffAsync));
        }
    }

    partial void OnOnlyChangesChanged(bool value)
    {
        if (_diff is { TooLarge: false } diff)
        {
            DiffLines = BuildRows(diff.Lines, value);
        }
    }

    private async Task ComputeDiffAsync(HistoryVersionItemViewModel item)
    {
        _diffCancellation?.Cancel();
        _diffCancellation?.Dispose();
        _diffCancellation = new CancellationTokenSource();
        var token = _diffCancellation.Token;
        var generation = ++_diffGeneration;

        IsLoading = true;
        try
        {
            var version = await notes.GetVersionAsync(item.Id, token);
            if (version == null || generation != _diffGeneration)
            {
                return;
            }

            var current = await ReadCurrentTextAsync(token);
            var diff = await Task.Run(() => LineDiff.Compute(version.Content, current), token);
            if (generation != _diffGeneration)
            {
                return;   // a newer selection owns the view
            }

            _selectedContent = version.Content;
            _diff = diff;
            IsTooLarge = diff.TooLarge;
            DiffLines = diff.TooLarge ? [] : BuildRows(diff.Lines, OnlyChanges);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Superseded by another selection.
        }
        finally
        {
            if (generation == _diffGeneration)
            {
                IsLoading = false;
            }
        }
    }

    /// <summary>What the note says now: the open tab's buffer (UI thread), else the stored row.</summary>
    private async Task<string> ReadCurrentTextAsync(CancellationToken cancellationToken)
    {
        var tab = writer.FindOpenTab(noteId);
        if (tab is { CanShowHistory: true })
        {
            return tab.GetContentForSave();
        }

        return (await noteRows.GetAsync(noteId, cancellationToken))?.Content ?? string.Empty;
    }

    /// <summary>
    /// The rows to show. With <paramref name="onlyChanges"/>, a run of more than <see cref="COLLAPSE_RUN_LINES"/>
    /// unchanged lines keeps <see cref="CONTEXT_LINES"/> at each end around a gap row. Capped at
    /// <see cref="AppConstants.MAX_DIFF_LINES"/> rows.
    /// </summary>
    internal static List<DiffLineViewModel> BuildRows(IReadOnlyList<DiffLine> lines, bool onlyChanges)
    {
        List<DiffLineViewModel> rows = [];
        var i = 0;
        while (i < lines.Count && rows.Count < AppConstants.MAX_DIFF_LINES)
        {
            if (!onlyChanges || lines[i].Kind != DiffKind.Same)
            {
                rows.Add(DiffLineViewModel.From(lines[i]));
                i++;
                continue;
            }

            var end = i;
            while (end < lines.Count && lines[end].Kind == DiffKind.Same)
            {
                end++;
            }

            var run = end - i;
            if (run <= COLLAPSE_RUN_LINES)
            {
                for (var k = i; k < end; k++)
                {
                    rows.Add(DiffLineViewModel.From(lines[k]));
                }
            }
            else
            {
                // At the very start or end of the text there is no change on that side to give context to.
                var head = i == 0 ? 0 : CONTEXT_LINES;
                var tail = end == lines.Count ? 0 : CONTEXT_LINES;
                for (var k = i; k < i + head; k++)
                {
                    rows.Add(DiffLineViewModel.From(lines[k]));
                }

                rows.Add(DiffLineViewModel.Gap(run - head - tail));
                for (var k = end - tail; k < end; k++)
                {
                    rows.Add(DiffLineViewModel.From(lines[k]));
                }
            }

            i = end;
        }

        if (rows.Count > AppConstants.MAX_DIFF_LINES)
        {
            rows.RemoveRange(AppConstants.MAX_DIFF_LINES, rows.Count - AppConstants.MAX_DIFF_LINES);
        }

        return rows;
    }

    [RelayCommand]
    private Task RestoreAsync() => ExecuteGuardedAsync(RestoreCoreAsync, nameof(RestoreAsync));

    private async Task RestoreCoreAsync()
    {
        var item = SelectedVersion;
        if (item == null)
        {
            return;
        }

        var tab = writer.FindOpenTab(noteId);
        if (tab is { CanShowHistory: false })
        {
            Report(UNAVAILABLE_MESSAGE);
            return;
        }

        var linkedTab = tab is { LinkedFilePath: not null };
        var body = linkedTab
            ? $"Restore the version from {item.CreatedText}? It replaces the text in the open tab; the file changes only when you save it, and Undo brings the current text back."
            : $"Restore the version from {item.CreatedText}? The current text is kept in history first.";
        var confirmed = await Dialogs.ConfirmAsync(
            RESTORE_CONFIRM_TITLE,
            body,
            RESTORE_CONFIRM_BUTTON,
            DialogButtons.CANCEL,
            destructive: false);
        if (!confirmed)
        {
            return;
        }

        // The tab may have closed, or another opened, while the dialog was up.
        tab = writer.FindOpenTab(noteId);
        if (tab is { CanShowHistory: false })
        {
            Report(UNAVAILABLE_MESSAGE);
            return;
        }

        if (tab is { LinkedFilePath: not null })
        {
            await RestoreIntoLinkedTabAsync(tab, item);
            return;
        }

        DateTime? expected;
        if (tab != null)
        {
            // An open tab's typing goes into the row first, so the service keeps it as the pre-restore version.
            await tab.FlushAsync(CancellationToken.None);
            expected = tab.LastKnownUpdatedUtc;
        }
        else
        {
            var row = await noteRows.GetAsync(noteId, CancellationToken.None);
            if (row is { LinkedFilePath: not null })
            {
                // A store write would change the row but never the file, and the next open would show it as saved.
                Log.Info($"HistoryViewModel - restore refused, the closed note is file-linked - NoteId={noteId}");
                Report(AppConstants.REWRITE_LINKED_FILE_MESSAGE);
                return;
            }

            expected = row?.UpdatedUtc;
        }

        if (expected is not { } expectedUtc)
        {
            Report(MISSING_MESSAGE);
            CloseRequested?.Invoke(this, EventArgs.Empty);
            return;
        }

        // The service answers NothingToChange when the text and the line functions both match; a text-only check here
        // would refuse a restore that brings back functions.
        var result = await notes.RestoreVersionAsync(noteId, item.Id, expectedUtc, CancellationToken.None);
        Log.Info($"HistoryViewModel - restore - NoteId={noteId} VersionId={item.Id} Outcome={result.Outcome}");
        switch (result.Outcome)
        {
            case RewriteOutcome.Applied:
                if (tab != null)
                {
                    await tab.ReloadFromDatabaseIfChangedAsync(CancellationToken.None);
                }

                Report($"Restored the version from {item.CreatedText}.");
                CloseRequested?.Invoke(this, EventArgs.Empty);
                break;

            case RewriteOutcome.NothingToChange:
                Report(NOTHING_TO_CHANGE_MESSAGE);
                break;

            case RewriteOutcome.LinkedFile:
                Report(AppConstants.REWRITE_LINKED_FILE_MESSAGE);
                break;

            case RewriteOutcome.TooLargeToKeep:
                Report(AppConstants.REWRITE_TOO_LARGE_MESSAGE);
                break;

            case RewriteOutcome.Stale:
                // The open tab adopts the newer row (unless it has typing of its own), so a second try can apply.
                if (tab != null)
                {
                    await tab.ReloadFromDatabaseIfChangedAsync(CancellationToken.None);
                }

                Report(STALE_MESSAGE);
                await LoadAsync(CancellationToken.None);
                break;

            default:
                Report(MISSING_MESSAGE);
                CloseRequested?.Invoke(this, EventArgs.Empty);
                break;
        }
    }

    /// <summary>Puts the version into an open file-linked tab as an edit, so the tab stays out of step with its file until saved.</summary>
    private async Task RestoreIntoLinkedTabAsync(NoteTabViewModel tab, HistoryVersionItemViewModel item)
    {
        if (!tab.CanAppend)
        {
            Report(TAB_BUSY_MESSAGE);
            return;
        }

        var version = await notes.GetVersionAsync(item.Id, CancellationToken.None);
        if (version == null)
        {
            // Pruned while the window was open.
            Report(STALE_MESSAGE);
            await LoadAsync(CancellationToken.None);
            return;
        }

        if (string.Equals(version.Content, tab.GetContentForSave(), StringComparison.Ordinal)
            && tab.HasEquivalentLineFunctions(version.LineFunctions))
        {
            Report(NOTHING_TO_CHANGE_MESSAGE);
            return;
        }

        tab.ReplaceAllText(version.Content, version.LineFunctions);
        await tab.FlushAsync(CancellationToken.None);
        Log.Info($"HistoryViewModel - restore into the linked tab - NoteId={noteId} VersionId={item.Id}");
        Report($"Restored the version from {item.CreatedText}; save to write it to the file.");
        CloseRequested?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private Task CopyVersionAsync() => ExecuteGuardedAsync(
        async () =>
        {
            var item = SelectedVersion;
            if (item == null)
            {
                return;
            }

            var content = _selectedContent ?? (await notes.GetVersionAsync(item.Id, CancellationToken.None))?.Content;
            if (content == null)
            {
                return;
            }

            await clipboard.SetTextAsync(content);
            Report($"Copied the version from {item.CreatedText}.");
        },
        nameof(CopyVersionAsync));

    [RelayCommand]
    private void Close() => CloseRequested?.Invoke(this, EventArgs.Empty);

    private void Report(string message)
    {
        StatusMessage = message;
        showStatus(message);
    }
}
