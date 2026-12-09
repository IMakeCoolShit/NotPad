using System.Globalization;
using NotPad.Core;
using NotPad.Core.Recording;
using NotPad.Core.Recording.Editing;
using Xunit;

namespace NotPad.Tests;

/// <summary>Cutting an MP4 with ffmpeg: the filter graph it builds, and real cuts of synthetic clips.</summary>
/// <remarks>
/// The argument tests pin the graph shape (video and audio pads interleaved per range, invariant decimals) because a
/// wrong graph fails only at run time, with an ffmpeg error the user cannot act on. The ffmpeg tests check the written
/// file's length through its boxes, which is what the cutter itself trusts.
/// </remarks>
public sealed class Mp4CutterTests
{
    private const int CLIP_SECONDS = 6;
    private const int CLIP_FPS = 30;
    private const long DURATION_TOLERANCE_MS = 150;
    private const int SAMPLE_RATE = 48_000;

    private const string LISTING_WITH_AUDIO =
        "Input #0, mov,mp4,m4a,3gp,3g2,mj2, from 'rec.mp4':\n"
        + "  Duration: 00:00:06.00, start: 0.000000, bitrate: 214 kb/s\n"
        + "  Stream #0:0[0x1](und): Video: h264 (High) (avc1 / 0x31637661), yuv420p(progressive), 320x240 [SAR 1:1 DAR 4:3], 80 kb/s, 30 fps\n"
        + "  Stream #0:1[0x2](und): Audio: aac (LC) (mp4a / 0x6134706D), 48000 Hz, mono, fltp, 129 kb/s\n"
        + "At least one output file must be specified\n";

    private const string LISTING_VIDEO_ONLY =
        "  Stream #0:0[0x1](und): Video: h264 (High) (avc1 / 0x31637661), yuv420p(tv, progressive), 1920x1080, 30 fps\n";

    [Fact]
    public void BuildArguments_OneRange_UsesTrimAndConcatOne()
    {
        var edits = EditDecisionList.Whole(6_000).Trim(1_000, 4_500);

        var arguments = Mp4Cutter.BuildArguments("in.mp4", edits, hasAudio: false, FfmpegArgumentsBuilder.LIBX264, "out.part");

        var graph = GraphOf(arguments);
        Assert.StartsWith("[0:v]trim=start=1:end=5.5,", graph, StringComparison.Ordinal);
        Assert.EndsWith(FfmpegArgumentsBuilder.EVEN_DIMENSIONS_FILTER + "[v]", graph, StringComparison.Ordinal);
        Assert.Equal("out.part", arguments[^1]);
        Assert.Contains("mp4", arguments);
    }

    [Fact]
    public void BuildArguments_TwoRanges_WithAudio_JoinsExactPicturesAndSoundsApart()
    {
        var edits = EditDecisionList.Whole(6_000).Cut(2_000, 3_000);

        var arguments = Mp4Cutter.BuildArguments("in.mp4", edits, hasAudio: true, FfmpegArgumentsBuilder.LIBX264, "out.part");

        var graph = GraphOf(arguments);
        Assert.Contains("[0:a]atrim=start=0:end=2,asetpts=PTS-STARTPTS,aresample=48000,afade=t=out:st=1.98:d=0.02,apad=whole_len=96000,atrim=end_sample=96000[a0];", graph, StringComparison.Ordinal);
        Assert.Contains("[0:a]atrim=start=3:end=6,asetpts=PTS-STARTPTS,aresample=48000,afade=t=in:st=0:d=0.02,apad=whole_len=144000,atrim=end_sample=144000[a1];", graph, StringComparison.Ordinal);
        Assert.Contains("[0:v]trim=start=3:end=7,settb=1/30000,setpts='if(isnan(PREV_INPTS),0,round(PREV_INPTS-90000)+1)',fps=30:round=up:start_time=0,tpad=stop_mode=clone:stop=3,trim=end_frame=90[v1];", graph, StringComparison.Ordinal);
        Assert.Contains("[v0][v1]concat=n=2:v=1:a=0,settb=1/30,setpts=N,settb=AVTB[vc];[a0][a1]concat=n=2:v=0:a=1[a]", graph, StringComparison.Ordinal);
        Assert.Contains("[a]", arguments);
        Assert.Contains("aac", arguments);
    }

