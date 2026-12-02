using NotPad.Core.Capture;
using NotPad.Core.Capture.Windows;
using NotPad.Core.Recording;
using Xunit;

namespace NotPad.Tests;

/// <summary>The recorder's ffmpeg command line, built from a plan with no process involved.</summary>
/// <remarks>
/// <para>
/// Each assertion pins a measured fix: two-second keyframes (seeking, jump links and thumbnails
/// land at most two seconds early), a live-input queue that no longer hides a stall for 85 s, a
/// mixer that outlives a dead microphone, Desktop Duplication on the adapter that owns the monitor,
/// GPU frames only where the encoder and the adapter match, and tiny regions that hardware
/// encoders refuse. <c>-use_wallclock_as_timestamps</c> must never return: it was measured to lose
/// the audio track.
/// </para>
/// </remarks>
public sealed class FfmpegArgumentsBuilderTests
{
    private static readonly CaptureRegion _display = new(0, 0, 1920, 1080);
    private static readonly DxgiOutput _nvidiaOutput = new(1, 0, @"\\.\DISPLAY1", _display, 0x10DE);

    [Theory]
    [InlineData("h264_nvenc")]
    [InlineData("h264_amf")]
    [InlineData("h264_qsv")]
    [InlineData("h264_mf")]
    [InlineData("libx264")]
    public void EncoderTuning_45Fps_HasTwoSecondGop(string encoder)
    {
        var tuning = FfmpegArgumentsBuilder.EncoderTuning(encoder, 45);

        Assert.Equal("90", ValueAfter(tuning, "-g"));
    }

    [Fact]
    public void EncoderTuning_Nvenc_ForcesIdrAndNoBFrames()
    {
        var tuning = FfmpegArgumentsBuilder.EncoderTuning("h264_nvenc", 30);

        Assert.Equal("1", ValueAfter(tuning, "-forced-idr"));
        Assert.Equal("0", ValueAfter(tuning, "-bf"));
    }

    [Fact]
    public void Build_MicrophoneAndSystem_MixesForTheLongestInputWithResampledMic()
    {
        var plan = Plan("h264_nvenc", 30, VideoGrabber.Gdi, null, gpuFrames: false, useD3d11Scale: false) with
        {
            Audio =
            [
                new AudioInput(AudioInputKind.Microphone, FfmpegArgumentsBuilder.DshowMicrophone("Mic (Test)")),
                new AudioInput(AudioInputKind.SystemAudio, ["-f", "f32le", "-ar", "48000", "-ac", "2", "-i", @"\\.\pipe\x"])
            ]
        };

        var arguments = FfmpegArgumentsBuilder.Build(plan);
        var audioGraph = arguments.Single(argument => argument.Contains("amix", StringComparison.Ordinal));

        Assert.Contains("aresample=async=1:first_pts=0", audioGraph, StringComparison.Ordinal);
        Assert.Contains("duration=longest", audioGraph, StringComparison.Ordinal);
        Assert.Contains("[1:a]", audioGraph, StringComparison.Ordinal);
        Assert.Contains("[2:a]", audioGraph, StringComparison.Ordinal);
        Assert.DoesNotContain("-use_wallclock_as_timestamps", arguments);
        Assert.Equal(2, arguments.Count(argument => argument == "-thread_queue_size"));
        Assert.Equal("512", ValueAfter(arguments, "-thread_queue_size"));
        Assert.Equal("50", ValueAfter(arguments, "-audio_buffer_size"));
        Assert.Equal("[aout]", arguments[arguments.ToList().LastIndexOf("-map") + 1]);
    }

    [Fact]
    public void Build_DesktopDuplication_UsesTheOutputsAdapter()
    {
        var plan = Plan("h264_nvenc", 60, VideoGrabber.DesktopDuplication, _nvidiaOutput, gpuFrames: true, useD3d11Scale: false);

        var arguments = FfmpegArgumentsBuilder.Build(plan);
        var graph = ValueAfter(arguments, "-filter_complex");

        Assert.Equal("d3d11va=dda:1", ValueAfter(arguments, "-init_hw_device"));
        Assert.Equal("dda", ValueAfter(arguments, "-filter_hw_device"));
        Assert.StartsWith("ddagrab=output_idx=0:framerate=60:", graph, StringComparison.Ordinal);
        Assert.DoesNotContain("hwdownload", graph, StringComparison.Ordinal);
        Assert.DoesNotContain("-pix_fmt", arguments);
    }

    [Fact]
    public void Build_SoftwarePathWithD3d11Scale_ScalesOnTheGpuAndCapsFrameRate()
    {
        var encoded = new CaptureRegion(0, 0, 1280, 720);
        var plan = Plan("libx264", 60, VideoGrabber.DesktopDuplication, _nvidiaOutput, gpuFrames: false, useD3d11Scale: true) with { Encoded = encoded };

        var arguments = FfmpegArgumentsBuilder.Build(plan);
        var graph = ValueAfter(arguments, "-filter_complex");

        Assert.Contains("framerate=30:", graph, StringComparison.Ordinal);
        Assert.Contains("scale_d3d11=width=1280:height=720,hwdownload,format=bgra", graph, StringComparison.Ordinal);
        Assert.Equal("30", ValueAfter(arguments, "-r"));
        Assert.Equal("60", ValueAfter(arguments, "-g"));
    }

