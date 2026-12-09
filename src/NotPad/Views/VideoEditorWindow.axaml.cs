using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using NotPad.ViewModels;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NotPad.ViewModels.Inspector;
using NotPad.ViewModels.Media;
using NotPad.Views.Controls;

namespace NotPad.Views;

/// <summary>
/// The recording editor: a preview, a timeline to mark and cut on, and a save that writes a new recording beside the
/// original. Closing with unsaved cuts, or mid-save, asks first.
/// </summary>
public partial class VideoEditorWindow : Window
{
    /// <summary>Below this width the toolbars' tools show their icons only.</summary>
    internal const double COMPACT_WIDTH = 900;

    /// <summary>Below this width undo and redo show their arrows only, and the volume drops its number.</summary>
    internal const double MEDIUM_WIDTH = 1100;

    /// <summary>
    /// Below this width the media panel is a rail of icons whose pages open as flyouts over the player, and the
    /// Inspector a drawer over its right side, so the picture keeps its room.
    /// </summary>
    internal const double NARROW_WIDTH = 1000;

    /// <summary>
    /// Below this width (a portrait screen, a window snapped to a third) the timeline's zoom keeps its buttons but not
    /// its slider, Properties and Fit show their icons only and the result's length is left to the transport's clock,
    /// so the toolbar fits on one line; the Export card stacks its two columns.
    /// </summary>
    internal const double PHONE_WIDTH = 700;

    /// <summary>Each of the Export card's two option columns, side by side on a window wider than a phone.</summary>
    private const double SAVE_OPTIONS_COLUMN_WIDTH = 290;

    /// <summary>The narrow window's rail, and the flyout and drawer that open over the player.</summary>
    internal const double RAIL_WIDTH = 44;
    private const double FLYOUT_PAGE_WIDTH = 280;
    private const double DRAWER_WIDTH = 300;

    /// <summary>The pseudo-class a control carries while it has focus reached by keyboard.</summary>
    private const string FOCUS_VISIBLE = ":focus-visible";

    /// <summary>The media panel's and the Inspector's share of the window's width, and the least and most they take.</summary>
    private const double MEDIA_SHARE = 0.2;
    private const double MIN_MEDIA_WIDTH = 260;
    private const double MAX_MEDIA_WIDTH = 340;
    private const double INSPECTOR_SHARE = 0.22;
    private const double MIN_INSPECTOR_WIDTH = 280;
    private const double MAX_INSPECTOR_WIDTH = 380;

    /// <summary>How far a splitter can widen a panel beyond its usual most.</summary>
    private const double DRAGGED_PANEL_ROOM = 1.5;

    /// <summary>
    /// The timeline's share of the window's height, and the least and most it takes: on the smallest window V1 and A1
    /// still show in full under the ruler; on a big one every track shows without scrolling.
    /// </summary>
    private const double TIMELINE_SHARE = 0.36;

    /// <summary>On a short window the timeline takes a little more, up to <see cref="COMPACT_TIMELINE_HEIGHT"/>, so every track shows.</summary>
    private const double COMPACT_TIMELINE_SHARE = 0.42;
    private const double COMPACT_TIMELINE_HEIGHT = 230;
    private const double MIN_TIMELINE_HEIGHT = 190;
    private const double MAX_TIMELINE_HEIGHT = 520;

    /// <summary>
    /// The window size the editor is laid out for at its own size; a window bigger every way draws it larger, up to
    /// <see cref="MAX_UI_SCALE"/>, so a 2560 by 1440 screen shows the editor as a 1920 by 1080 one does, only sharper.
    /// </summary>
    private const double DESIGN_WIDTH = 1_920;
    private const double DESIGN_HEIGHT = 1_080;
    private const double MAX_UI_SCALE = 1.5;

    /// <summary>Less larger than this is not worth the softer edges: the editor stays at its own size.</summary>
    private const double MIN_UI_SCALE = 1.1;

    /// <summary>Below this height the tracks are compact, so all six show under the ruler without scrolling.</summary>
    internal const double COMPACT_TRACKS_HEIGHT = 760;

    /// <summary>The least the player keeps above the timeline when its splitter is dragged.</summary>
    private const double MIN_WORKSPACE_HEIGHT = 220;

    private const string COMPACT_CLASS = "compact";
    private const string MEDIUM_CLASS = "medium";
    private const string NARROW_CLASS = "narrow";
    private const string PHONE_CLASS = "phone";
    private const string COMPACT_TRACKS_CLASS = "compactTracks";
    private const string OVERLAY_CLASS = "overlay";
    private const string TIGHT_PLAYER_CLASS = "tightPlayer";

