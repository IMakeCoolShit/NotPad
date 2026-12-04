using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Threading;
using NotPad.Core;
using NotPad.Core.Focus;
using NotPad.Core.Notes;
using NotPad.Core.Storage;
using NotPad.Models;
using NotPad.ViewModels;

namespace NotPad.Views;

/// <summary>The floating quick-note box that Ctrl+Shift+3, the tray and <c>--quick-note</c> open from anywhere.</summary>
/// <remarks>
/// <para>
/// One instance for the life of the shell, hidden rather than closed, so it comes up as fast as the first time. It
/// opens on the screen under the mouse, where it was last left there, above every other window, and takes the keyboard
/// the moment it appears. It hides when it loses focus, and gives focus back to the application the user came from
/// when they send-and-close or press Escape.
/// </para>
/// <para>
/// <b>One key handler, on the window.</b> Keys used to hang off the text box, which was disabled with no target, so
/// Escape and Ctrl+T stopped working exactly when they were needed. Enter adds, Ctrl+Enter adds and closes,
/// Shift+Enter breaks a line, Escape hides (or closes the picker), Ctrl+T picks the target, F5 stamps the time.
/// </para>
/// <para>
/// <b>Inserted text goes through the text box's own input path</b> (a <see cref="TextInputEventArgs"/>), so a paste,
/// a stamp or a dropped link replaces the selection and is one step of the box's own undo, like typing.
/// </para>
/// </remarks>
public partial class QuickCaptureWindow : Window
{
    private const double DRAG_START_DISTANCE = 6;
    private const string LINK_OPEN = "[";
    private const string LINK_CLOSE = "] ";
    private const string LINK_SEPARATOR = " ";

    private PointerPressedEventArgs? _pendingDrag;
    private Point _pressPoint;
    private QuickCaptureViewModel? _viewModel;
    private nint _previousForeground;
    private bool _hiding;
    private bool _activatedSinceShow;

    public QuickCaptureWindow()
    {
        InitializeComponent();
        WindowIconLoader.Apply(this);

        // From the constants placement clamps to, so a resize can never go below what the next show re-clamps to;
        // and no more text than a draft can hold, so everything typed can be restored.
        Width = AppConstants.QUICK_CAPTURE_DEFAULT_WIDTH;
        MinWidth = AppConstants.QUICK_CAPTURE_MIN_WIDTH;
        MinHeight = AppConstants.QUICK_CAPTURE_MIN_HEIGHT;
        Input.MaxLength = QuickNoteDraftStore.MAX_DRAFT_CHARS;

        AddHandler(KeyDownEvent, OnWindowKeyDown, RoutingStrategies.Tunnel);
        DragDrop.SetAllowDrop(Input, true);
        Input.AddHandler(DragDrop.DragOverEvent, OnInputDragOver, RoutingStrategies.Bubble, handledEventsToo: true);
        Input.AddHandler(DragDrop.DropEvent, OnInputDropAsync, RoutingStrategies.Bubble, handledEventsToo: true);
        Header.PointerPressed += OnHeaderPointerPressed;
        ResizeGrip.PointerPressed += OnResizeGripPointerPressed;
        CloseButton.Click += OnCloseClick;
        Activated += OnActivated;
        Deactivated += OnDeactivated;

        DataContextChanged += OnDataContextChanged;
    }

    /// <summary>Hands focus back to a window; a seam for tests, which must never move focus on the real desktop.</summary>
    internal Func<nint, bool> RestoreFocus { get; set; } = ForegroundWindow.TryRestore;

    /// <summary>True when the box is on screen and has the keyboard.</summary>
    public bool IsBoxActive => IsVisible && IsActive;

    /// <summary>Builds the visual tree while hidden, so the first show costs no XAML or layout work. Set DataContext first.</summary>
    public void Prewarm()
    {
        ApplyTemplate();
        Measure(new Size(AppConstants.QUICK_CAPTURE_DEFAULT_WIDTH, double.PositiveInfinity));
        Arrange(new Rect(DesiredSize));
    }

