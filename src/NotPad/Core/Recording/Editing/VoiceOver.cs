namespace NotPad.Core.Recording.Editing;

/// <summary>
/// Words spoken over the video: a recorded take or a sound file, starting at a moment of the result and playing once,
/// at its own volume. The music is lowered under it as under the recording's own sound.
/// </summary>
/// <remarks>
/// Runs in result time, like the music: cuts and speed changes move the picture under it, never the voice itself. The
/// file is read where it is when saved and played; a take recorded in the editor is kept in the edit's own folder.
/// </remarks>
/// <param name="Path">The sound (or video) file the voice comes from.</param>
/// <param name="Name">What the editor calls it.</param>
/// <param name="LengthMs">How long the file plays.</param>
/// <param name="AtResultMs">Where in the result it starts.</param>
/// <param name="Volume">How loud, 0 to <see cref="MAX_VOLUME"/>: 1 as the file is.</param>
internal sealed record VoiceOver(Guid Id, string Path, string Name, long LengthMs, long AtResultMs, double Volume = 1)
{
    public const double MAX_VOLUME = 2;

    /// <summary>The shortest take kept: anything shorter is a click.</summary>
    public const long MIN_LENGTH_MS = 300;

    internal const string NO_SOUND_MESSAGE = "That file has no sound to use as a voice-over.";

    /// <summary>The volume kept within what can be asked for.</summary>
    public double ClampedVolume => Math.Clamp(Volume, 0, MAX_VOLUME);

    /// <summary>Where it plays in the result.</summary>
    public TimeRange InResult => new(AtResultMs, AtResultMs + LengthMs);
}