    /// <summary>A player too narrow even for the tight transport: Mark start, Mark end and the playback speed go too.</summary>
    private const string CRAMPED_PLAYER_CLASS = "crampedPlayer";

    /// <summary>Below this width the player's transport drops its extras, which keep their keys.</summary>
    private const double TIGHT_PLAYER_WIDTH = 720;

    /// <summary>Room kept free between the transport's three groups, so they never touch.</summary>
    private const double TRANSPORT_GAP = 12;
    private const int MEDIA_COLUMN = 0;
    private const int VIEWER_COLUMN = 2;
    private const int INSPECTOR_COLUMN = 4;
    private const int TIMELINE_ROW = 4;

    private VideoEditorViewModel? _editor;
    private bool _closeConfirmed;
    private bool _confirming;

    /// <summary>Set by a lane as its menu is asked for, so a right-click anywhere else in the lanes' panel opens nothing.</summary>
    private bool _laneMenuArmed;

    /// <summary>The panels' sizes once a splitter has been dragged: they hold for the session instead of following the window.</summary>
    private double? _mediaWidth;
    private double? _inspectorWidth;
    private double? _timelineHeight;

    /// <summary>True while the player itself is narrower than <see cref="TIGHT_PLAYER_WIDTH"/>.</summary>
    private bool _playerTooNarrow;

    /// <summary>What the transport was last fitted for: its width, what its groups need, the player's narrowness and the classes then.</summary>
    private (double Available, double Needs, bool TooNarrow, bool Tight, bool Cramped) _transportFitFor;

    /// <summary>The key whose press the editor took, so its release is swallowed too.</summary>
    private Key? _keyTaken;

    /// <summary>How wide the transport was with all its extras, when it last had to give them up.</summary>
    private double _roomyTransportWidth;

    /// <summary>What the tight transport needed when it no longer fitted, so it comes back once there is that room.</summary>
    private double _tightTransportWidth;

    public VideoEditorWindow()
    {
        InitializeComponent();
        WindowIconLoader.Apply(this);

        // Tunnelling, so the editor's single keys win over whichever button last had focus (Space would press it).
        // The Ctrl shortcuts and Escape are the window's KeyBindings.
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        AddHandler(KeyUpEvent, OnPreviewKeyUp, RoutingStrategies.Tunnel);
        AddHandler(PointerPressedEvent, OnShellPointerPressed, RoutingStrategies.Tunnel);
        Timeline.MenuRequested += OnLaneMenuRequested;
        PictureOverlay.AreaDrawn += OnAreaDrawn;
        PictureOverlay.AreaMoved += OnAreaMoved;
        PictureOverlay.LookClicked += OnLookClicked;
        PictureOverlay.CropChanged += OnCropChanged;
        PictureOverlay.AimDragged += OnAimDragged;
        PictureOverlay.AimDropped += OnAimDropped;
        PictureOverlay.AimCancelled += OnAimCancelled;
        MediaSplitter.DragCompleted += OnMediaSplitterDragged;
        InspectorSplitter.DragCompleted += OnInspectorSplitterDragged;
        TimelineSplitter.DragCompleted += OnTimelineSplitterDragged;
        ActualThemeVariantChanged += OnThemeChanged;
        ShowThemeIcon();
        WireMediaDrag();
        TracksScroller.SizeChanged += (_, _) => FitTrackGrowth();
        TransportGrid.LayoutUpdated += (_, _) => FitTransport();
    }

    /// <summary>
    /// The media panel's and the Inspector's widths in a window <paramref name="windowWidth"/> across: a share of it
    /// within bounds, so the player takes the rest; on a narrow window the rail alone, and no Inspector beside it.
    /// </summary>
    internal static (double Media, double Inspector) PanelWidths(double windowWidth) =>
        windowWidth < NARROW_WIDTH
            ? (RAIL_WIDTH, 0)
            : (Math.Clamp(windowWidth * MEDIA_SHARE, MIN_MEDIA_WIDTH, MAX_MEDIA_WIDTH),
               Math.Clamp(windowWidth * INSPECTOR_SHARE, MIN_INSPECTOR_WIDTH, MAX_INSPECTOR_WIDTH));

    /// <summary>
    /// The timeline's height in a window <paramref name="windowHeight"/> tall: a share of it, so the picture keeps its
    /// room on a short window and the tracks grow on a tall one; what does not fit scrolls up and down. A short window
    /// gives it a little more of its height, so all six compact tracks show under the ruler.
    /// </summary>
    internal static double TimelineHeight(double windowHeight) => Math.Clamp(
        Math.Max(windowHeight * TIMELINE_SHARE, Math.Min(windowHeight * COMPACT_TIMELINE_SHARE, COMPACT_TIMELINE_HEIGHT)), MIN_TIMELINE_HEIGHT, MAX_TIMELINE_HEIGHT);

