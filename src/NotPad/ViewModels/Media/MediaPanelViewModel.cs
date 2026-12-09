using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.Globalization;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sequence;
using NotPad.ViewModels.Timeline;

namespace NotPad.ViewModels.Media;

/// <summary>
/// The panel of things to add, as a major editor's media browser: the note's clips, music and voice-overs, text
/// styles, transitions and effects, as tiles to drag onto the timeline or add with "+", and the list of changes.
/// </summary>
/// <remarks>
/// A tile's "+" adds where it makes sense without a drop: a clip at the end, text, effects and a voice-over at the
/// playhead, a transition on the cut nearest it. Each is one undo step through the timeline's own drop.
/// </remarks>
internal sealed partial class MediaPanelViewModel : ObservableObject, IDisposable
{
    private const string CHANGES_TAB_FORMAT = "Changes ({0})";
    private const string CHANGES_TAB_EMPTY = "Changes";
    private const string IMPORT_CLIP_NAME = "Import…";
    private const string IMPORT_CLIP_DESCRIPTION = "A video or picture from your computer";
    private const string MUSIC_FILE_NAME = "Music file…";
    private const string MUSIC_FILE_DESCRIPTION = "Plays under the video from where you drop it, looping if it is short; drag its ends on the timeline to trim it";
    private const string VOICE_FILE_NAME = "Voice-over file…";
    private const string VOICE_FILE_DESCRIPTION = "A sound file spoken over the video from where you drop it";
    private const string RECORD_VOICE_NAME = "Record voice";
    private const string RECORD_VOICE_DESCRIPTION = "Talk over the video from the playhead while it plays";
    private const string TITLE_CARD_NAME = "Title card";
    private const string TITLE_CARD_DESCRIPTION = "A few seconds of words on their own before the video";
    private const string END_CARD_NAME = "End card";
    private const string END_CARD_DESCRIPTION = "A few seconds of words on their own after the video";
    private const string BLUR_NAME = "Blur area";
    private const string BLUR_DESCRIPTION = "Blurs an area you draw on the picture, such as a password";
    private const string BLACK_BOX_NAME = "Black box";
    private const string BLACK_BOX_DESCRIPTION = "Covers an area you draw on the picture with black";
    private const string ARROW_NAME = "Arrow";
    private const string ARROW_DESCRIPTION = "Points at something: drag from the tail to the tip on the picture";
    private const string BOX_NAME = "Box";
    private const string BOX_DESCRIPTION = "Rings something: drag a box round it on the picture";
    private const string ZOOM_NAME = "Zoom in";
    private const string ZOOM_DESCRIPTION = "A close-up on an area you draw on the picture";
    private const string ADD_AT_END_TIP = "Add at the end of the video";
    private const string ADD_AT_PLAYHEAD_TIP = "Add at the playhead";
    private const string ADD_MUSIC_TIP = "Add music under the whole video (or drag it onto the timeline)";
    private const string ADD_AT_CUT_TIP = "Put on the cut nearest the playhead";
    private const string ADD_CARD_TIP = "Add the card";
    internal const string TRACK_LOCKED_FORMAT = "The {0} track is locked: unlock it to add to it";

    /// <summary>Most clip pictures kept; past it the longest unused that no tile shows goes, so the cache never grows without end.</summary>
    internal const int MAX_THUMBNAILS = 64;

    private static readonly IReadOnlyList<EditorChoice<MediaTab>> _tabs =
    [
        new(MediaTab.Media, "Media", "The note's videos and pictures, and importing one"),
        new(MediaTab.Audio, "Audio", "Music and voice-overs"),
        new(MediaTab.Text, "Text", "Captions and cards"),
        new(MediaTab.Transitions, "Transitions", "How one part turns into the next"),
        new(MediaTab.Effects, "Effects", "Blur, black box, arrow, box and zoom"),
        new(MediaTab.Changes, "Changes", "Every change made; each can be taken away on its own"),
    ];

    private static readonly MediaAssetViewModel _importClip =
        new(MediaAssetKind.ImportClip, IMPORT_CLIP_NAME, IMPORT_CLIP_DESCRIPTION, null, SequenceTrackKind.Video, ADD_AT_END_TIP);

