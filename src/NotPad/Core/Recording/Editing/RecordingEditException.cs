namespace NotPad.Core.Recording.Editing;

/// <summary>
/// An edit, or a recording, the editor cannot go on with: nothing left, ffmpeg missing, a file gone, a failed cut.
/// The message is written for the user and is shown as it is.
/// </summary>
/// <remarks>
/// Its own type so the editor catches only these refusals; an <see cref="InvalidOperationException"/> from a real bug
/// still reaches the app's error handling instead of being shown as if it were an ordinary answer.
/// </remarks>
internal sealed class RecordingEditException(string message, Exception? innerException = null)
    : Exception(message, innerException);
