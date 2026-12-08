using System.Globalization;

namespace NotPad.Core.Recording.Editing;

/// <summary>
/// A rough guess at how big a saved edit will be, for the save options: from the original's own rate of bytes per
/// second, scaled by how much is kept and by the choices made. A guess, said as one; what is on screen decides the rest.
/// </summary>
/// <remarks>
/// A .nxrec keeps its frames as they are, so its result is the kept share of the original. An MP4 is encoded again:
/// its picture is taken to cost what the original's did, less the sound, then scaled by quality and by the share of
/// pixels a smaller size keeps (to the power <see cref="PIXEL_EXPONENT"/>, as fewer pixels compress less well each);
/// the sound, unless left out, adds its fixed rate.
/// </remarks>
internal static class SaveSizeEstimate
{
    internal const double SMALLER_FACTOR = 0.45;
    internal const double BALANCED_FACTOR = 1;
    internal const double BEST_FACTOR = 1.8;
    internal const double PIXEL_EXPONENT = 0.75;

    /// <summary>The sound's rate in a saved MP4: the encoder's 128 kb/s.</summary>
    internal const double AUDIO_BYTES_PER_SECOND = 128_000 / 8d;

    /// <summary>Below this the picture's own rate is not trusted (a file that is mostly sound): it is taken as at least this.</summary>
    internal const double MIN_VIDEO_BYTES_PER_SECOND = 12_500;

    private const double MILLISECONDS_PER_SECOND = 1_000;
    private const double BYTES_PER_MEGABYTE = 1024d * 1024d;
    private const string UNDER_ONE_MB_TEXT = "under 1 MB";
    private const string SMALL_MB_FORMAT = "about {0:0.0} MB";
    private const string MB_FORMAT = "about {0:0} MB";
    private const double ONE_DECIMAL_BELOW_MB = 10;

    /// <summary>The bytes a .nxrec edit keeping <paramref name="resultMs"/> of <paramref name="sourceMs"/> will take.</summary>
    public static long ForNxrec(long sourceBytes, long sourceMs, long resultMs) =>
        sourceMs <= 0 ? 0 : (long)(sourceBytes * Math.Clamp((double)resultMs / sourceMs, 0, 1));

    /// <summary>The bytes an MP4 edit keeping <paramref name="resultMs"/> will take with <paramref name="options"/>.</summary>
    public static long ForMp4(
        long sourceBytes, long sourceMs, long resultMs, int sourceHeight, bool hasSound, VideoSaveOptions options)
    {
        if (sourceMs <= 0 || resultMs <= 0)
        {
            return 0;
        }

        var sourceSeconds = sourceMs / MILLISECONDS_PER_SECOND;
        var soundRate = hasSound ? AUDIO_BYTES_PER_SECOND : 0;
        var pictureRate = Math.Max(MIN_VIDEO_BYTES_PER_SECOND, (sourceBytes / sourceSeconds) - soundRate);

        var quality = options.Quality switch
        {
            SaveQuality.Smaller => SMALLER_FACTOR,
            SaveQuality.Best => BEST_FACTOR,
            _ => BALANCED_FACTOR
        };
        var pixels = options.TargetHeight(sourceHeight) is { } target && sourceHeight > 0
            ? Math.Pow((double)target / sourceHeight * ((double)target / sourceHeight), PIXEL_EXPONENT)
            : 1;
        var savedSoundRate = options.WithoutSound ? 0 : soundRate;

        return (long)(((pictureRate * quality * pixels) + savedSoundRate) * (resultMs / MILLISECONDS_PER_SECOND));
    }

    /// <summary>"about 14 MB", "about 2.5 MB" or "under 1 MB".</summary>
    public static string Describe(long bytes)
    {
        var megabytes = bytes / BYTES_PER_MEGABYTE;
        return megabytes < 1 ? UNDER_ONE_MB_TEXT
            : string.Format(CultureInfo.CurrentCulture, megabytes < ONE_DECIMAL_BELOW_MB ? SMALL_MB_FORMAT : MB_FORMAT, megabytes);
    }
}
