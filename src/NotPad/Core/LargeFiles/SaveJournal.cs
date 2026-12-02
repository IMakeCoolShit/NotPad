using System.Buffers.Binary;

namespace NotPad.Core.LargeFiles;

/// <summary>One step of a save: move a range of the file, or write a run of bytes at an offset.</summary>
internal readonly struct JournalOp
{
    public const byte MOVE_KIND = 0;
    public const byte WRITE_KIND = 1;

    public byte Kind { get; init; }

    public long Src { get; init; }

    public long Dest { get; init; }

    public long Length { get; init; }

    public byte[] Bytes { get; init; }

    public static JournalOp Move(long src, long dest, long length) => new() { Kind = MOVE_KIND, Src = src, Dest = dest, Length = length, Bytes = [] };

    public static JournalOp Write(long dest, byte[] bytes) => new() { Kind = WRITE_KIND, Dest = dest, Length = bytes.Length, Bytes = bytes };
}

/// <summary>The recorded intent of a save: enough to complete an interrupted in-place write.</summary>
internal sealed class JournalPlan
{
    public required bool Grow { get; init; }

    public required long BomLength { get; init; }

    public required long OriginalLength { get; init; }

    public required long FinalLength { get; init; }

    /// <summary>How far the save has durably progressed. Grow shrinks it from FinalLength; shrink grows it from BomLength.</summary>
    public long Frontier { get; set; }

    public required IReadOnlyList<JournalOp> Ops { get; init; }

    /// <summary>A move chunk written to the journal but not yet confirmed in the file. Null if none.</summary>
    public (long Dest, long FrontierAfter, byte[] Bytes)? Pending { get; set; }
}

/// <summary>
/// A crash-safe record of an in-place save. It holds the plan (only the changed bytes plus a little
/// metadata — never a copy of the file), a durable <c>Frontier</c> marking how far the save has got, and
/// a single rolling <i>pending</i> chunk: the bytes of the move currently in flight. Because an
/// overlapping shift clobbers its own source as it runs, that in-flight chunk is written here first, so a
/// crash mid-shift is completed from the journal rather than from the (now partly overwritten) file. The
/// journal never grows past one chunk beyond the changed bytes, so it stays small however large the file.
/// </summary>
internal static class SaveJournal
{
    /// <summary>The unit a move is journaled and flushed in. Settable so tests can force many chunks.</summary>
    internal static int ChunkBytes = 8 << 20;   // 8 MiB

    private const string SUFFIX = ".notpad-save-journal";

    private const int OFF_FRONTIER = 8;
    private const int OFF_PENDING_ACTIVE = 41;
    private const int OFF_PENDING_DEST = 42;
    private const int OFF_PENDING_FRONTIER = 50;
    private const int OFF_PENDING_LEN = 58;
    private const int OFF_PENDING_REGION = 62;
    private const int OFF_OP_COUNT = 70;
    private const int OPS_START = 74;

    private static ReadOnlySpan<byte> Magic => "NPJRNL02"u8;

    public static string PathFor(string file) => file + SUFFIX;

    public static bool Exists(string file) => File.Exists(PathFor(file));

    /// <summary>Writes the plan and returns the open journal stream so progress can be recorded on it.</summary>
    public static async Task<FileStream> BeginAsync(string file, JournalPlan plan, CancellationToken cancellationToken)
    {
        FileStream stream = new(PathFor(file), FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 16, FileOptions.Asynchronous);

        using MemoryStream head = new();
        head.Write(Magic);                               // 0
        WriteLong(head, plan.Frontier);                  // 8
        head.WriteByte(plan.Grow ? (byte)1 : (byte)0);   // 16
        WriteLong(head, plan.BomLength);                 // 17
        WriteLong(head, plan.OriginalLength);            // 25
        WriteLong(head, plan.FinalLength);               // 33
        head.WriteByte(0);                               // 41 pending active
        WriteLong(head, 0);                              // 42 pending dest
        WriteLong(head, 0);                              // 50 pending frontier-after
        WriteInt(head, 0);                               // 58 pending len
        WriteLong(head, 0);                              // 62 pending region offset (filled below)
        WriteInt(head, plan.Ops.Count);                  // 70

        foreach (var op in plan.Ops)
        {
            head.WriteByte(op.Kind);
            if (op.Kind == JournalOp.MOVE_KIND)
            {
                WriteLong(head, op.Src);
                WriteLong(head, op.Dest);
                WriteLong(head, op.Length);
            }
            else
            {
                WriteLong(head, op.Dest);
                WriteInt(head, op.Bytes.Length);
                head.Write(op.Bytes);
            }
        }

        var pendingRegion = (int)head.Length;
        var bytes = head.GetBuffer();
        BinaryPrimitives.WriteInt64LittleEndian(bytes.AsSpan(OFF_PENDING_REGION, 8), pendingRegion);

        await stream.WriteAsync(bytes.AsMemory(0, (int)head.Length), cancellationToken);
        stream.Flush(flushToDisk: true);
        return stream;
    }

