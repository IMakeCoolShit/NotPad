using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Notes;

namespace NotPad.ViewModels;

/// <summary>One todo line of the current note: where it is, what it says and its function (To do, Done...).</summary>
/// <remarks>Immutable: a state change edits the buffer and the panel rescans, so a changed line becomes a new item.</remarks>
internal sealed partial class TodoItemViewModel(
    int lineIndex,
    string line,
    string text,
    LineFunction state,
    Action<TodoItemViewModel, LineFunction> setState,
    Action<TodoItemViewModel> select) : ObservableObject
{
    /// <summary>Zero-based line in the note. Moved in place when lines above it are added or removed.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(LineLabel))]
    public partial int LineIndex { get; internal set; } = lineIndex;

    /// <summary>Where the todo is, as the editor's line numbers show it.</summary>
    public string LineLabel => string.Create(CultureInfo.InvariantCulture, $"Line {LineIndex + 1}");

    /// <summary>The whole raw line as read; a state change checks the line still reads exactly this.</summary>
    public string Line => line;

    /// <summary>The line trimmed and capped for display, or a placeholder when it is blank.</summary>
    public string Text => text;

    /// <summary>The line's function when it was read; a state change checks it is still this.</summary>
    public LineFunction State => state;

    public string StateName { get; } = LineFunctions.DisplayName(state);

    public bool IsDone => state == LineFunction.Done;

    [RelayCommand]
    private void SetState(LineFunction function) => setState(this, function);

    [RelayCommand]
    private void Select() => select(this);

    /// <summary>The tick box: Done goes back to To do, any open state goes Done.</summary>
    [RelayCommand]
    private void ToggleDone() => setState(this, IsDone ? LineFunction.ToDo : LineFunction.Done);
}
