using System.Globalization;
using NotPad.Core;
using NotPad.Core.Imaging;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using Xunit;

namespace NotPad.Tests;

/// <summary>
/// Saves with many cuts, checked frame by frame on a test pattern that shows its own frame number: every saved frame
/// is the source frame the edit says, the save is the edit's length to the frame, the preview shows the saved frame,
/// and a beep on a flash stays on it after fifty cuts. Joining pieces whole used to round each one to its own frames,
/// so every cut could slip a frame and the sound drifted from the picture over a long edit.
/// </summary>
/// <remarks>Skipped (passing) without ffmpeg, as every ffmpeg test is.</remarks>
public sealed class FrameAccurateSaveTests
{
    private const int FPS = 30;
    private const int WIDTH = 320;
    private const int HEIGHT = 240;
    private const int SAMPLE_RATE = 48_000;

    /// <summary>The frame number is written as bits, one white or black block each, across the top half.</summary>
    private const int BITS = 11;
    private const int BIT_WIDTH = 28;
    private const int BIT_ROW = 60;

    /// <summary>A white bar across the bottom on the first frame of every second, when the beep sounds.</summary>
    private const int FLASH_TOP = 140;
    private const int FLASH_ROW = 190;
    private const double BEEP_SECONDS = 0.03;
    private const float BEEP_LEVEL = 0.2f;

    private const double FRAME_MS = 1_000d / FPS;

    [Fact]
    public Task FortyCuts_EverySavedFrameIsTheSourceFrameTheEditShows_AndThePreviewMatchesAsync() =>
        WithPatternAsync(20, async (source, directory) =>
        {
            var edits = EditDecisionList.Whole(20_000);
            for (var index = 0; index < 40; index++)
            {
                // Cuts at odd milliseconds, mid-frame as often as not, of odd lengths.
                var start = 300L + (index * 470) + (index * 37 % 29);
                edits = edits.Cut(start, start + 90 + (index * 13 % 70));
            }

            var saved = await SaveAsync(source, edits, directory);

            var frames = await DecodeFramesAsync(saved, directory);
            AssertEveryFrame(edits, frames, skip: null);

            // The preview where the playhead stands, on frames and between them, is the saved frame there.
            using var preview = await Mp4FrameSource.OpenAsync(TestFfmpeg.Path!, source, NullLogSink.Instance, CancellationToken.None);
            Assert.Equal(FPS, preview.SavedFps);
            SkiaImageCodec codec = new();
            foreach (var sourceMs in new double[] { 0, 290, 395, 777, 2_345.5, 5_000, 9_999, 14_321, 19_000 })
            {
                var resultMs = edits.ToResultMs((long)sourceMs);
                Assert.NotNull(resultMs);
                var shown = SavedFrames.ShownSourceMs(edits, sourceMs, FPS)!.Value;
                using var picture = codec.Decode(await preview.GetFrameAtAsync(shown, CancellationToken.None));
                var savedFrame = frames[(int)SavedFrames.FrameShownAt(ResultOf(edits, sourceMs), FPS)];
                Assert.Equal(savedFrame, NumberOf(picture));
            }
        });

    [Fact]
    public Task MovedParts_SpeedsAndSlowMotion_SaveExactFramesAsync() =>
        WithPatternAsync(20, async (source, directory) =>
        {
            var edits = EditDecisionList.Whole(20_000).Cut(1_013, 1_517).Cut(4_000, 4_011);
            foreach (var at in new long[] { 3_001, 6_017, 9_500, 13_333 })
            {
                edits = edits.Split(at);
            }

            edits = edits.MovePart(edits.PartOrder[^1], 0).MovePart(edits.PartOrder[3], 1);
            edits = edits.SpeedUp(7_010, 8_222, 2).SpeedUp(10_000, 10_700, 0.5).SpeedUp(15_000, 17_000, 4).SpeedUp(11_000, 11_500, 1.5);

            var saved = await SaveAsync(source, edits, directory);

            AssertEveryFrame(edits, await DecodeFramesAsync(saved, directory), skip: null);
        });

    [Fact]
    public Task EasedSpeedRamps_ManyOneFramePieces_SaveExactFramesAsync() =>
        WithPatternAsync(20, async (source, directory) =>
        {
            // Easing a speed change cuts it into short steps, many of them a single saved frame; each must be kept.
            var edits = EditDecisionList.Whole(20_000).Cut(9_000, 9_500)
                .SpeedUp(1_000, 6_000, 2, ramp: true).SpeedUp(10_000, 12_000, 0.5, ramp: true).SpeedUp(13_000, 18_000, 1.5, ramp: true);
            Assert.Contains(edits.Pieces, piece => SavedFrames.Frames(piece, FPS).Count == 1);

            var saved = await SaveAsync(source, edits, directory);

            AssertEveryFrame(edits, await DecodeFramesAsync(saved, directory), skip: null);
        });

