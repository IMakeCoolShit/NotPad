using System.ComponentModel;
using System.Globalization;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core;
using NotPad.Models;

namespace NotPad.ViewModels;

internal sealed partial class MainWindowViewModel
{
    [ObservableProperty]
    public partial bool IsSidePanelVisible { get; set; } = true;

    /// <summary>The panel width the user chose, which is what gets persisted.</summary>
    [ObservableProperty]
    public partial double SidePanelWidth { get; set; } = AppConstants.DEFAULT_SIDE_PANEL_WIDTH;

    /// <summary>The width actually given to the grid column. Zero collapses it entirely.</summary>
    /// <remarks>
    /// <para>
    /// <b>The width has to live on the column, not on the child.</b> A <c>GridSplitter</c> writes a
    /// <c>GridLength</c> into the adjacent <c>ColumnDefinition</c>; it cannot write the child's
    /// <c>Width</c>. The panel used to carry a two-way binding on its own width inside an
    /// <c>Auto</c> column, so dragging moved the column while the child stayed put, the binding
    /// never fired back, and the persisted width was always the field initialiser.
    /// </para>
    /// <para>
    /// It is a second property rather than binding <see cref="SidePanelWidth"/> directly because
    /// hiding the panel has to collapse the column to nothing — and writing that zero into the
    /// persisted width would mean F9 permanently forgot how wide the panel was.
    /// </para>
    /// </remarks>
    [ObservableProperty]
    public partial double SidePanelColumnWidth { get; set; } = AppConstants.DEFAULT_SIDE_PANEL_WIDTH;

    /// <summary>Keeps the window above other applications; persisted.</summary>
    [ObservableProperty]
    public partial bool AlwaysOnTop { get; set; }

    /// <summary>
    /// What the window's Topmost follows: Always on Top, except while recording, so the shell never
    /// sits over the area being recorded or over the recording indicator.
    /// </summary>
    public bool IsWindowTopmost => AlwaysOnTop && !Attachments.IsRecording;

    partial void OnAlwaysOnTopChanged(bool value) => OnPropertyChanged(nameof(IsWindowTopmost));