    [Fact]
    public void BuildArguments_NoAudio_HasNoAtrimNorAudioMap()
    {
        var arguments = Mp4Cutter.BuildArguments("in.mp4", EditDecisionList.Whole(6_000).Cut(2_000, 3_000), false, FfmpegArgumentsBuilder.LIBX264, "out.part");

        Assert.DoesNotContain("atrim", GraphOf(arguments), StringComparison.Ordinal);
        Assert.DoesNotContain("[a]", arguments);
        Assert.DoesNotContain("aac", arguments);
    }

    [Fact]
    public void BuildArguments_InvariantCultureDecimals()
    {
        var previous = CultureInfo.CurrentCulture;
        // The tests run globalization-invariant, so a named culture is unavailable; a comma separator is what matters.
        var comma = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        comma.NumberFormat.NumberDecimalSeparator = ",";
        CultureInfo.CurrentCulture = comma;
        try
        {
            var arguments = Mp4Cutter.BuildArguments("in.mp4", EditDecisionList.Whole(6_000).Trim(1_250, 4_500), false, FfmpegArgumentsBuilder.LIBX264, "out.part");

            Assert.StartsWith("[0:v]trim=start=1.25:end=5.5,", GraphOf(arguments), StringComparison.Ordinal);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
        }
    }

    [Fact]
    public void Probe_HasAudioStream_ParsesTheListing()
    {
        Assert.True(Mp4Probe.HasAudioStream(LISTING_WITH_AUDIO));
        Assert.False(Mp4Probe.HasAudioStream(LISTING_VIDEO_ONLY));
    }

    [Fact]
    public void Probe_ParseVideoSize_SkipsTheCodecTag()
    {
        Assert.Equal((320, 240), Mp4Probe.ParseVideoSize(LISTING_WITH_AUDIO));
        Assert.Equal((1920, 1080), Mp4Probe.ParseVideoSize(LISTING_VIDEO_ONLY));
        Assert.Null(Mp4Probe.ParseVideoSize("no streams here"));
    }

    [Fact]
    public void WithGraphFromFile_SwapsTheInlineGraphForTheFile_AndOnlyALongCommandNeedsIt()
    {
        var arguments = Mp4Cutter.BuildArguments("in.mp4", EditDecisionList.Whole(6_000).Cut(2_000, 3_000), true, FfmpegArgumentsBuilder.LIBX264, "out.part");

        var fromFile = Mp4Cutter.WithGraphFromFile(arguments, "graph.txt", oldSyntax: false);
        var oldWay = Mp4Cutter.WithGraphFromFile(arguments, "graph.txt", oldSyntax: true);

        Assert.Equal(arguments.Count, fromFile.Count);
        Assert.DoesNotContain(Mp4Cutter.FILTER_GRAPH_OPTION, fromFile);
        Assert.Equal("graph.txt", fromFile[fromFile.ToList().IndexOf(Mp4Cutter.GRAPH_FILE_OPTION) + 1]);
        Assert.Equal("graph.txt", oldWay[oldWay.ToList().IndexOf(Mp4Cutter.OLD_GRAPH_FILE_OPTION) + 1]);
        Assert.False(Mp4Cutter.IsTooLongForCommandLine("ffmpeg", arguments));
        Assert.True(Mp4Cutter.IsTooLongForCommandLine("ffmpeg", [.. arguments, new string('x', Mp4Cutter.MAX_COMMAND_CHARS)]));
    }

    [Fact]
    public Task Cut_GraphReadFromAFile_WritesTheSameCutAsync() =>
        WithClipAsync(320, 240, withAudio: true, fragmented: false, async (source, directory) =>
        {
            // A rich edit's graph is too long for a Windows command line; read from a file, ffmpeg must cut just the same.
            var edits = EditDecisionList.Whole(CLIP_SECONDS * 1_000).Cut(1_000, 3_500);
            var destination = Path.Combine(directory, "out.mp4");
            var arguments = Mp4Cutter.BuildArguments(source, edits, true, FfmpegArgumentsBuilder.LIBX264, destination);
            var graphPath = Path.Combine(directory, "graph.txt");
            await File.WriteAllTextAsync(graphPath, GraphOf(arguments));

            var run = await FfmpegProcess.RunAsync(
                TestFfmpeg.Path!, Mp4Cutter.WithGraphFromFile(arguments, graphPath, oldSyntax: false), TimeSpan.FromMinutes(2), null, CancellationToken.None);

            Assert.True(run.Succeeded, run.StderrTail);
            Assert.InRange(Mp4BoxInspector.Inspect(destination).DurationMs, 3_500 - DURATION_TOLERANCE_MS, 3_500 + DURATION_TOLERANCE_MS);
        });

