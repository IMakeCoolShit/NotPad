using System.ComponentModel;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using NotPad.ViewModels;
using NotPad.Views.Controls;

namespace NotPad.Views;

/// <summary>
/// The recording editor: a preview, a timeline to mark and cut on, and a save that writes a new recording beside the
/// original. Closing with unsaved cuts, or mid-save, asks first.
/// </summary>
public partial class VideoEditorWindow : Window
{
    /// <summary>Below this width the toolbar's tools show their icons only.</summary>
    internal const double COMPACT_WIDTH = 900;

    /// <summary>Below this width undo and redo show their arrows only, and the volume drops its number.</summary>
    internal const double MEDIUM_WIDTH = 1100;

    /// <summary>Below this height an open Tools panel runs down beside the transport, which keeps to the picture's width.</summary>
    internal const double TALL_TOOLS_HEIGHT = 800;

    private const string COMPACT_CLASS = "compact";
    private const string MEDIUM_CLASS = "medium";
    private const string TOOLS_TALL_CLASS = "toolsTall";
    private const string WIDE_TRANSPORT_COLUMNS = "*,Auto,*";
    private const string BESIDE_TOOLS_TRANSPORT_COLUMNS = "Auto,*,Auto";

    /// <summary>How far the save options stay from the window's bottom edge, and the room their frame takes.</summary>
    private const double SAVE_OPTIONS_BOTTOM_ROOM = 34;
    private const double MIN_SAVE_OPTIONS_HEIGHT = 160;
    private const double BASE_WINDOW_HEIGHT = 640;
    private const double MIN_TIMELINE_HEIGHT = 76;
    private const double MAX_TIMELINE_HEIGHT = 112;
    private const double TIMELINE_GROWTH = 0.08;
    private const double MIN_SOUND_HEIGHT = 48;
    private const double MAX_SOUND_HEIGHT = 80;
    private const double SOUND_GROWTH = 0.07;
    private const double SHORT_WINDOW_HEIGHT = 540;
    private const double SHORT_TIMELINE_HEIGHT = 58;
    private const double SHORT_SOUND_HEIGHT = 34;
    private const double MUSIC_HEIGHT = 30;
    private const double SHORT_MUSIC_HEIGHT = 22;
    private const double VOICE_HEIGHT = 40;
    private const double SHORT_VOICE_HEIGHT = 28;

    private VideoEditorViewModel? _editor;
    private bool _closeConfirmed;
    private bool _confirming;

    /// <summary>Whether Tools runs down beside the transport now; unset until the first fit.</summary>
    private bool? _toolsBeside;

    /// <summary>Set by a lane as its menu is asked for, so a right-click anywhere else in the lanes' panel opens nothing.</summary>
    private bool _laneMenuArmed;

    public VideoEditorWindow()
    {
        InitializeComponent();
        WindowIconLoader.Apply(this);

        // Tunnelling, so the editor's single keys win over whichever button last had focus (Space would press it).
        // The Ctrl shortcuts and Escape are the window's KeyBindings.
        AddHandler(KeyDownEvent, OnPreviewKeyDown, RoutingStrategies.Tunnel);
        Timeline.SeekStarted += OnSeekStarted;
        Timeline.SeekEnded += OnSeekEnded;
        Timeline.TrimRequested += OnTrimRequested;
        Timeline.PartClicked += OnPartClicked;
        Timeline.JoinRequested += OnJoinRequested;
        Timeline.PartMoveRequested += OnPartMoveRequested;
        Timeline.MenuRequested += OnLaneMenuRequested;
        VoiceLane.VoiceEdited += OnVoiceEdited;
        SoundLane.Waveform.MenuRequested += OnLaneMenuRequested;
        PictureOverlay.AreaDrawn += OnAreaDrawn;
        PictureOverlay.AreaMoved += OnAreaMoved;
        PictureOverlay.LookClicked += OnLookClicked;
        PictureOverlay.CropChanged += OnCropChanged;
        PictureOverlay.AimDragged += OnAimDragged;
        PictureOverlay.AimDropped += OnAimDropped;
        PictureOverlay.AimCancelled += OnAimCancelled;
    }

