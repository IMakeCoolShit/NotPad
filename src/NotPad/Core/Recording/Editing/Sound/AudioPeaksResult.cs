namespace NotPad.Core.Recording.Editing.Sound;

/// <summary>How reading a recording's sound ended.</summary>
internal enum AudioPeaksOutcome
{
    /// <summary>The sound was read; <see cref="AudioPeaksResult.Peaks"/> has it.</summary>
    Read,

    /// <summary>The file has no audio stream at all: a silent recording, not a failure.</summary>
    NoAudio,

    /// <summary>ffmpeg could not start, timed out, or could not decode the sound.</summary>
    Failed
}

/// <summary>The waveform of a recording's sound, or why there is none.</summary>
internal readonly record struct AudioPeaksResult(AudioPeaksOutcome Outcome, AudioPeaks? Peaks)
{
    public static AudioPeaksResult NoAudio { get; } = new(AudioPeaksOutcome.NoAudio, null);

    public static AudioPeaksResult Failed { get; } = new(AudioPeaksOutcome.Failed, null);
}
