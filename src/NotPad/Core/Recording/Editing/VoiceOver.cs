namespace NotPad.Core.Recording.Editing;

/// <summary>
/// Words spoken over the video: a recorded take or a sound file, starting at a moment of the result and playing once,
/// at its own volume. The music is lowered under it as under the recording's own sound.
/// </summary>
/// <remarks>
/// Runs in result time, like the music: cuts and speed changes move the picture under it, never the voice itself. The
/// file is read where it is when saved and played; a take recorded in the editor is kept in the edit's own folder. Its
/// ends can be trimmed: it plays <paramref name="LengthMs"/> of the file from <paramref name="FromMs"/> on.
/// </remarks>
/// <param name="Path">The sound (or video) file the voice comes from.</param>
/// <param name="Name">What the editor calls it.</param>
/// <param name="LengthMs">How long it plays: all of the file, or what is left once its ends are trimmed.</param>
/// <param name="AtResultMs">Where in the result it starts.</param>
/// <param name="Volume">How loud, 0 to <see cref="MAX_VOLUME"/>: 1 as the file is.</param>
/// <param name="FromMs">Where in the file it starts playing: 0 unless its start is trimmed.</param>
/// <param name="FileLengthMs">How long the whole file is, so a trimmed end can be dragged back out; 0 when not known.</param>
internal sealed record VoiceOver(
    Guid Id, string Path, string Name, long LengthMs, long AtResultMs, double Volume = 1, long FromMs = 0, long FileLengthMs = 0)
{
    public const double MAX_VOLUME = 2;

    /// <summary>The shortest take kept: anything shorter is a click.</summary>
    public const long MIN_LENGTH_MS = 300;

    internal const string NO_SOUND_MESSAGE = "That file has no sound to use as a voice-over.";

    /// <summary>The volume kept within what can be asked for.</summary>
    public double ClampedVolume => Math.Clamp(Volume, 0, MAX_VOLUME);

    /// <summary>Where it plays in the result.</summary>
    public TimeRange InResult => new(AtResultMs, AtResultMs + LengthMs);

    /// <summary>How long the whole file is: as known, and never less than what plays of it.</summary>
    public long WholeLengthMs => Math.Max(FileLengthMs, FromMs + LengthMs);

    /// <summary>True when part of the file is left out at either end.</summary>
    public bool IsTrimmed => FromMs > 0 || FromMs + LengthMs < WholeLengthMs;

    /// <summary>
    /// The voice playing from <paramref name="resultStartMs"/> to <paramref name="resultEndMs"/> of the result: its ends
    /// trimmed (or brought back) to there, within the file and never shorter than <see cref="MIN_LENGTH_MS"/>; the words
    /// stay where they were in the result.
    /// </summary>
    public VoiceOver TrimmedTo(long resultStartMs, long resultEndMs)
    {
        var whole = WholeLengthMs;
        var fileStart = AtResultMs - FromMs;
        var earliest = Math.Max(0, fileStart);
        var start = Math.Clamp(resultStartMs, earliest, Math.Max(earliest, fileStart + whole - MIN_LENGTH_MS));
        var end = Math.Clamp(resultEndMs, start + Math.Min(MIN_LENGTH_MS, whole), Math.Max(start + Math.Min(MIN_LENGTH_MS, whole), fileStart + whole));
        return this with { AtResultMs = start, FromMs = start - fileStart, LengthMs = end - start, FileLengthMs = whole };
    }
}
