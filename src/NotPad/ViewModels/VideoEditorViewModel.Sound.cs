using System.Globalization;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Recording.Editing;
using NotPad.Core.Recording.Editing.Playback;
using NotPad.Core.Recording.Editing.Sound;
using NotPad.Services;

namespace NotPad.ViewModels;

/// <summary>
/// The editor's sound: the waveform under the timeline, and real playback of an MP4 with its sound.
/// </summary>
/// <remarks>
/// <para>
/// An MP4 plays through <see cref="Mp4Playback"/>: decoded pictures are copied into two bitmaps used in turn (the
/// preview only redraws when it is handed a different one), and the playhead follows the sound. Pausing, seeking or a
/// new edit stops that playback; the still preview then shows the exact frame where it stopped. A .nxrec has no sound
/// and plays as before, on <see cref="PlaybackClock"/>.
/// </para>
/// </remarks>
internal sealed partial class VideoEditorViewModel
{
    internal const string SOUND_LOADING_TEXT = "Reading the sound…";
    internal const string NO_SOUND_TEXT = "No sound in this recording";
    internal const string SOUND_FAILED_TEXT = "The sound could not be read";
    private const string MUTE_TIP = "Mute the sound while playing (Shift+M)";
    private const string UNMUTE_TIP = "Turn the sound back on (Shift+M)";
    private const string NO_SOUND_TIP = "This recording has no sound, so there is nothing to mute";
    private const string SOUND_LOADING_TIP = "The sound is still being read; mute and volume work once it is";
    private const string VOLUME_TIP = "Playback volume (Shift+M mutes)";
    private const string MUTE_NAME = "Mute";
    private const string UNMUTE_NAME = "Unmute";
    private const string MUTED_TEXT = "Muted";

    private Mp4FrameSource? _streamSource;
    private Mp4Playback? _stream;
    private EditDecisionList? _streamEdits;
    private WriteableBitmap? _streamFront;
    private WriteableBitmap? _streamBack;
    private byte[]? _streamCropBuffer;
    private byte[]? _streamShapeBuffer;

    /// <summary>Bumped by every stop, so a start still opening the speaker knows it is no longer wanted.</summary>
    private int _streamGeneration;
    private bool _streamStarting;
    private AudioPeaksOutcome? _soundOutcome;

    /// <summary>The waveform, once read; null while reading, or with no sound.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSound))]
    public partial AudioPeaks? SoundPeaks { get; set; }

    [ObservableProperty]
    public partial bool IsSoundLoading { get; set; }

    /// <summary>What the sound lane says in place of a waveform: reading, no sound, or a failure; empty with one.</summary>
    /// <remarks>Set as the sound's outcome becomes known, so whether it can be muted is raised with it.</remarks>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CanMute), nameof(MuteToolTip), nameof(VolumeToolTip), nameof(ShowSoundWaves))]
    [NotifyCanExecuteChangedFor(nameof(ToggleMuteCommand))]
    public partial string SoundStatusText { get; set; } = string.Empty;

