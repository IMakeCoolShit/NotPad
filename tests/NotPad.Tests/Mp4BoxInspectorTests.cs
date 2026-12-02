using System.Buffers.Binary;
using System.Text;
using NotPad.Core.Recording;
using Xunit;

namespace NotPad.Tests;

/// <summary>The top-level MP4 box walk, on hand-built byte arrays.</summary>
public sealed class Mp4BoxInspectorTests
{
    private const uint TIMESCALE = 1_000;

    [Fact]
    public void ProgressiveFile_MoovBeforeMdat_WithDuration()
    {
        var layout = Inspect(Box("ftyp", new byte[8]), Box("moov", Box("mvhd", MvhdV0(TIMESCALE, 6_000))), Box("mdat", new byte[64]));

        Assert.Equal(new Mp4Layout(true, true, true, false, 6_000), layout);
    }

    [Fact]
    public void MoovAfterMdat_IsNotFastStart()
    {
        var layout = Inspect(Box("ftyp", new byte[8]), Box("mdat", new byte[64]), Box("moov", Box("mvhd", MvhdV0(TIMESCALE, 1_000))));

        Assert.True(layout.HasMoov);
        Assert.False(layout.MoovBeforeMdat);
    }

    [Fact]
    public void MvhdVersion1_ReadsSixtyFourBitDuration()
    {
        var layout = Inspect(Box("ftyp", new byte[8]), Box("moov", Box("mvhd", MvhdV1(90_000, 90_000L * 7_200))));

        Assert.Equal(7_200_000, layout.DurationMs);
    }

    [Fact]
    public void FragmentedFile_UsesMehdDuration()
    {
        var moov = Box("moov", Concat(Box("mvhd", MvhdV0(TIMESCALE, 0)), Box("mvex", Box("mehd", MehdV0(4_500)))));

        var layout = Inspect(Box("ftyp", new byte[8]), moov, Box("moof", new byte[16]), Box("mdat", new byte[32]));

        Assert.True(layout.IsFragmented);
        Assert.Equal(4_500, layout.DurationMs);
    }

    [Fact]
    public void LargeSizeBox_IsWalkedPast()
    {
        var largeMdat = new byte[16 + 32];
        BinaryPrimitives.WriteUInt32BigEndian(largeMdat, 1);
        Encoding.ASCII.GetBytes("mdat").CopyTo(largeMdat, 4);
        BinaryPrimitives.WriteUInt64BigEndian(largeMdat.AsSpan(8), (ulong)largeMdat.Length);

        var layout = Inspect(Box("ftyp", new byte[8]), largeMdat, Box("moov", Box("mvhd", MvhdV0(TIMESCALE, 2_000))));

        Assert.True(layout.HasMoov);
        Assert.False(layout.MoovBeforeMdat);
        Assert.Equal(2_000, layout.DurationMs);
    }

    [Fact]
    public void TruncatedBox_ReturnsWhatWasSeen()
    {
        var whole = Concat(Box("ftyp", new byte[8]), Box("moov", Box("mvhd", MvhdV0(TIMESCALE, 1_000))));

        var layout = Inspect(whole[..(whole.Length - 5)]);

        Assert.True(layout.HasFtyp);
        Assert.False(layout.HasMoov);
    }

    [Fact]
    public void FortyBytesOfJunk_HasNoMoov()
    {
        var junk = new byte[40];
        new Random(7).NextBytes(junk);

        var layout = Inspect(junk);

        Assert.False(layout.HasMoov);
        Assert.Equal(0, layout.DurationMs);
    }

    private static Mp4Layout Inspect(params byte[][] boxes)
    {
        using MemoryStream stream = new(Concat(boxes));
        return Mp4BoxInspector.Inspect(stream);
    }

    private static byte[] Box(string type, byte[] body)
    {
        var box = new byte[8 + body.Length];
        BinaryPrimitives.WriteUInt32BigEndian(box, (uint)box.Length);
        Encoding.ASCII.GetBytes(type).CopyTo(box, 4);
        body.CopyTo(box, 8);
        return box;
    }

    private static byte[] MvhdV0(uint timescale, uint duration)
    {
        var body = new byte[20];
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(12), timescale);
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(16), duration);
        return body;
    }

    private static byte[] MvhdV1(uint timescale, long duration)
    {
        var body = new byte[32];
        body[0] = 1;
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(20), timescale);
        BinaryPrimitives.WriteUInt64BigEndian(body.AsSpan(24), (ulong)duration);
        return body;
    }

    private static byte[] MehdV0(uint duration)
    {
        var body = new byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(4), duration);
        return body;
    }

    private static byte[] Concat(params byte[][] parts) => [.. parts.SelectMany(part => part)];
}
