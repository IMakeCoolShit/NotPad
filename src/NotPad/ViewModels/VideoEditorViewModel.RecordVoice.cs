using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Core.Recording.Microphone;

namespace NotPad.ViewModels;

/// <summary>Where recording a voice-over from the microphone has got to.</summary>
internal enum VoiceTakeStage
{
    Idle,
    CountingDown,
    Recording,
    Finishing,
}

/// <summary>
/// Recording a voice-over from the microphone: press Record voice, a 3-2-1 countdown, then the video plays from the
/// playhead while you speak, a meter showing you are heard; press Stop (or let the video end) and the take becomes a
/// voice-over from where the playhead was, one change in Changes, undone like any other.
/// </summary>
internal sealed partial class VideoEditorViewModel
{
    internal const string RECORD_VOICE_TITLE = "Record voice-over";
    internal const string VOICE_TAKE_NAME_FORMAT = "Your voice {0}";
    internal const int COUNTDOWN_SECONDS = 3;
    private const string RECORD_VOICE_TEXT = "Record voice";
    private const string STOP_COUNTDOWN_TEXT = "Cancel";
    private const string STOP_RECORDING_TEXT = "Stop recording";
    private const string FINISHING_TEXT = "Adding your voice…";
    private const string RECORD_VOICE_TIP = "Record your voice from the microphone while the video plays from the playhead";
    private const string STOP_RECORDING_TIP = "Stop recording; your voice is added from where the playhead was";
    private const string COUNTDOWN_HELP = "Get ready: the video plays from the playhead when the count reaches zero.";
    private const string RECORDING_HELP_FORMAT = "Recording {0} · speak now. The meter moves when the microphone hears you.";
    private const string VOICE_TAKES_FOLDER = "NotPad voice takes";
    private const string WAV_NAME_FORMAT = "voice-{0:N}.wav";
    private const int METER_TICK_MS = 50;
    private const double METER_FALL = 0.82;

    private CancellationTokenSource? _takeCancellation;
    private bool _stopTake;
    private int _takeCount;