    private static readonly IReadOnlyList<MediaAssetViewModel> _effects =
    [
        new(MediaAssetKind.Blur, BLUR_NAME, BLUR_DESCRIPTION, null, SequenceTrackKind.Effects, ADD_AT_PLAYHEAD_TIP),
        new(MediaAssetKind.BlackBox, BLACK_BOX_NAME, BLACK_BOX_DESCRIPTION, null, SequenceTrackKind.Effects, ADD_AT_PLAYHEAD_TIP),
        new(MediaAssetKind.Arrow, ARROW_NAME, ARROW_DESCRIPTION, null, SequenceTrackKind.Effects, ADD_AT_PLAYHEAD_TIP),
        new(MediaAssetKind.Box, BOX_NAME, BOX_DESCRIPTION, null, SequenceTrackKind.Effects, ADD_AT_PLAYHEAD_TIP),
        new(MediaAssetKind.Zoom, ZOOM_NAME, ZOOM_DESCRIPTION, null, SequenceTrackKind.Effects, ADD_AT_PLAYHEAD_TIP),
    ];

    private readonly VideoEditorViewModel _editor;
    private readonly TimelineViewModel _timeline;

    /// <summary>
    /// Each clip's picture by its file, read once, and when it was last asked for; null while it is read or when it
    /// can't be. Bounded by <see cref="MAX_THUMBNAILS"/>, beyond the pictures tiles show.
    /// </summary>
    private readonly Dictionary<string, (Bitmap? Picture, long Used)> _thumbnails = [];
    private long _thumbnailClock;

    /// <summary>The music tile: per editor, as it shows the music in use.</summary>
    private readonly MediaAssetViewModel _musicFile =
        new(MediaAssetKind.MusicFile, MUSIC_FILE_NAME, MUSIC_FILE_DESCRIPTION, null, SequenceTrackKind.Music, ADD_MUSIC_TIP);
    private bool _clipsLoaded;
    private bool _disposed;

    public MediaPanelViewModel(VideoEditorViewModel editor, TimelineViewModel timeline)
    {
        _editor = editor;
        _timeline = timeline;
        TextStyles =
        [
            .. editor.CaptionStyleChoices.Select(style => new MediaAssetViewModel(
                MediaAssetKind.TextStyle, style.Label, style.Description, style.Value, SequenceTrackKind.Text, ADD_AT_PLAYHEAD_TIP)),
            new(MediaAssetKind.TitleCard, TITLE_CARD_NAME, TITLE_CARD_DESCRIPTION, null, SequenceTrackKind.Text, ADD_CARD_TIP),
            new(MediaAssetKind.EndCard, END_CARD_NAME, END_CARD_DESCRIPTION, null, SequenceTrackKind.Text, ADD_CARD_TIP),
        ];
        Transitions =
        [
            .. editor.TransitionChoices.Where(choice => choice.Value != TransitionKind.None).Select(choice => new MediaAssetViewModel(
                MediaAssetKind.Transition, choice.Label, choice.Description, choice.Value, SequenceTrackKind.Video, ADD_AT_CUT_TIP)),
        ];
        AudioAssets =
        [
            _musicFile,
            new(MediaAssetKind.VoiceFile, VOICE_FILE_NAME, VOICE_FILE_DESCRIPTION, null, SequenceTrackKind.Voice, ADD_AT_PLAYHEAD_TIP),
            new(MediaAssetKind.RecordVoice, RECORD_VOICE_NAME, RECORD_VOICE_DESCRIPTION, null, SequenceTrackKind.Voice, ADD_AT_PLAYHEAD_TIP),
        ];
        _musicFile.Peaks = editor.MusicPeaks;
        Clips = [_importClip, .. editor.ClipChoices.Select(ClipTile)];
        editor.ClipChoices.CollectionChanged += OnClipChoicesChanged;
        editor.PropertyChanged += OnEditorChanged;
    }

    /// <summary>Media, Audio, Text, Transitions, Effects and Changes.</summary>
    public IReadOnlyList<EditorChoice<MediaTab>> Tabs => _tabs;

    /// <summary>The page showing; Media to start with.</summary>
    [ObservableProperty]
    public partial MediaTab SelectedTab { get; set; }

    /// <summary>The page showing, as a choice for the rail; picking one shows it.</summary>
    public EditorChoice<MediaTab> SelectedTabChoice
    {
        get => _tabs.First(tab => tab.Value == SelectedTab);
        set
        {
            if (value != null)
            {
                SelectedTab = value.Value;
            }
        }
    }

    /// <summary>The tiles of the page showing; none on Changes, which lists the changes instead.</summary>
    public IReadOnlyList<MediaAssetViewModel> CurrentAssets => AssetsOf(SelectedTab);

    /// <summary>True on the Changes page.</summary>
    public bool IsChangesTab => SelectedTab == MediaTab.Changes;

