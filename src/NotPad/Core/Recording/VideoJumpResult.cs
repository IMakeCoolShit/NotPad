namespace NotPad.Core.Recording;

/// <summary>The clip to open, or why there is none. <see cref="ClipPath"/> is set exactly when <see cref="Failure"/> is None.</summary>
internal sealed record VideoJumpResult(string? ClipPath, VideoJumpFailure Failure, string? Detail)
{
    public static VideoJumpResult Failed(VideoJumpFailure failure, string? detail) => new(null, failure, detail);
}
