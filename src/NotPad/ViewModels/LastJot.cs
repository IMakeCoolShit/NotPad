using NotPad.Core.Models;
using NotPad.Models;

namespace NotPad.ViewModels;

/// <summary>The last jot the quick-note box sent, kept so it can be taken back out. The box keeps at most one.</summary>
/// <param name="Target">Where it went.</param>
/// <param name="NoteId">The note that received it: the Inbox, the picked note, or the note the card sits beside.</param>
/// <param name="Appended">
/// Exactly what was added: for a note, the text the append wrote (its separating newline and any stamp included), which
/// undo compares against the end of the note; for a card, the card's text.
/// </param>
/// <param name="Card">The card that was added; set only for <see cref="QuickCaptureTarget.CurrentNote"/>.</param>
/// <param name="Sent">What the user typed, before any stamp; put back into an empty box when the jot is taken out.</param>
internal sealed record LastJot(QuickCaptureTarget Target, Guid NoteId, string Appended, QuickNote? Card, string Sent);
