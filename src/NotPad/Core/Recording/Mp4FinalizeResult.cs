namespace NotPad.Core.Recording;

/// <summary>The finalizer's answer. <see cref="OutputPath"/> is null only for <see cref="Mp4FinalizeOutcome.Unreadable"/>.</summary>
internal sealed record Mp4FinalizeResult(Mp4FinalizeOutcome Outcome, string? OutputPath, long DurationMs, TimeSpan Elapsed, string? Detail);
