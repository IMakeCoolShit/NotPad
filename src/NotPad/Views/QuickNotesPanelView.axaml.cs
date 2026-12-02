using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NotPad.Core;
using NotPad.ViewModels;

namespace NotPad.Views;

/// <summary>The quick notes panel: cards that select, edit, reorder, drag into the editor, and delete.</summary>
/// <remarks>
/// <para>
/// A drag carries the ids of the cards, never their text: the editor asks the panel for the text
/// at drop time and tells it which cards went in, so the cards disappear only once the text is
/// actually in the note. A drag that is cancelled leaves everything as it was. The same drag dropped
/// on another card of this panel reorders instead.
/// </para>
/// <para>
/// The list is virtualized, so card containers come and go as it scrolls; keyboard moves between cards
/// therefore go through <see cref="ItemsControl.ScrollIntoView(int)"/> and <see cref="ItemsControl.ContainerFromIndex"/>
/// rather than holding on to controls.
/// </para>
/// </remarks>
public partial class QuickNotesPanelView : UserControl
{
    internal static readonly DataFormat<string> QuickNoteFormat =
        DataFormat.CreateStringApplicationFormat("NotPad.QuickNoteIds");

    internal const string ID_SEPARATOR = "\n";

    internal const string CARD_CLASS = "quickNoteCard";

    private const double DRAG_START_DISTANCE = 6;

    private readonly DispatcherTimer _ageTimer = new() { Interval = TimeSpan.FromSeconds(AppConstants.QUICK_NOTES_AGE_REFRESH_SECONDS) };
    private QuickNotesPanelViewModel? _panel;
    private PointerPressedEventArgs? _pendingDrag;
    private Point _pressPoint;

    public QuickNotesPanelView()
    {
        InitializeComponent();
        _ageTimer.Tick += OnAgeTimerTick;
        AddHandler(KeyDownEvent, OnPanelKeyDown, RoutingStrategies.Bubble);
        FilterBox.AddHandler(KeyDownEvent, OnFilterKeyDown, RoutingStrategies.Tunnel);

        // The edit box accepts Return itself, so its Enter and Esc are caught on the way down.
        Cards.AddHandler(KeyDownEvent, OnEditBoxKeyDown, RoutingStrategies.Tunnel);

        DragDrop.SetAllowDrop(Cards, true);
        Cards.AddHandler(DragDrop.DragOverEvent, OnCardsDragOver, RoutingStrategies.Bubble, handledEventsToo: true);
        Cards.AddHandler(DragDrop.DropEvent, OnCardsDrop, RoutingStrategies.Bubble, handledEventsToo: true);
    }