    [Fact]
    public Task Cut_TrimBothEnds_DurationMatchesAsync() =>
        WithClipAsync(320, 240, withAudio: true, fragmented: false, async (source, directory) =>
        {
            var edits = EditDecisionList.Whole(CLIP_SECONDS * 1_000).Trim(1_000, 4_000);
            var destination = Path.Combine(directory, "out.part");

            var result = await NewCutter().CutAsync(TestFfmpeg.Path!, source, edits, VideoSaveOptions.Default, destination, null, CancellationToken.None);

            Assert.True(result.Succeeded, result.Detail);
            Assert.InRange(Mp4BoxInspector.Inspect(destination).DurationMs, 3_000 - DURATION_TOLERANCE_MS, 3_000 + DURATION_TOLERANCE_MS);
        });

    [Fact]
    public Task Cut_MiddleOut_DurationIsTheSum_AndHasAudioAsync() =>
        WithClipAsync(320, 240, withAudio: true, fragmented: false, async (source, directory) =>
        {
            var edits = EditDecisionList.Whole(CLIP_SECONDS * 1_000).Cut(1_000, 3_500);
            var destination = Path.Combine(directory, "out.part");
            List<double> reports = [];

            var result = await NewCutter().CutAsync(TestFfmpeg.Path!, source, edits, VideoSaveOptions.Default, destination, new SynchronousProgress(reports.Add), CancellationToken.None);

            Assert.True(result.Succeeded, result.Detail);
            Assert.InRange(result.DurationMs, 3_500 - DURATION_TOLERANCE_MS, 3_500 + DURATION_TOLERANCE_MS);
            var probe = await Mp4Probe.ProbeAsync(TestFfmpeg.Path!, destination, NullLogSink.Instance, CancellationToken.None);
            Assert.True(probe.HasAudio);
            Assert.Equal(1, reports[^1]);
        });

    [Fact]
    public Task Cut_AudiolessClip_WorksAsync() =>
        WithClipAsync(320, 240, withAudio: false, fragmented: false, async (source, directory) =>
        {
            var destination = Path.Combine(directory, "out.part");

            var result = await NewCutter().CutAsync(
                TestFfmpeg.Path!, source, EditDecisionList.Whole(CLIP_SECONDS * 1_000).Cut(0, 2_000), VideoSaveOptions.Default, destination, null, CancellationToken.None);

            Assert.True(result.Succeeded, result.Detail);
            Assert.InRange(result.DurationMs, 4_000 - DURATION_TOLERANCE_MS, 4_000 + DURATION_TOLERANCE_MS);
        });

    [Fact]
    public Task Cut_FragmentedSource_WorksAsync() =>
        WithClipAsync(320, 240, withAudio: true, fragmented: true, async (source, directory) =>
        {
            var destination = Path.Combine(directory, "out.part");

            var result = await NewCutter().CutAsync(
                TestFfmpeg.Path!, source, EditDecisionList.Whole(CLIP_SECONDS * 1_000).Trim(500, 2_500), VideoSaveOptions.Default, destination, null, CancellationToken.None);

            Assert.True(result.Succeeded, result.Detail);
            Assert.False(Mp4BoxInspector.Inspect(destination).IsFragmented);
        });

    [Fact]
    public Task Cut_OddDimensions_ComeOutEvenAsync() =>
        WithClipAsync(321, 241, withAudio: false, fragmented: false, async (source, directory) =>
        {
            var destination = Path.Combine(directory, "out.part");

            var result = await NewCutter().CutAsync(
                TestFfmpeg.Path!, source, EditDecisionList.Whole(CLIP_SECONDS * 1_000).Trim(0, 2_000), VideoSaveOptions.Default, destination, null, CancellationToken.None);

            // libx264 may already have evened the source, so compare against the source rounded up rather than 322x242.
            Assert.True(result.Succeeded, result.Detail);
            var input = await Mp4Probe.ProbeAsync(TestFfmpeg.Path!, source, NullLogSink.Instance, CancellationToken.None);
            var output = await Mp4Probe.ProbeAsync(TestFfmpeg.Path!, destination, NullLogSink.Instance, CancellationToken.None);
            Assert.Equal((input.Width + 1) / 2 * 2, output.Width);
            Assert.Equal((input.Height + 1) / 2 * 2, output.Height);
            Assert.Equal((output.Width, output.Height), (result.Width, result.Height));
        });