    [Fact]
    public void Build_SoftwarePathWithoutD3d11Scale_DownloadsThenScales()
    {
        var plan = Plan("libx264", 30, VideoGrabber.DesktopDuplication, _nvidiaOutput, gpuFrames: false, useD3d11Scale: false)
            with { Encoded = new CaptureRegion(0, 0, 1280, 720) };

        var graph = ValueAfter(FfmpegArgumentsBuilder.Build(plan), "-filter_complex");

        Assert.Contains("hwdownload,format=bgra,scale=1280:720:flags=fast_bilinear[vout]", graph, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("h264_nvenc", 0x10DEu, true)]
    [InlineData("h264_nvenc", 0x1002u, false)]
    [InlineData("h264_amf", 0x1002u, true)]
    [InlineData("h264_amf", 0x10DEu, false)]
    [InlineData("h264_qsv", 0x8086u, false)]
    public void CanEncodeGpuFrames_RequiresTheEncodersOwnVendor(string encoder, uint vendor, bool expected)
    {
        DxgiOutput output = new(0, 0, @"\\.\DISPLAY1", _display, vendor);

        Assert.Equal(expected, FfmpegArgumentsBuilder.CanEncodeGpuFrames(encoder, output));
    }

    [Fact]
    public void NormalizeRegion_OnePixel_GrowsToMinimumEven()
    {
        var normalized = FfmpegArgumentsBuilder.NormalizeRegion(new CaptureRegion(100, 100, 1, 1), _display);

        Assert.Equal(16, normalized.Width);
        Assert.Equal(16, normalized.Height);
        Assert.Equal(0, normalized.Width % 2);
    }

    [Fact]
    public void NormalizeRegion_AtDisplayEdge_StaysOnTheDisplay()
    {
        var normalized = FfmpegArgumentsBuilder.NormalizeRegion(new CaptureRegion(1919, 1079, 1, 1), _display);

        Assert.True(normalized.Right <= _display.Right && normalized.Bottom <= _display.Bottom);
        Assert.Equal(16, normalized.Width);
    }

    [Fact]
    public void NormalizeRegion_OddSize_IsMadeEven()
    {
        var normalized = FfmpegArgumentsBuilder.NormalizeRegion(new CaptureRegion(10, 10, 641, 361), _display);

        Assert.Equal(new CaptureRegion(10, 10, 640, 360), normalized);
    }

    [Fact]
    public void ChooseEncoderForRegion_BelowHardwareMinimum_UsesSoftware()
    {
        Assert.Equal("libx264", FfmpegArgumentsBuilder.ChooseEncoderForRegion("h264_nvenc", new CaptureRegion(0, 0, 200, 100)));
        Assert.Equal("h264_nvenc", FfmpegArgumentsBuilder.ChooseEncoderForRegion("h264_nvenc", new CaptureRegion(0, 0, 256, 144)));
    }

    [Fact]
    public void FitToSoftwareBudget_KeepsTodaysNumbers()
    {
        Assert.Equal(new CaptureRegion(0, 0, 1920, 1080), FfmpegArgumentsBuilder.FitToSoftwareBudget(new CaptureRegion(0, 0, 1920, 1080), 60));
        Assert.Equal(new CaptureRegion(0, 0, 1920, 1080), FfmpegArgumentsBuilder.FitToSoftwareBudget(new CaptureRegion(0, 0, 3840, 2160), 60));
        Assert.Equal(new CaptureRegion(0, 0, 2714, 1526), FfmpegArgumentsBuilder.FitToSoftwareBudget(new CaptureRegion(0, 0, 3840, 2160), 30));
    }

    [Fact]
    public void Build_SamePlan_SameArguments()
    {
        var plan = Plan("h264_nvenc", 30, VideoGrabber.Gdi, null, gpuFrames: false, useD3d11Scale: false);

        Assert.Equal(FfmpegArgumentsBuilder.Build(plan), FfmpegArgumentsBuilder.Build(plan));
    }

    [Fact]
    public void Build_Recording_IsAFragmentedMp4()
    {
        var arguments = FfmpegArgumentsBuilder.Build(Plan("h264_nvenc", 30, VideoGrabber.Gdi, null, gpuFrames: false, useD3d11Scale: false));

        Assert.Equal("+frag_keyframe+empty_moov+default_base_moof", ValueAfter(arguments, "-movflags"));
        Assert.Equal("out.mp4", arguments[^1]);
    }

    private static FfmpegRecordingPlan Plan(string encoder, int fps, VideoGrabber grabber, DxgiOutput? output, bool gpuFrames, bool useD3d11Scale)
    {
        CaptureRegion region = new(0, 0, 1920, 1080);
        return new FfmpegRecordingPlan(encoder, fps, region, region, grabber, output, gpuFrames, useD3d11Scale, [], ":0", "out.mp4");
    }

    private static string ValueAfter(IReadOnlyList<string> arguments, string key)
    {
        var list = arguments.ToList();
        var index = list.IndexOf(key);
        Assert.True(index >= 0 && index + 1 < list.Count, $"{key} is missing");
        return list[index + 1];
    }
}
