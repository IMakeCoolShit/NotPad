using Avalonia;
using Avalonia.Controls;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Views;

namespace NotPad.Services;

/// <summary>The notification-area icon that keeps NotPad, and so its quick-note hotkey, reachable with no window open.</summary>
/// <remarks>
/// <para>
/// Avalonia owns the platform work: a shell notify icon on Windows and a StatusNotifierItem over D-Bus on Linux. A
/// Linux desktop without a tray host (stock GNOME, some Wayland compositors, a bare X session) accepts the icon without
/// an error and shows nothing, so <see cref="IsShown"/> cannot tell. <see cref="CanRestoreHiddenWindow"/> is therefore
/// true only where a tray always exists; elsewhere the shell treats a close as a real exit.
/// </para>
/// <para>
/// <b>Nothing here throws.</b> A tray is a convenience, and a broken D-Bus session or a missing icon host must never
/// stop the application, so <see cref="Show"/> is a last-resort boundary that logs and leaves <see cref="IsShown"/>
/// false.
/// </para>
/// </remarks>
internal sealed class TrayIconService(ILogSink log) : IDisposable
{
    private const string QUICK_NOTE_HEADER = "Quick note";
    private const string EXIT_HEADER = "Exit";

    private static readonly string _openHeader = $"Open {AppConstants.APP_NAME}";

    private Application? _application;
    private TrayIcon? _icon;

    /// <summary>True once the icon has been handed to the platform.</summary>
    public bool IsShown { get; private set; }

    /// <summary>True when a hidden window can be brought back from the icon: shown, on a platform whose tray always exists.</summary>
    public bool CanRestoreHiddenWindow => IsShown && (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS());

    /// <summary>The icon's menu, kept for tests; null until <see cref="Show"/> has built it.</summary>
    internal NativeMenu? Menu { get; private set; }

    /// <summary>Puts the icon in the notification area. Idempotent; never throws. Call on the UI thread.</summary>
    public void Show(Application application, Action openShell, Action quickNote, Action exit)
    {
        if (_icon != null)
        {
            return;
        }

        try
        {
            // Commands rather than Click handlers: the same path the platform's menu exporter uses, and one a test can
            // invoke, since NativeMenuItem has no public way to raise Click.
            NativeMenuItem open = new(_openHeader) { Command = new RelayCommand(openShell) };
            NativeMenuItem jot = new(QUICK_NOTE_HEADER) { Command = new RelayCommand(quickNote) };
            NativeMenuItem quit = new(EXIT_HEADER) { Command = new RelayCommand(exit) };

            Menu = new NativeMenu { Items = { open, jot, new NativeMenuItemSeparator(), quit } };

            TrayIcon icon = new()
            {
                Icon = WindowIconLoader.Load(),
                ToolTipText = AppConstants.APP_NAME,
                Menu = Menu
            };
            icon.Clicked += (_, _) => openShell();

            _icon = icon;
            _application = application;
            TrayIcon.SetIcons(application, [icon]);
            IsShown = true;
            log.Info("TrayIconService - tray icon shown");
        }
        catch (Exception exception)
        {
            // Last-resort boundary: a tray that cannot be shown costs only the tray.
            log.Error("TrayIconService - tray icon not shown", exception);
            IsShown = false;
        }
    }

    /// <summary>Removes the icon. Idempotent; never throws.</summary>
    public void Hide()
    {
        var icon = _icon;
        var application = _application;
        _icon = null;
        _application = null;
        IsShown = false;

        if (icon == null)
        {
            return;
        }

        try
        {
            icon.IsVisible = false;
            if (application != null)
            {
                TrayIcon.SetIcons(application, []);
            }

            icon.Dispose();
        }
        catch (Exception exception)
        {
            // Last-resort boundary: this runs during shutdown, where a tray failure must not stop the flush.
            log.Error("TrayIconService - tray icon not removed", exception);
        }
    }

    public void Dispose() => Hide();
}
