namespace NotPad.Core.Notes;

/// <summary>A line diff, or the statement that the texts were too large or too different to compare.</summary>
/// <param name="TooLarge">True when no diff was computed; <paramref name="Lines"/> is then empty.</param>
internal sealed record LineDiffResult(bool TooLarge, IReadOnlyList<DiffLine> Lines)
{
    public static LineDiffResult TooLargeToCompare { get; } = new(true, []);
}
