using System.Buffers;
using System.Globalization;

namespace NotPad.Core.Capture;

/// <summary>One captured BGRA32 top-down frame, on a buffer rented from the shared array pool.</summary>
/// <remarks>
/// <para>
/// Pooled because an 8 MB frame every 125 ms would push 64 MB a second onto the large object heap and the
/// gen-2 pauses would drop frames. So whoever holds a frame disposes it on every path, including the
/// recorder's drop path; a forgotten buffer is never returned to the pool.
/// </para>
/// <para>
/// <see cref="Dispose"/> is idempotent.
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
