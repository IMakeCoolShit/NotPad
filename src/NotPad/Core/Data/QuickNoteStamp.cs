namespace NotPad.Core.Data;

/// <summary>A cheap fingerprint of one note's quick notes: it changes when a card is added, removed, edited or pinned.</summary>
/// <remarks>
/// <para>
/// Compared, not interpreted: the panel reloads only when the stamp it last saw differs. <c>Count</c> and
/// <c>TextLengthSum</c> move on almost any insert or delete, and <c>MaxCreatedUtc</c> on a new jot even when it replaces
/// a card of the same length; <c>MaxUpdatedUtc</c> moves on an edit and <c>PinnedCount</c> on a pin. A reorder made elsewhere is not seen until
/// the next reload; only this app reorders.
/// </para>
/// </remarks>
/// <param name="Count">Quick notes the note has, including any past the list cap.</param>
/// <param name="TextLengthSum">Sum of the cards' text lengths.</param>
/// <param name="MaxUpdatedUtc">The latest edit time as stored, or empty when no card was ever edited.</param>
/// <param name="PinnedCount">Pinned quick notes.</param>
/// <param name="MaxCreatedUtc">The newest creation time as stored, or empty when there are none.</param>
internal readonly record struct QuickNoteStamp(int Count, long TextLengthSum, string MaxUpdatedUtc, int PinnedCount, string MaxCreatedUtc);
