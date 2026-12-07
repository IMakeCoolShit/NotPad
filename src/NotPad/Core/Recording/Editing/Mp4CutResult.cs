namespace NotPad.Core.Recording.Editing;

/// <summary>
/// How an MP4 cut ended. When it succeeded, <see cref="DurationMs"/> is the written file's length and
/// <see cref="Width"/> x <see cref="Height"/> its picture size (0 when the source's size could not be read).
/// </summary>
internal sealed record Mp4CutResult(Mp4CutFailure Failure, string? Detail, long DurationMs, int Width, int Height)
{
    public bool Succeeded => Failure == Mp4CutFailure.None;

    public static Mp4CutResult Failed(Mp4CutFailure failure, string? detail) => new(failure, detail, 0, 0, 0);
}
