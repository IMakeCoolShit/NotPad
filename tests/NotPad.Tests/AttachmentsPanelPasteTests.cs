using System.Buffers.Binary;
using Avalonia.Headless;
using NotPad.Core;
using NotPad.Services;
using NotPad.ViewModels;
using Xunit;

namespace NotPad.Tests;

/// <summary>The quick-note box pastes an image into whichever note the jot goes to, not only the one the panel shows.</summary>
public sealed class AttachmentsPanelPasteTests
{
    private static readonly Lazy<HeadlessUnitTestSession> _session = TestHeadless.Session;

    [Fact]
    public Task PasteIntoAnotherNote_AttachesThereAndReturnsTheNameAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);
                var shown = await services.Notes.CreateAsync("shown", cancellationToken: CancellationToken.None);
                var other = await services.Notes.CreateAsync("other", cancellationToken: CancellationToken.None);

                StatusBarViewModel statusBar = new();
                CaptureOptionsViewModel captureOptions = new(services.Capture, services.AppMeta, services.Dialogs, services.Log);
                using AttachmentsPanelViewModel panel = new(
                    services.Attachments,
                    services.Capture,
                    services.Thumbnails,
                    new ImageClipboard(MakePng()),
                    services.Shell,
                    services.FileStore,
                    services.Paths,
                    services.Mp4Exporter,
                    captureOptions,
                    statusBar,
                    services.Dialogs,
                    services.Log)
                {
                    NoteId = shown.Id
                };

                var names = await panel.PasteAttachmentsFromClipboardAsync(other.Id);

                var name = Assert.Single(names);
                Assert.StartsWith("Pasted ", name, StringComparison.Ordinal);
                var stored = await services.AttachmentRows.ListForNoteAsync(other.Id, CancellationToken.None);
                Assert.Equal(name, Assert.Single(stored).DisplayName);
                Assert.Empty(await services.AttachmentRows.ListForNoteAsync(shown.Id, CancellationToken.None));
                Assert.Empty(panel.Items);
                return true;
            },
            CancellationToken.None);

    [Fact]
    public Task PasteFromTheBoxIntoTheShownNote_FileThatCannotBeLinked_IsAStatusNotADialogAsync() =>
        _session.Value.Dispatch(
            async () =>
            {
                using TestEnvironment environment = new();
                using AppServices services = new();
                await services.InitializeAsync(CancellationToken.None);
                var shown = await services.Notes.CreateAsync("shown", cancellationToken: CancellationToken.None);
                var missing = Path.Combine(services.Paths.RootDirectory, "gone.txt");

                ScriptedDialogs dialogs = new();
                StatusBarViewModel statusBar = new();
                CaptureOptionsViewModel captureOptions = new(services.Capture, services.AppMeta, dialogs, services.Log);
                using AttachmentsPanelViewModel panel = new(
                    services.Attachments,
                    services.Capture,
                    services.Thumbnails,
                    new FilesClipboard([missing]),
                    services.Shell,
                    services.FileStore,
                    services.Paths,
                    services.Mp4Exporter,
                    captureOptions,
                    statusBar,
                    dialogs,
                    services.Log)
                {
                    NoteId = shown.Id
                };

                var names = await panel.PasteAttachmentsFromClipboardAsync(shown.Id);

                Assert.Empty(names);
                Assert.Empty(dialogs.Errors);
                Assert.Contains("gone.txt", statusBar.WarningText, StringComparison.Ordinal);
                return true;
            },
            CancellationToken.None);

    /// <summary>A minimal valid PNG header and end chunk, enough for the store to accept it as an image.</summary>
    internal static byte[] MakePng()
    {
        byte[] header = new byte[13];
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(0, 4), 1);
        BinaryPrimitives.WriteInt32BigEndian(header.AsSpan(4, 4), 1);
        header[8] = 8;
        header[9] = 6;

        using MemoryStream stream = new();
        stream.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        WriteChunk(stream, "IHDR"u8, header);
        WriteChunk(stream, "IEND"u8, []);
        return stream.ToArray();
    }

    private static void WriteChunk(Stream stream, ReadOnlySpan<byte> type, ReadOnlySpan<byte> data)
    {
        Span<byte> word = stackalloc byte[4];
        BinaryPrimitives.WriteInt32BigEndian(word, data.Length);
        stream.Write(word);
        stream.Write(type);
        stream.Write(data);

        var covered = new byte[type.Length + data.Length];
        type.CopyTo(covered);
        data.CopyTo(covered.AsSpan(type.Length));
        BinaryPrimitives.WriteUInt32BigEndian(word, Crc32.Compute(covered));
        stream.Write(word);
    }

    private sealed class ImageClipboard(byte[] png) : IClipboardService
    {
        public bool IsAvailable => true;

        public Task<byte[]?> TryGetImagePngAsync() => Task.FromResult<byte[]?>(png);

        public Task<IReadOnlyList<string>> TryGetFilePathsAsync() => Task.FromResult<IReadOnlyList<string>>([]);

        public Task<string?> TryGetTextAsync() => Task.FromResult<string?>(null);

        public Task SetTextAsync(string text) => Task.CompletedTask;

        public Task<bool> SetImageAsync(ReadOnlyMemory<byte> png) => Task.FromResult(false);

        public Task<bool> SetFilesAsync(IReadOnlyList<string> paths) => Task.FromResult(false);
    }

    private sealed class FilesClipboard(IReadOnlyList<string> files) : IClipboardService
    {
        public bool IsAvailable => true;

        public Task<byte[]?> TryGetImagePngAsync() => Task.FromResult<byte[]?>(null);

        public Task<IReadOnlyList<string>> TryGetFilePathsAsync() => Task.FromResult(files);

        public Task<string?> TryGetTextAsync() => Task.FromResult<string?>(null);

        public Task SetTextAsync(string text) => Task.CompletedTask;

        public Task<bool> SetImageAsync(ReadOnlyMemory<byte> png) => Task.FromResult(false);

        public Task<bool> SetFilesAsync(IReadOnlyList<string> paths) => Task.FromResult(false);
    }
}