    /// <summary>Playback volume, 0 to 1.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(VolumeText))]
    public partial double Volume { get; set; } = 1;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(MuteToolTip), nameof(MuteName), nameof(VolumeText), nameof(ShowSoundWaves))]
    public partial bool IsMuted { get; set; }

    /// <summary>The speaker icon's waves: sound that plays; without sound, or muted, the speaker is drawn bare or crossed.</summary>
    public bool ShowSoundWaves => CanMute && !IsMuted;

    public bool HasSound => SoundPeaks != null;

    /// <summary>
    /// True once the recording is known to have sound that plays: an MP4 whose sound was read, or could not be drawn but
    /// still plays. Off for a .nxrec, a silent MP4, and while the sound is still being read.
    /// </summary>
    public bool CanMute => _soundOutcome is { } outcome && outcome != AudioPeaksOutcome.NoAudio;

    /// <summary>The mute button's tooltip: what it does, or why it is off.</summary>
    public string MuteToolTip =>
        CanMute ? (IsMuted ? UNMUTE_TIP : MUTE_TIP)
        : _soundOutcome == null && _streamSource != null ? SOUND_LOADING_TIP
        : NO_SOUND_TIP;

    /// <summary>The mute button's accessible name.</summary>
    public string MuteName => IsMuted ? UNMUTE_NAME : MUTE_NAME;

    /// <summary>The volume slider's tooltip, which says why it is off as the mute button's does.</summary>
    public string VolumeToolTip => CanMute ? VOLUME_TIP : MuteToolTip;

    /// <summary>The volume beside its slider, as a percentage, or "Muted".</summary>
    public string VolumeText => IsMuted ? MUTED_TEXT : string.Create(CultureInfo.CurrentCulture, $"{Math.Round(Math.Clamp(Volume, 0, 1) * 100):0}%");

    /// <summary>True while an MP4 is playing through its own decoder rather than the still preview.</summary>
    /// <remarks>Also while the speaker is being opened for it, so the still preview does not start fetching meanwhile.</remarks>
    private bool IsStreaming => _stream != null || _streamStarting;

    private float EffectiveVolume => IsMuted ? 0f : (float)Math.Clamp(Volume, 0, 1);

    /// <summary>M: mutes or unmutes; does nothing for a recording without sound.</summary>
    [RelayCommand(CanExecute = nameof(CanMute))]
    private void ToggleMute()
    {
        if (CanMute)
        {
            IsMuted = !IsMuted;
        }
    }

    partial void OnVolumeChanged(double value)
    {
        if (value > 0 && IsMuted)
        {
            IsMuted = false;
        }

        ApplyVolume();
    }

    partial void OnIsMutedChanged(bool value) => ApplyVolume();

    private void ApplyVolume()
    {
        if (_tailSound != null)
        {
            _tailSound.Volume = EffectiveVolume;
        }

        if (_stream != null)
        {
            _stream.Volume = EffectiveVolume;
        }
    }

    /// <summary>True when the recording can be played by streaming it: an MP4.</summary>
    private static bool CanStream(IVideoFrameSource frames) => frames is Mp4FrameSource;

    /// <summary>Starts reading the waveform of an MP4; anything else has no sound.</summary>
    private void OpenSound(IVideoFrameSource frames)
    {
        if (frames is not Mp4FrameSource mp4)
        {
            _soundOutcome = AudioPeaksOutcome.NoAudio;
            SoundStatusText = NO_SOUND_TEXT;
            return;
        }

        _streamSource = mp4;
        _ = ExecuteGuardedAsync(() => LoadSoundAsync(mp4), nameof(LoadSoundAsync));
    }

    private async Task LoadSoundAsync(Mp4FrameSource mp4)
    {
        IsSoundLoading = true;
        SoundStatusText = SOUND_LOADING_TEXT;
        try
        {
            var result = await AudioPeakReader.ReadAsync(mp4.FfmpegPath, mp4.SourcePath, mp4.DurationMs, Log, _lifetime.Token);
            if (_disposed)
            {
                return;
            }

            ShowSound(result);
        }
        finally
        {
            IsSoundLoading = false;
        }
    }

    /// <summary>Takes in the waveform as read: the lane draws it, and mute and quiet parts follow whether there is sound.</summary>
    internal void ShowSound(AudioPeaksResult result)
    {
        _soundOutcome = result.Outcome;
        SoundPeaks = result.Peaks;
        SoundStatusText = result.Outcome switch
        {
            AudioPeaksOutcome.Read => string.Empty,
            AudioPeaksOutcome.NoAudio => NO_SOUND_TEXT,
            _ => SOUND_FAILED_TEXT
        };
        RaiseSpeedAndSoundChanged();
    }

    /// <summary>Starts streaming an MP4 from the playhead; does nothing for a .nxrec.</summary>
    private void StartStream()
    {
        if (_disposed || _streamSource is not { } mp4 || OutputEdits is not { } output)
        {
            return;
        }

        StopStreamCore();
        var segments = PlaybackSegments.From(output, (long)PositionMs);
        if (segments.Count == 0)
        {
            return;
        }

        // Before the waveform is read the sound is assumed to be there; a file without it just plays silence. Music is
        // heard whether the recording has sound or not, from where the playhead is in the result.
        var hasOwnSound = _soundOutcome != AudioPeaksOutcome.NoAudio;
        var startResultMs = output.ToResultMs(segments[0].StartMs) ?? 0;
        var music = output.Music is { } song ? new PlaybackMusic(song, startResultMs, output.ResultDurationMs) : null;
        var voices = output.Voices.Count > 0 ? new PlaybackVoices(output.Voices, startResultMs) : null;
        Mp4PlaybackRequest request = new(
            mp4.FfmpegPath, mp4.SourcePath, segments, PreviewSize.Fit(mp4.Width, mp4.Height), hasOwnSound || music != null || voices != null, SelectedSpeed.Value)
        {
            Muted = output.Muted,
            SpedUp = output.SpedUp,
            Sound = output.Sound,
            Music = music,
            Voices = voices,
            SourceHasSound = hasOwnSound
        };
        var edits = output;
        if (SoundShaping.Shapes(edits))
        {
            request = request with { Gain = sourceMs => SoundShaping.GainAt(edits, sourceMs) };
        }

        if (!request.WithAudio)
        {
            BeginStream(request, null, edits);
            return;
        }

        _streamStarting = true;
        var generation = _streamGeneration;
        _ = ExecuteGuardedAsync(() => OpenSpeakerThenStreamAsync(request, edits, generation), nameof(OpenSpeakerThenStreamAsync));
    }

    /// <summary>
    /// Opens the speaker off the UI thread (it takes tens of milliseconds, every time play is pressed or the playhead
    /// moves while playing), then starts the stream, unless it was stopped or restarted in the meantime.
    /// </summary>
    private async Task OpenSpeakerThenStreamAsync(Mp4PlaybackRequest request, EditDecisionList edits, int generation)
    {
        var audio = await Task.Run(() => PcmOutputs.TryOpen(Log));
        if (_disposed || generation != _streamGeneration)
        {
            if (audio != null)
            {
                _ = Task.Run(audio.Dispose);
            }

            return;
        }

        _streamStarting = false;
        BeginStream(request with { WithAudio = audio != null }, audio, edits);
    }

    private void BeginStream(Mp4PlaybackRequest request, IPcmOutput? audio, EditDecisionList edits)
    {
        _stream = new Mp4Playback(request, audio, TimeProvider.System, Log)
        {
            Volume = EffectiveVolume
        };

        // The edit it plays: a change since (made while the speaker was opening) restarts it on the next tick.
        _streamEdits = edits;
        _stream.Start();
        Log.Info($"VideoEditor - Streaming started. FromMs={request.Segments[0].StartMs} Segments={request.Segments.Count} Sound={_stream.HasSound} Speed={_stream.Speed}");
    }

    /// <summary>Stops streaming and puts the exact still frame of the playhead on screen.</summary>
    private void StopStream()
    {
        if (!IsStreaming)
        {
            return;
        }

        StopStreamCore();
        _clock.MoveTo(PositionMs);
        _shownFrameKey = NO_FRAME_SHOWN;
        _preview.Request(PositionMs);
    }

    /// <summary>The playhead moved, or the edit changed, while streaming: carry on from the new place.</summary>
    private void RestartStream()
    {
        StopStreamCore();
        StartStream();
    }

    /// <summary>
    /// Stops the stream, or one still starting. Its decoders and speaker are let go off the UI thread, which a pause or
    /// a seek while playing would otherwise wait on; closing the editor (<paramref name="atOnce"/>) waits, so no ffmpeg
    /// outlives it.
    /// </summary>
    private void StopStreamCore(bool atOnce = false)
    {
        _streamGeneration++;
        _streamStarting = false;
        var stream = _stream;
        _stream = null;
        _streamEdits = null;
        if (stream != null)
        {
            if (atOnce)
            {
                stream.Dispose();
            }
            else
            {
                _ = Task.Run(stream.Dispose);
            }
        }

        // The front bitmap stays on screen until the still preview replaces (and disposes) it; the back one is unseen.
        if (_streamBack != null && !ReferenceEquals(_streamBack, Preview))
        {
            _streamBack.Dispose();
        }

        _streamBack = null;
        _streamFront = null;
    }

    /// <summary>One playback tick while streaming: the newest due picture, the playhead, and the end.</summary>
    private void TickStream()
    {
        if (_stream is not { } stream || OutputEdits is not { } output)
        {
            return;
        }

        if (!ReferenceEquals(_streamEdits, output))
        {
            // A split changes the parts, not what plays: only a change to what is kept, muted, sped up or cleaned up starts
            // it again.
            if (_streamEdits == null || !_streamEdits.Runs.SequenceEqual(output.Runs) || !_streamEdits.Muted.SequenceEqual(output.Muted)
                || !_streamEdits.SpedUp.SequenceEqual(output.SpedUp) || _streamEdits.Sound != output.Sound
                || !_streamEdits.Volumes.SequenceEqual(output.Volumes) || !_streamEdits.PartFades.SequenceEqual(output.PartFades)
                || _streamEdits.Music != output.Music || !_streamEdits.Voices.SequenceEqual(output.Voices))
            {
                RestartStream();
                return;
            }

            _streamEdits = output;
        }

        if (stream.TryTakeFrame(out var frame))
        {
            try
            {
                ShowStreamFrame(stream.Size, frame);
            }
            finally
            {
                stream.ReturnFrame(frame);
            }
        }

        if (stream.IsEnded)
        {
            // The end of the last kept part: on into the black under a caption or effect, else stop on its final moment,
            // as the saved result ends there.
            ReachVideoEnd(Edits ?? output);
            return;
        }

        if (stream.SourcePositionMs is { } at)
        {
            PositionMs = at;
            if (output.Looks.FadeIn || output.Looks.FadeOut)
            {
                // The sound fades with the picture, as the saved video will.
                stream.Volume = EffectiveVolume * (float)PreviewMoment(output, (long)at).Level;
            }
        }
    }

    private void ShowStreamFrame(PreviewSize size, PlaybackFrame frame)
    {
        var (pixels, width, height) = OutputEdits is { } edits && PaintsPicture(edits)
            ? PictureLooksPainter.Apply(frame.Pixels, size.Width, size.Height, PreviewMoment(edits, (long)frame.SourceMs), ref _streamCropBuffer, ref _streamShapeBuffer)
            : (frame.Pixels, size.Width, size.Height);

        // A crop makes a smaller picture; the back bitmap is made again whenever the size it must hold changes.
        if (_streamBack is { } back && (back.PixelSize.Width != width || back.PixelSize.Height != height))
        {
            if (!ReferenceEquals(back, Preview))
            {
                back.Dispose();
            }

            _streamBack = null;
        }

        var target = _streamBack ?? BitmapFactory.CreateVideoFrame(width, height);
        BitmapFactory.CopyFrame(pixels, target);

        var previous = Preview;
        _streamBack = _streamFront;
        _streamFront = target;
        Preview = target;

        // A still frame shown before playing is done with; the other stream bitmap is kept for the next picture.
        if (previous != null && !ReferenceEquals(previous, _streamBack) && !ReferenceEquals(previous, target))
        {
            previous.Dispose();
        }
    }

    private void DisposeSound()
    {
        StopStreamCore(atOnce: true);
        StopTailSound(atOnce: true);
        _streamSource = null;
    }
}
