using NotPad.Core.Data;
using NotPad.Core.Services;
using NotPad.Core.Storage;

namespace NotPad.Tests;

/// <summary>A real <see cref="NoteService"/> over a test environment's database, for ViewModel tests that need the store.</summary>
internal static class TestNotes
{
    public static NoteService CreateService(TestEnvironment environment, TimeProvider? time = null) => new(
        new NoteRepository(environment.ConnectionFactory),
        new AttachmentRepository(environment.ConnectionFactory),
        new QuickNoteRepository(environment.ConnectionFactory),
        new AttachmentFileStore(environment.Paths, environment.Log),
        environment.Paths,
        new LanguageCatalog(),
        environment.Log,
        new NoteVersionRepository(environment.ConnectionFactory),
        time ?? TimeProvider.System);
}
