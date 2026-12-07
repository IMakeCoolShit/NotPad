namespace NotPad.Core.Recording.Editing;

/// <summary>
/// Splits a stream of JPEGs written back to back (ffmpeg's <c>image2pipe</c> with <c>mjpeg</c>) into one image at a
/// time, each handed over as soon as its last byte has arrived.
/// </summary>
/// <remarks>
/// An image is found by walking its segments rather than by looking for the end marker's two bytes: a header's
/// contents are not escaped, so those bytes could appear inside one. In the compressed data a 0xFF is always followed
/// by a zero byte or a restart marker, so the first other marker after it ends the image.
/// </remarks>
internal sealed class JpegStreamReader(Stream source)
{
    private const int READ_CHUNK_BYTES = 64 * 1024;
    private const int INCOMPLETE = -1;
    private const byte MARKER = 0xFF;
    private const byte START_OF_IMAGE = 0xD8;
    private const byte END_OF_IMAGE = 0xD9;
    private const byte START_OF_SCAN = 0xDA;
    private const byte FIRST_RESTART = 0xD0;
    private const byte LAST_RESTART = 0xD7;
    private const byte TEMPORARY = 0x01;
    private const byte STUFFED = 0x00;

    private byte[] _buffer = new byte[READ_CHUNK_BYTES];
    private int _length;
    private bool _ended;

    /// <summary>The next whole image, or null once the stream has ended (anything left over is not an image).</summary>
    /// <exception cref="InvalidDataException">The stream holds something that is not a JPEG.</exception>
    public async Task<byte[]?> ReadNextAsync(CancellationToken cancellationToken)
    {
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var end = _length == 0 ? INCOMPLETE : CompleteLength(_buffer.AsSpan(0, _length));
            if (end != INCOMPLETE)
            {
                var image = _buffer.AsSpan(0, end).ToArray();
                _buffer.AsSpan(end, _length - end).CopyTo(_buffer);
                _length -= end;
                return image;
            }

            if (_ended)
            {
                return null;
            }

            if (_buffer.Length - _length < READ_CHUNK_BYTES)
            {
                Array.Resize(ref _buffer, _buffer.Length * 2);
            }

            var read = await source.ReadAsync(_buffer.AsMemory(_length, READ_CHUNK_BYTES), cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                _ended = true;
            }

            _length += read;
        }
    }

    /// <summary>How many bytes the image at the start of <paramref name="data"/> takes, or <see cref="INCOMPLETE"/>.</summary>
    /// <exception cref="InvalidDataException"><paramref name="data"/> does not start with a JPEG.</exception>
    internal static int CompleteLength(ReadOnlySpan<byte> data)
    {
        if (data.Length < 2)
        {
            return INCOMPLETE;
        }

        if (data[0] != MARKER || data[1] != START_OF_IMAGE)
        {
            throw new InvalidDataException("The stream is not a run of JPEG images.");
        }

        var at = 2;
        while (true)
        {
            if (at + 1 >= data.Length)
            {
                return INCOMPLETE;
            }

            if (data[at] != MARKER)
            {
                throw new InvalidDataException("A JPEG segment does not start with a marker.");
            }

            var marker = data[at + 1];
            if (marker == MARKER)
            {
                // Fill before a marker.
                at++;
                continue;
            }

            if (marker == END_OF_IMAGE)
            {
                return at + 2;
            }

            if (marker == TEMPORARY || marker is >= FIRST_RESTART and <= LAST_RESTART)
            {
                at += 2;
                continue;
            }

            if (at + 3 >= data.Length)
            {
                return INCOMPLETE;
            }

            at += 2 + ((data[at + 2] << 8) | data[at + 3]);
            if (marker == START_OF_SCAN && (at = EndOfScan(data, at)) == INCOMPLETE)
            {
                return INCOMPLETE;
            }
        }
    }

    /// <summary>Where the compressed data from <paramref name="at"/> ends: at the next real marker.</summary>
    private static int EndOfScan(ReadOnlySpan<byte> data, int at)
    {
        for (; at + 1 < data.Length; at++)
        {
            if (data[at] == MARKER && data[at + 1] != STUFFED && data[at + 1] is not (>= FIRST_RESTART and <= LAST_RESTART))
            {
                return at;
            }
        }

        return INCOMPLETE;
    }
}
