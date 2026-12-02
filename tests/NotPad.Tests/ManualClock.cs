namespace NotPad.Tests;

/// <summary>The real wall clock plus an offset the test moves forward, for logic keyed on <c>GetUtcNow</c>.</summary>
/// <remarks>
/// <see cref="ManualTimeProvider"/> drives timestamps only. Services that stamp rows need a wall clock that still
/// advances on its own (consecutive saves must get distinct timestamps) yet can be jumped past an interval.
/// </remarks>
internal sealed class ManualClock : TimeProvider
{
    private long _offsetTicks;

    public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddTicks(Interlocked.Read(ref _offsetTicks));

    public void Advance(TimeSpan by) => Interlocked.Add(ref _offsetTicks, by.Ticks);
}