    /// <summary>
    /// How tall the timeline and the lanes are in a window <paramref name="windowHeight"/> tall: their usual size at the
    /// default height, growing modestly on a big window so the filmstrip and the waveform are easier to read, and
    /// slimmer on a short one so the picture keeps a useful size.
    /// </summary>
    internal static (double Timeline, double Sound, double Music, double Voice) LaneHeights(double windowHeight)
    {
        if (windowHeight < BASE_WINDOW_HEIGHT)
        {
            var room = Math.Clamp((windowHeight - SHORT_WINDOW_HEIGHT) / (BASE_WINDOW_HEIGHT - SHORT_WINDOW_HEIGHT), 0, 1);
            static double Between(double low, double high, double at) => low + ((high - low) * at);
            return (
                Between(SHORT_TIMELINE_HEIGHT, MIN_TIMELINE_HEIGHT, room),
                Between(SHORT_SOUND_HEIGHT, MIN_SOUND_HEIGHT, room),
                Between(SHORT_MUSIC_HEIGHT, MUSIC_HEIGHT, room),
                Between(SHORT_VOICE_HEIGHT, VOICE_HEIGHT, room));
        }

        var extra = windowHeight - BASE_WINDOW_HEIGHT;
        return (
            Math.Min(MIN_TIMELINE_HEIGHT + (extra * TIMELINE_GROWTH), MAX_TIMELINE_HEIGHT),
            Math.Min(MIN_SOUND_HEIGHT + (extra * SOUND_GROWTH), MAX_SOUND_HEIGHT),
            MUSIC_HEIGHT,
            VOICE_HEIGHT);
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
        }

