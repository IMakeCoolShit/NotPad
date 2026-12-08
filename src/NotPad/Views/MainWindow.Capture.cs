using Avalonia.Controls;
using NotPad.Core.Capture;
using NotPad.Core.Capture.Windows;
using NotPad.Models;
using NotPad.Services;
using NotPad.ViewModels;

namespace NotPad.Views;

public partial class MainWindow
{
    private WindowState _stateBeforeCapture = WindowState.Normal;
    private bool _captureMinimisedWindow;
    private bool _captureTookFocus;

    /// <summary>Gets the shell out of the shot, remembering exactly what it changed.</summary>
    /// <remarks>
    /// A global hotkey can fire with the window minimised, behind others or unfocused. Only a window in the way is
    /// minimised, and only what was changed is restored, so a background capture never pops the app open.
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
    /// Called on every path, including after a failure, so the flags are cleared here: a capture that threw must not
    /// leave the next one owning a restore it never performed.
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
            _viewerWindow.PositionChanged += OnViewerMoved;
            _viewerWindow.Resized += OnViewerResized;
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

    Task IMainWindowView.ShowVideoEditorAsync(VideoEditorViewModel editor)
    {
        // One window per recording being edited, unowned like the viewer so it can sit on another monitor.
        VideoEditorWindow window = new() { DataContext = editor, Topmost = Topmost };

        // Opened from the viewer on another monitor, it belongs on that monitor, not the shell's.
        window.PlaceOnScreenOf(_viewerWindow is { IsActive: true } viewer ? viewer : this);
        window.Closed += OnVideoEditorClosed;
        _videoEditors.Add(window);
        window.Show();
        return Task.CompletedTask;
    }

    IScreenCaptureFactory IMainWindowView.CreateAppWindowCapture()
    {
        TopLevel recorded = this;
        return new AppWindowCaptureFactory(() => recorded = PickRecordedWindow(recorded), this);
    }

    /// <summary>The NotPad window a "NotPad window only" recording shows now: the one in front, or the last one that was.</summary>
    /// <remarks>
    /// When another application has the focus the recording keeps showing NotPad's last window rather than anything
    /// else, which is the whole promise of the option. The recording pill and the region overlay are never picked.
    /// </remarks>
    internal TopLevel PickRecordedWindow(TopLevel previous)
    {
        foreach (var editor in _videoEditors)
        {
            if (editor is { IsActive: true, IsVisible: true })
            {
                return editor;
            }
        }

        if (_viewerWindow is { IsActive: true, IsVisible: true } viewer)
        {
            return viewer;
        }

        if (IsActive)
        {
            return this;
        }

        return previous is Window { IsVisible: true } && (ReferenceEquals(previous, _viewerWindow) || (previous is VideoEditorWindow shown && _videoEditors.Contains(shown)))
            ? previous
            : this;
    }

    /// <summary>The open editor window showing <paramref name="viewModel"/>, or null; dialogs use it as their owner.</summary>
    internal Window? FindWindowShowing(object viewModel) =>
        _videoEditors.Find(window => ReferenceEquals(window.DataContext, viewModel));

    private void OnVideoEditorClosed(object? sender, EventArgs e)
    {
        if (sender is VideoEditorWindow window)
        {
            window.Closed -= OnVideoEditorClosed;
            _videoEditors.Remove(window);
            (DataContext as MainWindowViewModel)?.Attachments.RefreshKeptEdits();
        }
    }

    /// <summary>The app is going: open editors close without asking, and an unfinished save is abandoned.</summary>
    private void CloseVideoEditors()
    {
        foreach (var window in _videoEditors.ToArray())
        {
            window.CloseWithoutAsking();
        }
    }

    /// <summary>An unowned window cannot rise above a topmost shell, so the side windows share the shell's setting.</summary>
    private void ApplyTopmostToSideWindows(bool topmost)
    {
        if (_viewerWindow != null)
        {
            _viewerWindow.Topmost = topmost;
        }

        foreach (var window in _videoEditors)
        {
            window.Topmost = topmost;
        }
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

        // Minimised, the last bounds read stay the truth.
        return ReadBoundsOf(window) ?? _viewerBounds;
    }

    /// <summary>Puts the window back exactly as it was, without pulling it in front of the user.</summary>
    /// <remarks>
    /// <para>
    /// Assigning <c>WindowState.Maximized</c> maps to <c>SW_MAXIMIZE</c>, which activates the window.
    /// <c>SW_SHOWNOACTIVATE</c> restores the last placement (maximised or normal) without taking the foreground;
    /// <c>SW_SHOWNA</c> leaves the window minimised and <c>SetWindowPlacement</c> activates.
    /// </para>
    /// <para>
    /// False off Windows, where the caller assigns <c>WindowState</c>; on X11 the window manager decides focus.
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
}
