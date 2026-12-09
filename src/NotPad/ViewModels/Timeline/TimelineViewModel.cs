using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;

namespace NotPad.ViewModels.Timeline;

/// <summary>
/// The editor's timeline as major editors have it: tracks of clips in result time (cut material is gone and V1 closes
/// up), a playhead, the Select and Razor tools, snapping and linking, and every gesture made on it turned into one undo
/// step on the edit through the editor's own edit paths.
/// </summary>
/// <remarks>
/// The edit stays in source time and stays the one truth: <see cref="Layout"/> is worked out again from it on every
/// change (<see cref="SequenceLayout.Build"/>), never kept alongside it. The tracks are made once; their clips keep
/// their objects across an edit that leaves them alone, so a view bound to them carries on.
/// </remarks>
internal sealed partial class TimelineViewModel : ObservableObject, IDisposable
{
    /// <summary>How near, in pixels, a dragged moment has to come to a snap point to land on it.</summary>
    internal const double SNAP_REACH_PIXELS = 8;

    private readonly VideoEditorViewModel _editor;
    private readonly Dictionary<SequenceTrackKind, TimelineTrackViewModel> _tracks;
    private IReadOnlyList<TimeRange> _quiet = [];
    private bool _disposed;

    public TimelineViewModel(VideoEditorViewModel editor)
    {
        _editor = editor;
        _tracks = Enum.GetValues<SequenceTrackKind>().ToDictionary(kind => kind, kind => new TimelineTrackViewModel(kind));
        Tracks = [.. Enum.GetValues<SequenceTrackKind>().Select(kind => _tracks[kind])];
        foreach (var track in Tracks)
        {
            track.PropertyChanged += OnTrackChanged;
            track.SilenceRequested += OnSilenceRequested;
        }

        editor.PropertyChanged += OnEditorChanged;
        Viewport.Changed += OnViewportChanged;
        Rebuild();
    }

    /// <summary>Raised after every new layout, once the tracks' clips are up to date; the timeline redraws on it.</summary>
    public event EventHandler? LayoutChanged;

    /// <summary>Raised when a clip asks for its properties (a double-click): the Inspector opens, as a drawer on a narrow window.</summary>
    public event EventHandler? InspectorRequested;

    /// <summary>The edit laid out as tracks and clips in result time.</summary>
    public SequenceLayout Layout { get; private set; } = SequenceLayout.Empty;

    /// <summary>V3 Text, V2 Effects, V1 Video, A1 Recording sound, A2 Music, A3 Voice-over, top to bottom.</summary>
    public IReadOnlyList<TimelineTrackViewModel> Tracks { get; }

    /// <summary>The stretch of the result the tracks show: zoomed and scrolled, in result time.</summary>
    public TimelineViewport Viewport { get; } = new();

    /// <summary>What a click on a clip does: select it, or split V1 there.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRazor))]
    public partial TimelineTool Tool { get; set; }

    /// <summary>True while dragged moments snap to cuts, clip edges and the playhead (N); on to start with.</summary>
    [ObservableProperty]
    public partial bool IsSnapping { get; set; } = true;

    /// <summary>
    /// True while the voice-overs keep in step with the picture: removing, trimming or moving a V1 clip moves the voices
    /// spoken over what comes after it, in the same undo step. On to start with.
    /// </summary>
    [ObservableProperty]
    public partial bool IsLinked { get; set; } = true;

    /// <summary>
    /// True while the window is short and the tracks are drawn compact, so the video and its sound both show without
    /// scrolling; set by the window, which knows its size.
    /// </summary>
    [ObservableProperty]
    public partial bool IsCompactTracks { get; set; }

    /// <summary>
    /// How much taller than usual the tracks are drawn, so they fill a tall timeline rather than leave it half empty; 1
    /// on a short window. Set by the window, which knows how much room there is.
    /// </summary>
    [ObservableProperty]
    public partial double TrackGrowth { get; set; } = 1;

    /// <summary>The clip selected, or null.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteCommand), nameof(RippleDeleteCommand), nameof(DuplicateCommand))]
    public partial TimelineClipViewModel? SelectedClip { get; set; }

    /// <summary>The cut between two V1 clips selected (to change or take away its transition), or null.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteCommand))]
    public partial SequenceCut? SelectedCut { get; set; }

