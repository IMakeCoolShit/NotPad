using System.Text;
using NotPad.Core;
using Xunit;

namespace NotPad.Tests;

/// <summary>Pins <see cref="Crc32"/> against the published IEEE 802.3 test vectors.</summary>
/// <remarks>
/// <para>
/// The class of bug these catch is a silently wrong polynomial, a missing final complement, or a
/// reflected/non-reflected mix-up. Any of those still produces a stable, plausible-looking
/// number, so nothing downstream would notice until an <c>.nxrec</c> written by one build failed
/// to verify in another.
/// </para>
/// <para>
/// The <c>Append</c> composition test matters for a second reason: the recorder uses the same
/// function to detect duplicate frames, and a seed that does not compose would make elision
/// depend on how a buffer happened to be chunked.
/// </para>
/// </remarks>
public sealed class Crc32Tests
{
    [Fact]
    public void Compute_EmptyInput_IsZero()
    {
        Assert.Equal(0u, Crc32.Compute([]));
    }

    [Theory]
    [InlineData("123456789", 0xCBF43926u)]
    [InlineData("a", 0xE8B7BE43u)]
    [InlineData("abc", 0x352441C2u)]
    [InlineData("The quick brown fox jumps over the lazy dog", 0x414FA339u)]
    public void Compute_KnownVector_MatchesPublishedValue(string input, uint expected)
    {
        Assert.Equal(expected, Crc32.Compute(Encoding.ASCII.GetBytes(input)));
    }

    [Fact]
    public void Append_ChunkedInput_MatchesComputeOverTheWhole()
    {
        var whole = Encoding.ASCII.GetBytes("123456789");

        var seeded = Crc32.Compute(whole.AsSpan(0, 4));
        var chunked = Crc32.Append(seeded, whole.AsSpan(4));

        Assert.Equal(Crc32.Compute(whole), chunked);
    }

    [Fact]
    public void Append_EmptyContinuation_LeavesTheSeedUnchanged()
    {
        var seed = Crc32.Compute(Encoding.ASCII.GetBytes("abc"));

        Assert.Equal(seed, Crc32.Append(seed, []));
    }

    [Fact]
    public void Compute_AgreesWithTheTableImplementationOnArbitraryData()
    {
        // Compute delegates to the vectorised BCL implementation; Append is still the hand-rolled
        // reflected table loop. Agreeing across a range of lengths — including ones that do not
        // fill a vector register, which is where a vectorised implementation's tail handling would
        // go wrong — is what pins the swap as bit-identical rather than merely plausible.
        Random random = new(Seed: 20260910);

        foreach (var length in (int[])[0, 1, 3, 7, 15, 16, 17, 31, 32, 33, 63, 64, 255, 4096, 65_537])
        {
            var data = new byte[length];
            random.NextBytes(data);

            Assert.Equal(Crc32.Append(0u, data), Crc32.Compute(data));
        }
    }

    [Fact]
    public void Compute_SingleBitDifference_ProducesADifferentValue()
    {
        var first = Crc32.Compute([0x00, 0x00, 0x00, 0x00]);
        var second = Crc32.Compute([0x00, 0x00, 0x00, 0x01]);

        Assert.NotEqual(first, second);
    }
}
