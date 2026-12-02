using System.Buffers.Binary;
using System.Diagnostics;
using NotPad.Core;
using NotPad.Core.Imaging;
using NotPad.Core.Models;
using NotPad.Core.Storage;
using NotPad.Services;
using Xunit;

namespace NotPad.Tests;

/// <summary>Video tiles: a small keyframe thumbnail, and a broken file tried once per session, not once per refresh.</summary>
public sealed class VideoThumbnailTests : IDisposable
{
    private const int PNG_WIDTH_OFFSET = 16;
    private const int SKIP_BUDGET_MS = 50;

    private readonly TestEnvironment _environment = new();
    private readonly ThumbnailService _thumbnails;

    public VideoThumbnailTests()
    {
        _thumbnails = new ThumbnailService(
            _environment.Paths, new AttachmentFileStore(_environment.Paths, _environment.Log), new SkiaImageCodec(), _environment.Log);
    }

    public void Dispose()
    {
        _thumbnails.Dispose();
        _environment.Dispose();
    }

    [Fact]
    public async Task LinkedVideo_GetsASmallThumbnailAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var clip = Path.Combine(_environment.RootDirectory, "clip.mp4");
        await TestFfmpeg.MakeClipAsync(clip, 4, 1280, 720, 30, withAudio: false, fragmented: false, CancellationToken.None);
        var attachment = LinkedVideo(clip, 4_000);

        await _thumbnails.PrepareThumbnailAsync(attachment, CancellationToken.None);

        var png = await File.ReadAllBytesAsync(_environment.Paths.GetThumbnailPath(attachment.Id), CancellationToken.None);
        var width = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(PNG_WIDTH_OFFSET));
        var height = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(PNG_WIDTH_OFFSET + sizeof(int)));
        Assert.InRange(width, 1, AppConstants.THUMBNAIL_MAX_EDGE);
        Assert.InRange(height, 1, AppConstants.THUMBNAIL_MAX_EDGE);
    }

    [Fact]
    public async Task CorruptVideo_FailsOnce_ThenIsSkippedAsync()
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var clip = _environment.CreateScratchFile("broken.mp4", new byte[4_096]);
        var attachment = LinkedVideo(clip, 10_000);
        var source = new FileInfo(clip);

        await _thumbnails.PrepareThumbnailAsync(attachment, CancellationToken.None);

        Assert.False(File.Exists(_environment.Paths.GetThumbnailPath(attachment.Id)));
        Assert.True(_thumbnails.Failures.ShouldSkip(attachment.Id, source.Length, source.LastWriteTimeUtc));

        var clock = Stopwatch.StartNew();
        await _thumbnails.PrepareThumbnailAsync(attachment, CancellationToken.None);
        Assert.True(clock.ElapsedMilliseconds < SKIP_BUDGET_MS, $"the skip took {clock.ElapsedMilliseconds} ms");

        _thumbnails.Invalidate(attachment.Id);
        Assert.False(_thumbnails.Failures.ShouldSkip(attachment.Id, source.Length, source.LastWriteTimeUtc));
    }

    private static Attachment LinkedVideo(string path, int durationMs) => new()
    {
        Kind = AttachmentKind.File,
        DisplayName = Path.GetFileName(path),
        FileName = string.Empty,
        ContentType = "video/mp4",
        LinkedPath = path,
        DurationMs = durationMs,
        ByteSize = new FileInfo(path).Length,
        CreatedUtc = DateTime.UtcNow
    };
}