    [Fact]
    public Task EasedSpeedRamps_BetweenTransitions_SaveExactFramesOutsideTheBlendsAsync() =>
        WithPatternAsync(20, async (source, directory) =>
        {
            var edits = EditDecisionList.Whole(20_000).Cut(7_000, 8_000).Cut(14_000, 14_500)
                .SpeedUp(1_000, 6_000, 2, ramp: true).SpeedUp(9_000, 13_000, 0.5, ramp: true);
            edits = edits.WithTransitionEverywhere(TransitionKind.Crossfade, 300);
            Assert.Equal(2, edits.Transitions.Count);

            var saved = await SaveAsync(source, edits, directory);

            List<(long First, long Last)> blends = [];
            for (var index = 1; index < edits.Pieces.Count; index++)
            {
                var (previousFirst, previousCount) = SavedFrames.Frames(edits.Pieces[index - 1], FPS);
                var start = SavedFrames.Frames(edits.Pieces[index], FPS).First;
                if (start < previousFirst + previousCount)
                {
                    blends.Add((start, previousFirst + previousCount - 1));
                }
            }

            Assert.Equal(2, blends.Count);
            AssertEveryFrame(edits, await DecodeFramesAsync(saved, directory), frame => blends.Any(blend => frame >= blend.First && frame <= blend.Last));
        });

    [Fact]
    public Task Transitions_SaveTheEditsLength_AndExactFramesOutsideTheBlendsAsync() =>
        WithPatternAsync(20, async (source, directory) =>
        {
            var edits = EditDecisionList.Whole(20_000).Cut(2_007, 3_000).Cut(6_500, 7_123).Cut(12_000, 12_010);
            edits = edits.WithTransitionEverywhere(TransitionKind.Crossfade, 500);
            Assert.Equal(3, edits.Transitions.Count);

            var saved = await SaveAsync(source, edits, directory);

            // While two parts blend the frame is neither; every other frame is exact.
            List<(long First, long Last)> blends = [];
            for (var index = 1; index < edits.Pieces.Count; index++)
            {
                var (previousFirst, previousCount) = SavedFrames.Frames(edits.Pieces[index - 1], FPS);
                var start = SavedFrames.Frames(edits.Pieces[index], FPS).First;
                if (start < previousFirst + previousCount)
                {
                    blends.Add((start, previousFirst + previousCount - 1));
                }
            }

            Assert.Equal(3, blends.Count);
            AssertEveryFrame(edits, await DecodeFramesAsync(saved, directory), frame => blends.Any(blend => frame >= blend.First && frame <= blend.Last));
        });

    [Fact]
    public Task FiftyCuts_TheBeepStaysOnTheFlashAsync() =>
        WithPatternAsync(40, async (source, directory) =>
        {
            var edits = EditDecisionList.Whole(40_000);
            for (var index = 0; index < 50; index++)
            {
                // Between the flashes, at odd moments: (0.13 .. 0.93 s into a second) two or three to a second.
                var second = index * 39 / 50;
                var start = (second * 1_000L) + 130 + (index % 3 * 260) + (index * 7 % 23);
                edits = edits.Cut(start, start + 60 + (index * 11 % 90));
            }

            Assert.Equal(51, edits.Kept.Count);
            var saved = await SaveAsync(source, edits, directory);

            var frames = await DecodeFlashesAsync(saved, directory);
            var samples = await DecodeSoundAsync(saved, directory);
            var flashes = Enumerable.Range(0, frames.Length).Where(frame => frames[frame] && (frame == 0 || !frames[frame - 1])).ToList();
            var beeps = BeepStarts(samples);
            Assert.True(flashes.Count >= 38, $"Flashes seen: {flashes.Count}.");
            Assert.Equal(flashes.Count, beeps.Count);
            for (var index = 0; index < flashes.Count; index++)
            {
                // The flash shows on the frame whose moment is at or just before the beep: never after it, never more than a frame ahead,
                // however many cuts came before.
                var flashMs = flashes[index] * FRAME_MS;
                var beepMs = beeps[index] * 1_000d / SAMPLE_RATE;
                Assert.True(beepMs - flashMs is >= -2 and <= FRAME_MS + 2, string.Create(CultureInfo.InvariantCulture, $"Flash {index} at {flashMs:0.0} ms, its beep at {beepMs:0.0} ms."));
            }
        });

