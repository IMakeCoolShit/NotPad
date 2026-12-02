using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NotPad.Core.Capture.Windows;
using NotPad.Core.Focus;
using NotPad.Models;
using NotPad.ViewModels;

namespace NotPad.Views;

/// <summary>The shell window, and the implementation of everything a ViewModel cannot do itself.</summary>
/// <remarks>
/// <para>
/// <b>This window's close pipeline is the only thing that runs shutdown.</b> The first close
/// request is refused, the shutdown work is awaited — stopping any recording, writing every
/// pending buffer, saving the layout — and only then is <c>Close</c> called again behind a flag.
/// Letting the first close through would race the window's destruction against the writes, which
/// is how a bug-triage tool loses the bug report the user just typed. <c>App</c> deliberately does
/// not do the same work for the session-end path; it asks this window to close instead, because
/// two objects each cancelling the first close ran the whole sequence twice.
/// </para>
/// <para>
/// <b>The viewer window is created once and reused.</b> Opening a second attachment swaps the
/// data context and disposes the one it replaces, so a recording reader and its decoded frames
/// never outlive the attachment they belong to.
/// </para>
/// </remarks>
public partial class MainWindow : Window, IMainWindowView
{
    private MainWindowViewModel? _viewModel;
    private RecordingIndicatorWindow? _recordingIndicator;
    private QuickCaptureWindow? _quickCapture;
    private ViewerWindow? _viewerWindow;
    private WindowBounds? _viewerBounds;
    private WindowState _stateBeforeCapture = WindowState.Normal;
    private bool _captureMinimisedWindow;
    private bool _captureTookFocus;
    private bool _closeConfirmed;
    private bool _shuttingDown;
    private bool _hidingToTray;

    /// <summary>The window's KeyBindings, parked while the switcher is open; they fire even on handled keys.</summary>
    private KeyBinding[]? _parkedKeyBindings;

    public MainWindow()
    {
        InitializeComponent();
        FontBar.Editor = EditorHost.Editor;
        WindowIconLoader.Apply(this);
        DataContextChanged += OnDataContextChanged;

        // Tunnel, because the editor consumes Ctrl+Tab and Ctrl+PageUp/Down before a KeyBinding sees them;
        // Ctrl+1..9 live here too rather than as eighteen KeyBindings with x:Int32 parameters.
        AddHandler(KeyDownEvent, OnWindowTunnelKeyDown, RoutingStrategies.Tunnel);

        // Mouse back/forward buttons anywhere in the window; handledEventsToo because the editor handles its presses.
        AddHandler(PointerPressedEvent, OnWindowPointerPressed, RoutingStrategies.Tunnel, handledEventsToo: true);

        // Tunnel on the card, so the arrows, Enter and Escape work whether the box or the list has focus.
        SwitcherCard.AddHandler(KeyDownEvent, OnSwitcherCardKeyDown, RoutingStrategies.Tunnel);
    }

    /// <summary>True when a status message put on the strip right now would actually be seen.</summary>
    /// <remarks>
    /// A capture started by a system-wide hotkey finishes with the window minimised, behind another
    /// application, or simply unfocused, and a six-second transient message has expired long before
    /// the user looks. This is what decides whether a result is said once or left on screen.
    /// </remarks>
    bool IMainWindowView.IsStatusVisibleToUser => IsVisible && WindowState != WindowState.Minimized && IsActive;

    /// <summary>Gets the shell out of the shot, remembering exactly what it changed.</summary>
    /// <remarks>
    /// <para>
    /// <b>What this capture did is remembered, not what the window happened to look like.</b> A
    /// system-wide hotkey fires with the window minimised, behind other windows, or unfocused, and
    /// the old code answered all three the same way: it forced <c>_stateBeforeCapture</c> to
    /// <c>Normal</c> for an already-minimised window, so a background screenshot popped the
    /// application open over whatever the user was doing.
    /// </para>
    /// <para>
    /// An already-minimised window is not in the shot, so there is nothing to do and nothing is
    /// touched. That is the difference between a shortcut that works from the background and one
    /// that interrupts to do it.
    /// </para>
    /// </remarks>
    void IMainWindowView.MinimiseForCapture()
    {
        // Only a window that is in front can be in the way of the shot. One that is behind other
        // applications, maximised or not, is part of what is on screen and is left exactly as it
        // is: a capture must not change the picture it is about to take.
        // A topmost (Always on Top) window is in the shot even when another application has focus.
        _captureTookFocus = IsActive;
        _captureMinimisedWindow = (IsActive || Topmost) && WindowState != WindowState.Minimized;

        if (!_captureMinimisedWindow)
        {
            return;
        }

        _stateBeforeCapture = WindowState;
        WindowState = WindowState.Minimized;
    }