    /// <summary>True on the Media page, which says while a clip is being added.</summary>
    public bool IsMediaTab => SelectedTab == MediaTab.Media;

    /// <summary>True on the Audio page, which shows the microphone while a voice is recorded.</summary>
    public bool IsAudioTab => SelectedTab == MediaTab.Audio;

    /// <summary>True while a page is open as a flyout from the narrow window's rail.</summary>
    [ObservableProperty]
    public partial bool IsFlyoutOpen { get; set; }

    /// <summary>
    /// Importing a file, then the note's videos and pictures: kept in step with the editor's clips one at a time, so the
    /// tiles already shown stay as they are while more load.
    /// </summary>
    public ObservableCollection<MediaAssetViewModel> Clips { get; }

    /// <summary>A music file, a voice-over file and recording a voice-over.</summary>
    public IReadOnlyList<MediaAssetViewModel> AudioAssets { get; }

    /// <summary>The caption styles, then the title and end cards.</summary>
    public IReadOnlyList<MediaAssetViewModel> TextStyles { get; }

    /// <summary>Every kind of transition.</summary>
    public IReadOnlyList<MediaAssetViewModel> Transitions { get; }

    /// <summary>Blur, black box, arrow, box and zoom.</summary>
    public IReadOnlyList<MediaAssetViewModel> Effects => _effects;

    /// <summary>"Changes (3)": the Changes tab's name, with how many there are.</summary>
    public string ChangesTabText => _editor.Changes.Count == 0
        ? CHANGES_TAB_EMPTY
        : string.Format(CultureInfo.CurrentCulture, CHANGES_TAB_FORMAT, _editor.Changes.Count);

    /// <summary>The assets of <paramref name="tab"/>; none for Changes.</summary>
    public IReadOnlyList<MediaAssetViewModel> AssetsOf(MediaTab tab) => tab switch
    {
        MediaTab.Media => Clips,
        MediaTab.Audio => AudioAssets,
        MediaTab.Text => TextStyles,
        MediaTab.Transitions => Transitions,
        MediaTab.Effects => Effects,
        _ => []
    };

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        foreach (var (picture, _) in _thumbnails.Values)
        {
            picture?.Dispose();
        }

