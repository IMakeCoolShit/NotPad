namespace NotPad.Core.Recording.Editing.Playback;

/// <summary>
/// A speaker that playback writes interleaved 32-bit float PCM to, in its own <see cref="SampleRate"/> and
/// <see cref="Channels"/>, and whose progress is the playback clock.
/// </summary>
/// <remarks>All members may be called from any thread; writes after disposal are dropped.</remarks>
internal interface IPcmOutput : IDisposable
{
    public int SampleRate { get; }

    public int Channels { get; }

    /// <summary>Written but not yet played, in milliseconds.</summary>
    public double BufferedMs { get; }

    /// <summary>
    /// How much of what was written has been heard, in milliseconds since the first write. Stops, rather than runs
    /// on, when the buffer runs dry, so the picture waits for the sound instead of drifting ahead of it.
    /// </summary>
    public double PlayedMs { get; }

    /// <summary>True once the device has failed (unplugged, reset, taken away): it will play nothing more.</summary>
    public bool IsFaulted { get; }

    /// <summary>0 (silent) to 1 (as recorded); applies at once.</summary>
    public float Volume { get; set; }

    public void Write(byte[] pcm, int offset, int count);

    /// <summary>Starts the device; called once enough is buffered that it will not run dry at once.</summary>
    public void Play();
}
