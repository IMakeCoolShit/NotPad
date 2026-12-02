using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using NotPad.Core.Notes;

namespace NotPad.ViewModels;

/// <summary>One state's rows in the Todos panel (To do, In progress, In for review or Done), in line order.</summary>
/// <remarks>The panel fills the rows in place and calls <see cref="NotifyItemsChanged"/> after each pass, so the header hides when empty.</remarks>
internal sealed partial class TodoStateGroupViewModel(LineFunction state) : ObservableObject
{
    public LineFunction State { get; } = state;

    /// <summary>The section header, in caps like the panel's other headers.</summary>
    public string Title { get; } = LineFunctions.DisplayName(state).ToUpperInvariant();

    public ObservableCollection<TodoItemViewModel> Items { get; } = [];

    public bool HasItems => Items.Count > 0;

    internal void NotifyItemsChanged() => OnPropertyChanged(nameof(HasItems));
}