    /// <summary>Records a move chunk to the journal (durably) before it is written to the file.</summary>
    public static async Task SetPendingAsync(FileStream journal, long dest, long frontierAfter, ReadOnlyMemory<byte> bytes, CancellationToken cancellationToken)
    {
        var region = ReadPendingRegionOffset(journal);
        journal.Seek(region, SeekOrigin.Begin);
        await journal.WriteAsync(bytes, cancellationToken);

        var meta = new byte[OFF_PENDING_REGION - OFF_PENDING_ACTIVE];   // active(1) dest(8) frontier(8) len(4)
        meta[0] = 1;
        BinaryPrimitives.WriteInt64LittleEndian(meta.AsSpan(OFF_PENDING_DEST - OFF_PENDING_ACTIVE), dest);
        BinaryPrimitives.WriteInt64LittleEndian(meta.AsSpan(OFF_PENDING_FRONTIER - OFF_PENDING_ACTIVE), frontierAfter);
        BinaryPrimitives.WriteInt32LittleEndian(meta.AsSpan(OFF_PENDING_LEN - OFF_PENDING_ACTIVE), bytes.Length);
        journal.Seek(OFF_PENDING_ACTIVE, SeekOrigin.Begin);
        await journal.WriteAsync(meta, cancellationToken);
        journal.Flush(flushToDisk: true);
    }

    /// <summary>Clears the pending chunk and records the new durable frontier (the file is flushed by the caller first).</summary>
    public static async Task CommitAsync(FileStream journal, long frontier, CancellationToken cancellationToken)
    {
        var slot = new byte[9];
        BinaryPrimitives.WriteInt64LittleEndian(slot, frontier);   // OFF_FRONTIER
        journal.Seek(OFF_FRONTIER, SeekOrigin.Begin);
        await journal.WriteAsync(slot.AsMemory(0, 8), cancellationToken);
        journal.Seek(OFF_PENDING_ACTIVE, SeekOrigin.Begin);
        await journal.WriteAsync(slot.AsMemory(8, 1), cancellationToken);   // active = 0
        journal.Flush(flushToDisk: true);
    }

    public static void Delete(string file)
    {
        try
        {
            var journal = PathFor(file);
            if (File.Exists(journal))
            {
                File.Delete(journal);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <summary>Reads a journal, or null if there is none or it is unreadable (then no save had begun).</summary>
    public static JournalPlan? Read(string file)
    {
        var path = PathFor(file);
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var bytes = File.ReadAllBytes(path);
            if (bytes.Length < OPS_START || !bytes.AsSpan(0, 8).SequenceEqual(Magic))
            {
                return null;
            }

            var frontier = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(OFF_FRONTIER, 8));
            var grow = bytes[16] == 1;
            var bom = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(17, 8));
            var original = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(25, 8));
            var final = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(33, 8));
            var pendingActive = bytes[OFF_PENDING_ACTIVE] == 1;
            var pendingDest = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(OFF_PENDING_DEST, 8));
            var pendingFrontier = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(OFF_PENDING_FRONTIER, 8));
            var pendingLen = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(OFF_PENDING_LEN, 4));
            var pendingRegion = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(OFF_PENDING_REGION, 8));
            var opCount = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(OFF_OP_COUNT, 4));

            var pos = OPS_START;
            List<JournalOp> ops = new(opCount);
            for (var i = 0; i < opCount; i++)
            {
                var kind = bytes[pos];
                pos += 1;
                if (kind == JournalOp.MOVE_KIND)
                {
                    var src = ReadLong(bytes, ref pos);
                    var dest = ReadLong(bytes, ref pos);
                    var length = ReadLong(bytes, ref pos);
                    ops.Add(JournalOp.Move(src, dest, length));
                }
                else
                {
                    var dest = ReadLong(bytes, ref pos);
                    var length = ReadInt(bytes, ref pos);
                    var data = bytes.AsSpan(pos, length).ToArray();
                    pos += length;
                    ops.Add(JournalOp.Write(dest, data));
                }
            }

            (long, long, byte[])? pending = null;
            if (pendingActive && pendingLen > 0 && pendingRegion + pendingLen <= bytes.Length)
            {
                pending = (pendingDest, pendingFrontier, bytes.AsSpan((int)pendingRegion, pendingLen).ToArray());
            }

            return new JournalPlan
            {
                Grow = grow,
                BomLength = bom,
                OriginalLength = original,
                FinalLength = final,
                Frontier = frontier,
                Ops = ops,
                Pending = pending,
            };
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException or IndexOutOfRangeException)
        {
            return null;
        }
    }

    private static long ReadPendingRegionOffset(FileStream journal)
    {
        Span<byte> slot = stackalloc byte[8];
        journal.Seek(OFF_PENDING_REGION, SeekOrigin.Begin);
        journal.ReadExactly(slot);
        return BinaryPrimitives.ReadInt64LittleEndian(slot);
    }

    private static void WriteLong(Stream stream, long value)
    {
        Span<byte> b = stackalloc byte[8];
        BinaryPrimitives.WriteInt64LittleEndian(b, value);
        stream.Write(b);
    }

    private static void WriteInt(Stream stream, int value)
    {
        Span<byte> b = stackalloc byte[4];
        BinaryPrimitives.WriteInt32LittleEndian(b, value);
        stream.Write(b);
    }

    private static long ReadLong(byte[] bytes, ref int pos)
    {
        var value = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(pos, 8));
        pos += 8;
        return value;
    }

    private static int ReadInt(byte[] bytes, ref int pos)
    {
        var value = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(pos, 4));
        pos += 4;
        return value;
    }
}