    /// <summary>Reads the ids a drag carries, or nothing when the payload is not a quick-note drag.</summary>
    internal static IReadOnlyList<Guid> ReadDraggedIds(DragEventArgs e)
    {
        var payload = e.DataTransfer.TryGetValue(QuickNoteFormat);
        if (string.IsNullOrEmpty(payload))
        {
            return [];
        }

        List<Guid> ids = [];
        foreach (var part in payload.Split(ID_SEPARATOR, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (Guid.TryParse(part, out var id))
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    /// <summary>The drag payload for these cards, as the editor and the panel both read it.</summary>
    internal static DataTransfer CreateDragData(IEnumerable<Guid> ids)
    {
        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(QuickNoteFormat, string.Join(ID_SEPARATOR, ids.Select(id => id.ToString("D")))));
        return data;
    }

    /// <summary>Scrolls card <paramref name="index"/> of the shown list into view and focuses it. False when there is none.</summary>
    internal bool FocusCard(int index)
    {
        if (index < 0 || index >= Cards.ItemCount)
        {
            return false;
        }

        Cards.ScrollIntoView(index);
        var card = FindCard(Cards.ContainerFromIndex(index));
        return card != null && card.Focus(NavigationMethod.Directional);
    }

    /// <summary>
    /// Puts the keyboard in the panel: on the selected card, else the first one; with no cards, on the filter or the
    /// Undo bar. False when there is nothing to focus.
    /// </summary>
    internal bool FocusPanel()
    {
        if (_panel is not { } panel)
        {
            return false;
        }

        var selected = panel.ShownItems.FirstOrDefault(item => item.IsSelected);
        if (FocusCard(selected == null ? 0 : panel.ShownItems.IndexOf(selected)))
        {
            return true;
        }

        if (FilterBox.IsEffectivelyVisible && FilterBox.Focus())
        {
            return true;
        }

        return UndoButton.IsEffectivelyVisible && UndoButton.Focus();
    }

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        _ageTimer.Start();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        _ageTimer.Stop();
        base.OnDetachedFromVisualTree(e);
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        if (_panel != null)
        {
            _panel.CardAdded -= OnCardAdded;
            _panel.PropertyChanged -= OnPanelPropertyChanged;
            _panel.FocusRequested -= OnFocusRequested;
        }

        _panel = DataContext as QuickNotesPanelViewModel;
        if (_panel != null)
        {
            _panel.CardAdded += OnCardAdded;
            _panel.PropertyChanged += OnPanelPropertyChanged;
            _panel.FocusRequested += OnFocusRequested;
        }
    }

    private static Border? FindCard(Control? container) =>
        container?.GetSelfAndVisualDescendants().OfType<Border>().FirstOrDefault(candidate => candidate.Classes.Contains(CARD_CLASS));

    private static Border? FindOwningCard(Visual inner) =>
        inner.GetVisualAncestors().OfType<Border>().FirstOrDefault(candidate => candidate.Classes.Contains(CARD_CLASS));

    private static void Invoke(object? sender, Func<QuickNoteItemViewModel, ICommand> selector)
    {
        if (sender is Control { DataContext: QuickNoteItemViewModel item })
        {
            var command = selector(item);
            if (command.CanExecute(null))
            {
                command.Execute(null);
            }
        }
    }

    // The panel may have just been made visible: focus once layout has realized its cards. A panel shown in the same
    // dispatcher turn can still have no containers at Loaded, so one retry runs after the next layout pass.
    private void OnFocusRequested(object? sender, EventArgs e) =>
        Dispatcher.UIThread.Post(
            () =>
            {
                if (!FocusPanel())
                {
                    Dispatcher.UIThread.Post(() => FocusPanel(), DispatcherPriority.Background);
                }
            },
            DispatcherPriority.Loaded);

    private void OnAgeTimerTick(object? sender, EventArgs e) => _panel?.RefreshAges();

    private void OnCardAdded(object? sender, QuickNoteItemViewModel item)
    {
        var index = _panel?.ShownItems.IndexOf(item) ?? -1;
        if (index >= 0)
        {
            Cards.ScrollIntoView(index);
        }
    }

    private void OnPanelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(QuickNotesPanelViewModel.ActivePicker) && _panel?.ActivePicker != null)
        {
            Dispatcher.UIThread.Post(
                () => PickerHost.GetVisualDescendants().OfType<NotePickerView>().FirstOrDefault()?.FocusQuery(),
                DispatcherPriority.Loaded);
        }
    }

    private void OnPanelKeyDown(object? sender, KeyEventArgs e)
    {
        if (_panel == null || e.Handled)
        {
            return;
        }

        if (e.Key == Key.F && e.KeyModifiers == KeyModifiers.Control)
        {
            e.Handled = true;
            FilterBox.Focus();
            FilterBox.SelectAll();
        }
        else if (e.Key == Key.Z && e.KeyModifiers == KeyModifiers.Control && _panel.HasPendingUndo)
        {
            e.Handled = true;
            _panel.UndoDeleteCommand.Execute(null);
        }
    }

    private void OnFilterKeyDown(object? sender, KeyEventArgs e)
    {
        if (_panel == null)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Escape when _panel.IsFiltered:
                e.Handled = true;
                _panel.ClearFilterCommand.Execute(null);
                break;

            case Key.Down:
                e.Handled = FocusCard(0);
                break;

            default:
                break;
        }
    }

    private void OnEditBoxKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is not TextBox { DataContext: QuickNoteItemViewModel { IsEditing: true } item } box)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            item.CancelEditCommand.Execute(null);
            FindOwningCard(box)?.Focus();
        }
        else if (e.Key == Key.Enter && e.KeyModifiers == KeyModifiers.None)
        {
            e.Handled = true;
            _ = CommitEditAsync(item, box);
        }
    }

    private async Task CommitEditAsync(QuickNoteItemViewModel item, TextBox box)
    {
        await item.CommitEditCommand.ExecuteAsync(null);
        if (!item.IsEditing)
        {
            FindOwningCard(box)?.Focus();
        }
    }

    private void OnCardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: QuickNoteItemViewModel item } card || _panel is not { } panel)
        {
            return;
        }

        if (e.Source is TextBox)
        {
            return;   // clicks inside the edit box place the caret; they do not select or drag the card
        }

        card.Focus();

        var properties = e.GetCurrentPoint(card).Properties;
        var modifiers = e.KeyModifiers;

        if (properties.IsLeftButtonPressed)
        {
            if (modifiers.HasFlag(KeyModifiers.Control))
            {
                panel.ToggleSelection(item);
            }
            else if (modifiers.HasFlag(KeyModifiers.Shift))
            {
                panel.SelectRangeTo(item);
            }
            else if (!item.IsSelected)
            {
                panel.SelectOnly(item);
            }

            _pendingDrag = e;
            _pressPoint = e.GetPosition(card);
        }
        else if (properties.IsRightButtonPressed && !item.IsSelected)
        {
            panel.SelectOnly(item);
        }
    }

    private async void OnCardPointerMovedAsync(object? sender, PointerEventArgs e)
    {
        if (_pendingDrag == null || sender is not Control { DataContext: QuickNoteItemViewModel item } card)
        {
            return;
        }

        if (!e.GetCurrentPoint(card).Properties.IsLeftButtonPressed)
        {
            _pendingDrag = null;
            return;
        }

        var delta = e.GetPosition(card) - _pressPoint;
        if (Math.Abs(delta.X) < DRAG_START_DISTANCE && Math.Abs(delta.Y) < DRAG_START_DISTANCE)
        {
            return;
        }

        var pressed = _pendingDrag;
        _pendingDrag = null;

        var ids = _panel?.ResolveDragIds(item.Id) ?? [item.Id];

        try
        {
            await DragDrop.DoDragDropAsync(pressed, CreateDragData(ids), DragDropEffects.Move);
        }
        catch (Exception exception) when (exception is InvalidOperationException or PlatformNotSupportedException)
        {
            // Async void boundary: a refused drag leaves the cards where they are; nothing to undo.
            _panel?.ReportDragFailure(exception);
        }
    }

    private void OnCardPointerReleased(object? sender, PointerReleasedEventArgs e) => _pendingDrag = null;

    private void OnCardDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is TextBox)
        {
            return;
        }

        e.Handled = true;
        Invoke(sender, item => item.InsertCommand);
    }

    private void OnCardCheckPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is not Control { DataContext: QuickNoteItemViewModel item } check
            || _panel is not { } panel
            || !e.GetCurrentPoint(check).Properties.IsLeftButtonPressed)
        {
            return;
        }

        e.Handled = true;
        panel.ToggleSelection(item);

        // The tick is inside the card, and swallowing the press means the card's own handler
        // never focuses it; Enter and Delete should still act on the card just ticked.
        check.FindAncestorOfType<Border>()?.Focus();
    }

    private void OnCardInsertPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control control && e.GetCurrentPoint(control).Properties.IsLeftButtonPressed)
        {
            e.Handled = true;
            Invoke(sender, item => item.InsertCommand);
        }
    }

    private void OnCardDeletePressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control control && e.GetCurrentPoint(control).Properties.IsLeftButtonPressed)
        {
            e.Handled = true;
            Invoke(sender, item => item.DeleteCommand);
        }
    }

    private void OnCardKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Source is TextBox || sender is not Control { DataContext: QuickNoteItemViewModel item } || _panel is not { } panel)
        {
            return;
        }

        var index = panel.ShownItems.IndexOf(item);
        var control = e.KeyModifiers.HasFlag(KeyModifiers.Control);
        var alt = e.KeyModifiers.HasFlag(KeyModifiers.Alt);

        switch (e.Key)
        {
            case Key.Up when alt:
                e.Handled = true;
                _ = MoveAndRefocusAsync(panel, item, -1);
                break;

            case Key.Down when alt:
                e.Handled = true;
                _ = MoveAndRefocusAsync(panel, item, 1);
                break;

            case Key.Up:
            case Key.Down:
                e.Handled = true;
                MoveFocus(panel, index + (e.Key == Key.Up ? -1 : 1));
                break;

            case Key.Home:
                e.Handled = true;
                MoveFocus(panel, 0);
                break;

            case Key.End:
                e.Handled = true;
                MoveFocus(panel, panel.ShownItems.Count - 1);
                break;

            case Key.Space:
                e.Handled = true;
                panel.ToggleSelection(item);
                break;

            case Key.Enter:
                e.Handled = true;
                item.InsertCommand.Execute(null);
                break;

            case Key.F2:
                e.Handled = true;
                BeginEdit(item, sender as Control);
                break;

            case Key.C when control:
                e.Handled = true;
                item.CopyCommand.Execute(null);
                break;

            // Not Ctrl+P: that is the window-wide Go to Note, and must keep working while a card has focus.
            case Key.P when e.KeyModifiers == (KeyModifiers.Control | KeyModifiers.Shift):
                e.Handled = true;
                item.TogglePinCommand.Execute(null);
                break;

            case Key.Delete:
                e.Handled = true;
                _ = DeleteAndRefocusAsync(item, index);
                break;

            case Key.Z when control && panel.HasPendingUndo:
                e.Handled = true;
                panel.UndoDeleteCommand.Execute(null);
                break;

            case Key.A when control:
                e.Handled = true;
                panel.SelectAllCommand.Execute(null);
                break;

            // Esc clears a selection; with nothing selected it hands the keyboard back to the editor.
            case Key.Escape when panel.HasSelection:
                e.Handled = true;
                panel.ClearSelectionCommand.Execute(null);
                break;

            case Key.Escape:
                e.Handled = true;
                panel.RequestReturnFocus();
                break;

            default:
                break;
        }
    }

    private void MoveFocus(QuickNotesPanelViewModel panel, int index)
    {
        if (index < 0 || index >= panel.ShownItems.Count)
        {
            return;
        }

        panel.SelectOnly(panel.ShownItems[index]);
        FocusCard(index);
    }

    // The menu routes through BeginEdit, as F2 does, so the caret lands in the box. Posted at Background: the closing
    // menu gives focus back to the card first, and would take it from the box.
    private void OnEditMenuClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: QuickNoteItemViewModel item })
        {
            return;
        }

        e.Handled = true;
        var index = _panel?.ShownItems.IndexOf(item) ?? -1;
        var card = index < 0 ? null : FindCard(Cards.ContainerFromIndex(index));
        Dispatcher.UIThread.Post(() => BeginEdit(item, card), DispatcherPriority.Background);
    }

    private void BeginEdit(QuickNoteItemViewModel item, Control? card)
    {
        item.BeginEditCommand.Execute(null);

        // The box becomes visible on the next layout pass; focus it then, caret at the end.
        Dispatcher.UIThread.Post(
            () =>
            {
                if (card?.GetVisualDescendants().OfType<TextBox>().FirstOrDefault() is { } box)
                {
                    box.Focus();
                    box.CaretIndex = box.Text?.Length ?? 0;
                }
            },
            DispatcherPriority.Loaded);
    }

    private async Task MoveAndRefocusAsync(QuickNotesPanelViewModel panel, QuickNoteItemViewModel item, int step)
    {
        await panel.MoveAsync(item.Id, step);
        FocusCard(panel.ShownItems.IndexOf(item));
    }

    private async Task DeleteAndRefocusAsync(QuickNoteItemViewModel item, int index)
    {
        await item.DeleteCommand.ExecuteAsync(null);
        if (_panel is not { } panel)
        {
            return;
        }

        if (panel.ShownItems.Count > 0)
        {
            FocusCard(Math.Min(index, panel.ShownItems.Count - 1));
            return;
        }

        // The last card went, and its container with it. Keep the keyboard in the panel, on Undo, so Ctrl+Z still
        // reaches the panel's handler; the bar becomes visible on the next layout pass.
        Dispatcher.UIThread.Post(() => UndoButton.Focus(), DispatcherPriority.Loaded);
    }

    private void OnCardsDragOver(object? sender, DragEventArgs e)
    {
        if (TryReadReorder(e) != null)
        {
            e.DragEffects = DragDropEffects.Move;
            e.Handled = true;
        }
        else if (ReadDraggedIds(e).Count > 0)
        {
            // Several cards dragged together go into the note; they do not reorder.
            e.DragEffects = DragDropEffects.None;
            e.Handled = true;
        }
    }

    private void OnCardsDrop(object? sender, DragEventArgs e)
    {
        if (TryReadReorder(e) is not { } reorder || _panel is not { } panel)
        {
            return;
        }

        e.Handled = true;
        e.DragEffects = DragDropEffects.Move;
        _ = panel.MoveToIndexAsync(reorder.Moved, reorder.Target);
    }

    /// <summary>One card of this panel dragged over another card of it: which goes where. Null otherwise.</summary>
    private (Guid Moved, Guid Target)? TryReadReorder(DragEventArgs e)
    {
        var ids = ReadDraggedIds(e);
        if (ids.Count != 1
            || e.Source is not StyledElement { DataContext: QuickNoteItemViewModel target }
            || target.Id == ids[0]
            || _panel?.ShownItems.Any(item => item.Id == ids[0]) != true)
        {
            return null;
        }

        return (ids[0], target.Id);
    }
}
