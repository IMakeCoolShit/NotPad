using System.ComponentModel;
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using NotPad.Core.Focus;
using NotPad.Models;
using NotPad.ViewModels;

namespace NotPad.Views;

/// <summary>The shell window, and the implementation of everything a ViewModel cannot do itself.</summary>
/// <remarks>
/// <para>
/// This window's close pipeline is the only thing that runs shutdown: the first close is refused, the shutdown work
/// (stop recording, write every buffer, save the layout) is awaited, and only then is <c>Close</c> called again
/// behind a flag. <c>App</c> asks this window to close at session end rather than running the work itself, so it
/// never runs twice.
/// </para>
/// <para>
/// The viewer window is created once and reused; opening another attachment disposes the data context it replaces.
/// </para>
/// </remarks>
public partial class MainWindow : Window, IMainWindowView
{
    /// <summary>How much of a restored window, in pixels each way, must lie on a screen for the user to reach it.</summary>
    private const int MIN_VISIBLE_PIXELS = 64;

    private MainWindowViewModel? _viewModel;
    private RecordingIndicatorWindow? _recordingIndicator;
    private QuickCaptureWindow? _quickCapture;
    private ViewerWindow? _viewerWindow;
    private readonly List<VideoEditorWindow> _videoEditors = [];
    private WindowBounds? _viewerBounds;
    private bool _closeConfirmed;
    private bool _shuttingDown;
    private bool _hidingToTray;
    private bool _confirmingQuit;
    private bool _unsavedChangesResolved;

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