    /// <summary>The hotkey's toggle: an active box hides and gives focus back; a hidden or inactive one comes forward.</summary>
    public void Toggle(nint previousForeground)
    {
        if (IsBoxActive)
        {
            HideBox(restoreFocus: true);
            return;
        }

        ShowForJot(previousForeground);
    }

    /// <summary>Shows the box with the application that had focus captured now.</summary>
    public void ShowForJot() => ShowForJot(ForegroundWindow.Capture());

    /// <summary>Shows the box on the screen under the mouse and puts the caret in it.</summary>
    /// <param name="previousForeground">The window to give focus back to on close; zero for none.</param>
    public void ShowForJot(nint previousForeground)
    {
        if (previousForeground != 0)
        {
            _previousForeground = previousForeground;
        }

        if (!IsVisible)
        {
            _activatedSinceShow = false;
            PlaceOnCurrentScreen();
            Show();
        }

        Activate();
        _viewModel?.OnShown();
        Dispatcher.UIThread.Post(
            () =>
            {
                Input.Focus();
                Input.CaretIndex = Input.Text?.Length ?? 0;
            },
            DispatcherPriority.Input);
    }

    /// <summary>Hides the box, keeping its text, and remembers where it was left on this screen.</summary>
    /// <param name="restoreFocus">Give focus back to the application the user came from, if the box had it.</param>
    public void HideBox(bool restoreFocus)
    {
        if (_hiding || !IsVisible)
        {
            return;
        }

        _hiding = true;
        try
        {
            var wasActive = IsActive;
            RememberPlacement();
            Hide();
            _viewModel?.OnHidden();

            if (restoreFocus && wasActive && _previousForeground != 0)
            {
                var restored = RestoreFocus(_previousForeground);
                _viewModel?.NoteFocusRestore(restored);
            }

            _previousForeground = 0;
        }
        finally
        {
            _hiding = false;
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // A close the user asked for (Alt+F4, the system menu) is a hide; the shell owns the lifetime. Anything else, the
        // application or an owner shutting down, must be allowed through rather than left to a forced shutdown.
        if (e.CloseReason == WindowCloseReason.WindowClosing && !e.IsProgrammatic)
        {
            e.Cancel = true;
            HideBox(restoreFocus: true);
        }

        base.OnClosing(e);
    }

    private void PlaceOnCurrentScreen()
    {
        var all = Screens.All;
        if (all.Count == 0)
        {
            return;
        }

        // The primary first, so it is the fallback when the mouse is nowhere useful.
        var primary = Screens.Primary;
        var screens = primary == null ? all.ToList() : [primary, .. all.Where(screen => !ReferenceEquals(screen, primary))];
        var workingAreas = screens.Select(screen => ToRect(screen.WorkingArea)).ToList();
        var bounds = screens.Select(screen => ToRect(screen.Bounds)).ToList();

        (int X, int Y)? point = null;
        if (ForegroundWindow.TryGetCursorPosition(out var cursorX, out var cursorY))
        {
            point = (cursorX, cursorY);
        }
        else if (ForegroundWindow.TryGetWindowCentre(_previousForeground, out var centreX, out var centreY))
        {
            point = (centreX, centreY);
        }

        var index = QuickCapturePlacement.ChooseScreen(workingAreas, bounds, point);
        var screen = screens[index];
        var stored = _viewModel?.FindPlacement(QuickCapturePlacement.ScreenKey(bounds[index]));
        var placed = QuickCapturePlacement.Place(workingAreas[index], screen.Scaling, stored, AppConstants.QUICK_CAPTURE_DEFAULT_WIDTH);

        // A user resize switches the window to manual sizing; each show goes back to growing with the text.
        SizeToContent = SizeToContent.Height;
        Width = placed.Width;
        MaxHeight = Math.Max(
            AppConstants.QUICK_CAPTURE_MIN_HEIGHT,
            workingAreas[index].Height / screen.Scaling * AppConstants.QUICK_CAPTURE_MAX_HEIGHT_FRACTION);
        Position = new PixelPoint(placed.X, placed.Y);
    }

    private void RememberPlacement()
    {
        if (_viewModel == null || Screens.ScreenFromWindow(this) is not { } screen)
        {
            return;
        }

        _viewModel.RememberPlacement(new BoxPlacement
        {
            ScreenKey = QuickCapturePlacement.ScreenKey(ToRect(screen.Bounds)),
            X = Position.X,
            Y = Position.Y,
            Width = ClientSize.Width
        });
    }

    private static ScreenRect ToRect(Avalonia.PixelRect rect) => new(rect.X, rect.Y, rect.Width, rect.Height);

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel != null)
        {
            _viewModel.CloseRequested -= OnCloseRequested;
            _viewModel.FocusTextRequested -= OnFocusTextRequested;
        }

