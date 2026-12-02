using System.Buffers.Binary;

namespace NotPad.Core.Recording;

/// <summary>Walks the top-level boxes of an MP4 and reads the movie duration, without ffprobe.</summary>
/// <remarks>
/// <para>
/// The finalizer has to know whether a remux really produced a progressive file before it throws
/// the fragmented one away, and "ffmpeg exited 0" is not that: a remux of a recording whose audio
/// never arrived exits 0 with a zero-length movie. Reading <c>moov</c>/<c>mdat</c> order and the
/// <c>mvhd</c> duration is a few hundred bytes of I/O and has no process to hang.
/// </para>
/// <para>
/// Malformed content never throws: a size that is too small or runs past the end stops the walk,
/// and the layout reports what was found up to there. Only real I/O failures propagate.
/// </para>
/// </remarks>
internal static class Mp4BoxInspector
{
    /// <summary>A real file has a handful of top-level boxes, a fragmented one a few per second; this bounds a hostile one.</summary>
    private const int MAX_TOP_LEVEL_BOXES = 4_096;
    private const int BOX_HEADER_BYTES = 8;
    private const int LARGE_SIZE_BYTES = 8;

    /// <summary>mvhd and mehd are tiny; anything bigger is not one this reader understands.</summary>
    private const int MAX_HEADER_BOX_BYTES = 256;

    public static Mp4Layout Inspect(string path)
    {
        using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Inspect(stream);
    }

    internal static Mp4Layout Inspect(Stream stream)
    {
        var hasFtyp = false;
        var hasMoov = false;
        var moovBeforeMdat = false;
        var isFragmented = false;
        var sawMdat = false;
        long durationMs = 0;

        var length = stream.Length;
        long position = 0;
        Span<byte> header = stackalloc byte[BOX_HEADER_BYTES];
        Span<byte> large = stackalloc byte[LARGE_SIZE_BYTES];

        for (var count = 0; count < MAX_TOP_LEVEL_BOXES && position + BOX_HEADER_BYTES <= length; count++)
        {
            stream.Position = position;
            if (!TryReadExactly(stream, header))
            {
                break;
            }

            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            var type = ReadType(header[4..]);
            var headerBytes = BOX_HEADER_BYTES;

            if (size == 1)
            {
                if (!TryReadExactly(stream, large))
                {
                    break;
                }

                var largeSize = BinaryPrimitives.ReadUInt64BigEndian(large);
                size = largeSize > long.MaxValue ? -1 : (long)largeSize;
                headerBytes += LARGE_SIZE_BYTES;
            }
            else if (size == 0)
            {
                size = length - position;
            }

            if (size < headerBytes || position + size > length)
            {
                break;
            }

            switch (type)
            {
                case "ftyp":
                    hasFtyp = true;
                    break;
                case "moov":
                    hasMoov = true;
                    moovBeforeMdat = !sawMdat;
                    durationMs = ReadMovieDuration(stream, position + headerBytes, position + size);
                    break;
                case "mdat":
                    sawMdat = true;
                    break;
                case "moof":
                    isFragmented = true;
                    break;
            }

            position += size;
        }

        return new Mp4Layout(hasFtyp, hasMoov, hasMoov && moovBeforeMdat, isFragmented, durationMs);
    }

    /// <summary>The mvhd duration, or mvex/mehd's (in mvhd's timescale) when mvhd says zero, as a fragmented file's empty moov does.</summary>
    private static long ReadMovieDuration(Stream stream, long start, long end)
    {
        uint timescale = 0;
        ulong duration = 0;
        ulong fragmentDuration = 0;
        foreach (var (type, bodyStart, bodyEnd) in EnumerateChildren(stream, start, end))
        {
            if (type == "mvhd")
            {
                (timescale, duration) = ReadMvhd(stream, bodyStart, bodyEnd);
            }
            else if (type == "mvex")
            {
                foreach (var (childType, childStart, childEnd) in EnumerateChildren(stream, bodyStart, bodyEnd))
                {
                    if (childType == "mehd")
                    {
                        fragmentDuration = ReadMehd(stream, childStart, childEnd);
                    }
                }
            }
        }

        return ToMilliseconds(duration > 0 ? duration : fragmentDuration, timescale);
    }

    private static List<(string Type, long BodyStart, long BodyEnd)> EnumerateChildren(Stream stream, long start, long end)
    {
        List<(string, long, long)> children = [];
        Span<byte> header = stackalloc byte[BOX_HEADER_BYTES];
        var position = start;
        while (position + BOX_HEADER_BYTES <= end && children.Count < MAX_TOP_LEVEL_BOXES)
        {
            stream.Position = position;
            if (!TryReadExactly(stream, header))
            {
                break;
            }

            long size = BinaryPrimitives.ReadUInt32BigEndian(header);
            if (size < BOX_HEADER_BYTES || position + size > end)
            {
                break;
            }

            children.Add((ReadType(header[4..]), position + BOX_HEADER_BYTES, position + size));
            position += size;
        }

        return children;
    }

    /// <summary>Timescale and duration from mvhd: version 0 holds 32-bit fields, version 1 64-bit ones.</summary>
    private static (uint Timescale, ulong Duration) ReadMvhd(Stream stream, long bodyStart, long bodyEnd)
    {
        var body = ReadBody(stream, bodyStart, bodyEnd);
        if (body.Length >= 32 && body[0] == 1)
        {
            return (BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(20)), BinaryPrimitives.ReadUInt64BigEndian(body.AsSpan(24)));
        }

        if (body.Length >= 20 && body[0] == 0)
        {
            return (BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(12)), BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(16)));
        }

        return (0, 0);
    }

    private static ulong ReadMehd(Stream stream, long bodyStart, long bodyEnd)
    {
        var body = ReadBody(stream, bodyStart, bodyEnd);
        if (body.Length >= 12 && body[0] == 1)
        {
            return BinaryPrimitives.ReadUInt64BigEndian(body.AsSpan(4));
        }

        return body.Length >= 8 ? BinaryPrimitives.ReadUInt32BigEndian(body.AsSpan(4)) : 0;
    }

    private static long ToMilliseconds(ulong duration, uint timescale)
    {
        if (timescale == 0 || duration == ulong.MaxValue || duration == uint.MaxValue)
        {
            return 0;
        }

        var milliseconds = (UInt128)duration * 1000 / timescale;
        return milliseconds > long.MaxValue ? 0 : (long)milliseconds;
    }

    private static byte[] ReadBody(Stream stream, long bodyStart, long bodyEnd)
    {
        var length = (int)Math.Min(bodyEnd - bodyStart, MAX_HEADER_BOX_BYTES);
        if (length <= 0)
        {
            return [];
        }

        var body = new byte[length];
        stream.Position = bodyStart;
        return TryReadExactly(stream, body) ? body : [];
    }

    private static string ReadType(ReadOnlySpan<byte> type) =>
        string.Create(4, type.ToArray(), static (chars, bytes) =>
        {
            for (var index = 0; index < 4; index++)
            {
                chars[index] = (char)bytes[index];
            }
        });

    private static bool TryReadExactly(Stream stream, Span<byte> buffer)
    {
        var total = 0;
        while (total < buffer.Length)
        {
            var read = stream.Read(buffer[total..]);
            if (read == 0)
            {
                return false;
            }

            total += read;
        }

        return true;
    }
}
