namespace NotPad.Core.Recording;

/// <summary>Why a jump clip could not be made, so the user is told the real reason.</summary>
internal enum VideoJumpFailure
{
    None = 0,
    NoFfmpeg = 1,
    TimedOut = 2,
    FfmpegFailed = 3,
    FileError = 4
}
