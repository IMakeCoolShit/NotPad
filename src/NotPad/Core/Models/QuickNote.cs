namespace NotPad.Core.Models;

/// <summary>A line or two jotted from anywhere, waiting beside a note until it is pulled in or thrown away.</summary>
internal sealed class QuickNote
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid NoteId { get; set; }

    public string Text { get; set; } = null!;

    public DateTime CreatedUtc { get; set; }

    /// <summary>Pinned cards are listed before the rest.</summary>
    public bool IsPinned { get; set; }

    /// <summary>The place the user dragged the card to; null until the cards of its note are reordered.</summary>
    public int? SortOrder { get; set; }

    /// <summary>When the text was last edited; null for a card never edited.</summary>
    public DateTime? UpdatedUtc { get; set; }
}
