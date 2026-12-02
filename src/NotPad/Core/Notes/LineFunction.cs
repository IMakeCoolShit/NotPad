namespace NotPad.Core.Notes;

/// <summary>What a line is, set beside the text and never part of it.</summary>
/// <remarks>
/// These values live in memory only. The stored form is a letter code per function, defined in
/// <see cref="LineFunctionCodec"/>, so the enum can be reordered without touching saved notes.
/// </remarks>
internal enum LineFunction
{
    None = 0,
    ToDo = 1,
    InProgress = 2,
    InReview = 3,
    Done = 4,
    Comment = 5,
    Note = 6
}
