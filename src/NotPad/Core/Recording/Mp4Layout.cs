namespace NotPad.Core.Recording;

/// <summary>What the top level of an MP4 holds, as far as a player deciding whether it can seek cares.</summary>
internal sealed record Mp4Layout(bool HasFtyp, bool HasMoov, bool MoovBeforeMdat, bool IsFragmented, long DurationMs);