    /// <summary>The frame's aim selected (a diamond on V1), or null.</summary>
    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DeleteCommand))]
    public partial Guid? SelectedKeyframeId { get; set; }

    public bool IsRazor => Tool == TimelineTool.Razor;

    /// <summary>The playhead, in result milliseconds.</summary>
    public double PlayheadMs => _editor.PlayheadResultMs;

    /// <summary>The markers on the ruler, in result time; one on a moment that was cut is not shown.</summary>
    public IReadOnlyList<TimelineMarkerViewModel> Markers { get; private set; } = [];

    /// <summary>
    /// How far the timeline is zoomed in, from 0 (the whole video) to 1 (the closest it goes), evenly in steps of
    /// doubling, for the zoom slider; set, it zooms about the playhead.
    /// </summary>
    public double ZoomLevel
    {
        get
        {
            var duration = Viewport.DurationMs;
            return duration <= TimelineViewport.MIN_VISIBLE_MS || Viewport.LengthMs <= 0
                ? 0
                : Math.Clamp(Math.Log(duration / Viewport.LengthMs) / Math.Log(duration / TimelineViewport.MIN_VISIBLE_MS), 0, 1);
        }

        set
        {
            var duration = Viewport.DurationMs;
            if (duration <= TimelineViewport.MIN_VISIBLE_MS || !double.IsFinite(value) || Math.Abs(value - ZoomLevel) < 0.001)
            {
                return;
            }

            var length = duration / Math.Pow(duration / TimelineViewport.MIN_VISIBLE_MS, Math.Clamp(value, 0, 1));
            Viewport.ZoomBy(Viewport.LengthMs / length, ZoomAnchorMs());
        }
    }

    /// <summary>The editor the timeline edits.</summary>
    internal VideoEditorViewModel Editor => _editor;

    /// <summary>The track of <paramref name="kind"/>.</summary>
    public TimelineTrackViewModel TrackOf(SequenceTrackKind kind) => _tracks[kind];

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _editor.PropertyChanged -= OnEditorChanged;
        Viewport.Changed -= OnViewportChanged;
        foreach (var track in Tracks)
        {
            track.PropertyChanged -= OnTrackChanged;
            track.SilenceRequested -= OnSilenceRequested;
        }
    }

    /// <summary>V: clicks select clips.</summary>
    [RelayCommand]
    private void SelectTool() => Tool = TimelineTool.Select;

    /// <summary>B: a click on a V1 clip splits it there.</summary>
    [RelayCommand]
    private void RazorTool() => Tool = TimelineTool.Razor;

    /// <summary>
    /// S: splits the selected caption, hidden area or drawing at the playhead when it is over it, as CapCut splits the
    /// selected clip; otherwise the V1 clip under the playhead (not on a locked V1).
    /// </summary>
    [RelayCommand]
    private void Split()
    {
        if (SelectedClip is { Item.Track: SequenceTrackKind.Text or SequenceTrackKind.Effects } look && !look.Track.IsLocked && !_editor.IsSaving
            && _editor.SplitLook(look.Id, (long)_editor.PositionMs))
        {
            return;
        }

        if (!TrackOf(SequenceTrackKind.Video).IsLocked && _editor.SplitAtPlayheadCommand.CanExecute(null))
        {
            _editor.SplitAtPlayheadCommand.Execute(null);
        }
    }

    /// <summary>M: a marker on the ruler at the playhead.</summary>
    [RelayCommand]
    private void AddMarker() => _editor.AddMarkerCommand.Execute(null);

    /// <summary>Takes a marker off the ruler.</summary>
    [RelayCommand]
    private void RemoveMarker(TimelineMarkerViewModel? marker)
    {
        if (marker != null)
        {
            _editor.RemoveMarker(marker.Id);
        }
    }

    /// <summary>The marker within <paramref name="reachMs"/> of <paramref name="resultMs"/>, the nearest, or null.</summary>
    public TimelineMarkerViewModel? MarkerNear(double resultMs, double reachMs) =>
        Markers.Where(marker => Math.Abs(marker.AtResultMs - resultMs) <= reachMs).MinBy(marker => Math.Abs(marker.AtResultMs - resultMs));

    /// <summary>N: snapping on or off.</summary>
    [RelayCommand]
    private void ToggleSnap() => IsSnapping = !IsSnapping;

    /// <summary>Voice-overs keeping in step with the picture, on or off.</summary>
    [RelayCommand]
    private void ToggleLink() => IsLinked = !IsLinked;

    [RelayCommand(CanExecute = nameof(CanZoomIn))]
    private void ZoomIn() => Viewport.ZoomBy(TimelineViewport.ZOOM_STEP, ZoomAnchorMs());

    [RelayCommand(CanExecute = nameof(IsZoomed))]
    private void ZoomOut() => Viewport.ZoomBy(1 / TimelineViewport.ZOOM_STEP, ZoomAnchorMs());

    [RelayCommand(CanExecute = nameof(IsZoomed))]
    private void ZoomToFit() => Viewport.Fit();

    /// <summary>A double-click on a clip: selects it and opens the Inspector on it.</summary>
    [RelayCommand]
    private void OpenInInspector(TimelineClipViewModel? clip)
    {
        if (clip != null)
        {
            Select(clip);
        }

        InspectorRequested?.Invoke(this, EventArgs.Empty);
    }

    private bool CanZoomIn() => Viewport.CanZoomIn;

    private bool IsZoomed() => Viewport.IsZoomed;

    /// <summary>The buttons zoom about the playhead when it is in sight, so it stays put; otherwise about the middle.</summary>
    private double ZoomAnchorMs() =>
        PlayheadMs >= Viewport.StartMs && PlayheadMs <= Viewport.EndMs ? PlayheadMs : Viewport.StartMs + (Viewport.LengthMs / 2);

    /// <summary>Lays the edit out again and brings the tracks, the viewport and the selection up to date.</summary>
    private void Rebuild()
    {
        var edits = _editor.Edits;
        _quiet = _editor.QuietRanges;
        Layout = edits == null ? SequenceLayout.Empty : SequenceLayout.Build(edits, new SequenceLayoutOptions(_editor.RecordingName, _quiet));
        foreach (var track in Tracks)
        {
            track.Update(Layout.ItemsOn(track.Kind), Layout.RowsOn(track.Kind));
            var flag = VideoEditorViewModel.FlagOf(track.Kind);
            track.ShowSilenced(edits != null && flag != SequenceTrack.None && edits.Silenced.HasFlag(flag));
        }

        // A marker on a moment cut away stays in sight, at the cut, so it can still be found and removed.
        Markers = edits == null ? [] : [.. edits.Markers
            .Select(marker => edits.ToResultMsAtCut(marker.AtMs) is { } at
                ? new TimelineMarkerViewModel(marker.Id, at, marker.Name, edits.ToResultMs(marker.AtMs) == null)
                : null)
            .OfType<TimelineMarkerViewModel>()];
        OnPropertyChanged(nameof(Markers));

        if (Viewport.DurationMs <= 0)
        {
            Viewport.Reset(Layout.DurationMs);
        }
        else if (Math.Abs(Viewport.DurationMs - Layout.DurationMs) > 0.5)
        {
            Viewport.Rebase(Layout.DurationMs);
        }

        OnPropertyChanged(nameof(Layout));
        ResolveSelection();
        OnViewportChanged(this, EventArgs.Empty);
        LayoutChanged?.Invoke(this, EventArgs.Empty);
    }

    private void OnEditorChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(VideoEditorViewModel.Edits):
                Rebuild();
                break;
            case nameof(VideoEditorViewModel.QuietRanges) when !_editor.QuietRanges.SequenceEqual(_quiet):
                Rebuild();
                break;
            case nameof(VideoEditorViewModel.PlayheadResultMs):
                OnPropertyChanged(nameof(PlayheadMs));
                Viewport.Reveal(PlayheadMs, _editor.IsPlaying);
                break;
            case nameof(VideoEditorViewModel.SelectedPart):
            case nameof(VideoEditorViewModel.SelectedLookId):
            case nameof(VideoEditorViewModel.SelectedVoiceId):
            case nameof(VideoEditorViewModel.IsMusicSelected):
                FollowEditorSelection();
                break;
            case nameof(VideoEditorViewModel.SelectedJoin):
                FollowEditorJoin();
                break;
        }
    }

    /// <summary>Zoomed or scrolled: the zoom buttons and the slider follow.</summary>
    private void OnViewportChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(ZoomLevel));
        ZoomInCommand.NotifyCanExecuteChanged();
        ZoomOutCommand.NotifyCanExecuteChanged();
        ZoomToFitCommand.NotifyCanExecuteChanged();
    }

    private void OnTrackChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(TimelineTrackViewModel.IsLocked) || sender is not TimelineTrackViewModel changed)
        {
            return;
        }

        DeleteCommand.NotifyCanExecuteChanged();
        _editor.TrimToSelectionCommand.NotifyCanExecuteChanged();
        _editor.OnTrackLockChanged(changed);

        // A clip, cut or aim on a track just locked lets go of its selection: it can't be changed until unlocked.
        if (sender is TimelineTrackViewModel { IsLocked: true } track
            && (SelectedClip?.Track == track
                || (track.Kind == SequenceTrackKind.Video && (SelectedCut != null || SelectedKeyframeId != null))
                || (_editor.SelectedLookId is { } look && track.Find(look) != null)))
        {
            Select(null);
        }
    }

    private void OnSilenceRequested(object? sender, bool silenced)
    {
        if (sender is TimelineTrackViewModel track)
        {
            _editor.SetTrackSilenced(track.Kind, silenced);
        }
    }

    private void RaiseCommandsChanged()
    {
        DeleteCommand.NotifyCanExecuteChanged();
        RippleDeleteCommand.NotifyCanExecuteChanged();
        DuplicateCommand.NotifyCanExecuteChanged();
    }
}
