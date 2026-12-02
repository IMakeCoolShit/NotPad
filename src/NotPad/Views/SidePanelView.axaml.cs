using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using NotPad.Core.Models;
using NotPad.ViewModels;

namespace NotPad.Views;

/// <summary>The persistent board: folders, search, the notes list and the attachments panel beneath it.</summary>
/// <remarks>
/// <para>
/// This is the "pre-board" half of the product. Every note the user has ever made is in this
/// list, including ones whose tab is closed, because closing a tab has never removed anything.
/// </para>
/// <para>
/// The code-behind carries only the gestures a binding cannot express: double-click and Enter to open, F2 to
/// rename, Delete to delete; the "Move to Folder" submenu, built when the menu opens; and F2/Delete on the folder
/// dropdown. The list selects several notes with Ctrl+click, Shift+click and Ctrl+A; Delete and the row menu's Delete
/// and Move to Folder then act on all of them (a right-click inside the selection keeps it). Notes move between folders through that submenu only: a dropdown's rows exist only while it is open,
/// so they cannot be drop targets.
/// </para>
/// </remarks>
public partial class SidePanelView : UserControl
{
    private const string MOVE_TO_FOLDER_TAG = "moveToFolder";
    private const string DELETE_NOTES_TAG = "deleteNotes";
    private const string DELETE_ONE_HEADER = "Delete";
    private const string ACCESS_KEY = "_";
    private const string ESCAPED_ACCESS_KEY = "__";

    public SidePanelView()
    {
        InitializeComponent();
    }

    /// <summary>The shell's folder list, once the shell exposes it.</summary>
    private FolderListViewModel? Folders => FolderSection.DataContext as FolderListViewModel;

    /// <summary>Fills a "Move to Folder" item from <paramref name="folders"/>; the folder the list shows is checked and disabled.</summary>
    internal static void BuildMoveMenu(MenuItem moveItem, Guid noteId, FolderListViewModel folders) =>
        BuildMoveMenu(moveItem, [noteId], folders);

    /// <summary>As <see cref="BuildMoveMenu(MenuItem, Guid, FolderListViewModel)"/>, moving every one of <paramref name="noteIds"/>.</summary>
    internal static void BuildMoveMenu(MenuItem moveItem, IReadOnlyList<Guid> noteIds, FolderListViewModel folders)
    {
        var scope = folders.Scope;
        var currentKnown = scope.Kind != NoteListScopeKind.All;

        moveItem.Items.Clear();
        foreach (var target in folders.MoveTargets)
        {
            var isCurrent = currentKnown && target.FolderId == scope.FolderId;
            MenuItem entry = new()
            {
                Header = target.DisplayName.Replace(ACCESS_KEY, ESCAPED_ACCESS_KEY, StringComparison.Ordinal),
                ToggleType = MenuItemToggleType.CheckBox,
                IsChecked = isCurrent,
                IsEnabled = !isCurrent
            };

            var folderId = target.FolderId;
            entry.Click += (_, _) => _ = MoveAllAsync(folders, noteIds, folderId);
            moveItem.Items.Add(entry);
        }
    }

    /// <summary>Moves the notes one by one; each move reports its own failure, and the rest still go.</summary>
    private static async Task MoveAllAsync(FolderListViewModel folders, IReadOnlyList<Guid> noteIds, Guid? folderId)
    {
        foreach (var noteId in noteIds)
        {
            await folders.MoveNoteAsync(noteId, folderId);
        }
    }

    /// <summary>
    /// The notes a row's verb acts on: every selected note when <paramref name="row"/> is one of several selected, else
    /// just <paramref name="row"/>.
    /// </summary>
    private List<NoteListItemViewModel> TargetsFor(NoteListItemViewModel row)
    {
        var selected = NoteList.SelectedItems?.OfType<NoteListItemViewModel>().ToList() ?? [];
        return selected.Count > 1 && selected.Contains(row) ? selected : [row];
    }

