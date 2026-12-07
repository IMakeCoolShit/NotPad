namespace NotPad.Core.Recording.Editing;

/// <summary>A half-open span of source time, [StartMs, EndMs), in milliseconds.</summary>
internal readonly record struct TimeRange(long StartMs, long EndMs)
{
    public long LengthMs => EndMs - StartMs;

    public bool Contains(long ms) => ms >= StartMs && ms < EndMs;
}