    [Fact]
    public Task Cut_Cancelled_ReturnsCancelledAndWritesNothingAsync() =>
        WithClipAsync(320, 240, withAudio: true, fragmented: false, async (source, directory) =>
        {
            var destination = Path.Combine(directory, "out.part");

            var result = await NewCutter().CutAsync(
                TestFfmpeg.Path!, source, EditDecisionList.Whole(CLIP_SECONDS * 1_000).Trim(0, 2_000), VideoSaveOptions.Default, destination, null, new CancellationToken(canceled: true));

            Assert.Equal(Mp4CutFailure.Cancelled, result.Failure);
            Assert.False(File.Exists(destination));
        });

    [Fact]
    public async Task Cut_MissingFfmpeg_ReportsNoFfmpegAsync()
    {
        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var missing = Path.Combine(directory, "no-such-ffmpeg.exe");

            var result = await NewCutter().CutAsync(
                missing, "in.mp4", EditDecisionList.Whole(6_000), VideoSaveOptions.Default, Path.Combine(directory, "out.part"), null, CancellationToken.None);

            Assert.Equal(Mp4CutFailure.NoFfmpeg, result.Failure);
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    [Fact]
    public void BuildArguments_Muted_SilencesTheJoinedSoundInResultTime()
    {
        // Cut [2000, 3000) and mute [4000, 5000): in the result the silence is [3000, 4000).
        var edits = EditDecisionList.Whole(6_000).Cut(2_000, 3_000).Mute(4_000, 5_000).Mute(500, 800);

        var graph = GraphOf(Mp4Cutter.BuildArguments("in.mp4", edits, hasAudio: true, FfmpegArgumentsBuilder.LIBX264, "out.part"));

        Assert.Contains("concat=n=2:v=0:a=1[ac];[ac]volume=volume=0:enable='between(t,0.5,0.8)+between(t,3,4)'[a];", graph, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildArguments_Muted_ButSavedWithoutSound_HasNoVolumeFilter()
    {
        var edits = EditDecisionList.Whole(6_000).Mute(1_000, 2_000);

        var arguments = Mp4Cutter.BuildArguments(
            "in.mp4", edits, hasAudio: true, FfmpegArgumentsBuilder.LIBX264, "out.part", new VideoSaveOptions(WithoutSound: true));

        Assert.DoesNotContain("volume", GraphOf(arguments), StringComparison.Ordinal);
        Assert.DoesNotContain("atrim", GraphOf(arguments), StringComparison.Ordinal);
        Assert.DoesNotContain("[a]", arguments);
        Assert.Contains("-an", arguments);
    }

    [Fact]
    public void BuildArguments_VeryShortPart_FadesAtMostHalfOfIt()
    {
        var edits = EditDecisionList.Whole(6_000).Trim(1_000, 1_030);

        var graph = GraphOf(Mp4Cutter.BuildArguments("in.mp4", edits, hasAudio: true, FfmpegArgumentsBuilder.LIBX264, "out.part"));

        Assert.Contains("afade=t=in:st=0:d=0.016,afade=t=out:st=0.017:d=0.016,apad=whole_len=1600,atrim=end_sample=1600[a0]", graph, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildArguments_WholeRecording_HasNoFades()
    {
        var graph = GraphOf(Mp4Cutter.BuildArguments("in.mp4", EditDecisionList.Whole(6_000), hasAudio: true, FfmpegArgumentsBuilder.LIBX264, "out.part"));

        Assert.DoesNotContain("afade", graph, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData((int)SaveQuality.Smaller, "veryfast", "28")]
    [InlineData((int)SaveQuality.Balanced, "veryfast", "20")]
    [InlineData((int)SaveQuality.Best, "medium", "17")]
    public void BuildArguments_Quality_SetsTheSoftwareEncodersPresetAndCrf(int quality, string preset, string crf)
    {
        var arguments = Mp4Cutter.BuildArguments(
            "in.mp4", EditDecisionList.Whole(6_000), false, FfmpegArgumentsBuilder.LIBX264, "out.part", new VideoSaveOptions((SaveQuality)quality)).ToList();

        Assert.Equal(preset, arguments[arguments.IndexOf("-preset") + 1]);
        Assert.Equal(crf, arguments[arguments.IndexOf("-crf") + 1]);
    }

    [Fact]
    public void BuildArguments_SmallerSize_ScalesBeforeThePad_OnlyWhenTheSourceIsTaller()
    {
        var options = new VideoSaveOptions(Size: SaveSize.Hd720);

        var scaled = GraphOf(Mp4Cutter.BuildArguments("in.mp4", EditDecisionList.Whole(6_000), false, FfmpegArgumentsBuilder.LIBX264, "out.part", options, 1_080));
        var kept = GraphOf(Mp4Cutter.BuildArguments("in.mp4", EditDecisionList.Whole(6_000), false, FfmpegArgumentsBuilder.LIBX264, "out.part", options, 720));

        Assert.EndsWith(";[vc]scale=-2:720," + FfmpegArgumentsBuilder.EVEN_DIMENSIONS_FILTER + "[v]", scaled, StringComparison.Ordinal);
        Assert.DoesNotContain("scale=-2", kept, StringComparison.Ordinal);
    }

    [Fact]
    public Task Cut_Joins_FadeTheSoundToNothingAtTheJoin_AndMuteIsSilentAsync() =>
        WithClipAsync(320, 240, withAudio: true, fragmented: false, async (source, directory) =>
        {
            // Cut [2000, 3000) and mute [4000, 5000): the join is at 2.0 s of the result, the silence [3.0, 4.0).
            var edits = EditDecisionList.Whole(CLIP_SECONDS * 1_000).Cut(2_000, 3_000).Mute(4_000, 5_000);
            var destination = Path.Combine(directory, "out.part");

            var result = await NewCutter().CutAsync(TestFfmpeg.Path!, source, edits, VideoSaveOptions.Default, destination, null, CancellationToken.None);

            Assert.True(result.Succeeded, result.Detail);
            var samples = await DecodeSoundAsync(destination, directory);

            // The tone runs at 0.125; somewhere within 40 ms of the join it dips to near nothing, with no click.
            var quietestNearJoin = Enumerable.Range(-40, 80).Min(ms => Loudest(samples, 2_000 + ms, 2));
            Assert.True(quietestNearJoin < 0.02, $"The quietest 2 ms near the join peaks at {quietestNearJoin}.");
            Assert.True(Loudest(samples, 1_000, 2) > 0.08, "The tone plays away from the join.");

            Assert.True(Rms(samples, 3_200, 600) < 0.002, "The muted stretch is silent.");
            Assert.True(Rms(samples, 1_200, 600) > 0.05, "The sound before the muted stretch plays.");
            Assert.True(Rms(samples, 4_200, 600) > 0.05, "The sound after the muted stretch plays.");
        });

    [Fact]
    public Task Cut_VolumeAndSoundFades_AreHeardInTheSavedSoundAsync() =>
        WithClipAsync(320, 240, withAudio: true, fragmented: false, async (source, directory) =>
        {
            // Half volume over [1000, 2000), a 1 s fade in at the start and a 1 s fade out at the end of the recording.
            var edits = EditDecisionList.Whole(CLIP_SECONDS * 1_000)
                .SetVolume(1_000, 2_000, 0.5)
                .WithPartFade(0, FadeEdge.In, 1_000)
                .WithPartFade(CLIP_SECONDS * 1_000, FadeEdge.Out, 1_000);
            var destination = Path.Combine(directory, "out.part");

            var result = await NewCutter().CutAsync(TestFfmpeg.Path!, source, edits, VideoSaveOptions.Default, destination, null, CancellationToken.None);

            Assert.True(result.Succeeded, result.Detail);
            var samples = await DecodeSoundAsync(destination, directory);
            var full = Rms(samples, 3_000, 500);
            Assert.True(full > 0.05, $"The tone plays at full volume in the middle ({full}).");
            Assert.InRange(Rms(samples, 1_200, 500) / full, 0.45, 0.55);

            // The fade in rises: quiet at its start, about half way through its middle.
            Assert.True(Rms(samples, 0, 50) < full * 0.1, "The sound starts from silence.");
            Assert.InRange(Rms(samples, 450, 100) / full, 0.35, 0.65);

            // The fade out falls to silence at the end.
            Assert.True(Rms(samples, (CLIP_SECONDS * 1_000) - 80, 50) < full * 0.15, "The sound ends in silence.");
            Assert.InRange(Rms(samples, (CLIP_SECONDS * 1_000) - 550, 100) / full, 0.35, 0.65);
        });

    [Fact]
    public Task Cut_WithoutSound_WritesNoAudioStreamAsync() =>
        WithClipAsync(320, 240, withAudio: true, fragmented: false, async (source, directory) =>
        {
            var destination = Path.Combine(directory, "out.part");

            var result = await NewCutter().CutAsync(
                TestFfmpeg.Path!, source, EditDecisionList.Whole(CLIP_SECONDS * 1_000).Trim(0, 2_000), new VideoSaveOptions(WithoutSound: true), destination, null, CancellationToken.None);

            Assert.True(result.Succeeded, result.Detail);
            var probe = await Mp4Probe.ProbeAsync(TestFfmpeg.Path!, destination, NullLogSink.Instance, CancellationToken.None);
            Assert.False(probe.HasAudio);
        });

    [Fact]
    public Task Cut_SmallerSize_WritesThatHeight_AndSaysSoAsync() =>
        WithClipAsync(1_280, 800, withAudio: false, fragmented: false, async (source, directory) =>
        {
            var destination = Path.Combine(directory, "out.part");

            var result = await NewCutter().CutAsync(
                TestFfmpeg.Path!, source, EditDecisionList.Whole(CLIP_SECONDS * 1_000).Trim(0, 1_000),
                new VideoSaveOptions(SaveQuality.Smaller, SaveSize.Hd720), destination, null, CancellationToken.None);

            Assert.True(result.Succeeded, result.Detail);
            var probe = await Mp4Probe.ProbeAsync(TestFfmpeg.Path!, destination, NullLogSink.Instance, CancellationToken.None);
            Assert.Equal((1_152, 720), (probe.Width, probe.Height));
            Assert.Equal((1_152, 720), (result.Width, result.Height));
        });

    /// <summary>The saved sound as mono 48 kHz floats.</summary>
    private static async Task<float[]> DecodeSoundAsync(string path, string directory)
    {
        var raw = Path.Combine(directory, "sound.raw");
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

    private static float Loudest(float[] samples, long startMs, long lengthMs) =>
        Window(samples, startMs, lengthMs).Select(Math.Abs).DefaultIfEmpty(0).Max();

    private static double Rms(float[] samples, long startMs, long lengthMs)
    {
        var window = Window(samples, startMs, lengthMs).ToList();
        return window.Count == 0 ? 0 : Math.Sqrt(window.Average(sample => (double)sample * sample));
    }

    private static IEnumerable<float> Window(float[] samples, long startMs, long lengthMs)
    {
        var first = (int)Math.Clamp(startMs * SAMPLE_RATE / 1_000, 0, samples.Length);
        var count = (int)Math.Clamp(lengthMs * SAMPLE_RATE / 1_000, 0, samples.Length - first);
        return samples.Skip(first).Take(count);
    }
    private static Mp4Cutter NewCutter() => new(new FfmpegCapabilities(NullLogSink.Instance, TimeProvider.System), NullLogSink.Instance);

    private static string GraphOf(IReadOnlyList<string> arguments) => arguments[arguments.ToList().IndexOf("-filter_complex") + 1];

    private static async Task WithClipAsync(int width, int height, bool withAudio, bool fragmented, Func<string, string, Task> body)
    {
        if (TestFfmpeg.Path == null)
        {
            return;
        }

        var directory = TestFfmpeg.CreateScratchDirectory();
        try
        {
            var source = Path.Combine(directory, "rec.mp4");
            await TestFfmpeg.MakeClipAsync(source, CLIP_SECONDS, width, height, CLIP_FPS, withAudio, fragmented, CancellationToken.None);
            await body(source, directory);
        }
        finally
        {
            TestFfmpeg.DeleteScratchDirectory(directory);
        }
    }

    /// <summary>Reports on the calling thread, so the test can read the values as soon as the cut returns.</summary>
    private sealed class SynchronousProgress(Action<double> report) : IProgress<double>
    {
        public void Report(double value) => report(value);
    }
}
