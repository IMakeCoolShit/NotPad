using System.Buffers;
using System.Globalization;

namespace NotPad.Core.Capture;

/// <summary>One captured BGRA32 top-down frame, on a buffer rented from the shared array pool.</summary>
/// <remarks>
/// <para>
/// <b>Pooling is not an optimisation here, it is the difference between working and not.</b> A
/// 1920x1080 frame is 8 MB and the recorder produces one every 125 ms. Allocating those would
/// push 64 MB a second straight into the large object heap, and the resulting gen-2 collections
/// would stall the capture thread badly enough to drop frames — during a recording, which is
/// the one time the app must not stutter.
/// </para>
/// <para>
/// The consequence is an ownership rule that every code path must honour: <b>whoever holds a
/// frame disposes it, on every path including exceptions.</b> The recorder's drop path is the
/// one most easily got wrong — when the encoder channel is full the capture thread must dispose
/// the frame it just took rather than letting it fall out of scope, because the pool never
/// notices a buffer that was simply forgotten. It just hands out a new 8 MB one next time.
/// </para>
/// <para>
/// <see cref="Dispose"/> is idempotent and safe to call from a <c>finally</c> that may run after
/// an earlier explicit dispose.
/// </para>
/// </remarks>
internal sealed class CapturedFrame : IDisposable
{
    /// <summary>Bytes per pixel in the BGRA32 layout every capture backend writes into this buffer.</summary>
    /// <remarks>
    /// Internal rather than private because <see cref="CapturedFrame"/> owns the buffer layout,
    /// and both native backends were each carrying their own private copy of the same 4.
    /// </remarks>
    internal const int BYTES_PER_PIXEL = 4;

    private byte[]? _buffer;

    public CapturedFrame(int width, int height, int stride)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentException(
                $"Frame dimensions must be positive but were {width.ToString(CultureInfo.InvariantCulture)}x{height.ToString(CultureInfo.InvariantCulture)}.",
                nameof(width));
        }

        if (stride < width * BYTES_PER_PIXEL)
        {
            throw new ArgumentException(
                $"Stride {stride.ToString(CultureInfo.InvariantCulture)} is too small for a {width.ToString(CultureInfo.InvariantCulture)}-pixel BGRA32 row.",
                nameof(stride));
        }

        Width = width;
        Height = height;
        Stride = stride;
        PixelByteLength = checked(stride * height);

        _buffer = ArrayPool<byte>.Shared.Rent(PixelByteLength);
    }

    public int Width { get; }

    public int Height { get; }

    public int Stride { get; }

    /// <summary>Bytes of <see cref="Buffer"/> that hold pixels. The rented array is usually longer.</summary>
    public int PixelByteLength { get; }

    /// <summary>The rented array. Its length is at least <see cref="PixelByteLength"/> and often more.</summary>
    public byte[] Buffer
    {
        get
        {
            ObjectDisposedException.ThrowIf(_buffer == null, this);
            return _buffer;
        }
    }

    public Span<byte> Span => Buffer.AsSpan(0, PixelByteLength);

    public ReadOnlySpan<byte> ReadOnlySpan => Buffer.AsSpan(0, PixelByteLength);

    public void Dispose()
    {
        var buffer = _buffer;
        if (buffer == null)
        {
            return;
        }

        _buffer = null;
        ArrayPool<byte>.Shared.Return(buffer);
    }
}
