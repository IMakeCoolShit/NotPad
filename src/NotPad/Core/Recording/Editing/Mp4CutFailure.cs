namespace NotPad.Core.Recording.Editing;

/// <summary>Why an MP4 cut produced nothing, so the user is told the real reason.</summary>
internal enum Mp4CutFailure
{
    None = 0,
    NoFfmpeg = 1,
    Cancelled = 2,
    TimedOut = 3,
    FfmpegFailed = 4,
    OutputInvalid = 5,
    FileError = 6,
    NothingToSave = 7
}