        _editor = DataContext as VideoEditorViewModel;
        if (_editor != null)
        {
            _editor.Saved += OnSaved;
            _editor.CloseRequested += OnCloseRequested;
            _editor.PropertyChanged += OnEditorPropertyChanged;

            // The Changes panel starts open on a roomy window; the size it opens at decides until it is resized.
            _editor.FitChangesToWidth((Bounds.Width > 0 ? Bounds.Width : Width) >= COMPACT_WIDTH);
        }
    }

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        var (timeline, sound, music, voice) = LaneHeights(e.NewSize.Height);
        Timeline.Height = timeline;
        SoundLane.Waveform.Height = sound;
        MusicLane.Height = music;
        VoiceLane.Height = voice;
        Root.Classes.Set(COMPACT_CLASS, e.NewSize.Width < COMPACT_WIDTH);
        Root.Classes.Set(MEDIUM_CLASS, e.NewSize.Width < MEDIUM_WIDTH);
        _editor?.FitChangesToWidth(e.NewSize.Width >= COMPACT_WIDTH);
        FitToolsBesideTransport();
    }

    /// <summary>
    /// On a short window with Tools open, Tools runs down beside the transport so its pages have more room: the
    /// transport keeps to the picture's width, and its playback settings go to the lanes' header. Otherwise the
    /// transport spans the window, settings and all.
    /// </summary>
    private void FitToolsBesideTransport()
    {
        var height = Bounds.Height > 0 ? Bounds.Height : Height;
        var beside = _editor is { ShowChangesPanel: true } && height < TALL_TOOLS_HEIGHT;
        if (beside == _toolsBeside)
        {
            return;
        }

        _toolsBeside = beside;
        Root.Classes.Set(TOOLS_TALL_CLASS, beside);
        Grid.SetRowSpan(ChangesPanel, beside ? 3 : 2);
        Grid.SetColumnSpan(TransportBar, beside ? 1 : 2);
        TransportGrid.ColumnDefinitions = new ColumnDefinitions(beside ? BESIDE_TOOLS_TRANSPORT_COLUMNS : WIDE_TRANSPORT_COLUMNS);

        var (from, to) = beside ? (TransportSettingsHost, LaneSettingsHost) : (LaneSettingsHost, TransportSettingsHost);
        if (from.Children.Remove(PlaybackSettings))
        {
            to.Children.Add(PlaybackSettings);
        }
    }

    /// <summary>The save options fit the window: what does not fit scrolls inside it rather than running off its edge.</summary>
    private void OnSaveOptionsOpening(object? sender, EventArgs e)
    {
        var top = SaveOptionsButton.TranslatePoint(new Point(0, SaveOptionsButton.Bounds.Height), this)?.Y ?? 0;
        SaveOptionsScroller.MaxHeight = Math.Max(MIN_SAVE_OPTIONS_HEIGHT, Bounds.Height - top - SAVE_OPTIONS_BOTTOM_ROOM);
    }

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

        Timeline.SeekStarted -= OnSeekStarted;
        Timeline.SeekEnded -= OnSeekEnded;
        Timeline.TrimRequested -= OnTrimRequested;
        Timeline.PartClicked -= OnPartClicked;
        Timeline.JoinRequested -= OnJoinRequested;
        Timeline.PartMoveRequested -= OnPartMoveRequested;
        Timeline.MenuRequested -= OnLaneMenuRequested;
        VoiceLane.VoiceEdited -= OnVoiceEdited;
        SoundLane.Waveform.MenuRequested -= OnLaneMenuRequested;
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

    /// <summary>Something newly selected shows its card at the top of its page, scrolled into view.</summary>
    private void OnEditorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VideoEditorViewModel.ShowChangesPanel))
        {
            FitToolsBesideTransport();
        }

        if (e.PropertyName == nameof(VideoEditorViewModel.SelectedLookId) && _editor?.SelectedLookId != null)
        {
            TextPageScroller.Offset = default;
            PicturePageScroller.Offset = default;
        }
    }

    private void OnSaved(object? sender, EventArgs e)
    {
        _closeConfirmed = true;
        Close();
    }

    private void OnCloseRequested(object? sender, EventArgs e) => Close();

    private void OnSeekStarted(object? sender, EventArgs e) => _editor?.BeginSeek();

    private void OnSeekEnded(object? sender, EventArgs e) => _editor?.EndSeek();

    private void OnTrimRequested(object? sender, TrimRequestedEventArgs e) => _editor?.TrimEnds(e.Range.StartMs, e.Range.EndMs);

    private void OnPartClicked(object? sender, PartClickedEventArgs e) => _editor?.SelectPartAt(e.SourceMs);

    private void OnJoinRequested(object? sender, PartClickedEventArgs e) => _editor?.JoinAt(e.SourceMs);

    private void OnPartMoveRequested(object? sender, PartMoveRequestedEventArgs e) => _editor?.MovePartBefore(e.Part, e.Before);

    /// <summary>A voice-over dragged on its lane becomes one change, undoable like any other.</summary>
    private void OnVoiceEdited(object? sender, VoiceEditedEventArgs e)
    {
        switch (e.Kind)
        {
            case VoiceEdit.Move:
                _editor?.MoveVoice(e.After.Id, e.After.AtResultMs);
                break;

            case VoiceEdit.Trim:
                _editor?.TrimVoice(e.After.Id, e.After.AtResultMs, e.After.InResult.EndMs);
                break;

            case VoiceEdit.Volume:
                _editor?.SetVoiceVolume(e.After.Id, e.After.Volume);
                break;
        }
    }

    private void OnLaneMenuRequested(object? sender, PartClickedEventArgs e)
    {
        if (_editor is { HasRecording: true, IsSaving: false } editor)
        {
            editor.OpenMenuAt(e.SourceMs, e.ReachMs);
            _laneMenuArmed = true;
        }
    }

    /// <summary>Opens only for a lane, which has just said where; not for the header's buttons or the scroll bar.</summary>
    private void OnLaneMenuOpening(object? sender, CancelEventArgs e)
    {
        e.Cancel = !_laneMenuArmed;
        _laneMenuArmed = false;
    }

    private void OnCloseClick(object? sender, RoutedEventArgs e) => Close();

    /// <summary>A clip picked in the Add clip list: the list goes away while it is added.</summary>
    private void OnClipChosen(object? sender, RoutedEventArgs e) => AddClipButton.Flyout?.Hide();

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

    /// <summary>The words are on the picture: the popover has done its job.</summary>
    /// <summary>A speed picked: the drop-down closes, so the timeline shows the part played faster.</summary>
    /// <summary>A tool picked from the narrow window's Cut drop-down: the drop-down closes, as a menu would.</summary>
    /// <summary>Arrow or Box picked: the drop-down closes, so the picture is free to draw on.</summary>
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

        var command = MapKey(editor, e.Key, e.KeyModifiers);
        if (command != null)
        {
            e.Handled = true;
            if (command.CanExecute(null))
            {
                command.Execute(null);
            }

            return;
        }
    }

    private static ICommand? MapKey(VideoEditorViewModel editor, Key key, KeyModifiers modifiers) =>
        (key, modifiers) switch
        {
            (Key.Space, KeyModifiers.None) => editor.TogglePlayCommand,
            (Key.J, KeyModifiers.None) => editor.ShuttleBackCommand,
            (Key.K, KeyModifiers.None) => editor.ShuttleStopCommand,
            (Key.L, KeyModifiers.None) => editor.ShuttleForwardCommand,
            (Key.Home, KeyModifiers.None) => editor.GoToStartCommand,
            (Key.End, KeyModifiers.None) => editor.GoToEndCommand,
            (Key.M, KeyModifiers.None) => editor.ToggleMuteCommand,
            (Key.OemComma, KeyModifiers.Shift) => editor.SlowerCommand,
            (Key.OemPeriod, KeyModifiers.Shift) => editor.FasterCommand,
            (Key.I, KeyModifiers.None) => editor.MarkInCommand,
            (Key.O, KeyModifiers.None) => editor.MarkOutCommand,
            (Key.T, KeyModifiers.None) => editor.TrimToSelectionCommand,
            (Key.S, KeyModifiers.None) => editor.SplitAtPlayheadCommand,
            (Key.Z, KeyModifiers.None) => editor.ZoomToSelectionCommand,
            (Key.Delete, KeyModifiers.None) or (Key.Back, KeyModifiers.None) when editor.HasSelectedLook && !editor.HasSelection =>
                editor.RemoveSelectedLookCommand,
            (Key.Delete, KeyModifiers.None) or (Key.Back, KeyModifiers.None) => editor.CutSelectionCommand,
            (Key.Left, KeyModifiers.None) => editor.StepBackCommand,
            (Key.Right, KeyModifiers.None) => editor.StepForwardCommand,
            (Key.Left, KeyModifiers.Shift) => editor.JumpBackCommand,
            (Key.Right, KeyModifiers.Shift) => editor.JumpForwardCommand,
            (Key.Left, KeyModifiers.Control) or (Key.OemComma, KeyModifiers.None) => editor.PreviousEditPointCommand,
            (Key.Right, KeyModifiers.Control) or (Key.OemPeriod, KeyModifiers.None) => editor.NextEditPointCommand,
            (Key.OemPlus, KeyModifiers.None or KeyModifiers.Shift) or (Key.Add, KeyModifiers.None) => editor.ZoomInCommand,
            (Key.OemMinus, KeyModifiers.None) or (Key.Subtract, KeyModifiers.None) => editor.ZoomOutCommand,
            (Key.D0, KeyModifiers.None) or (Key.NumPad0, KeyModifiers.None) => editor.ZoomToFitCommand,
            _ => null
        };
}
