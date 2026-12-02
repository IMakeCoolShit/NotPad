using System.Globalization;

namespace NotPad.Core.Recording;

/// <summary>Turns ffmpeg's <c>-progress pipe:1</c> lines into one snapshot per block.</summary>
/// <remarks>
/// <para>
/// A block is a run of <c>key=value</c> lines ended by <c>progress=continue</c> or
/// <c>progress=end</c>. <c>out_time_us</c> is read rather than <c>out_time</c>: it is an integer,
/// so no culture or <c>TimeSpan</c> parsing is involved. (<c>out_time_ms</c> is also microseconds in
/// ffmpeg, a long-standing misnomer, and is ignored.) ffmpeg prints <c>N/A</c> or a negative time
/// before the first packet; that keeps the previous value, so the media clock never goes backwards.
/// </para>
/// </remarks>
internal sealed class FfmpegProgressParser
{
    private const string FRAME_KEY = "frame";
    private const string OUT_TIME_KEY = "out_time_us";
    private const string DUP_KEY = "dup_frames";
    private const string DROP_KEY = "drop_frames";
    private const string SPEED_KEY = "speed";
    private const string PROGRESS_KEY = "progress";
    private const string END_VALUE = "end";

    private long _frame;
    private long _outTimeUs;
    private long _dup;
    private long _drop;
    private double _speed;

    /// <summary>Feeds one stdout line; returns the completed snapshot when the line ends a block, else null.</summary>
    public FfmpegProgress? Accept(string line)
    {
        var separator = line.IndexOf('=', StringComparison.Ordinal);
        if (separator <= 0)
        {
            return null;
        }

        var key = line.AsSpan(0, separator).Trim();
        var value = line.AsSpan(separator + 1).Trim();

        if (key.SequenceEqual(FRAME_KEY))
        {
            _frame = ParseCount(value, _frame);
        }
        else if (key.SequenceEqual(OUT_TIME_KEY))
        {
            _outTimeUs = ParseCount(value, _outTimeUs);
        }
        else if (key.SequenceEqual(DUP_KEY))
        {
            _dup = ParseCount(value, _dup);
        }
        else if (key.SequenceEqual(DROP_KEY))
        {
            _drop = ParseCount(value, _drop);
        }
        else if (key.SequenceEqual(SPEED_KEY))
        {
            var number = value.EndsWith("x") ? value[..^1] : value;
            _speed = double.TryParse(number, NumberStyles.Float, CultureInfo.InvariantCulture, out var speed) ? speed : 0;
        }
        else if (key.SequenceEqual(PROGRESS_KEY))
        {
            return new FfmpegProgress(_frame, _outTimeUs, _dup, _drop, _speed, value.SequenceEqual(END_VALUE));
        }

        return null;
    }

    private static long ParseCount(ReadOnlySpan<char> value, long previous) =>
        long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed >= 0 ? parsed : previous;
}