    /// <summary>Puts back only what this capture hid, and takes back focus only if it had it.</summary>
    /// <remarks>
    /// <para>
    /// <b>The unconditional <c>Activate()</c> this replaced is what made the feature useless.</b> A
    /// screenshot taken while the user was in another application ended by yanking the shell in
    /// front of them — a capture tool that interrupts the thing being captured. Re-activating only
    /// when this capture was the one that took the focus keeps the in-window press behaving exactly
    /// as it always has.
    /// </para>
    /// <para>
    /// Called on every path, including after a failure, which is why the flags are cleared here
    /// rather than at the next minimise: a capture that threw must not leave the next one thinking
    /// it owns a restore it never performed.
    /// </para>
    /// </remarks>
    void IMainWindowView.RestoreFromCapture()
    {
        if (!_captureMinimisedWindow)
        {
            return;
        }

        _captureMinimisedWindow = false;

        if (_captureTookFocus)
        {
            WindowState = _stateBeforeCapture;
            Activate();
            _captureTookFocus = false;
            return;
        }

        if (!TryRestoreWithoutTakingFocus())
        {
            WindowState = _stateBeforeCapture;
        }
    }

    Task IMainWindowView.ShowViewerAsync(ViewerWindowViewModel viewer)
    {
        if (_viewerWindow == null)
        {
            _viewerWindow = new();
            _viewerWindow.Closed += OnViewerClosed;
            ApplyStoredViewerBounds(_viewerWindow);
        }
        else if (!ReferenceEquals(_viewerWindow.DataContext, viewer))
        {
            // The window's own Closed handler disposes whatever it is showing, but a swap while it
            // stays open has to release the previous reader here or it leaks until the app exits.
            (_viewerWindow.DataContext as ViewerWindowViewModel)?.Dispose();
        }

        _viewerWindow.DataContext = viewer;

        // An unowned window cannot rise above a topmost shell, so it shares the shell's setting.
        _viewerWindow.Topmost = Topmost;

        if (_viewerWindow.IsVisible)
        {
            _viewerWindow.Activate();
        }
        else
        {
            // No owner: an owned window is always on top of the shell and cannot be parked on a
            // second monitor, which is the entire reason the viewer is a separate window.
            _viewerWindow.Show();
        }

        return Task.CompletedTask;
    }

    Task IMainWindowView.NotifyViewerAttachmentRemovedAsync(Guid attachmentId) =>
        _viewerWindow?.DataContext is ViewerWindowViewModel viewer
            ? viewer.RemoveAttachmentAsync(attachmentId)
            : Task.CompletedTask;

    WindowBounds? IMainWindowView.ReadViewerBounds()
    {
        var window = _viewerWindow;
        if (window == null)
        {
            // Never opened this session, so the bounds from the previous one are still the truth.
            return _viewerBounds;
        }

        return ReadBoundsOf(window);
    }

    void IMainWindowView.ApplyViewerBounds(WindowBounds bounds) => _viewerBounds = bounds;

    void IMainWindowView.ShowSettings(SettingsViewModel settings) =>
        new SettingsWindow { DataContext = settings }.ShowDialog(this);

    Task IMainWindowView.ShowHistoryAsync(HistoryViewModel history)
    {
        if (_shuttingDown || !IsVisible)
        {
            history.Dispose();
            return Task.CompletedTask;
        }

        return new HistoryWindow { DataContext = history }.ShowDialog(this);
    }

    void IMainWindowView.InvokeEditorAction(EditorAction action) => EditorHost.Invoke(action);

    void IMainWindowView.GoToLine(int line) => EditorHost.GoToLine(line);