        _viewModel = DataContext as QuickCaptureViewModel;

        if (_viewModel != null)
        {
            _viewModel.CloseRequested += OnCloseRequested;
            _viewModel.FocusTextRequested += OnFocusTextRequested;
        }
    }

    private void OnCloseRequested(object? sender, bool restoreFocus) => HideBox(restoreFocus);

    private void OnFocusTextRequested(object? sender, EventArgs e) => Input.Focus();

    private void OnCloseClick(object? sender, RoutedEventArgs e) => HideBox(restoreFocus: true);

    private void OnActivated(object? sender, EventArgs e) => _activatedSinceShow = true;

    private void OnDeactivated(object? sender, EventArgs e) => HandleFocusLost();

    /// <summary>Clicking into another application puts the box away, text kept; focus is already where the user clicked.</summary>
    /// <remarks>
    /// <para>
    /// Only a deactivation that follows this show's activation counts. Hiding the box queues a deactivation of its own,
    /// and a quick hide-then-show (the chord pressed twice) delivered it after the new show, which hid the box again.
    /// </para>
    /// <para>Internal so tests can stand in for the platform, since a headless desktop has no other application.</para>
    /// </remarks>
    internal void HandleFocusLost()
    {
        if (IsVisible && _activatedSinceShow)
        {
            HideBox(restoreFocus: false);
        }
    }

    private void OnHeaderPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginMoveDrag(e);
        }
    }

    private void OnResizeGripPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginResizeDrag(WindowEdge.SouthEast, e);
        }
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        var viewModel = _viewModel;
        if (viewModel == null)
        {
            return;
        }

        var inInput = Input.IsKeyboardFocusWithin;
        switch (e.Key, e.KeyModifiers)
        {
            case (Key.Escape, KeyModifiers.None):
                if (viewModel.Picker.IsOpen)
                {
                    viewModel.Picker.CancelCommand.Execute(null);
                }
                else
                {
                    HideBox(restoreFocus: true);
                }

                break;

            case (Key.Enter, KeyModifiers.None) when inInput:
                // Handled even when there is nothing to send, so Enter never leaves a stray line break behind.
                if (viewModel.CanCommit)
                {
                    viewModel.CommitCommand.Execute(null);
                }

                break;

            case (Key.Enter, KeyModifiers.Control):
                if (viewModel.CanCommit)
                {
                    viewModel.CommitAndCloseCommand.Execute(null);
                }

                break;

            case (Key.T, KeyModifiers.Control):
                viewModel.OpenPickerCommand.Execute(null);
                PickerView.FocusQuery();
                break;

            case (Key.F5, KeyModifiers.None) when inInput:
                InsertText(DateTimeStamp.Now());
                break;

            case (Key.V, KeyModifiers.Control) when inInput:
                _ = PasteAsync(viewModel);
                break;

            case (Key.Z, KeyModifiers.Control) when inInput && viewModel.CanUndoLastJot && string.IsNullOrEmpty(Input.Text):
                viewModel.UndoLastJotCommand.Execute(null);
                break;

            default:
                return;
        }

        e.Handled = true;
    }

    /// <summary>Text on the clipboard is pasted as text; otherwise an image or file is attached and linked.</summary>
    private async Task PasteAsync(QuickCaptureViewModel viewModel)
    {
        try
        {
            var text = Clipboard == null ? null : await Clipboard.TryGetTextAsync();
            if (!string.IsNullOrEmpty(text))
            {
                InsertText(text);
                return;
            }

            var names = await viewModel.PasteAttachmentsAsync();
            if (names.Count > 0)
            {
                InsertText(string.Concat(names.Select(name => LINK_OPEN + name + LINK_CLOSE)));
            }
        }
        catch (Exception exception)
        {
            // Last-resort boundary of a fire-and-forget paste: a clipboard that cannot be read costs only the paste.
            viewModel.NotePasteFailure(exception);
        }
    }

    /// <summary>Types <paramref name="text"/> into the box: it replaces the selection and is one step of the box's undo.</summary>
    private void InsertText(string text)
    {
        Input.Focus();
        Input.RaiseEvent(new TextInputEventArgs { RoutedEvent = InputElement.TextInputEvent, Text = text });
    }

    private static void OnInputDragOver(object? sender, DragEventArgs e)
    {
        if (string.IsNullOrEmpty(e.DataTransfer.TryGetValue(NoteEditorView.AttachmentNameFormat)))
        {
            return;
        }

        e.DragEffects = DragDropEffects.Link;
        e.Handled = true;
    }

    private async void OnInputDropAsync(object? sender, DragEventArgs e)
    {
        var payload = e.DataTransfer.TryGetValue(NoteEditorView.AttachmentNameFormat);
        if (string.IsNullOrEmpty(payload) || DataContext is not QuickCaptureViewModel viewModel)
        {
            return;
        }

        e.Handled = true;
        var dropped = payload.Split(NoteEditorView.DRAG_NAME_SEPARATOR, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        try
        {
            var names = await viewModel.LinkDroppedAttachmentsAsync(dropped);
            if (names.Count > 0)
            {
                InsertText(string.Join(LINK_SEPARATOR, names.Select(name => LINK_OPEN + name + LINK_CLOSE.TrimEnd())));
            }
        }
        catch (Exception exception)
        {
            // Async void boundary of a drop: a failed copy costs only the drop.
            viewModel.NotePasteFailure(exception);
        }
    }

    private void OnTilePointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control tile && e.GetCurrentPoint(tile).Properties.IsLeftButtonPressed)
        {
            _pendingDrag = e;
            _pressPoint = e.GetPosition(tile);
        }
    }

    private async void OnTilePointerMovedAsync(object? sender, PointerEventArgs e)
    {
        if (_pendingDrag == null || sender is not Control { DataContext: AttachmentItemViewModel item } tile)
        {
            return;
        }

        if (!e.GetCurrentPoint(tile).Properties.IsLeftButtonPressed)
        {
            _pendingDrag = null;
            return;
        }

        var delta = e.GetPosition(tile) - _pressPoint;
        if (Math.Abs(delta.X) < DRAG_START_DISTANCE && Math.Abs(delta.Y) < DRAG_START_DISTANCE)
        {
            return;
        }

        var pressed = _pendingDrag;
        _pendingDrag = null;

        var data = new DataTransfer();
        data.Add(DataTransferItem.Create(NoteEditorView.AttachmentNameFormat, item.DisplayName));
        data.Add(DataTransferItem.CreateText(item.DisplayName));

        try
        {
            await DragDrop.DoDragDropAsync(pressed, data, DragDropEffects.Link);
        }
        catch (Exception exception) when (exception is InvalidOperationException or PlatformNotSupportedException)
        {
            // Async void boundary: the tile stays, the text is untouched, and the panel logs it.
            item.ReportDragFailure(exception);
        }
    }

    private void OnTilePointerReleased(object? sender, PointerReleasedEventArgs e) => _pendingDrag = null;
}