    /// <summary>The microphone takes are recorded from; set by whoever opens the editor (a fake one in tests).</summary>
    internal IMicrophone? Microphone
    {
        get;
        set
        {
            field = value;
            RecordVoiceCommand.NotifyCanExecuteChanged();
        }
    }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsRecordingVoice), nameof(IsCountingDown), nameof(IsTakeRecording), nameof(RecordVoiceText), nameof(RecordVoiceToolTip), nameof(RecordVoiceHelpText))]
    [NotifyCanExecuteChangedFor(nameof(RecordVoiceCommand))]
    public partial VoiceTakeStage VoiceTake { get; private set; }

    /// <summary>The number the countdown is on: 3, 2, 1.</summary>
    [ObservableProperty]
    public partial int CountdownNumber { get; private set; }

    /// <summary>How loud the microphone is right now, 0 to 1, for the meter; it falls back slowly so speech reads steadily.</summary>
    [ObservableProperty]
    public partial double MicLevel { get; private set; }

    /// <summary>How long this take is so far.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RecordVoiceHelpText))]
    public partial string TakeLengthText { get; private set; } = string.Empty;

    /// <summary>True from the press of Record voice until the take is added.</summary>
    public bool IsRecordingVoice => VoiceTake != VoiceTakeStage.Idle;

    public bool IsCountingDown => VoiceTake == VoiceTakeStage.CountingDown;

    /// <summary>True while the microphone is recording: the red Recording badge with Stop shows over the picture.</summary>
    public bool IsTakeRecording => VoiceTake == VoiceTakeStage.Recording;

    public string RecordVoiceText => VoiceTake switch
    {
        VoiceTakeStage.CountingDown => STOP_COUNTDOWN_TEXT,
        VoiceTakeStage.Recording => STOP_RECORDING_TEXT,
        VoiceTakeStage.Finishing => FINISHING_TEXT,
        _ => RECORD_VOICE_TEXT
    };

    public string RecordVoiceToolTip => VoiceTake == VoiceTakeStage.Idle ? CanAddVoice ? RECORD_VOICE_TIP : AddVoiceToolTip : STOP_RECORDING_TIP;

    /// <summary>What is happening, in words, under the meter.</summary>
    public string RecordVoiceHelpText => VoiceTake switch
    {
        VoiceTakeStage.CountingDown => COUNTDOWN_HELP,
        VoiceTakeStage.Recording or VoiceTakeStage.Finishing => string.Format(CultureInfo.CurrentCulture, RECORDING_HELP_FORMAT, TakeLengthText),
        _ => string.Empty
    };

    private bool CanRecordVoice => VoiceTake switch
    {
        VoiceTakeStage.Idle => CanAddVoice && Microphone != null,
        VoiceTakeStage.Finishing => false,
        _ => true
    };

    /// <summary>Record voice starts a take; pressed again it stops one (or calls off the countdown).</summary>
    [RelayCommand(CanExecute = nameof(CanRecordVoice))]
    private void RecordVoice()
    {
        switch (VoiceTake)
        {
            case VoiceTakeStage.Idle:
                _ = RecordTakeAsync();
                break;

            case VoiceTakeStage.CountingDown:
                _takeCancellation?.Cancel();
                break;

            case VoiceTakeStage.Recording:
                _stopTake = true;
                break;

            default:
                break;
        }
    }

    /// <summary>One take, from the countdown to the voice-over it becomes; the task the Record voice press started, for tests.</summary>
    internal Task? TakeTask { get; private set; }

    private Task RecordTakeAsync()
    {
        TakeTask = RecordTakeCoreAsync();
        return TakeTask;
    }

    private async Task RecordTakeCoreAsync()
    {
        if (Microphone is not { } microphone)
        {
            return;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        _takeCancellation = cancellation;
        _stopTake = false;
        ErrorText = string.Empty;
        Pause();
        var atResultMs = PlayheadResultMs();
        var startMs = PositionMs;
        string? wavPath = null;
        IMicrophoneTake? take = null;
        try
        {
            VoiceTake = VoiceTakeStage.CountingDown;
            for (var count = COUNTDOWN_SECONDS; count > 0; count--)
            {
                CountdownNumber = count;
                await Task.Delay(TimeSpan.FromSeconds(1), _time, cancellation.Token);
            }

            wavPath = Path.Combine(TakesFolder(), string.Format(CultureInfo.InvariantCulture, WAV_NAME_FORMAT, Guid.NewGuid()));
            take = await microphone.StartAsync(wavPath, cancellation.Token);
            VoiceTake = VoiceTakeStage.Recording;
            SetPosition(startMs);
            Play();
            var playing = IsPlaying;
            var started = _time.GetTimestamp();
            while (!_stopTake && !(playing && !IsPlaying))
            {
                MicLevel = Math.Max(take.TakeLevel(), MicLevel * METER_FALL);
                TakeLengthText = FormatLength((long)_time.GetElapsedTime(started).TotalMilliseconds);
                await Task.Delay(TimeSpan.FromMilliseconds(METER_TICK_MS), _time, cancellation.Token);
            }

            VoiceTake = VoiceTakeStage.Finishing;
            Pause();
            await take.StopAsync();
            take.Dispose();
            take = null;
            var name = string.Format(CultureInfo.CurrentCulture, VOICE_TAKE_NAME_FORMAT, ++_takeCount);
            if (!await AddVoiceFromFileAsync(wavPath, atResultMs, name, RECORD_VOICE_TITLE))
            {
                TryDeleteTake(wavPath);
            }
        }
        catch (MicrophoneUnavailableException exception)
        {
            Log.Warn("No voice was recorded: " + exception.Message);
            ErrorText = exception.Message;
            TryDeleteTake(wavPath);
        }
        catch (OperationCanceledException)
        {
            // Called off during the countdown, or the editor closed mid-take: nothing is added.
            Log.Info("A voice take was called off before it was added.");
            take?.Dispose();
            take = null;
            TryDeleteTake(wavPath);
        }
        finally
        {
            take?.Dispose();
            _takeCancellation = null;
            MicLevel = 0;
            TakeLengthText = string.Empty;
            if (!_disposed)
            {
                Pause();
                VoiceTake = VoiceTakeStage.Idle;
            }
        }
    }

    /// <summary>Where takes are kept: with the edit, so they go when the recording does; else a temporary folder.</summary>
    private string TakesFolder()
    {
        if (_edits.FolderForEditFiles(_source) is { } folder)
        {
            return folder;
        }

        var temporary = Path.Combine(Path.GetTempPath(), VOICE_TAKES_FOLDER);
        Directory.CreateDirectory(temporary);
        return temporary;
    }

    private void TryDeleteTake(string? wavPath)
    {
        if (wavPath == null || !File.Exists(wavPath))
        {
            return;
        }

        try
        {
            File.Delete(wavPath);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            Log.Warn("A voice take that was not used could not be deleted; it stays with the edit: " + exception.Message);
        }
    }
}