    private void OnAttachmentsPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(AttachmentsPanelViewModel.IsRecording))
        {
            OnPropertyChanged(nameof(IsWindowTopmost));
        }
    }

    /// <summary>Zero while the panel is hidden, so the collapsed column keeps no minimum.</summary>
    public double SidePanelMinWidth => IsSidePanelVisible ? AppConstants.MIN_SIDE_PANEL_WIDTH : 0d;

    /// <summary>The chevron on the handle: points the way the panel will move.</summary>
    public string SidePanelHandleGlyph => IsSidePanelVisible ? "‹" : "›";

    /// <summary>The quick notes panel on the right. Hidden by default; F10 or its handle shows it.</summary>
    [ObservableProperty]
    public partial bool IsQuickNotesVisible { get; set; }

    public string QuickNotesHandleGlyph => IsQuickNotesVisible ? "›" : "‹";

    public double QuickNotesPanelWidth => AppConstants.QUICK_NOTES_PANEL_WIDTH;

    partial void OnIsQuickNotesVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(QuickNotesHandleGlyph));
        RightPanel.IsVisible = value;
    }

    partial void OnIsSidePanelVisibleChanged(bool value)
    {
        OnPropertyChanged(nameof(SidePanelHandleGlyph));
        OnPropertyChanged(nameof(SidePanelMinWidth));
        SidePanelColumnWidth = value ? SidePanelWidth : 0d;
    }

    partial void OnSidePanelColumnWidthChanged(double value)
    {
        // The splitter writes here. A collapsed column is F9, not a width the user chose, so it is
        // deliberately not carried back into the value that gets persisted.
        if (IsSidePanelVisible && value >= AppConstants.MIN_SIDE_PANEL_WIDTH)
        {
            SidePanelWidth = value;
        }
    }

    [RelayCommand]
    private Task ToggleSidePanelAsync() => ExecuteGuardedAsync(
        async () =>
        {
            IsSidePanelVisible = !IsSidePanelVisible;
            await _appMeta.SetAsync(
                AppConstants.META_KEY_SIDE_PANEL_VISIBLE,
                IsSidePanelVisible ? bool.TrueString : bool.FalseString,
                CancellationToken.None);
        },
        nameof(ToggleSidePanelAsync));

    [RelayCommand]
    private Task ToggleQuickNotesAsync() => ExecuteGuardedAsync(
        async () =>
        {
            IsQuickNotesVisible = !IsQuickNotesVisible;
            if (IsQuickNotesVisible)
            {
                // The keyboard goes with the panel, so the cards are reachable without a click. Posted below layout, so
                // the panel just made visible has realized its cards before the view looks for one.
                RightPanel.SelectedTab = RightPanelTab.QuickNotes;
                Dispatcher.UIThread.Post(QuickNotes.RequestFocus, DispatcherPriority.Background);
            }

            await _appMeta.SetAsync(
                AppConstants.META_KEY_QUICK_NOTES_VISIBLE,
                IsQuickNotesVisible ? bool.TrueString : bool.FalseString,
                CancellationToken.None);
        },
        nameof(ToggleQuickNotesAsync));

    /// <summary>Esc on a card with nothing selected: the keyboard goes back to the note.</summary>
    private void OnQuickNotesReturnFocusRequested(object? sender, EventArgs e) => View?.InvokeEditorAction(EditorAction.Focus);

    /// <summary>Ctrl+Shift+L: shows the right column on its Todos tab.</summary>
    [RelayCommand]
    private Task ShowTodosAsync() => ExecuteGuardedAsync(
        async () =>
        {
            RightPanel.SelectedTab = RightPanelTab.Todos;
            if (!IsQuickNotesVisible)
            {
                IsQuickNotesVisible = true;
                await _appMeta.SetAsync(AppConstants.META_KEY_QUICK_NOTES_VISIBLE, bool.TrueString, CancellationToken.None);
            }
        },
        nameof(ShowTodosAsync));

    [RelayCommand]
    private Task ToggleAlwaysOnTopAsync() => ExecuteGuardedAsync(
        async () =>
        {
            AlwaysOnTop = !AlwaysOnTop;
            await _appMeta.SetAsync(AppConstants.META_KEY_ALWAYS_ON_TOP, AlwaysOnTop ? "1" : "0", CancellationToken.None);
        },
        nameof(ToggleAlwaysOnTopAsync));

    private async Task RestoreLayoutAsync(CancellationToken cancellationToken)
    {
        var storedFontSize = await _appMeta.GetAsync(AppConstants.META_KEY_EDITOR_FONT_SIZE, cancellationToken);
        if (int.TryParse(storedFontSize, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fontSize))
        {
            EditorFontSize = Math.Clamp(fontSize, AppConstants.MIN_EDITOR_FONT_SIZE, AppConstants.MAX_EDITOR_FONT_SIZE);
        }

        ShowLineNumbers = string.Equals(await _appMeta.GetAsync(AppConstants.META_KEY_EDITOR_LINE_NUMBERS, cancellationToken), "1", StringComparison.Ordinal);
        ShowFunctionColumn = !string.Equals(await _appMeta.GetAsync(AppConstants.META_KEY_EDITOR_FUNCTION_COLUMN, cancellationToken), "0", StringComparison.Ordinal);
        UseMonospaceFont = string.Equals(await _appMeta.GetAsync(AppConstants.META_KEY_EDITOR_MONOSPACE, cancellationToken), "1", StringComparison.Ordinal);
        AlwaysOnTop = string.Equals(await _appMeta.GetAsync(AppConstants.META_KEY_ALWAYS_ON_TOP, cancellationToken), "1", StringComparison.Ordinal);

        var storedWidth = await _appMeta.GetAsync(AppConstants.META_KEY_SIDE_PANEL_WIDTH, cancellationToken);
        if (double.TryParse(storedWidth, NumberStyles.Float, CultureInfo.InvariantCulture, out var width)
            && width >= AppConstants.MIN_SIDE_PANEL_WIDTH)
        {
            SidePanelWidth = width;
        }

        var storedVisible = await _appMeta.GetAsync(AppConstants.META_KEY_SIDE_PANEL_VISIBLE, cancellationToken);
        if (bool.TryParse(storedVisible, out var visible))
        {
            IsSidePanelVisible = visible;
        }

        var storedQuickNotes = await _appMeta.GetAsync(AppConstants.META_KEY_QUICK_NOTES_VISIBLE, cancellationToken);
        if (bool.TryParse(storedQuickNotes, out var quickNotesVisible))
        {
            IsQuickNotesVisible = quickNotesVisible;
        }

        await RightPanel.LoadAsync(cancellationToken);
        await RunSyncStepAsync(() => RefreshTemplatesAsync(cancellationToken), nameof(RefreshTemplatesAsync));
        await RunSyncStepAsync(RestoreScopeAsync, nameof(RestoreScopeAsync));

        // Applied after both, because the column width depends on the visibility as well as the
        // width, and the change handler above only fires when the value actually changes.
        SidePanelColumnWidth = IsSidePanelVisible ? SidePanelWidth : 0d;
        OnPropertyChanged(nameof(SidePanelMinWidth));

        var bounds = await _appMeta.GetJsonAsync<WindowBounds>(AppConstants.META_KEY_MAIN_WINDOW_BOUNDS, cancellationToken);
        if (bounds != null)
        {
            View?.ApplyBounds(bounds);
        }

        var viewerBounds = await _appMeta.GetJsonAsync<WindowBounds>(
            AppConstants.META_KEY_VIEWER_WINDOW_BOUNDS, cancellationToken);

        if (viewerBounds != null && viewerBounds.IsUsable)
        {
            View?.ApplyViewerBounds(viewerBounds);
        }
    }

    private async Task PersistLayoutAsync(CancellationToken cancellationToken)
    {
        await _appMeta.SetAsync(
            AppConstants.META_KEY_SIDE_PANEL_WIDTH,
            SidePanelWidth.ToString(CultureInfo.InvariantCulture),
            cancellationToken);

        await _appMeta.SetAsync(
            AppConstants.META_KEY_SIDE_PANEL_VISIBLE,
            IsSidePanelVisible ? bool.TrueString : bool.FalseString,
            cancellationToken);

        var bounds = View?.ReadBounds();
        if (bounds != null && bounds.IsUsable)
        {
            await _appMeta.SetJsonAsync(AppConstants.META_KEY_MAIN_WINDOW_BOUNDS, bounds, cancellationToken);
        }

        var viewerBounds = View?.ReadViewerBounds();
        if (viewerBounds != null && viewerBounds.IsUsable)
        {
            await _appMeta.SetJsonAsync(AppConstants.META_KEY_VIEWER_WINDOW_BOUNDS, viewerBounds, cancellationToken);
        }

        if (SelectedTab != null)
        {
            await _appMeta.SetAsync(
                AppConstants.META_KEY_ACTIVE_NOTE_ID,
                SelectedTab.Id.ToString("D", CultureInfo.InvariantCulture),
                cancellationToken);
        }
    }
}
