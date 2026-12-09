using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Sound;
using NotPad.Services;

namespace NotPad.ViewModels;

/// <summary>
/// The music: a song from an audio or video file under the result, from the start to the end until it is moved or
/// trimmed on the timeline, looped or cut to its length, at its own volume, faded in and out, and lowered while someone
/// talks. Heard while playing, drawn on its own lane, saved
/// with the video, listed in Changes and undone like any edit.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    internal const string ADD_MUSIC_TITLE = "Add music";
    internal const string MUSIC_VOLUME_TITLE = "Music volume";
    internal const string MUSIC_DUCKING_TITLE = "Lower the music while someone talks";
    internal const string MUSIC_FADE_IN_TITLE = "Music fades in";
    internal const string MUSIC_FADE_OUT_TITLE = "Music fades out";
    internal const string MOVE_MUSIC_TITLE = "Move the music";
    internal const string TRIM_MUSIC_TITLE = "Trim the music";
    internal const string WHOLE_VIDEO_MUSIC_TITLE = "Music under the whole video";
    internal const string MUSIC_CHANGE_FORMAT = "Music: {0}";
    internal const string MUSIC_UNREADABLE_MESSAGE = "That file could not be read as music.";
    private const string PICK_MUSIC_TITLE = "Add music";
    private const string MUSIC_LOOPS_FORMAT = "{0} long, played {1} times to fill {2}";
    private const string MUSIC_FITS_FORMAT = "{0} long; the first {1} plays";
    private const string MUSIC_DETAIL_FORMAT = "Whole video · {0}%{1}";
    private const string PLACED_MUSIC_DETAIL_FORMAT = "{2} to {3} · {0}%{1}";
    private const string PLACED_MUSIC_FORMAT = "Plays from {0} to {1} of the video; drag it on the timeline to move it, or its ends to trim it";
    private const string MUSIC_DUCKED_SUFFIX = " · lowered under speech";
    private const string NO_MUSIC_TEXT = "No music yet. Add a song from an audio or video file; it plays under the whole video until you move or trim it.";
    private const string ADD_MUSIC_TIP = "Pick an audio or video file to play under the video";
    private const string MUSIC_NEEDS_MP4_TIP = "Music needs ffmpeg and a kept edit; this recording can't have any";
    private const string REMOVE_MUSIC_TIP = "Take the music away";
    private const double MUSIC_PERCENT = 100;

    private string? _musicPeaksPath;

    /// <summary>The music file's waveform for its lane; null while read, or with no music.</summary>
    [ObservableProperty]
    public partial AudioPeaks? MusicPeaks { get; set; }

    /// <summary>True while the music is selected on the timeline.</summary>
    [ObservableProperty]
    public partial bool IsMusicSelected { get; set; }

    /// <summary>
    /// True when music can be added, not saving: to an MP4, or to a .nxrec whose edit is kept, which then plays and
    /// saves as a video (the recording made an MP4 with the music under it).
    /// </summary>
    public bool CanAddMusic => !IsSaving && Edits != null && (_streamSource != null || CanGiveRecordingMusic);

    public string AddMusicToolTip => !CanAddMusic && Edits != null && !IsSaving ? MUSIC_NEEDS_MP4_TIP : ADD_MUSIC_TIP;

    /// <summary>A .nxrec can have music once it plays from the working video, which needs a kept edit.</summary>
    private bool CanGiveRecordingMusic => !RecordingEditService.NeedsFfmpeg(_source) && _edits.KeepsEdits;

    /// <summary>The ffmpeg to read music with: the playing video's, or for a .nxrec the one the app would use.</summary>
    private string? MusicFfmpeg => _streamSource?.FfmpegPath ?? (CanGiveRecordingMusic ? Mp4Exporter.FindFfmpeg() : null);

    public bool HasMusic => Edits?.Music != null;

    /// <summary>True once the music was moved or trimmed on the timeline, so it can be put back under the whole video.</summary>
    public bool IsMusicPlaced => Edits?.Music?.IsPlacedOrTrimmed == true;

    /// <summary>The music's file name, or nothing.</summary>
    public string MusicName => Edits?.Music?.Name ?? string.Empty;

    /// <summary>How the music fills the result: "0:20 long, played 3 times to fill 0:55", or what to do without any.</summary>
    public string MusicSummaryText
    {
        get
        {
            if (Edits is not { Music: { } music } edits)
            {
                return NO_MUSIC_TEXT;
            }

            var result = edits.ResultDurationMs;
            if (music.IsPlacedOrTrimmed)
            {
                return string.Format(
                    CultureInfo.CurrentCulture, PLACED_MUSIC_FORMAT, FormatLength(music.StartIn(result)), FormatLength(music.EndIn(result)));
            }

            return music.LoopsFor(result)
                ? string.Format(
                    CultureInfo.CurrentCulture, MUSIC_LOOPS_FORMAT, FormatLength(music.LengthMs), Math.Ceiling(result / (double)music.LengthMs), FormatLength(result))
                : string.Format(CultureInfo.CurrentCulture, MUSIC_FITS_FORMAT, FormatLength(music.LengthMs), FormatLength(result));
        }
    }

    /// <summary>The music's volume as a percentage (0 to 100); dragging the slider sets it, one undo step per drag.</summary>
    public double MusicVolumePercent
    {
        get => Math.Round((Edits?.Music?.ClampedVolume ?? BackgroundMusic.DEFAULT_VOLUME) * MUSIC_PERCENT);
        set
        {
            if (Edits?.Music is not { } music || IsSaving || Math.Abs(value - MusicVolumePercent) < 0.5)
            {
                return;
            }

            var volume = Math.Clamp(value / MUSIC_PERCENT, 0, BackgroundMusic.MAX_VOLUME);
            Apply(MUSIC_VOLUME_TITLE, edits => edits.WithMusic(music with { Volume = volume }), mergeWithLast: true);
        }
    }

    /// <summary>"40%" beside the music's slider.</summary>
    public string MusicVolumeText => string.Format(CultureInfo.CurrentCulture, PERCENT_FORMAT, MusicVolumePercent);

    /// <summary>Lower the music while the recording's own sound is heard.</summary>
    public bool MusicLowersUnderSpeech
    {
        get => Edits?.Music?.LowerUnderSpeech ?? true;
        set => ChangeMusic(MUSIC_DUCKING_TITLE, music => music with { LowerUnderSpeech = value });
    }

    /// <summary>The music comes in gently at the start.</summary>
    public bool MusicFadesIn
    {
        get => Edits?.Music?.FadeInMs > 0;
        set => ChangeMusic(MUSIC_FADE_IN_TITLE, music => music with { FadeInMs = value ? BackgroundMusic.DEFAULT_FADE_MS : 0 });
    }

    /// <summary>The music goes gently at the end.</summary>
    public bool MusicFadesOut
    {
        get => Edits?.Music?.FadeOutMs > 0;
        set => ChangeMusic(MUSIC_FADE_OUT_TITLE, music => music with { FadeOutMs = value ? BackgroundMusic.DEFAULT_FADE_MS : 0 });
    }

    /// <summary>Asks for an audio or video file and puts its sound under the whole video.</summary>
    [RelayCommand(CanExecute = nameof(CanAddMusic))]
    private async Task AddMusicAsync()
    {
        var paths = await Dialogs.OpenFilesAsync(PICK_MUSIC_TITLE, allowMultiple: false, FilePickerFilters.MusicFiles);
        if (paths.Count > 0)
        {
            await AddMusicFromFileAsync(paths[0]);
        }
    }

    /// <summary>Puts moved or trimmed music back under the whole video, from the start of the song.</summary>
    [RelayCommand]
    private void PlayMusicUnderWholeVideo() =>
        ChangeMusic(WHOLE_VIDEO_MUSIC_TITLE, music => music with { AtResultMs = 0, FromMs = 0, PlayMs = 0 });

    /// <summary>Takes the music away; Undo brings it back.</summary>
    [RelayCommand(CanExecute = nameof(HasMusic))]
    private void RemoveMusic()
    {
        if (Edits?.Music is { } music)
        {
            Apply(Removing(MusicTitle(music)), edits => edits.WithMusic(null));
        }
    }

    /// <summary>
    /// Puts <paramref name="path"/>'s sound under the video, after checking it has some and how long it plays: from
    /// <paramref name="atResultMs"/> of the result when given (where it was dropped), else where the last song started.
    /// </summary>
    internal async Task<bool> AddMusicFromFileAsync(string path, long? atResultMs = null)
    {
        if (!CanAddMusic || MusicFfmpeg is not { } ffmpeg)
        {
            ErrorText = CanAddMusic ? RecordingEditService.NO_FFMPEG_MESSAGE : string.Empty;
            return false;
        }

        var info = await Mp4Probe.ProbeSoundAsync(ffmpeg, path, Log, _lifetime.Token);
        var problem = !info.HasAudio ? BackgroundMusic.NO_SOUND_MESSAGE
            : info.DurationMs is not { } length ? MUSIC_UNREADABLE_MESSAGE
            : length < BackgroundMusic.MIN_LENGTH_MS ? BackgroundMusic.TOO_SHORT_MESSAGE
            : null;
        if (problem != null || _disposed)
        {
            ErrorText = problem ?? string.Empty;
            return false;
        }

        // Keeps the choices of music already added, so trying another song does not undo the volume set for the last.
        var previous = Edits?.Music;
        BackgroundMusic music = new(path, Path.GetFileName(path), info.DurationMs!.Value)
        {
            Volume = previous?.Volume ?? BackgroundMusic.DEFAULT_VOLUME,
            LowerUnderSpeech = previous?.LowerUnderSpeech ?? true,
            FadeInMs = previous?.FadeInMs ?? BackgroundMusic.DEFAULT_FADE_MS,
            FadeOutMs = previous?.FadeOutMs ?? BackgroundMusic.DEFAULT_FADE_MS,
            AtResultMs = Math.Max(0, atResultMs ?? previous?.AtResultMs ?? 0),
        };
        return Apply(ADD_MUSIC_TITLE, edits => edits.WithMusic(music.MovedTo(music.AtResultMs, edits.ResultDurationMs)));
    }

    /// <summary>Asks for an audio or video file and puts its sound under the video from <paramref name="atResultMs"/>: music dropped on A2.</summary>
    internal async Task<bool> AddMusicAtAsync(long atResultMs)
    {
        if (!CanAddMusic)
        {
            return false;
        }

        var paths = await Dialogs.OpenFilesAsync(PICK_MUSIC_TITLE, allowMultiple: false, FilePickerFilters.MusicFiles);
        return paths.Count > 0 && await AddMusicFromFileAsync(paths[0], atResultMs);
    }

    /// <summary>The music dragged along the timeline to start at <paramref name="atResultMs"/>, as long as it was; one undo step.</summary>
    internal bool MoveMusic(long atResultMs) =>
        Edits?.Music is { } music && ChangeMusicTo(MOVE_MUSIC_TITLE, edits => music.MovedTo(atResultMs, edits.ResultDurationMs));

    /// <summary>
    /// The music's ends dragged to play from <paramref name="resultStartMs"/> to <paramref name="resultEndMs"/>: its
    /// start no earlier than the song's own, its end anywhere in the video (it loops); one undo step.
    /// </summary>
    internal bool TrimMusic(long resultStartMs, long resultEndMs) =>
        Edits?.Music is { } music && ChangeMusicTo(TRIM_MUSIC_TITLE, edits => music.TrimmedTo(resultStartMs, resultEndMs, edits.ResultDurationMs));

    private bool ChangeMusicTo(string title, Func<EditDecisionList, BackgroundMusic> change)
    {
        if (Edits is not { Music: { } music } current || change(current) == music)
        {
            return false;
        }

        return ApplyEdit(title, edits => edits.WithMusic(change(edits)));
    }

    /// <summary>The music, as Changes lists it: one row over the whole recording.</summary>
    private static IEnumerable<EditorChange> ToMusicChanges(EditDecisionList edits)
    {
        if (edits.Music is not { } music)
        {
            yield break;
        }

        var result = edits.ResultDurationMs;
        var detail = string.Format(
            CultureInfo.CurrentCulture,
            music.IsPlacedOrTrimmed ? PLACED_MUSIC_DETAIL_FORMAT : MUSIC_DETAIL_FORMAT,
            Math.Round(music.ClampedVolume * MUSIC_PERCENT),
            music.LowerUnderSpeech ? MUSIC_DUCKED_SUFFIX : string.Empty,
            FormatLength(music.StartIn(result)),
            FormatLength(music.EndIn(result)));
        yield return new EditorChange(EditorChangeKind.Music, 0, edits.SourceDurationMs, MusicTitle(music), detail, REMOVE_MUSIC_TIP);
    }

    /// <summary>Takes the music away from Changes, or returns false when the change is not the music.</summary>
    private bool RemoveMusicChange(EditorChange change)
    {
        if (change.Kind != EditorChangeKind.Music)
        {
            return false;
        }

        RemoveMusic();
        return true;
    }

    private static string MusicTitle(BackgroundMusic music) => string.Format(CultureInfo.CurrentCulture, MUSIC_CHANGE_FORMAT, music.Name);

    private void ChangeMusic(string title, Func<BackgroundMusic, BackgroundMusic> change)
    {
        if (Edits?.Music is { } music && !IsSaving)
        {
            Apply(title, edits => edits.WithMusic(change(music)));
        }
    }

    /// <summary>The music page follows the edit; a new song has its waveform read for the lane.</summary>
    private void RaiseMusicChanged()
    {
        OnPropertyChanged(nameof(CanAddMusic));
        OnPropertyChanged(nameof(AddMusicToolTip));
        OnPropertyChanged(nameof(HasMusic));
        OnPropertyChanged(nameof(IsMusicPlaced));
        OnPropertyChanged(nameof(MusicName));
        OnPropertyChanged(nameof(MusicSummaryText));
        OnPropertyChanged(nameof(MusicVolumePercent));
        OnPropertyChanged(nameof(MusicVolumeText));
        OnPropertyChanged(nameof(MusicLowersUnderSpeech));
        OnPropertyChanged(nameof(MusicFadesIn));
        OnPropertyChanged(nameof(MusicFadesOut));
        AddMusicCommand.NotifyCanExecuteChanged();
        RemoveMusicCommand.NotifyCanExecuteChanged();

        var path = Edits?.Music?.Path;
        if (path == _musicPeaksPath)
        {
            return;
        }

        _musicPeaksPath = path;
        MusicPeaks = null;
        if (path != null && Edits?.Music is { } music && MusicFfmpeg is { } ffmpeg)
        {
            _ = ExecuteGuardedAsync(() => LoadMusicPeaksAsync(ffmpeg, music), nameof(LoadMusicPeaksAsync));
        }
    }

    private async Task LoadMusicPeaksAsync(string ffmpegPath, BackgroundMusic music)
    {
        var result = await AudioPeakReader.ReadAsync(ffmpegPath, music.Path, music.LengthMs, Log, _lifetime.Token);
        if (!_disposed && _musicPeaksPath == music.Path)
        {
            MusicPeaks = result.Peaks;
        }
    }
}