    [Fact]
    public void Nxrec_FiftyCutsAndSlowMotion_ShowTheFrameThePreviewShows_AtEveryMillisecond()
    {
        // Frames at uneven moments, as a recording of a mostly still window writes them.
        List<int> stamps = [];
        for (var at = 0; at < 30_000; at += 10 + (stamps.Count * 37 % 61))
        {
            stamps.Add(at);
        }

        using var source = RecordingReader.Open(WriteNxrec(stamps, 30_000));
        var edits = EditDecisionList.Whole(30_000);
        for (var index = 0; index < 50; index++)
        {
            var start = 200L + (index * 580) + (index * 13 % 17);
            edits = edits.Cut(start, start + 50 + (index * 29 % 113));
        }

        edits = edits.SpeedUp(3_001, 4_003, 0.5).SpeedUp(20_000, 21_111, 0.5);
        edits = edits.MovePart(edits.PartOrder[7], 2);

        MemoryStream destination = new();
        var result = NxrecCutter.Cut(source, edits, destination, null, CancellationToken.None);
        destination.Position = 0;
        using var saved = RecordingReader.Open(destination);

        Assert.Equal(edits.ResultDurationMs, result.DurationMs);
        for (var resultMs = 0; resultMs < edits.ResultDurationMs; resultMs++)
        {
            var shown = BitConverter.ToInt32(saved.ReadFramePayload(saved.FindFrameIndexAt(resultMs)));
            var previewed = source.FindFrameIndexAt((int)edits.ToSourceMs(resultMs));
            Assert.True(previewed == shown, string.Create(CultureInfo.InvariantCulture, $"At {resultMs} ms the save shows frame {shown}, the preview {previewed}."));
        }
    }

    /// <summary>Every saved frame (but those <paramref name="skip"/> names) is the first source frame at or after its moment.</summary>
    private static void AssertEveryFrame(EditDecisionList edits, int[] frames, Func<long, bool>? skip)
    {
        var expectedCount = SavedFrames.FrameCount(edits, FPS);
        Assert.Equal(expectedCount, frames.Length);
        Assert.InRange(frames.Length * FRAME_MS, edits.ResultDurationMs - FRAME_MS, edits.ResultDurationMs + FRAME_MS);
        for (var frame = 0; frame < frames.Length; frame++)
        {
            if (skip?.Invoke(frame) == true)
            {
                continue;
            }

            var sourceMs = SavedFrames.SourceMsOfFrame(edits, frame, FPS);
            var expected = (int)Math.Ceiling((sourceMs / FRAME_MS) - 1e-6);
            Assert.True(expected == frames[frame], string.Create(CultureInfo.InvariantCulture, $"Saved frame {frame}: expected source frame {expected}, got {frames[frame]}."));
        }
    }

    private static double ResultOf(EditDecisionList edits, double sourceMs)
    {
        var piece = edits.Pieces.First(piece => sourceMs >= piece.Source.StartMs && sourceMs < piece.Source.EndMs);
        return piece.ResultStartMs + ((sourceMs - piece.Source.StartMs) / piece.Factor);
    }

    private static int NumberOf(DecodedImage image)
    {
        var number = 0;
        for (var bit = 0; bit < BITS; bit++)
        {
            var at = (BIT_ROW * image.Stride) + (((bit * BIT_WIDTH) + (BIT_WIDTH / 2)) * 4);
            if (image.Bgra[at + 1] > 128)
            {
                number |= 1 << bit;
            }
        }

        return number;
    }

    private static async Task<string> SaveAsync(string source, EditDecisionList edits, string directory)
    {
        var saved = Path.Combine(directory, "saved.mp4");
        Mp4Cutter cutter = new(new FfmpegCapabilities(NullLogSink.Instance, TimeProvider.System), NullLogSink.Instance);

        var result = await cutter.CutAsync(TestFfmpeg.Path!, source, edits, new VideoSaveOptions(SaveQuality.Best), saved, null, CancellationToken.None);

        Assert.True(result.Succeeded, result.Detail);
        Assert.InRange(result.DurationMs, edits.ResultDurationMs - FRAME_MS - 1, edits.ResultDurationMs + FRAME_MS + 1);
        return saved;
    }

    /// <summary>Each saved frame's number, read from its bits.</summary>
    private static async Task<int[]> DecodeFramesAsync(string path, string directory)
    {
        var bytes = await DecodeGrayAsync(path, directory);
        var frames = new int[bytes.Length / (WIDTH * HEIGHT)];
        for (var frame = 0; frame < frames.Length; frame++)
        {
            var offset = frame * WIDTH * HEIGHT;
            for (var bit = 0; bit < BITS; bit++)
            {
                if (bytes[offset + (BIT_ROW * WIDTH) + (bit * BIT_WIDTH) + (BIT_WIDTH / 2)] > 128)
                {
                    frames[frame] |= 1 << bit;
                }
            }
        }

        return frames;
    }