    /// <summary>
    /// How much larger the editor is drawn in a window <paramref name="windowWidth"/> by <paramref name="windowHeight"/>:
    /// 1 up to a little past 1920 by 1080, then as much as the window is bigger both ways, so type and controls on a
    /// 2560 by 1440 screen are as big to the eye as on a 1920 by 1080 one.
    /// </summary>
    internal static double UiScale(double windowWidth, double windowHeight)
    {
        var scale = Math.Clamp(Math.Min(windowWidth / DESIGN_WIDTH, windowHeight / DESIGN_HEIGHT), 1, MAX_UI_SCALE);
        return scale < MIN_UI_SCALE ? 1 : Math.Round(scale, 2);
    }

    /// <summary>Closes without asking, for when the app itself is shutting down.</summary>
    internal void CloseWithoutAsking()
    {
        _closeConfirmed = true;
        Close();
    }

    /// <summary>
    /// Centres the window on <paramref name="launcher"/>'s screen, shrunk to fit its working area, so it opens where the
    /// user clicked rather than on the primary monitor.
    /// </summary>
    internal void PlaceOnScreenOf(Window launcher)
    {
        var screen = launcher.Screens.ScreenFromWindow(launcher) ?? launcher.Screens.Primary;
        if (screen == null)
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            return;
        }

