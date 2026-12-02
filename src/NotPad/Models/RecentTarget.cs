namespace NotPad.Models;

/// <summary>A note the quick-note box recently sent to, offered again in the target picker.</summary>
internal sealed class RecentTarget
{
    public Guid NoteId { get; set; }

    /// <summary>The title when last sent to; a renamed note shows its new title once loaded.</summary>
    public string Title { get; set; } = null!;
}
