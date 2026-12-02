namespace NotPad.Core.Notes;

/// <summary>One line of a line diff.</summary>
/// <param name="OldLine">One-based line in the older text; null for an added line.</param>
/// <param name="NewLine">One-based line in the newer text; null for a removed line.</param>
internal sealed record DiffLine(DiffKind Kind, int? OldLine, int? NewLine, string Text);