    /// <summary>Deletes <paramref name="rows"/>: one through its own command, several after a single confirmation.</summary>
    private void DeleteRows(List<NoteListItemViewModel> rows)
    {
        if (rows.Count == 1)
        {
            Invoke(rows[0], item => item.DeleteCommand);
        }
        else if (rows.Count > 1 && DataContext is MainWindowViewModel shell)
        {
            _ = shell.DeleteNotesAsync([.. rows.Select(item => item.Id)]);
        }
    }

    private void OnNoteDeleteClick(object? sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: NoteListItemViewModel row })
        {
            DeleteRows(TargetsFor(row));
        }
    }

    private static void Invoke(NoteListItemViewModel? row, Func<NoteListItemViewModel, ICommand> selector)
    {
        if (row == null)
        {
            return;
        }

        Run(selector(row), null);
    }

    private static void Run(ICommand command, object? parameter)
    {
        if (command.CanExecute(parameter))
        {
            command.Execute(parameter);
        }
    }

    private void OnNoteDoubleTapped(object? sender, TappedEventArgs e)
    {
        e.Handled = true;

        if (sender is Control { DataContext: NoteListItemViewModel row })
        {
            Invoke(row, item => item.OpenCommand);
        }
    }

    /// <summary>Enter opens, F2 renames and Delete deletes the selected row.</summary>
    /// <remarks>
    /// Handled on the list rather than on the item template. A key event bubbles up from the
    /// focused element — the <c>ListBoxItem</c> container — and the template's own grid is a
    /// descendant of it, so a handler attached there is never on the route. Resolving the list's
    /// <c>SelectedItem</c> also makes the gestures work for keyboard-only navigation, which
    /// per-item focus would not.
    /// </remarks>
    private void OnNoteListKeyDown(object? sender, KeyEventArgs e)
    {
        var row = (sender as ListBox)?.SelectedItem as NoteListItemViewModel;
        if (row == null)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Enter:
                e.Handled = true;
                Invoke(row, item => item.OpenCommand);
                break;

            case Key.F2:
                e.Handled = true;
                Invoke(row, item => item.RenameCommand);
                break;

            case Key.Delete:
                e.Handled = true;
                DeleteRows(TargetsFor(row));
                break;

            default:
                break;
        }
    }

    /// <summary>F2 renames and Delete deletes the selected folder, as on the note list; "All notes" and "Unfiled" ignore both.</summary>
    /// <remarks>The open list is closed first: its popup dismisses on any outside click, so a modal prompt over it would close it mid-dialog.</remarks>
    private void OnFolderPickerKeyDown(object? sender, KeyEventArgs e)
    {
        if (Folders is not { } folders || folders.Selected is not { IsRealFolder: true } folder)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.F2:
                e.Handled = true;
                FolderPicker.IsDropDownOpen = false;
                Run(folders.RenameFolderCommand, folder);
                break;

            case Key.Delete:
                e.Handled = true;
                FolderPicker.IsDropDownOpen = false;
                Run(folders.DeleteFolderCommand, folder);
                break;

            default:
                break;
        }
    }

    /// <summary>Rebuilt each time the menu opens, so it always lists the folders as they are now.</summary>
    private void OnNoteContextMenuOpened(object? sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu { DataContext: NoteListItemViewModel row } menu)
        {
            return;
        }

        var targets = TargetsFor(row);
        if (menu.Items.OfType<MenuItem>().FirstOrDefault(item => Equals(item.Tag, DELETE_NOTES_TAG)) is { } deleteItem)
        {
            deleteItem.Header = targets.Count > 1
                ? string.Create(System.Globalization.CultureInfo.InvariantCulture, $"Delete {targets.Count} Notes")
                : DELETE_ONE_HEADER;
        }

        var moveItem = menu.Items.OfType<MenuItem>().FirstOrDefault(item => Equals(item.Tag, MOVE_TO_FOLDER_TAG));
        if (moveItem == null)
        {
            return;
        }

        var folders = Folders;
        moveItem.IsVisible = folders != null;
        if (folders != null)
        {
            BuildMoveMenu(moveItem, [.. targets.Select(item => item.Id)], folders);
        }
    }
}
