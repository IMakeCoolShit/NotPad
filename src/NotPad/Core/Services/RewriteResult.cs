namespace NotPad.Core.Services;

/// <summary>What a conditional whole-body rewrite did.</summary>
/// <param name="UpdatedUtc">The timestamp the rewrite wrote when applied; default otherwise.</param>
internal sealed record RewriteResult(RewriteOutcome Outcome, DateTime UpdatedUtc);
