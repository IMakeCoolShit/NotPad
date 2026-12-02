using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Core.LargeFiles;
using NotPad.Core.Notes;
using NotPad.Services;

namespace NotPad.ViewModels;

/// <summary>The current note's todo lines, grouped by their function (To do, In progress, In for review, Done).</summary>
/// <remarks>
/// <para>
/// <b>The list is read from the open tab's buffer, not from the store.</b> Todos are per note, and the buffer is what
/// the user is looking at: unsaved typing shows up after a short debounce, and nothing waits for an autosave.
/// It follows the selected tab and rescans only while its tab of the right panel is showing.
/// </para>
/// <para>
/// <b>The list comes from the lines' functions, never from their text.</b> A typed <c>- [ ]</c> is plain text; Comment
/// and None lines are not todos. Each row's state button sets the line's function, as one undo step in the note.
/// </para>
/// <para>
/// <b>A state change checks the actual line first.</b> Each item carries the line text and the function it was read
/// with; when either changed, nothing is written, the user is told and the list is rescanned.
/// </para>
/// <para>
/// <b>The "Add a todo" box appends to the note's buffer too</b>: a plain text line marked To do, as one undo step, so
/// it is in the note at once and Ctrl+Z in the editor takes it back out.
/// </para>
/// </remarks>
internal sealed partial class TodoPanelViewModel(
    Action<long, int, int> selectInEditor,
    Action<string> showStatus,
    IDialogService dialogs,
    ILogSink log) : ViewModelBase(dialogs, log), IDisposable
{
    internal const string STALE_MESSAGE = "That line changed; the list is refreshed.";

    internal const string NO_NOTE_TEXT = "Open a note to see its todos.";

    internal const string NO_TODOS_TEXT = "No todos in this note. Add one above, or press Ctrl+Enter on a line.";

    internal const string HUGE_FILE_TEXT = "Todos are not available for a file this large.";

    internal const string EMPTY_LINE_TEXT = "(empty line)";

    internal const string ADD_REFUSED_MESSAGE = "This note can't take a todo right now.";

    private const int RESCAN_DEBOUNCE_MS = 300;

    private const int MAX_DISPLAY_CHARS = 500;

    private CancellationTokenSource? _rescanCancellation;
    private NoteTabViewModel? _tab;
    private bool _disposed;

    /// <summary>The four state groups, in <see cref="LineFunctions.TodoStates"/> order; an empty one hides its header.</summary>
    public IReadOnlyList<TodoStateGroupViewModel> Groups { get; } = [.. LineFunctions.TodoStates.Select(state => new TodoStateGroupViewModel(state))];

    /// <summary>Every listed row, group by group; for tests and counts.</summary>
    internal IReadOnlyList<TodoItemViewModel> AllItems => [.. Groups.SelectMany(group => group.Items)];

    /// <summary>Set by the right panel while the Todos tab is the one showing. An inactive list never scans.</summary>
    [ObservableProperty]
    public partial bool IsActive { get; set; }

    /// <summary>How many listed todos are still open.</summary>
    public int OpenCount { get; private set; }

    public bool HasOpen => OpenCount > 0;

    /// <summary>What the panel says instead of a list; empty while there are todos to show.</summary>
    public string EmptyText { get; private set; } = NO_NOTE_TEXT;

    public bool HasEmptyText => EmptyText.Length > 0;

    /// <summary>The "Add a todo" box's text; Enter adds it to the current note.</summary>
    [ObservableProperty]
    public partial string NewTodoText { get; set; } = string.Empty;

    /// <summary>Whether the current tab can take a new todo: there is one, it has line functions, it is not streaming or closing.</summary>
    public bool CanAddTodo => _tab is { SupportsLineFunctions: true, IsStreaming: false, IsClosing: false };

    /// <summary>Follows the selected tab; null when no tab is selected.</summary>
    public void ShowTab(NoteTabViewModel? tab)
    {
        if (ReferenceEquals(tab, _tab) || _disposed)
        {
            return;
        }

        if (_tab != null)
        {
            _tab.ContentChanged -= OnTabContentChanged;
        }

        _tab = tab;
        if (_tab != null)
        {
            _tab.ContentChanged += OnTabContentChanged;
        }

        CancelPendingRescan();
        OnPropertyChanged(nameof(CanAddTodo));
        if (IsActive)
        {
            Rescan();
        }
        else
        {
            // Never show the previous note's list, not even for a frame, when the panel is next shown.
            ClearGroups();
            SetOpenCount(0);
            SetEmptyText(DescribeEmpty());
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelPendingRescan();
        if (_tab != null)
        {
            _tab.ContentChanged -= OnTabContentChanged;
        }

        _tab = null;
    }

    /// <summary>Queues a rescan after a short quiet period; repeated calls collapse into one.</summary>
    internal Task StartRescanAsync()
    {
        if (_disposed)
        {
            return Task.CompletedTask;
        }

        CancelPendingRescan();
        _rescanCancellation = new CancellationTokenSource();
        var token = _rescanCancellation.Token;
        return ExecuteGuardedAsync(() => RescanAfterDelayAsync(token), nameof(StartRescanAsync));
    }

    /// <summary>Reads the current tab's todos now.</summary>
    internal void Rescan()
    {
        if (_disposed)
        {
            return;
        }

        OnPropertyChanged(nameof(CanAddTodo));
        var tab = _tab;
        if (tab is not { SupportsLineFunctions: true, IsStreaming: false } || tab.EditorDocument is not InMemoryDocument document)
        {
            ClearGroups();
            SetOpenCount(0);
            SetEmptyText(DescribeEmpty());
            return;
        }

        var scanned = ScanTodos(document);
        Apply(scanned);
        SetEmptyText(scanned.Count == 0 ? NO_TODOS_TEXT : string.Empty);
    }

    /// <summary>
    /// The lines whose function is a todo state, in line order. Bounded: at most <see cref="AppConstants.MAX_TODOS_PER_NOTE"/>
    /// items; a note with no functions costs nothing.
    /// </summary>
    internal static IReadOnlyList<(int LineIndex, string Line, LineFunction State)> ScanTodos(InMemoryDocument document)
    {
        List<(int LineIndex, string Line, LineFunction State)> todos = [];
        if (document.FunctionCount == 0)
        {
            return todos;
        }

        var functions = document.Functions;
        for (var i = 0; i < functions.Count && todos.Count < AppConstants.MAX_TODOS_PER_NOTE; i++)
        {
            if (LineFunctions.IsTodoState(functions[i]))
            {
                todos.Add((i, document.GetLine(i), functions[i]));
            }
        }

        return todos;
    }

    partial void OnIsActiveChanged(bool value)
    {
        if (value)
        {
            Rescan();
        }
        else
        {
            CancelPendingRescan();
        }
    }

    private void OnTabContentChanged(object? sender, EventArgs e)
    {
        if (!IsActive)
        {
            return;
        }

        _ = StartRescanAsync();
    }

    private async Task RescanAfterDelayAsync(CancellationToken cancellationToken)
    {
        try
        {
            await Task.Delay(RESCAN_DEBOUNCE_MS, cancellationToken);
            Rescan();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Superseded by a newer edit or a tab switch, or the panel was hidden; that one (or none) shows the list.
        }
    }

    /// <summary>Fills each state group from the scan, in place (see <see cref="ApplyGroup"/>).</summary>
    private void Apply(IReadOnlyList<(int LineIndex, string Line, LineFunction State)> scanned)
    {
        var open = 0;
        foreach (var group in Groups)
        {
            List<(int LineIndex, string Line)> rows = [];
            foreach (var (lineIndex, line, state) in scanned)
            {
                if (state == group.State)
                {
                    rows.Add((lineIndex, line));
                }
            }

            ApplyGroup(group, rows);
            if (LineFunctions.IsOpen(group.State))
            {
                open += rows.Count;
            }
        }

        SetOpenCount(open);
    }

    /// <summary>
    /// Updates one group's items in place: rows whose line text is unchanged at the start and end of the list are kept (only
    /// their line number moves), and only the rows in between are replaced, so focus and scroll stay put while typing elsewhere.
    /// </summary>
    private void ApplyGroup(TodoStateGroupViewModel group, List<(int LineIndex, string Line)> scanned)
    {
        var items = group.Items;
        var prefix = 0;
        while (prefix < items.Count && prefix < scanned.Count && SameLine(items[prefix], scanned[prefix].Line))
        {
            items[prefix].LineIndex = scanned[prefix].LineIndex;
            prefix++;
        }

        var suffix = 0;
        while (suffix < items.Count - prefix
               && suffix < scanned.Count - prefix
               && SameLine(items[items.Count - 1 - suffix], scanned[scanned.Count - 1 - suffix].Line))
        {
            items[items.Count - 1 - suffix].LineIndex = scanned[scanned.Count - 1 - suffix].LineIndex;
            suffix++;
        }

        for (var i = items.Count - suffix - 1; i >= prefix; i--)
        {
            items.RemoveAt(i);
        }

        for (var i = prefix; i < scanned.Count - suffix; i++)
        {
            items.Insert(i, CreateItem(scanned[i].LineIndex, scanned[i].Line, group.State));
        }

        group.NotifyItemsChanged();
    }

    private void ClearGroups()
    {
        foreach (var group in Groups)
        {
            group.Items.Clear();
            group.NotifyItemsChanged();
        }
    }

    private static bool SameLine(TodoItemViewModel item, string line) => string.Equals(item.Line, line, StringComparison.Ordinal);

    private TodoItemViewModel CreateItem(int lineIndex, string line, LineFunction state)
    {
        var text = line.Trim();
        if (text.Length > MAX_DISPLAY_CHARS)
        {
            text = text[..MAX_DISPLAY_CHARS];
        }

        return new TodoItemViewModel(lineIndex, line, text.Length == 0 ? EMPTY_LINE_TEXT : text, state, SetState, Select);
    }

    private void SetState(TodoItemViewModel item, LineFunction function)
    {
        if (_tab?.TrySetLineFunction(item.LineIndex, item.Line, item.State, function) != true)
        {
            showStatus(STALE_MESSAGE);
            Log.Info($"TodoPanelViewModel - state change stale - Line={item.LineIndex}");
        }

        // Always, so a refused change snaps back and an applied one shows its new group now rather than after the debounce.
        Rescan();
    }

    private void Select(TodoItemViewModel item) => selectInEditor(item.LineIndex, 0, item.Line.Length);

    /// <summary>Adds the box's first line to the end of the current note as a To do line; its text is kept exactly as typed.</summary>
    [RelayCommand]
    private void AddTodo()
    {
        var text = NewTodoText.AsSpan();
        var lineEnd = text.IndexOfAny('\r', '\n');
        text = (lineEnd >= 0 ? text[..lineEnd] : text).Trim();
        if (text.IsEmpty)
        {
            return;
        }

        if (_tab?.TryAppendLine(text.ToString(), LineFunction.ToDo) != true)
        {
            showStatus(ADD_REFUSED_MESSAGE);
            Log.Info("TodoPanelViewModel - add refused");
            return;
        }

        NewTodoText = string.Empty;
        Rescan();
        Log.Info($"TodoPanelViewModel - todo added - Count={AllItems.Count}");
    }

    private string DescribeEmpty()
    {
        if (_tab == null)
        {
            return NO_NOTE_TEXT;
        }

        return !_tab.SupportsLineFunctions || _tab.IsStreaming ? HUGE_FILE_TEXT : NO_TODOS_TEXT;
    }

    private void SetOpenCount(int value)
    {
        if (OpenCount == value)
        {
            return;
        }

        OpenCount = value;
        OnPropertyChanged(nameof(OpenCount));
        OnPropertyChanged(nameof(HasOpen));
    }

    private void SetEmptyText(string value)
    {
        if (string.Equals(EmptyText, value, StringComparison.Ordinal))
        {
            return;
        }

        EmptyText = value;
        OnPropertyChanged(nameof(EmptyText));
        OnPropertyChanged(nameof(HasEmptyText));
    }

    private void CancelPendingRescan()
    {
        _rescanCancellation?.Cancel();
        _rescanCancellation?.Dispose();
        _rescanCancellation = null;
    }
}