    void IMainWindowView.GoToPosition(int lineOneBased, int columnOneBased) => EditorHost.GoToPosition(lineOneBased, columnOneBased);

    void IMainWindowView.InsertTextAtCaret(string text) => EditorHost.InsertTextAtCaret(text);

    void IMainWindowView.InsertTextAtCaret(string text, string? encodedFunctions) => EditorHost.InsertTextAtCaret(text, encodedFunctions);

    EditorPlace? IMainWindowView.ReadEditorPlace() => EditorHost.ReadPlace();

    void IMainWindowView.RestoreEditorPlace(EditorPlace place) => EditorHost.RestorePlace(place);

    void IMainWindowView.SelectInLine(long line, int column, int length) => EditorHost.SelectInLine(line, column, length);

    void IMainWindowView.ToggleQuickCapture(QuickCaptureViewModel capture)
    {
        // Only a box the user is looking at goes away; a box left visible behind another window comes forward.
        if (_quickCapture is { IsBoxActive: true } box)
        {
            box.HideBox(restoreFocus: true);
            return;
        }

        ShowQuickCapture(capture, rememberForeground: true);
    }

    void IMainWindowView.ShowQuickCapture(QuickCaptureViewModel capture, bool rememberForeground) =>
        ShowQuickCapture(capture, rememberForeground);

    void IMainWindowView.PrewarmQuickCapture(QuickCaptureViewModel capture) => EnsureQuickCaptureWindow(capture).Prewarm();

    void IMainWindowView.ShowFromTray() => ShowFromTray();

    /// <summary>Shows the box, capturing the window to return to before any window work changes the foreground.</summary>
    private void ShowQuickCapture(QuickCaptureViewModel capture, bool rememberForeground)
    {
        var previous = rememberForeground ? ForegroundWindow.Capture() : 0;
        var stopwatch = Stopwatch.StartNew();
        var box = EnsureQuickCaptureWindow(capture);
        capture.Refresh();
        box.ShowForJot(previous);

        // Input priority runs after the show's layout and render, so this is close to "typeable".
        Dispatcher.UIThread.Post(
            () => _viewModel?.ReportQuickCaptureShown(stopwatch.ElapsedMilliseconds),
            DispatcherPriority.Input);
    }

    /// <summary>Puts the box away at the start of shutdown, so nothing is typed into it after its draft is flushed.</summary>
    internal void PutAwayQuickCapture() => _quickCapture?.HideBox(restoreFocus: false);

    /// <summary>The box's window when it has been built (warm-up or first press); null otherwise. For tests.</summary>
    internal QuickCaptureWindow? QuickCaptureWindowIfBuilt => _quickCapture;

    /// <summary>The one box window, built on first use and reused.</summary>
    private QuickCaptureWindow EnsureQuickCaptureWindow(QuickCaptureViewModel capture)
    {
        _quickCapture ??= new QuickCaptureWindow();
        if (!ReferenceEquals(_quickCapture.DataContext, capture))
        {
            _quickCapture.DataContext = capture;
        }

        return _quickCapture;
    }

    /// <summary>Brings the shell back from the tray or from minimised.</summary>
    internal void ShowFromTray()
    {
        Show();
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }

        Activate();
    }

    /// <summary>The owner for a dialog: a shell hidden in the tray comes back first, so the dialog is never invisible.</summary>
    internal Window GetDialogOwner()
    {
        if (!IsVisible && !_shuttingDown)
        {
            ShowFromTray();
        }

        return this;
    }

    /// <summary>A close hides to the tray only when the user closed the window from its title bar with the setting on.</summary>
    internal static bool ShouldHideToTray(WindowCloseReason reason, bool isProgrammatic, bool keepRunningInTray, bool shuttingDown) =>
        keepRunningInTray && !shuttingDown && !isProgrammatic && reason == WindowCloseReason.WindowClosing;

    Task IMainWindowView.InsertQuickNotesAsync(IReadOnlyList<Guid> quickNoteIds) =>
        EditorHost.InsertQuickNotesAtCaretAsync(quickNoteIds);

    Task<RegionSelection> IMainWindowView.SelectCaptureRegionAsync() => new RegionSelectWindow().SelectAsync(this);

    void IMainWindowView.ShowRecordingIndicator(Func<Task> stopAsync)
    {
        HideIndicator();
        _recordingIndicator = new RecordingIndicatorWindow(stopAsync, exception => _viewModel?.ReportRecordingIndicatorFailure(exception));
        _recordingIndicator.ShowAtTop(this);
    }

    void IMainWindowView.UpdateRecordingIndicator(RecordingIndicatorState state) => _recordingIndicator?.Apply(state);

    void IMainWindowView.HideRecordingIndicator() => HideIndicator();

    private void HideIndicator()
    {
        _recordingIndicator?.Close();
        _recordingIndicator = null;
    }

    WindowBounds IMainWindowView.ReadBounds() => ReadBoundsOf(this);

    void IMainWindowView.ApplyBounds(WindowBounds bounds)
    {
        if (!bounds.IsUsable)
        {
            return;
        }

        Width = bounds.Width;
        Height = bounds.Height;
        Position = new PixelPoint(bounds.X, bounds.Y);
        WindowStartupLocation = WindowStartupLocation.Manual;

        if (bounds.IsMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    void IMainWindowView.RequestClose() => Close();

    void IMainWindowView.RestartApplication()
    {
        var executable = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(executable))
        {
            // Spawned from Closed, so the database is released before the new copy opens it.
            Closed += (_, _) => System.Diagnostics.Process.Start(
                new System.Diagnostics.ProcessStartInfo(executable) { UseShellExecute = true });
        }

        Close();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);

        if (_closeConfirmed)
        {
            return;
        }

        e.Cancel = true;
        if (ShouldHideToTray(e.CloseReason, e.IsProgrammatic, _viewModel?.KeepRunningInTray == true, _shuttingDown))
        {
            _ = HideToTrayAsync();
            return;
        }

        _ = CloseAfterShutdownAsync();
    }

    /// <summary>Says once that NotPad stays in the tray, writes every pending edit, then hides; Exit closes for real.</summary>
    internal async Task HideToTrayAsync()
    {
        if (_viewModel == null || _hidingToTray)
        {
            return;
        }

        _hidingToTray = true;
        try
        {
            if (!await _viewModel.ConfirmKeepRunningInTrayAsync())
            {
                _ = CloseAfterShutdownAsync();
                return;
            }

            // A hidden app can be ended by a logoff that never reaches the shutdown path; nothing typed waits for it.
            await _viewModel.QuickNotes.FlushPendingEditsAsync(quiet: false);
            await _viewModel.DrainQuickNoteWritesAsync();
            await _viewModel.FlushPendingEditsAsync(CancellationToken.None);
            if (!_shuttingDown)
            {
                Hide();
            }
        }
        catch (Exception exception)
        {
            // Unawaited, so this is the last boundary; the window stays up, which loses nothing.
            _viewModel.ReportViewFailure("NotPad could not move to the tray.", exception);
        }
        finally
        {
            _hidingToTray = false;
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);

        DataContextChanged -= OnDataContextChanged;

        if (_viewModel != null)
        {
            // The back-reference has to go, or a later PersistLayoutAsync reads a window whose
            // platform implementation is gone: the position degrades to the origin while the size
            // keeps its last value, and the bogus rectangle looks valid enough to store.
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.Switcher.PropertyChanged -= OnSwitcherPropertyChanged;
            _viewModel.View = null;
        }

        ClearEditorHooks();
        _viewerWindow?.Close();
    }

    /// <summary>The editor's callbacks into the shell, dropped so a closed window holds no ViewModel alive.</summary>
    private void ClearEditorHooks()
    {
        EditorHost.ZoomRequested = null;
        EditorHost.SpellChecker = null;
    }

    /// <summary>Puts the window back exactly as it was, without pulling it in front of the user.</summary>
    /// <remarks>
    /// <para>
    /// <b>Assigning <c>WindowState</c> is not enough, and this was measured rather than assumed.</b>
    /// Avalonia maps <c>WindowState.Maximized</c> to <c>SW_MAXIMIZE</c>, which activates the window:
    /// a background screenshot taken with the shell maximised behind the user's work restored the
    /// right state and then took the foreground, which defeats the whole point of a system-wide
    /// shortcut. Restoring to <c>Normal</c> happens not to activate, which is why the fault only
    /// showed up on a maximised window.
    /// </para>
    /// <para>
    /// <c>SW_SHOWNOACTIVATE</c> restores the window's most recent placement — maximised or normal,
    /// whichever it was — and leaves the foreground alone, so <c>_stateBeforeCapture</c> is not even
    /// needed on this path. The two rejected alternatives were measured too: <c>SW_SHOWNA</c> leaves
    /// the window minimised, and <c>SetWindowPlacement</c> with <c>SW_SHOWMAXIMIZED</c> activates
    /// just as <c>SW_MAXIMIZE</c> does.
    /// </para>
    /// <para>
    /// False on any platform without this call, and the caller then uses the plain
    /// <c>WindowState</c> assignment. On X11 the window manager decides whether a restore takes the
    /// focus, and there is no portable request to make of it.
    /// </para>
    /// </remarks>
    private bool TryRestoreWithoutTakingFocus()
    {
        if (!OperatingSystem.IsWindows())
        {
            return false;
        }

        if (TryGetPlatformHandle() is not { Handle: not 0 } handle)
        {
            return false;
        }

        // The result says whether the window was previously visible, which a minimised window is,
        // so there is nothing here to test and nothing to fall back to.
        _ = NativeMethodsWin32.ShowWindow(handle.Handle, NativeMethodsWin32.SW_SHOWNOACTIVATE);
        return true;
    }

    private static WindowBounds ReadBoundsOf(Window window) => new()
    {
        X = window.Position.X,
        Y = window.Position.Y,
        Width = window.Width,
        Height = window.Height,
        IsMaximized = window.WindowState == WindowState.Maximized
    };

    private void ApplyStoredViewerBounds(Window window)
    {
        var bounds = _viewerBounds;
        if (bounds == null || !bounds.IsUsable)
        {
            return;
        }

        window.Width = bounds.Width;
        window.Height = bounds.Height;
        window.Position = new PixelPoint(bounds.X, bounds.Y);
        window.WindowStartupLocation = WindowStartupLocation.Manual;

        if (bounds.IsMaximized)
        {
            window.WindowState = WindowState.Maximized;
        }
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_viewModel != null)
        {
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
            _viewModel.Switcher.PropertyChanged -= OnSwitcherPropertyChanged;
            _viewModel.View = null;
            ClearEditorHooks();
        }

        _viewModel = DataContext as MainWindowViewModel;

        if (_viewModel == null)
        {
            return;
        }

        _viewModel.View = this;
        _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        _viewModel.Switcher.PropertyChanged += OnSwitcherPropertyChanged;

        EditorHost.Registry = _viewModel.TextMateRegistry;
        EditorHost.Attachments = _viewModel.Attachments;
        EditorHost.QuickNotes = _viewModel.QuickNotes;
        EditorHost.OpenFileIntoNote = _viewModel.OpenFileIntoSelectedTabAsync;
        EditorHost.OpenWebAddress = _viewModel.OpenWebAddress;
        EditorHost.ShowStatus = _viewModel.StatusBar.ShowTransientMessage;
        EditorHost.CanTakeFocus = () => _viewModel is { Switcher.IsOpen: false };
        EditorHost.BrowseForFile = () => _viewModel.BrowseFileIntoSelectedTabCommand.ExecuteAsync(null);
        EditorHost.EditorFontSize = _viewModel.EditorFontSize;
        EditorHost.ShowLineNumbers = _viewModel.ShowLineNumbers;
        EditorHost.ShowFunctionColumn = _viewModel.ShowFunctionColumn;
        EditorHost.ToggleFunctionColumn = () => _viewModel?.ToggleFunctionColumnCommand.Execute(null);
        EditorHost.UseMonospaceFont = _viewModel.UseMonospaceFont;
        EditorHost.SaveRequested = () => { _viewModel.SaveCommand.Execute(null); return System.Threading.Tasks.Task.CompletedTask; };
        EditorHost.ZoomRequested = step => RunZoom(step);
        EditorHost.SpellChecker = _viewModel.Spelling;
        EditorHost.SpellingEnabled = _viewModel.IsSpellingEnabled;
    }

    /// <summary>Ctrl+mouse wheel in the editor: one View-menu zoom step per notch, through the same commands.</summary>
    private void RunZoom(int step)
    {
        var command = step > 0 ? _viewModel?.ZoomInCommand : _viewModel?.ZoomOutCommand;
        if (command != null && command.CanExecute(null))
        {
            command.Execute(null);
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_viewModel == null)
        {
            return;
        }

        switch (e.PropertyName)
        {
            case nameof(MainWindowViewModel.EditorFontSize):
                EditorHost.EditorFontSize = _viewModel.EditorFontSize;
                break;

            case nameof(MainWindowViewModel.ShowLineNumbers):
                EditorHost.ShowLineNumbers = _viewModel.ShowLineNumbers;
                break;

            case nameof(MainWindowViewModel.ShowFunctionColumn):
                EditorHost.ShowFunctionColumn = _viewModel.ShowFunctionColumn;
                break;

            case nameof(MainWindowViewModel.UseMonospaceFont):
                EditorHost.UseMonospaceFont = _viewModel.UseMonospaceFont;
                break;

            case nameof(MainWindowViewModel.Spelling):
                EditorHost.SpellChecker = _viewModel.Spelling;
                break;

            case nameof(MainWindowViewModel.IsSpellingEnabled):
                EditorHost.SpellingEnabled = _viewModel.IsSpellingEnabled;
                break;

            case nameof(MainWindowViewModel.IsWindowTopmost) when _viewerWindow != null:
                _viewerWindow.Topmost = _viewModel.IsWindowTopmost;
                break;

            default:
                break;
        }
    }

    /// <summary>
    /// The Edit menu's line-function items follow the shown tab and its selection, read as the menu opens (as the editor's
    /// context menu does): disabled on a tab without functions, and Copy with Functions also without a selection.
    /// </summary>
    private void OnEditMenuOpened(object? sender, RoutedEventArgs e)
    {
        CopyWithFunctionsMenuItem.IsEnabled = EditorHost.CanCopyWithFunctions;
        ToggleTodoMenuItem.IsEnabled = EditorHost.CanUseLineFunctions;
        ConvertTypedCheckboxesMenuItem.IsEnabled = EditorHost.CanUseLineFunctions;
    }

    private void OnViewerClosed(object? sender, EventArgs e)
    {
        if (_viewerWindow != null)
        {
            // Captured before the reference is dropped, so the placement survives into the layout
            // write at shutdown even though the window itself is gone by then.
            _viewerBounds = ReadBoundsOf(_viewerWindow);
            _viewerWindow.Closed -= OnViewerClosed;
            _viewerWindow = null;
        }
    }

    private void OnWindowTunnelKeyDown(object? sender, KeyEventArgs e)
    {
        if (_viewModel == null || _viewModel.Switcher.IsOpen)
        {
            return;
        }

        if (e.KeyModifiers == KeyModifiers.Alt && (e.Key == Key.Left || e.Key == Key.Right))
        {
            // A text box keeps Alt+arrow for itself (word jump); everywhere else, the editor included, it is Back/Forward,
            // handled even with nowhere to go so the editor's caret never moves instead.
            if ((e.Source as Visual)?.FindAncestorOfType<TextBox>(includeSelf: true) != null)
            {
                return;
            }

            ExecuteHistoryStep(back: e.Key == Key.Left);
            e.Handled = true;
            return;
        }

        if (!e.KeyModifiers.HasFlag(KeyModifiers.Control) || e.KeyModifiers.HasFlag(KeyModifiers.Alt))
        {
            return;
        }

        var shift = e.KeyModifiers.HasFlag(KeyModifiers.Shift);
        switch (e.Key)
        {
            case Key.Tab when shift:
            case Key.PageUp when !shift:
                _viewModel.SelectPreviousTabCommand.Execute(null);
                break;

            case Key.Tab:
            case Key.PageDown when !shift:
                _viewModel.SelectNextTabCommand.Execute(null);
                break;

            case >= Key.D1 and <= Key.D9 when !shift:
                _viewModel.SelectTabAtCommand.Execute(e.Key - Key.D0);
                break;

            case >= Key.NumPad1 and <= Key.NumPad9 when !shift:
                _viewModel.SelectTabAtCommand.Execute(e.Key - Key.NumPad0);
                break;

            default:
                return;
        }

        e.Handled = true;
    }

    private void OnWindowPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_viewModel == null || _viewModel.Switcher.IsOpen)
        {
            return;
        }

        var kind = e.GetCurrentPoint(this).Properties.PointerUpdateKind;
        if (kind == PointerUpdateKind.XButton1Pressed)
        {
            ExecuteHistoryStep(back: true);
            e.Handled = true;
        }
        else if (kind == PointerUpdateKind.XButton2Pressed)
        {
            ExecuteHistoryStep(back: false);
            e.Handled = true;
        }
    }

    private void ExecuteHistoryStep(bool back)
    {
        var command = back ? _viewModel?.GoBackCommand : _viewModel?.GoForwardCommand;
        if (command?.CanExecute(null) == true)
        {
            command.Execute(null);
        }
    }

    private void OnSwitcherCardKeyDown(object? sender, KeyEventArgs e)
    {
        var switcher = _viewModel?.Switcher;
        if (switcher == null)
        {
            return;
        }

        switch (e.Key)
        {
            case Key.Down:
                switcher.MoveSelection(1);
                break;

            case Key.Up:
                switcher.MoveSelection(-1);
                break;

            case Key.Enter:
                switcher.OpenSelectedCommand.Execute(null);
                break;

            case Key.Escape:
                switcher.CloseCommand.Execute(null);
                break;

            default:
                return;
        }

        e.Handled = true;
    }

    private void OnSwitcherResultDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (e.Source is Visual source && source.FindAncestorOfType<ListBoxItem>(includeSelf: true) != null)
        {
            _viewModel?.Switcher.OpenSelectedCommand.Execute(null);
        }
    }

    private void OnSwitcherBackdropPressed(object? sender, PointerPressedEventArgs e) =>
        _viewModel?.Switcher.CloseCommand.Execute(null);

    /// <summary>Whichever way the switcher opens or closes, focus follows it.</summary>
    private void OnSwitcherPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_viewModel == null || e.PropertyName != nameof(QuickSwitcherViewModel.IsOpen))
        {
            return;
        }

        if (_viewModel.Switcher.IsOpen)
        {
            ParkKeyBindings();
            Dispatcher.UIThread.Post(() => SwitcherQueryBox.Focus(), DispatcherPriority.Loaded);
        }
        else
        {
            RestoreKeyBindings();
            EditorHost.Invoke(EditorAction.Focus);
        }
    }

    /// <summary>Takes the window's key bindings away while the switcher owns the keyboard; parking twice is a no-op.</summary>
    private void ParkKeyBindings()
    {
        if (_parkedKeyBindings == null)
        {
            _parkedKeyBindings = [.. KeyBindings];
            KeyBindings.Clear();
        }
    }

    private void RestoreKeyBindings()
    {
        if (_parkedKeyBindings == null)
        {
            return;
        }

        KeyBindings.AddRange(_parkedKeyBindings);
        _parkedKeyBindings = null;
    }

    /// <summary>Finishes every outstanding write, then closes for real.</summary>
    private async Task CloseAfterShutdownAsync()
    {
        if (_shuttingDown)
        {
            return;
        }

        _shuttingDown = true;

        try
        {
            if (_viewModel != null)
            {
                await _viewModel.ShutdownAsync();
            }
        }
        catch (Exception exception)
        {
            // This runs unawaited, so nothing above can catch it, and the window must close either
            // way — refusing to close because a save failed would trap the user in the app.
            _viewModel?.ReportViewFailure("Shutdown did not complete cleanly.", exception);
        }
        finally
        {
            _closeConfirmed = true;

            try
            {
                Close();
            }
            catch (Exception closeFailure)
            {
                // A throw from inside a finally is not caught by the handler above it and would
                // become an unobserved task exception with no context at all.
                _viewModel?.ReportViewFailure("The shell window could not be closed.", closeFailure);
            }
        }
    }
}