        var area = screen.WorkingArea;
        var scaling = screen.Scaling;
        Width = Math.Max(MinWidth, Math.Min(Width, area.Width / scaling));
        Height = Math.Max(MinHeight, Math.Min(Height, area.Height / scaling));
        Position = new PixelPoint(
            area.X + Math.Max(0, (area.Width - (int)(Width * scaling)) / 2),
            area.Y + Math.Max(0, (area.Height - (int)(Height * scaling)) / 2));
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);

        if (_editor != null)
        {
            _editor.Saved -= OnSaved;
            _editor.CloseRequested -= OnCloseRequested;
            _editor.PropertyChanged -= OnEditorPropertyChanged;
            _editor.Timeline.InspectorRequested -= OnInspectorRequested;
            _editor.Timeline.LayoutChanged -= OnTracksLaidOut;
            _editor.Media.PropertyChanged -= OnOverlayChanged;
            _editor.Inspector.PropertyChanged -= OnOverlayChanged;
        }

        _editor = DataContext as VideoEditorViewModel;
        if (_editor != null)
        {
            _editor.Saved += OnSaved;
            _editor.CloseRequested += OnCloseRequested;
            _editor.PropertyChanged += OnEditorPropertyChanged;
            _editor.Timeline.InspectorRequested += OnInspectorRequested;
            _editor.Timeline.LayoutChanged += OnTracksLaidOut;
            _editor.Media.PropertyChanged += OnOverlayChanged;
            _editor.Inspector.PropertyChanged += OnOverlayChanged;
        }

        FitPanels();
    }

    /// <summary>
    /// The transport drops its extras when the player is narrow, or when its clock, buttons and settings would not fit
    /// side by side (a long result clock beside the volume on a laptop window): the centre would otherwise be squeezed
    /// under the settings, the play button covered. They come back once the bar is as wide as they needed.
    /// </summary>
    private void FitTransport()
    {
        // Every layout pass in the window comes here (a playing clock lays out on each frame): with nothing it looks at
        // changed, there is nothing to work out again.
        var available = TransportGrid.Bounds.Width;
        var tight = Root.Classes.Contains(TIGHT_PLAYER_CLASS);
        var fitFor = (available, TransportNeeds(), _playerTooNarrow, tight, Root.Classes.Contains(CRAMPED_PLAYER_CLASS));
        if (fitFor == _transportFitFor)
        {
            return;
        }

        _transportFitFor = fitFor;
        var wasTight = tight;
        if (!tight && !_playerTooNarrow && available > 0)
        {
            var needed = TransportNeeds();
            if (needed > available)
            {
                _roomyTransportWidth = needed;
                tight = true;
            }
        }
        else if (tight && !_playerTooNarrow && available >= _roomyTransportWidth)
        {
            tight = false;
        }

        tight |= _playerTooNarrow;
        Root.Classes.Set(TIGHT_PLAYER_CLASS, tight);

        // Still too wide once tight: the play button must never be covered, so the marks and playback speed go too, as
        // CapCut keeps little more than the clock, play and the picture's shape under a small player.
        var cramped = tight && Root.Classes.Contains(CRAMPED_PLAYER_CLASS);
        // Measured only once the tight transport is laid out: before that its widths are still the roomy ones.
        if (wasTight && tight && !cramped && available > 0 && TransportNeeds() is var needs && needs > available)
        {
            _tightTransportWidth = needs;
            cramped = true;
        }
        else if (cramped && available >= _tightTransportWidth)
        {
            cramped = false;
        }

        Root.Classes.Set(CRAMPED_PLAYER_CLASS, cramped);
    }

    /// <summary>The width the transport's three groups take side by side, with room between them.</summary>
    private double TransportNeeds() => RowWidth(ClockGroup) + RowWidth(TransportButtons) + RowWidth(PlaybackSettings) + (2 * TRANSPORT_GAP);

    /// <summary>
    /// What a row of controls takes when nothing squeezes it: its shown children's own widths, margins and spacing.
    /// Its own measured width cannot say, as a squeezed panel is measured no wider than it was given.
    /// </summary>
    private static double RowWidth(StackPanel row)
    {
        var (width, shown) = (0d, 0);
        foreach (var child in row.Children)
        {
            if (child.IsVisible)
            {
                width += child.DesiredSize.Width;
                shown++;
            }
        }

        return width + (Math.Max(0, shown - 1) * row.Spacing) + row.Margin.Left + row.Margin.Right;
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        FitPanels();
    }

    /// <summary>
    /// The top bar's columns: the title centred between two equal sides, or, on a compact window where those sides
    /// cannot hold Undo and Redo on one and Help to Export on the other, the buttons at their own width and the title
    /// in the room between them, shortened with an ellipsis.
    /// </summary>
    private void FitTopBar(bool compact)
    {
        var columns = TopBarRow.ColumnDefinitions;
        if (columns[0].Width.IsAuto == compact)
        {
            return;
        }

        columns[0].Width = compact ? GridLength.Auto : GridLength.Star;
        columns[1].Width = compact ? GridLength.Star : GridLength.Auto;
        columns[2].Width = compact ? GridLength.Auto : GridLength.Star;
        ProjectTitle.HorizontalAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Stretch;
    }

    /// <summary>
    /// The Export card's options: two columns side by side, or on a phone-narrow window one above the other at the card's
    /// width, so the card fits inside the window rather than running past both sides of it.
    /// </summary>
    private void FitSaveOptions(bool stacked)
    {
        if (SaveOptionsColumns.ColumnDefinitions.Count == (stacked ? 1 : 2))
        {
            return;
        }

        SaveOptionsColumns.ColumnDefinitions = stacked ? new ColumnDefinitions("*") : new ColumnDefinitions("Auto,Auto");
        SaveOptionsColumns.RowDefinitions = stacked ? new RowDefinitions("Auto,Auto") : [];
        Grid.SetColumn(SaveOptionsRight, stacked ? 0 : 1);
        Grid.SetRow(SaveOptionsRight, stacked ? 1 : 0);
        SaveOptionsLeft.Width = stacked ? double.NaN : SAVE_OPTIONS_COLUMN_WIDTH;
        SaveOptionsRight.Width = stacked ? double.NaN : SAVE_OPTIONS_COLUMN_WIDTH;
        SaveOptionsLeft.Margin = stacked ? new Thickness(0, 0, 0, 12) : new Thickness(0, 0, 16, 0);
    }

    /// <summary>
    /// The panels for the window's size: the media panel, the player and the Inspector side by side, or on a narrow
    /// window the rail with its flyout and the Inspector's drawer over the player; the timeline's height below them.
    /// </summary>
    private void FitPanels()
    {
        var windowWidth = Bounds.Width > 0 ? Bounds.Width : Width;
        var windowHeight = Bounds.Height > 0 ? Bounds.Height : Height;
        var scale = UiScale(windowWidth, windowHeight);
        if (UiScaler.LayoutTransform is not ScaleTransform current || current.ScaleX != scale)
        {
            UiScaler.LayoutTransform = scale == 1 ? null : new ScaleTransform(scale, scale);
        }

        // Laid out in the editor's own units: a window drawn larger is, to the panels, that much smaller.
        var width = windowWidth / scale;
        var height = windowHeight / scale;
        Root.Classes.Set(COMPACT_CLASS, width < COMPACT_WIDTH);
        FitTopBar(width < COMPACT_WIDTH);
        var phone = width < PHONE_WIDTH;
        Root.Classes.Set(PHONE_CLASS, phone);
        FitSaveOptions(phone);
        Root.Classes.Set(MEDIUM_CLASS, width < MEDIUM_WIDTH);
        var narrow = width < NARROW_WIDTH;
        Root.Classes.Set(NARROW_CLASS, narrow);
        if (_editor != null)
        {
            _editor.IsNarrowLayout = narrow;
        }

        var (media, inspector) = PanelWidths(width);
        var columns = Workspace.ColumnDefinitions;
        columns[MEDIA_COLUMN].MinWidth = narrow ? 0 : MIN_MEDIA_WIDTH;
        columns[MEDIA_COLUMN].MaxWidth = narrow ? RAIL_WIDTH : MAX_MEDIA_WIDTH * DRAGGED_PANEL_ROOM;
        columns[MEDIA_COLUMN].Width = new GridLength(narrow ? RAIL_WIDTH : _mediaWidth ?? media);
        columns[INSPECTOR_COLUMN].MinWidth = narrow ? 0 : MIN_INSPECTOR_WIDTH;
        columns[INSPECTOR_COLUMN].MaxWidth = narrow ? 0 : MAX_INSPECTOR_WIDTH * DRAGGED_PANEL_ROOM;
        columns[INSPECTOR_COLUMN].Width = new GridLength(narrow ? 0 : _inspectorWidth ?? inspector);
        var player = width - columns[MEDIA_COLUMN].Width.Value - columns[INSPECTOR_COLUMN].Width.Value;
        _playerTooNarrow = player < TIGHT_PLAYER_WIDTH;
        FitTransport();
        MediaSplitter.IsVisible = !narrow;
        InspectorSplitter.IsVisible = !narrow;

        var timeline = Shell.RowDefinitions[TIMELINE_ROW];
        timeline.MinHeight = MIN_TIMELINE_HEIGHT;
        timeline.MaxHeight = Math.Max(MIN_TIMELINE_HEIGHT, height - MIN_WORKSPACE_HEIGHT);
        timeline.Height = new GridLength(_timelineHeight ?? TimelineHeight(height));
        var compact = height < COMPACT_TRACKS_HEIGHT;
        if (_editor != null)
        {
            _editor.Timeline.IsCompactTracks = compact;
        }

        var headers = TrackHeaders.Margin;
        TrackHeaders.Margin = new Thickness(headers.Left, TimelineMetrics.RulerHeight(compact), headers.Right, headers.Bottom);
        Root.Classes.Set(COMPACT_TRACKS_CLASS, compact);
        FitTrackGrowth();
        FitOverlays();
    }

    private void OnTracksLaidOut(object? sender, EventArgs e) => FitTrackGrowth();

    /// <summary>On a tall timeline the tracks grow to fill it, as a major editor's do, rather than leave room empty below them.</summary>
    private void FitTrackGrowth()
    {
        if (_editor?.Timeline is not { } timeline || TracksScroller.Bounds.Height <= 0)
        {
            return;
        }

        var compact = timeline.IsCompactTracks;
        timeline.TrackGrowth = TimelineMetrics.GrowthToFill(
            TracksScroller.Bounds.Height - TimelineMetrics.RulerHeight(compact),
            timeline.Tracks.Select(track => (track.Kind, track.Rows, track.IsEmpty)),
            compact);
    }

    /// <summary>
    /// On a narrow window, the media page opens as a flyout beside the rail and the Inspector as a drawer from the right,
    /// both over the player; on a wider one they stand in their own columns.
    /// </summary>
    private void FitOverlays()
    {
        var open = _editor is { HasRecording: true };
        var narrow = Root.Classes.Contains(NARROW_CLASS);
        var flyout = narrow && _editor is { Media.IsFlyoutOpen: true };
        var drawer = narrow && _editor is { Inspector.IsOpenOnNarrow: true };

        MediaPanel.IsVisible = open;
        MediaPage.IsVisible = !narrow || flyout;
        Grid.SetColumnSpan(MediaPanel, flyout ? VIEWER_COLUMN + 1 : 1);
        MediaPanel.Width = flyout ? RAIL_WIDTH + FLYOUT_PAGE_WIDTH : double.NaN;
        MediaPanel.HorizontalAlignment = flyout ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        MediaPanel.Classes.Set(OVERLAY_CLASS, flyout);

        InspectorPanel.IsVisible = open && (!narrow || drawer);
        Grid.SetColumn(InspectorPanel, narrow ? VIEWER_COLUMN : INSPECTOR_COLUMN);
        Grid.SetColumnSpan(InspectorPanel, narrow ? INSPECTOR_COLUMN - VIEWER_COLUMN + 1 : 1);
        InspectorPanel.Width = narrow ? DRAWER_WIDTH : double.NaN;
        InspectorPanel.HorizontalAlignment = narrow ? HorizontalAlignment.Right : HorizontalAlignment.Stretch;
        InspectorPanel.Classes.Set(OVERLAY_CLASS, narrow);

        // The drawer covers the player's right side: the bar over the picture (and its Done) keeps clear of it.
        if (drawer)
        {
            PictureBar.Margin = new Thickness(0, 0, DRAWER_WIDTH, 0);
        }
        else
        {
            PictureBar.ClearValue(MarginProperty);
        }
    }

    private void OnMediaSplitterDragged(object? sender, VectorEventArgs e) => _mediaWidth = Workspace.ColumnDefinitions[MEDIA_COLUMN].ActualWidth;

    private void OnInspectorSplitterDragged(object? sender, VectorEventArgs e) =>
        _inspectorWidth = Workspace.ColumnDefinitions[INSPECTOR_COLUMN].ActualWidth;

    private void OnTimelineSplitterDragged(object? sender, VectorEventArgs e) => _timelineHeight = Shell.RowDefinitions[TIMELINE_ROW].ActualHeight;

    /// <summary>The flyout opened or closed, the drawer, or the recording opened: the panels follow.</summary>
    private void OnOverlayChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(MediaPanelViewModel.IsFlyoutOpen) or nameof(InspectorViewModel.IsOpenOnNarrow))
        {
            FitOverlays();
        }
    }

    /// <summary>A page picked on the narrow window's rail opens as a flyout.</summary>
    private void OnRailTapped(object? sender, TappedEventArgs e)
    {
        if (_editor is { IsNarrowLayout: true } editor)
        {
            editor.Media.IsFlyoutOpen = true;
        }
    }

    /// <summary>A press anywhere outside the open flyout closes it, as a menu would.</summary>
    private void OnShellPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_editor is { IsNarrowLayout: true, Media.IsFlyoutOpen: true } editor
            && e.Source is Visual source && !MediaPanel.IsVisualAncestorOf(source) && !ReferenceEquals(MediaPanel, source))
        {
            editor.Media.IsFlyoutOpen = false;
        }
    }

    private void OnThemeChanged(object? sender, EventArgs e) => ShowThemeIcon();

    /// <summary>The sun or the moon: what the theme button switches to.</summary>
    private void ShowThemeIcon()
    {
        var dark = ActualThemeVariant == ThemeVariant.Dark;
        ThemeLightIcon.IsVisible = dark;
        ThemeDarkIcon.IsVisible = !dark;
    }

    /// <summary>The editor opens dark, as the major editors do; this switches it to light and back.</summary>
    private void OnThemeClick(object? sender, RoutedEventArgs e) =>
        RequestedThemeVariant = ActualThemeVariant == ThemeVariant.Dark ? ThemeVariant.Light : ThemeVariant.Dark;

    protected override void OnOpened(EventArgs e)
    {
        base.OnOpened(e);
        _editor?.TickOnScreenFrames(RequestAnimationFrame);
        _editor?.LoadCommand.Execute(null);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);

        if (_closeConfirmed || _editor is not { NeedsCloseConfirmation: true } editor)
        {
            return;
        }

        e.Cancel = true;
        if (!_confirming)
        {
            _ = ConfirmThenCloseAsync(editor);
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);

        Timeline.MenuRequested -= OnLaneMenuRequested;
        ActualThemeVariantChanged -= OnThemeChanged;
        MediaSplitter.DragCompleted -= OnMediaSplitterDragged;
        InspectorSplitter.DragCompleted -= OnInspectorSplitterDragged;
        TimelineSplitter.DragCompleted -= OnTimelineSplitterDragged;
        PictureOverlay.AreaDrawn -= OnAreaDrawn;
        PictureOverlay.AreaMoved -= OnAreaMoved;
        PictureOverlay.LookClicked -= OnLookClicked;
        PictureOverlay.CropChanged -= OnCropChanged;
        PictureOverlay.AimDragged -= OnAimDragged;
        PictureOverlay.AimDropped -= OnAimDropped;
        PictureOverlay.AimCancelled -= OnAimCancelled;
        var editor = _editor;
        DataContext = null;
        editor?.Dispose();
    }

    private async Task ConfirmThenCloseAsync(VideoEditorViewModel editor)
    {
        _confirming = true;
        try
        {
            if (!await editor.ConfirmCloseAsync())
            {
                return;
            }
        }
        finally
        {
            _confirming = false;
        }

        _closeConfirmed = true;
        Close();
    }

    /// <summary>Something newly selected shows its settings from the top of the Inspector; the recording opening shows the panels.</summary>
    private void OnEditorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VideoEditorViewModel.HasRecording))
        {
            FitOverlays();
        }

        if (e.PropertyName == nameof(VideoEditorViewModel.SelectedLookId) && _editor?.SelectedLookId != null)
        {
            InspectorScroller.Offset = default;
        }
    }

    private void OnSaved(object? sender, EventArgs e)
    {
        _closeConfirmed = true;
        Close();
    }

    private void OnCloseRequested(object? sender, EventArgs e) => Close();

    /// <summary>The timeline has selected what was right-clicked and made the menu ready: it may open.</summary>
    private void OnLaneMenuRequested(object? sender, EventArgs e) => _laneMenuArmed = true;

    /// <summary>"Settings for this" in the timeline's menu: the selected clip's or cut's settings.</summary>
    private void OnMenuPropertiesClick(object? sender, RoutedEventArgs e) =>
        _editor?.Timeline.OpenInInspectorCommand.Execute(_editor.Timeline.SelectedClip);

    /// <summary>A clip double-clicked: its settings show in the Inspector (the drawer opens on a narrow window), words ready to type.</summary>
    private void OnInspectorRequested(object? sender, EventArgs e)
    {
        InspectorScroller.Offset = default;
        if (_editor?.Inspector.Subject == InspectorSubject.Text)
        {
            Dispatcher.UIThread.Post(() => CaptionTextBox.Focus());
        }
    }

    /// <summary>Opens only for a lane, which has just said where; not for the header's buttons or the scroll bar.</summary>
    private void OnLaneMenuOpening(object? sender, CancelEventArgs e)
    {
        e.Cancel = !_laneMenuArmed;
        _laneMenuArmed = false;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    private void OnAreaDrawn(object? sender, PictureAreaEventArgs e) => _editor?.AddDrawn(e.Area, e.Tip);

    private void OnAimDragged(object? sender, AimDragEventArgs e) => _editor?.DragAim(e.Share);

    private void OnAimDropped(object? sender, EventArgs e) => _editor?.DropAim();

    private void OnAimCancelled(object? sender, EventArgs e) => _editor?.CancelAim();

    private void OnAreaMoved(object? sender, PictureAreaEventArgs e)
    {
        if (e.Id is { } id)
        {
            _editor?.MoveLook(id, e.Area);
        }
    }

    private void OnLookClicked(object? sender, PictureAreaEventArgs e) => _editor?.SelectLook(e.Id);

    private void OnCropChanged(object? sender, PictureAreaEventArgs e) => _editor?.SetCrop(e.Area);

    /// <summary>Enter in the selected caption's box applies the words typed.</summary>
    private void OnCaptionTextKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && _editor is { } editor && editor.UpdateCaptionTextCommand.CanExecute(null))
        {
            editor.UpdateCaptionTextCommand.Execute(null);
            e.Handled = true;
        }
    }

    private void OnPreviewKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Handled || _editor is not { } editor)
        {
            return;
        }

        // While saving the overlay owns the window: Escape (a key binding) asks to stop, everything else waits.
        if (editor.IsSaving)
        {
            e.Handled = e.Key != Key.Escape;
            return;
        }

        // Typing words for a caption: every key is a letter, not a tool.
        if (e.Source is TextBox)
        {
            return;
        }

        // The Export dialog sits over the editor: its own controls own the keys, so nothing changes behind it.
        if (editor.IsExportOpen)
        {
            return;
        }

        // A focused list, slider or button keeps its own keys (arrows to move, Space to press), as everywhere else.
        if (OwnsKey(e.Source as Visual, e.Key))
        {
            return;
        }

        var command = MapKey(editor, e.Key, e.KeyModifiers);
        if (command != null)
        {
            e.Handled = true;
            _keyTaken = e.Key;
            if (command.CanExecute(null))
            {
                command.Execute(null);
            }

            return;
        }
    }

    /// <summary>
    /// The release of a key the editor took on its press goes nowhere else: a focused button clicks on Space's release,
    /// so Space would otherwise both play and press whichever button was last clicked.
    /// </summary>
    private void OnPreviewKeyUp(object? sender, KeyEventArgs e)
    {
        if (_keyTaken == e.Key)
        {
            _keyTaken = null;
            e.Handled = true;
        }
    }

    /// <summary>
    /// Whether the focused control uses this key itself: arrows, Home and End move a list's or a slider's choice, and
    /// Space or Enter presses a button. Only once the control was reached by keyboard (Tab): after a click the editor's
    /// keys stay the editor's, so Space still plays after pressing a button with the mouse.
    /// </summary>
    internal static bool OwnsKey(Visual? source, Key key)
    {
        var navigates = key is Key.Up or Key.Down or Key.Left or Key.Right or Key.Home or Key.End or Key.PageUp or Key.PageDown;
        var presses = key is Key.Space or Key.Enter;
        if ((!navigates && !presses) || source is not StyledElement { Classes: var classes } || !classes.Contains(FOCUS_VISIBLE))
        {
            return false;
        }

        for (var visual = source; visual != null; visual = visual.GetVisualParent())
        {
            switch (visual)
            {
                case Button when presses:
                case Avalonia.Controls.Primitives.SelectingItemsControl or Slider or NumericUpDown when navigates:
                    return true;
                case TrackTimeline or Window:
                    return false;
            }
        }

        return false;
    }

    /// <summary>
    /// The editor's keys: the major editors' own (Space, J K L, I O, S or Ctrl+B to split, V and B for the tools, D to select the clip under the playhead,
    /// Delete and Shift+Delete, Alt+arrows to move a clip, the arrows to step, M for a marker), each also a button or a menu
    /// item.
    /// </summary>
    private static ICommand? MapKey(VideoEditorViewModel editor, Key key, KeyModifiers modifiers)
    {
        var timeline = editor.Timeline;
        return (key, modifiers) switch
        {
            (Key.Space, KeyModifiers.None) => editor.TogglePlayCommand,
            (Key.J, KeyModifiers.None) => editor.ShuttleBackCommand,
            (Key.K, KeyModifiers.None) => editor.ShuttleStopCommand,
            (Key.L, KeyModifiers.None) => editor.ShuttleForwardCommand,
            (Key.Home, KeyModifiers.None) => editor.GoToStartCommand,
            (Key.End, KeyModifiers.None) => editor.GoToEndCommand,
            (Key.M, KeyModifiers.None) => timeline.AddMarkerCommand,
            (Key.M, KeyModifiers.Shift) => editor.ToggleMuteCommand,
            (Key.OemComma, KeyModifiers.Shift) => editor.SlowerCommand,
            (Key.OemPeriod, KeyModifiers.Shift) => editor.FasterCommand,
            (Key.I, KeyModifiers.None) => editor.MarkInCommand,
            (Key.O, KeyModifiers.None) => editor.MarkOutCommand,
            (Key.T, KeyModifiers.None) => editor.TrimToSelectionCommand,
            (Key.S, KeyModifiers.None) or (Key.B, KeyModifiers.Control) or (Key.K, KeyModifiers.Control) => timeline.SplitCommand,
            (Key.V, KeyModifiers.None) => timeline.SelectToolCommand,
            (Key.D, KeyModifiers.None) => timeline.SelectAtPlayheadCommand,
            (Key.B, KeyModifiers.None) => timeline.RazorToolCommand,
            (Key.N, KeyModifiers.None) => timeline.ToggleSnapCommand,
            (Key.Z, KeyModifiers.None) => editor.ZoomToSelectionCommand,
            (Key.Z, KeyModifiers.Shift) => timeline.ZoomToFitCommand,
            (Key.D, KeyModifiers.Control) => timeline.DuplicateCommand,
            (Key.Delete, KeyModifiers.Shift) => timeline.RippleDeleteCommand,
            (Key.Delete, KeyModifiers.None) or (Key.Back, KeyModifiers.None) when !timeline.DeleteCommand.CanExecute(null) && editor.HasSelectedLook =>
                editor.RemoveSelectedLookCommand,
            (Key.Delete, KeyModifiers.None) or (Key.Back, KeyModifiers.None) => timeline.DeleteCommand,
            (Key.Left, KeyModifiers.Alt) => editor.MovePartEarlierCommand,
            (Key.Right, KeyModifiers.Alt) => editor.MovePartLaterCommand,
            (Key.Left, KeyModifiers.None) => editor.StepBackCommand,
            (Key.Right, KeyModifiers.None) => editor.StepForwardCommand,
            (Key.Left, KeyModifiers.Shift) => editor.JumpBackCommand,
            (Key.Right, KeyModifiers.Shift) => editor.JumpForwardCommand,
            (Key.Left, KeyModifiers.Control) or (Key.OemComma, KeyModifiers.None) or (Key.Up, KeyModifiers.None) => editor.PreviousEditPointCommand,
            (Key.Right, KeyModifiers.Control) or (Key.OemPeriod, KeyModifiers.None) or (Key.Down, KeyModifiers.None) => editor.NextEditPointCommand,
            (Key.OemPlus, KeyModifiers.None or KeyModifiers.Shift) or (Key.Add, KeyModifiers.None) => timeline.ZoomInCommand,
            (Key.OemMinus, KeyModifiers.None) or (Key.Subtract, KeyModifiers.None) => timeline.ZoomOutCommand,
            (Key.D0, KeyModifiers.None) or (Key.NumPad0, KeyModifiers.None) => timeline.ZoomToFitCommand,
            (Key.F1, KeyModifiers.None) => editor.ToggleGuideCommand,
            _ => null
        };
    }
}
