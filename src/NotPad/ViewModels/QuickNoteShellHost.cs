namespace NotPad.ViewModels;

/// <summary>An <see cref="IQuickNoteHost"/> made of one delegate per member.</summary>
/// <remarks>
/// The shell builds it from its own methods; tests build the same class from lambdas, so there is no fake to keep in step
/// with the interface.
/// </remarks>
internal sealed class QuickNoteShellHost(
    Func<Guid, string, CancellationToken, Task<NoteAppendReceipt>> append,
    Func<string, CancellationToken, Task<Guid>> createNote,
    Func<Guid, Task> openNote,
    Func<string, Task> copyText,
    Action<string> showStatus,
    Func<NotePickerViewModel> createPicker) : IQuickNoteHost
{
    public Task<NoteAppendReceipt> AppendToNoteAsync(Guid noteId, string text, CancellationToken cancellationToken = default) =>
        append(noteId, text, cancellationToken);

    public Task<Guid> CreateNoteAsync(string text, CancellationToken cancellationToken = default) => createNote(text, cancellationToken);

    public Task OpenNoteAsync(Guid noteId) => openNote(noteId);

    public Task CopyTextAsync(string text) => copyText(text);

    public void ShowStatus(string message) => showStatus(message);

    public NotePickerViewModel CreatePicker() => createPicker();
}