    /// <summary>For each saved frame, whether the flash bar is lit.</summary>
    private static async Task<bool[]> DecodeFlashesAsync(string path, string directory)
    {
        var bytes = await DecodeGrayAsync(path, directory);
        var frames = new bool[bytes.Length / (WIDTH * HEIGHT)];
        for (var frame = 0; frame < frames.Length; frame++)
        {
            frames[frame] = bytes[(frame * WIDTH * HEIGHT) + (FLASH_ROW * WIDTH) + (WIDTH / 2)] > 128;
        }

        return frames;
    }

    private static async Task<byte[]> DecodeGrayAsync(string path, string directory)
    {
        var raw = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".gray");
        var run = await FfmpegProcess.RunAsync(
            TestFfmpeg.Path!,
            FfmpegProcess.Quiet("-y", "-i", path, "-f", "rawvideo", "-pix_fmt", "gray", raw),
            TimeSpan.FromMinutes(2),
            null,
            CancellationToken.None);
        Assert.True(run.Succeeded, run.StderrTail);
        return await File.ReadAllBytesAsync(raw);
    }

    private static async Task<float[]> DecodeSoundAsync(string path, string directory)
    {
        var raw = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".pcm");
        var run = await FfmpegProcess.RunAsync(
            TestFfmpeg.Path!,
            FfmpegProcess.Quiet("-y", "-i", path, "-vn", "-ac", "1", "-ar", SAMPLE_RATE.ToString(CultureInfo.InvariantCulture), "-f", "f32le", raw),
            TimeSpan.FromMinutes(1),
            null,
            CancellationToken.None);
        Assert.True(run.Succeeded, run.StderrTail);
        var bytes = await File.ReadAllBytesAsync(raw);
        var samples = new float[bytes.Length / sizeof(float)];
        Buffer.BlockCopy(bytes, 0, samples, 0, samples.Length * sizeof(float));
        return samples;
    }

    /// <summary>Where each beep starts: the first loud sample after a stretch of silence.</summary>
    private static List<long> BeepStarts(float[] samples)
    {
        List<long> starts = [];
        var quietSince = long.MinValue / 2;
        for (long index = 0; index < samples.Length; index++)
        {
            if (Math.Abs(samples[index]) < BEEP_LEVEL)
            {
                continue;
            }

            if (index - quietSince > SAMPLE_RATE / 10)
            {
                // A 1 kHz sine is loud within a few hundredths of a millisecond of its start.
                starts.Add(index);
            }

            quietSince = index;
        }

        return starts;
    }

    private static MemoryStream WriteNxrec(IReadOnlyList<int> stamps, int durationMs)
    {
        MemoryStream stream = new();
        using (var writer = RecordingWriter.Create(stream, 64, 48, RecordingCodec.Jpeg, DateTime.UtcNow, leaveOpen: true))
        {
            for (var index = 0; index < stamps.Count; index++)
            {
                writer.WriteFrame(stamps[index], BitConverter.GetBytes(index));
            }

            writer.Complete(durationMs);
        }

        stream.Position = 0;
        return stream;
    }

    /// <summary>
    /// A clip of <paramref name="seconds"/> whose every frame shows its number, with a flash and a short beep together at
    /// the start of every second.
    /// </summary>
    private static async Task WithPatternAsync(int seconds, Func<string, string, Task> body)
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var source = Path.Combine(directory, "pattern.mp4");
            var picture = string.Create(CultureInfo.InvariantCulture, $"color=c=black:size={WIDTH}x{HEIGHT}:rate={FPS}");
            for (var bit = 0; bit < BITS; bit++)
            {
                picture += string.Create(
                    CultureInfo.InvariantCulture,
                    $",drawbox=x={bit * BIT_WIDTH}:y=0:w={BIT_WIDTH}:h={FLASH_TOP - 20}:color=white:t=fill:enable='mod(floor(n/{1 << bit}),2)'");
            }

            picture += string.Create(CultureInfo.InvariantCulture, $",drawbox=x=0:y={FLASH_TOP}:w={WIDTH}:h={HEIGHT - FLASH_TOP}:color=white:t=fill:enable='eq(mod(n,{FPS}),0)',format=yuv420p");
            var sound = string.Create(
                CultureInfo.InvariantCulture, $"aevalsrc='if(lt(mod(t,1),{BEEP_SECONDS}),0.8*sin(2*PI*1000*t),0)':s={SAMPLE_RATE}");
            var run = await FfmpegProcess.RunAsync(
                TestFfmpeg.Path,
                FfmpegProcess.Quiet(
                    "-y", "-f", "lavfi", "-i", picture, "-f", "lavfi", "-i", sound,
                    "-t", seconds.ToString(CultureInfo.InvariantCulture), "-c:v", "libx264", "-preset", "ultrafast", "-crf", "12", "-g", "60",
                    "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", "-f", "mp4", source),
                TimeSpan.FromMinutes(1),
                null,
                CancellationToken.None);
            Assert.True(run.Succeeded, run.StderrTail);
            await body(source, directory);
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }
}