        _thumbnails.Clear();
        _editor.ClipChoices.CollectionChanged -= OnClipChoicesChanged;
        _editor.PropertyChanged -= OnEditorChanged;
    }

    /// <summary>
    /// A tile's "+": a clip at the end, music under the whole video, text, effects and voice-overs at the playhead, a
    /// transition on the cut nearest the playhead, a card where cards go.
    /// </summary>
    [RelayCommand]
    private Task<bool> AddAsync(MediaAssetViewModel? asset)
    {
        if (asset == null)
        {
            return Task.FromResult(false);
        }

        if (_timeline.TrackOf(asset.Target) is { IsLocked: true } track)
        {
            _editor.ShowToast(string.Format(CultureInfo.CurrentCulture, TRACK_LOCKED_FORMAT, track.Name));
            return Task.FromResult(false);
        }

        var at = asset.Kind switch
        {
            MediaAssetKind.Clip or MediaAssetKind.ImportClip => _timeline.Layout.DurationMs,
            MediaAssetKind.MusicFile => 0,
            _ => _timeline.PlayheadMs
        };
        return _timeline.DropAssetAsync(asset, asset.Target, at);
    }

    /// <summary>
    /// A tile dropped on the player, as in CapCut: what "+" does, except that a clip goes in at the playhead (between the
    /// clips there) rather than at the end.
    /// </summary>
    internal Task<bool> DropOnPlayerAsync(MediaAssetViewModel asset) =>
        asset.Kind is MediaAssetKind.Clip or MediaAssetKind.ImportClip
            ? _timeline.DropAssetAsync(asset, asset.Target, _timeline.PlayheadMs)
            : AddAsync(asset);

    /// <summary>Shows <paramref name="tab"/>; the first time Media shows, the note's clips are looked for.</summary>
    [RelayCommand]
    private void ShowTab(MediaTab tab) => SelectedTab = tab;

    /// <summary>Looks for the note's videos and pictures, once: when the Media page first shows.</summary>
    [RelayCommand]
    private Task LoadClipsAsync()
    {
        if (_clipsLoaded)
        {
            return Task.CompletedTask;
        }

        _clipsLoaded = true;
        return _editor.LoadClipChoicesCommand.ExecuteAsync(null);
    }

    /// <summary>The × on a flyout's header: the narrow window's rail is left on its own again.</summary>
    [RelayCommand]
    private void CloseFlyout() => IsFlyoutOpen = false;

    partial void OnSelectedTabChanged(MediaTab value)
    {
        OnPropertyChanged(nameof(SelectedTabChoice));
        OnPropertyChanged(nameof(CurrentAssets));
        OnPropertyChanged(nameof(IsChangesTab));
        OnPropertyChanged(nameof(IsMediaTab));
        OnPropertyChanged(nameof(IsAudioTab));
        if (value == MediaTab.Media)
        {
            _ = LoadClipsCommand.ExecuteAsync(null);
        }
    }

    private MediaAssetViewModel ClipTile(ClipChoiceItem item) =>
        WithThumbnail(new MediaAssetViewModel(MediaAssetKind.Clip, item.Name, item.Detail, item, SequenceTrackKind.Video, ADD_AT_END_TIP));

    /// <summary><paramref name="asset"/> with its clip's picture: kept from before, or read once in the background.</summary>
    private MediaAssetViewModel WithThumbnail(MediaAssetViewModel asset)
    {
        if (asset.Payload is not ClipChoiceItem { Choice: var choice })
        {
            return asset;
        }

        if (_thumbnails.TryGetValue(choice.Path, out var known))
        {
            asset.Thumbnail = known.Picture;
            _thumbnails[choice.Path] = known with { Used = ++_thumbnailClock };
        }
        else
        {
            _thumbnails[choice.Path] = (null, ++_thumbnailClock);
            _ = LoadThumbnailAsync(choice);
        }

        return asset;
    }

    private async Task LoadThumbnailAsync(ClipChoice choice)
    {
        var picture = await _editor.ClipThumbnailAsync(choice);
        if (_disposed || !_thumbnails.TryGetValue(choice.Path, out var entry))
        {
            // Closed, or let go of while it was read: no tile is waiting for it.
            picture?.Dispose();
            return;
        }

        _thumbnails[choice.Path] = entry with { Picture = picture };
        foreach (var asset in Clips.Where(asset => asset.Payload is ClipChoiceItem item && item.Choice.Path == choice.Path))
        {
            asset.Thumbnail = picture;
        }

        TrimThumbnails(choice.Path);
    }

    /// <summary>
    /// Lets go of the pictures used longest ago while more than <see cref="MAX_THUMBNAILS"/> are kept; one a tile shows
    /// (or is still being read for one), and <paramref name="justRead"/>, stay, so a picture on screen is never disposed under it.
    /// </summary>
    private void TrimThumbnails(string justRead)
    {
        if (_thumbnails.Count <= MAX_THUMBNAILS)
        {
            return;
        }

        HashSet<string> shown = [justRead, .. Clips.Select(asset => asset.Payload).OfType<ClipChoiceItem>().Select(item => item.Choice.Path)];
        var spare = _thumbnails
            .Where(pair => !shown.Contains(pair.Key))
            .OrderBy(pair => pair.Value.Used)
            .Take(_thumbnails.Count - MAX_THUMBNAILS)
            .ToList();
        foreach (var (path, (picture, _)) in spare)
        {
            _thumbnails.Remove(path);
            picture?.Dispose();
        }
    }

    /// <summary>How many clip pictures are kept now; for tests.</summary>
    internal int KeptThumbnails => _thumbnails.Count;

    /// <summary>The editor's clips changed: the tiles follow, one tile for each clip added or taken away; the import tile stays first.</summary>
    private void OnClipChoicesChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        switch (e.Action)
        {
            case NotifyCollectionChangedAction.Add when e.NewItems != null:
                for (var index = 0; index < e.NewItems.Count; index++)
                {
                    Clips.Insert(e.NewStartingIndex + 1 + index, ClipTile((ClipChoiceItem)e.NewItems[index]!));
                }

                break;
            case NotifyCollectionChangedAction.Remove when e.OldItems != null:
                for (var index = 0; index < e.OldItems.Count; index++)
                {
                    Clips.RemoveAt(e.OldStartingIndex + 1);
                }

                break;
            default:
                while (Clips.Count > 1)
                {
                    Clips.RemoveAt(Clips.Count - 1);
                }

                foreach (var item in _editor.ClipChoices)
                {
                    Clips.Add(ClipTile(item));
                }

                break;
        }
    }

    private void OnEditorChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(VideoEditorViewModel.Changes))
        {
            OnPropertyChanged(nameof(ChangesTabText));
        }
        else if (e.PropertyName == nameof(VideoEditorViewModel.MusicPeaks))
        {
            _musicFile.Peaks = _editor.MusicPeaks;
        }
    }
}