        TabRow.SizeChanged += (_, _) => FitTabStrip();
        NoteTabStrip.SelectionChanged += (_, _) => Dispatcher.UIThread.Post(ShowSelectedTab, DispatcherPriority.Loaded);
    }

    /// <summary>
    /// The tab strip gets the row's width less Back, Forward and the new-tab button, so on a narrow window it scrolls
    /// instead of pushing the selected tab and the new-tab button off the right edge.
    /// </summary>
    private void FitTabStrip()
    {
        // Desired sizes, so the buttons' margins are counted too.
        TabScroller.MaxWidth = Math.Max(0, TabRow.Bounds.Width - TabNavButtons.DesiredSize.Width - NewTabButton.DesiredSize.Width);
        ShowSelectedTab();
    }

    /// <summary>Scrolls the strip so the selected tab is in sight, as a browser does on a narrow window.</summary>
    private void ShowSelectedTab()
    {
        if (NoteTabStrip.SelectedIndex >= 0 && NoteTabStrip.ContainerFromIndex(NoteTabStrip.SelectedIndex) is { } selected)
        {
            selected.BringIntoView();
        }
    }

    /// <summary>True when a status message put on the strip right now would actually be seen.</summary>
    /// <remarks>
    /// A capture started by a system-wide hotkey finishes with the window minimised, behind another
    /// application, or simply unfocused, and a six-second transient message has expired long before
    /// the user looks. This is what decides whether a result is said once or left on screen.
    /// </remarks>
    bool IMainWindowView.IsStatusVisibleToUser => IsVisible && WindowState != WindowState.Minimized && IsActive;

    // The same rule MinimiseForCapture uses to decide a window is in the way.
    bool IMainWindowView.IsWindowInTheShot => IsVisible && WindowState != WindowState.Minimized && (IsActive || Topmost);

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

    WindowBounds? IMainWindowView.ReadBounds() => ReadBoundsOf(this);

    void IMainWindowView.ApplyBounds(WindowBounds bounds)
    {
        if (!bounds.IsUsable || !IsOnAScreen(bounds, WorkingAreasOf(this)))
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

        // A second prompt could be cancelled after the move is armed, leaving it pending for the next quit.
        _unsavedChangesResolved = true;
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
        CloseVideoEditors();
    }

    /// <summary>The editor's callbacks into the shell, dropped so a closed window holds no ViewModel alive.</summary>
    private void ClearEditorHooks()
    {
        EditorHost.ZoomRequested = null;
        EditorHost.SpellChecker = null;
    }

    /// <summary>The window's placement, or null while it is minimised.</summary>
    /// <remarks>A minimised window reports a parking spot such as (-32000, -32000), which would restore off-screen.</remarks>
    private static WindowBounds? ReadBoundsOf(Window window) => window.WindowState == WindowState.Minimized
        ? null
        : new()
        {
            X = window.Position.X,
            Y = window.Position.Y,
            Width = window.Width,
            Height = window.Height,
            IsMaximized = window.WindowState == WindowState.Maximized
        };

    /// <summary>
    /// Whether enough of <paramref name="bounds"/> lies on one of <paramref name="workingAreas"/> to be reached; true
    /// when no screens are known, since nothing then says the placement is wrong.
    /// </summary>
    /// <remarks>The size is in device-independent pixels; scaling only makes the window larger, so this errs towards keeping it.</remarks>
    internal static bool IsOnAScreen(WindowBounds bounds, IReadOnlyList<ScreenRect> workingAreas)
    {
        if (workingAreas.Count == 0)
        {
            return true;
        }

        var right = bounds.X + (long)bounds.Width;
        var bottom = bounds.Y + (long)bounds.Height;
        return workingAreas.Any(area =>
            Math.Min(right, (long)area.X + area.Width) - Math.Max(bounds.X, area.X) >= MIN_VISIBLE_PIXELS
            && Math.Min(bottom, (long)area.Y + area.Height) - Math.Max(bounds.Y, area.Y) >= MIN_VISIBLE_PIXELS);
    }

    private static List<ScreenRect> WorkingAreasOf(Window window) =>
        window.Screens.All.Select(screen => new ScreenRect(
            screen.WorkingArea.X, screen.WorkingArea.Y, screen.WorkingArea.Width, screen.WorkingArea.Height)).ToList();

    private void OnViewerMoved(object? sender, PixelPointEventArgs e) => RememberViewerBounds(sender);

    private void OnViewerResized(object? sender, WindowResizedEventArgs e) => RememberViewerBounds(sender);

    /// <summary>Keeps the viewer's last real placement, so one closed while minimised still reopens where it was.</summary>
    /// <remarks>The on-screen check skips the parking spot Windows moves a minimised window to.</remarks>
    private void RememberViewerBounds(object? sender)
    {
        if (sender is Window window
            && ReadBoundsOf(window) is { IsUsable: true } bounds
            && IsOnAScreen(bounds, WorkingAreasOf(window)))
        {
            _viewerBounds = bounds;
        }
    }

    private void ApplyStoredViewerBounds(Window window)
    {
        var bounds = _viewerBounds;
        if (bounds == null || !bounds.IsUsable || !IsOnAScreen(bounds, WorkingAreasOf(window)))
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

            case nameof(MainWindowViewModel.IsWindowTopmost):
                ApplyTopmostToSideWindows(_viewModel.IsWindowTopmost);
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
            _viewerBounds = ReadBoundsOf(_viewerWindow) ?? _viewerBounds;
            _viewerWindow.Closed -= OnViewerClosed;
            _viewerWindow.PositionChanged -= OnViewerMoved;
            _viewerWindow.Resized -= OnViewerResized;
            _viewerWindow = null;
        }
    }

    /// <summary>Finishes every outstanding write, then closes for real.</summary>
    private async Task CloseAfterShutdownAsync()
    {
        if (_shuttingDown || _confirmingQuit)
        {
            return;
        }

        // Unsaved file edits get the same prompt a tab close shows; Cancel, or a save that failed, keeps the app open.
        _confirmingQuit = true;
        try
        {
            if (_viewModel != null && !_unsavedChangesResolved && !await _viewModel.ConfirmUnsavedFileChangesAsync())
            {
                return;
            }
        }
        catch (Exception exception)
        {
            // Unawaited, so this is the last boundary; staying open loses nothing.
            _viewModel?.ReportViewFailure("Your changes could not be saved, so NotPad stayed open.", exception);
            return;
        }
        finally
        {
            _confirmingQuit = false;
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
