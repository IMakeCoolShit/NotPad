using System.Buffers.Binary;
using NotPad.Core;
using NotPad.Core.Imaging;
using NotPad.Core.Models;
using NotPad.Core.Storage;
using NotPad.Services;
using Xunit;

namespace NotPad.Tests;

/// <summary>Thumbnails cached by an older renderer are redrawn once, not kept forever.</summary>
public sealed class ThumbnailCacheVersionTests : IDisposable
{
    private const int PNG_WIDTH_OFFSET = 16;
    private const int WIDTH = 40;
    private const int HEIGHT = 20;
    private const int STALE_EDGE = 1;

    private readonly TestEnvironment _environment = new();
    private readonly SkiaImageCodec _codec = new();
    private readonly AttachmentFileStore _fileStore;

    public ThumbnailCacheVersionTests()
    {
        _fileStore = new AttachmentFileStore(_environment.Paths, _environment.Log);
    }

    public void Dispose() => _environment.Dispose();

    [Fact]
    public async Task ThumbnailFromAnOlderRenderer_IsRedrawnAsync()
    {
        var attachment = StoreImage();

        // A sideways JPEG thumbnail cached before orientation was honoured would otherwise be served forever.
        Directory.CreateDirectory(_environment.Paths.ThumbnailsDirectory);
        await File.WriteAllBytesAsync(_environment.Paths.GetThumbnailPath(attachment.Id), MakePng(STALE_EDGE, STALE_EDGE), CancellationToken.None);

        using (var thumbnails = CreateService())
        {
            await thumbnails.PrepareThumbnailAsync(attachment, CancellationToken.None);
        }

        Assert.Equal(WIDTH, ReadCachedWidth(attachment));
    }

    [Fact]
    public async Task ThumbnailFromTheCurrentRenderer_IsKeptAcrossSessionsAsync()
    {
        var attachment = StoreImage();

        using (var first = CreateService())
        {
            await first.PrepareThumbnailAsync(attachment, CancellationToken.None);
        }

        // Stand-in for "already drawn by this renderer": a second session must read it, not redraw it.
        await File.WriteAllBytesAsync(_environment.Paths.GetThumbnailPath(attachment.Id), MakePng(STALE_EDGE, STALE_EDGE), CancellationToken.None);

        using (var second = CreateService())
        {
            await second.PrepareThumbnailAsync(attachment, CancellationToken.None);
        }

        Assert.Equal(STALE_EDGE, ReadCachedWidth(attachment));
    }

    private ThumbnailService CreateService() => new(_environment.Paths, _fileStore, _codec, _environment.Log);

    private Attachment StoreImage()
    {
        Attachment attachment = new()
        {
            Kind = AttachmentKind.Image,
            DisplayName = "shot",
            FileName = FileNameSanitizer.CreateStoredName(Guid.NewGuid(), AppConstants.PNG_EXTENSION),
            ContentType = AppConstants.PNG_CONTENT_TYPE,
            Width = WIDTH,
            Height = HEIGHT,
            CreatedUtc = DateTime.UtcNow
        };

        var path = _fileStore.GetFullPath(attachment.FileName);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, MakePng(WIDTH, HEIGHT));
        return attachment;
    }

    private int ReadCachedWidth(Attachment attachment)
    {
        var png = File.ReadAllBytes(_environment.Paths.GetThumbnailPath(attachment.Id));
        return BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(PNG_WIDTH_OFFSET));
    }

    private byte[] MakePng(int width, int height) =>
        _codec.EncodePng(new byte[width * height * 4], width, height, width * 4, maxLongEdge: 0);
}
