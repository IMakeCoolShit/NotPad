using System.Globalization;
using NotPad.Core.Capture;
using NotPad.Core.Capture.Windows;

namespace NotPad.Core.Recording;

/// <summary>Builds the recorder's ffmpeg command line from a plan. Pure: no files, no processes.</summary>
/// <remarks>
/// <para>
/// <b>Keyframes every two seconds on every encoder.</b> The hardware encoders default to a GOP of
/// 250 frames or more, which is 4–8 s at screen frame rates: a seek, a jump link or a thumbnail
/// lands that far early or decodes that much. <c>-maxrate/-bufsize</c> were rejected: VBR/CQ output
/// for screen content is already bounded, and a cap collapses quality on a fast scroll.
/// </para>
/// <para>
/// <b>Live inputs get a 512-packet queue</b>, not 4096: 4096 packets of PCM is about 85 s, which
/// did not prevent a stall, only hid it until the file was already wrong.
/// </para>
/// <para>
/// <b>The mixer resamples the microphone with <c>async=1</c> and runs for the longest input.</b>
/// dshow leaves gaps when its buffer overflows; <c>aresample async</c> fills them so the mixed track
/// does not end early, and <c>duration=longest</c> stops a dead microphone from ending the track.
/// <c>-use_wallclock_as_timestamps</c> was rejected again: measured, it stamped audio hours ahead
/// of the grabber's clock and the muxer held it back until the queue overflowed. The clock-locked
/// loopback writer makes the system track's timestamps right by construction instead.
/// </para>
/// <para>
/// One <c>-filter_complex</c> per graph, never joined with <c>;</c>: in one graph the audio mixer
/// waiting on two live inputs starves the screen grabber, measured as every frame duplicated.
/// </para>
/// </remarks>
internal static class FfmpegArgumentsBuilder
{
    /// <summary>The smallest region edge recorded; anything smaller is grown around its centre.</summary>
    internal const int MIN_REGION_EDGE = 16;

    /// <summary>Below 256x144 NVENC refuses to open and x264 costs nothing, so tiny regions use x264.</summary>
    internal const int HARDWARE_MIN_WIDTH = 256;
    internal const int HARDWARE_MIN_HEIGHT = 144;

    /// <summary>x264 at ultrafast cannot hold 60 fps of a large region on a typical CPU; 30 it can.</summary>
    internal const int SOFTWARE_MAX_FPS = 30;
    internal const int LIVE_QUEUE_PACKETS = 512;

    /// <summary>dshow's default buffer is 500 ms; 50 keeps the microphone close to real time.</summary>
    internal const int DSHOW_BUFFER_MS = 50;

    internal const string LIBX264 = "libx264";
    internal const string H264_NVENC = "h264_nvenc";
    internal const string H264_AMF = "h264_amf";
    internal const string H264_QSV = "h264_qsv";
    internal const string H264_MF = "h264_mf";

    /// <summary>
    /// Pixels per second the software encoder is asked to sustain: 1080p at 60. Beyond it frames
    /// queue behind the encoder, the stop has to flush that queue, and the timelines drift.
    /// </summary>
    private const long SOFTWARE_PIXEL_BUDGET_PER_SECOND = 1920L * 1080L * 60L;
    private const int GOP_SECONDS = 2;
    private const int CRF_QUALITY = 23;
    private const int MF_QUALITY = 70;
    private const uint VENDOR_NVIDIA = 0x10DE;
    private const uint VENDOR_AMD = 0x1002;
    private const string AUDIO_BITRATE = "128k";
    private const string VIDEO_LABEL = "[vout]";
    private const string AUDIO_LABEL = "[aout]";

    public static IReadOnlyList<string> Build(FfmpegRecordingPlan plan)
    {
        var fps = EffectiveFramesPerSecond(plan.Encoder, plan.FramesPerSecond);
        var fpsText = Text(fps);
        var region = plan.Region;
        var encoded = plan.Encoded;
        var scaled = encoded.Width != region.Width || encoded.Height != region.Height;

        List<string> arguments = ["-y", "-hide_banner", "-loglevel", "error", "-nostats", "-progress", "pipe:1"];
        List<string> filterGraphs = [];
        var inputIndex = 0;
        string videoMap;
        string? cpuScale = null;

        if (plan.Grabber == VideoGrabber.DesktopDuplication && plan.Output != null)
        {
            var output = plan.Output;
            arguments.AddRange(["-init_hw_device", "d3d11va=dda:" + Text(output.AdapterIndex), "-filter_hw_device", "dda"]);
            var chain = string.Create(
                CultureInfo.InvariantCulture,
                $"ddagrab=output_idx={output.OutputIndex}:framerate={fps}:draw_mouse=1:offset_x={region.X - output.DesktopBounds.X}"
                + $":offset_y={region.Y - output.DesktopBounds.Y}:video_size={region.Width}x{region.Height}");

            if (plan.GpuFrames)
            {
                chain += VIDEO_LABEL;
            }
            else if (scaled && plan.UseD3d11Scale)
            {
                chain += string.Create(CultureInfo.InvariantCulture, $",scale_d3d11=width={encoded.Width}:height={encoded.Height},hwdownload,format=bgra{VIDEO_LABEL}");
            }
            else
            {
                chain += ",hwdownload,format=bgra" + (scaled ? "," + SoftwareScale(encoded) : string.Empty) + VIDEO_LABEL;
            }

            filterGraphs.Add(chain);
            videoMap = VIDEO_LABEL;
        }
        else if (plan.Grabber == VideoGrabber.X11)
        {
            arguments.AddRange(
            [
                "-f", "x11grab", "-framerate", fpsText, "-draw_mouse", "1",
                "-video_size", Size(region),
                "-i", string.Create(CultureInfo.InvariantCulture, $"{plan.X11Display}+{region.X},{region.Y}")
            ]);
            videoMap = Text(inputIndex++) + ":v";
            cpuScale = scaled ? SoftwareScale(encoded) : null;
        }
        else
        {
            arguments.AddRange(
            [
                "-f", "gdigrab", "-framerate", fpsText, "-draw_mouse", "1",
                "-offset_x", Text(region.X), "-offset_y", Text(region.Y),
                "-video_size", Size(region),
                "-i", "desktop"
            ]);
            videoMap = Text(inputIndex++) + ":v";
            cpuScale = scaled ? SoftwareScale(encoded) : null;
        }

        int? microphoneIndex = null;
        int? systemIndex = null;
        foreach (var input in plan.Audio)
        {
            arguments.AddRange(["-thread_queue_size", Text(LIVE_QUEUE_PACKETS)]);
            arguments.AddRange(input.InputArguments);
            if (input.Kind == AudioInputKind.Microphone)
            {
                microphoneIndex = inputIndex++;
            }
            else
            {
                systemIndex = inputIndex++;
            }
        }

        string? audioMap = null;
        if (microphoneIndex != null && systemIndex != null)
        {
            filterGraphs.Add(string.Create(
                CultureInfo.InvariantCulture,
                $"[{microphoneIndex}:a]aresample=async=1:first_pts=0[mic];"
                + $"[mic][{systemIndex}:a]amix=inputs=2:duration=longest:dropout_transition=0:normalize=0{AUDIO_LABEL}"));
            audioMap = AUDIO_LABEL;
        }
        else if (microphoneIndex != null || systemIndex != null)
        {
            audioMap = Text((microphoneIndex ?? systemIndex)!.Value) + ":a";
        }

        foreach (var graph in filterGraphs)
        {
            arguments.AddRange(["-filter_complex", graph]);
        }

        arguments.AddRange(["-map", videoMap]);
        if (audioMap != null)
        {
            arguments.AddRange(["-map", audioMap]);
        }

        if (cpuScale != null)
        {
            arguments.AddRange(["-vf", cpuScale]);
        }

        arguments.AddRange(["-c:v", plan.Encoder]);
        arguments.AddRange(EncoderTuning(plan.Encoder, fps));
        arguments.AddRange(["-r", fpsText]);
        if (!plan.GpuFrames)
        {
            arguments.AddRange(["-pix_fmt", PixelFormat(plan.Encoder)]);
        }

        if (audioMap != null)
        {
            arguments.AddRange(["-c:a", "aac", "-b:a", AUDIO_BITRATE]);
        }

        arguments.AddRange(["-movflags", "+frag_keyframe+empty_moov+default_base_moof", "-f", "mp4", plan.OutputPath]);
        return arguments;
    }

    /// <summary>Quality and keyframe options per encoder: a keyframe every two seconds, no B-frames on hardware.</summary>
    public static IReadOnlyList<string> EncoderTuning(string encoder, int framesPerSecond)
    {
        var gop = Text(Math.Max(1, framesPerSecond) * GOP_SECONDS);
        var crf = Text(CRF_QUALITY);
        return encoder switch
        {
            H264_NVENC => ["-preset", "p4", "-rc", "vbr", "-cq", crf, "-g", gop, "-forced-idr", "1", "-bf", "0"],
            H264_AMF => ["-quality", "speed", "-rc", "vbr_latency", "-g", gop, "-bf", "0"],
            H264_QSV => ["-preset", "veryfast", "-global_quality", crf, "-g", gop, "-bf", "0"],
            H264_MF => ["-hw_encoding", "1", "-rate_control", "quality", "-quality", Text(MF_QUALITY), "-scenario", "display_remoting", "-g", gop],
            _ => ["-preset", "ultrafast", "-tune", "zerolatency", "-crf", crf, "-g", gop]
        };
    }

    /// <summary>The pixel format a CPU frame is converted to for the encoder.</summary>
    /// <remarks>Media Foundation's hardware H.264 transform negotiates only NV12 (measured: yuv420p fails "format negotiation").</remarks>
    public static string PixelFormat(string encoder) => encoder == H264_MF ? "nv12" : "yuv420p";

    /// <summary>The frame rate actually recorded: the request, capped for the software encoder.</summary>
    public static int EffectiveFramesPerSecond(string encoder, int framesPerSecond)
    {
        var fps = Math.Clamp(framesPerSecond, RecordingFormat.MIN_FPS, RecordingFormat.MAX_FPS);
        return encoder == LIBX264 ? Math.Min(fps, SOFTWARE_MAX_FPS) : fps;
    }

    /// <summary>Grows a region below <see cref="MIN_REGION_EDGE"/> around its centre, keeps it on the display, and makes both edges even.</summary>
    /// <remarks>H.264 wants even dimensions. Shrinking by a pixel beats a pad filter, which cannot run on frames that stay on the GPU.</remarks>
    public static CaptureRegion NormalizeRegion(CaptureRegion region, CaptureRegion displayBounds)
    {
        var width = Math.Max(region.Width, MIN_REGION_EDGE);
        var height = Math.Max(region.Height, MIN_REGION_EDGE);
        var x = region.X - ((width - region.Width) / 2);
        var y = region.Y - ((height - region.Height) / 2);

        if (!displayBounds.IsEmpty)
        {
            width = Math.Min(width, displayBounds.Width);
            height = Math.Min(height, displayBounds.Height);
            x = Math.Clamp(x, displayBounds.X, displayBounds.Right - width);
            y = Math.Clamp(y, displayBounds.Y, displayBounds.Bottom - height);
        }

        return new CaptureRegion(x, y, width & ~1, height & ~1);
    }

    /// <summary>The probed encoder, unless the encoded size is below what hardware encoders accept.</summary>
    public static string ChooseEncoderForRegion(string probed, CaptureRegion encoded) =>
        encoded.Width < HARDWARE_MIN_WIDTH || encoded.Height < HARDWARE_MIN_HEIGHT ? LIBX264 : probed;

    /// <summary>
    /// True when the encoder can take ddagrab's textures directly: NVENC on an NVIDIA adapter, AMF on
    /// an AMD one. A monitor on the iGPU with NVENC on the dGPU must download instead.
    /// </summary>
    public static bool CanEncodeGpuFrames(string encoder, DxgiOutput? output) =>
        output != null
        && ((encoder == H264_NVENC && output.VendorId == VENDOR_NVIDIA) || (encoder == H264_AMF && output.VendorId == VENDOR_AMD));

    /// <summary>Shrinks the region, keeping its shape, until width times height times fps fits the software budget.</summary>
    public static CaptureRegion FitToSoftwareBudget(CaptureRegion region, int framesPerSecond)
    {
        var fps = Math.Clamp(framesPerSecond, RecordingFormat.MIN_FPS, RecordingFormat.MAX_FPS);
        var pixelsPerSecond = (long)region.Width * region.Height * fps;
        if (pixelsPerSecond <= SOFTWARE_PIXEL_BUDGET_PER_SECOND)
        {
            return region;
        }

        var factor = Math.Sqrt((double)SOFTWARE_PIXEL_BUDGET_PER_SECOND / pixelsPerSecond);
        var width = Math.Max(2, (int)(region.Width * factor) & ~1);
        var height = Math.Max(2, (int)(region.Height * factor) & ~1);
        return new CaptureRegion(region.X, region.Y, width, height);
    }

    /// <summary>dshow microphone input, with a short buffer so it stays near real time.</summary>
    public static IReadOnlyList<string> DshowMicrophone(string deviceName) =>
        ["-audio_buffer_size", Text(DSHOW_BUFFER_MS), "-f", "dshow", "-i", "audio=" + deviceName];

    private static string SoftwareScale(CaptureRegion encoded) =>
        string.Create(CultureInfo.InvariantCulture, $"scale={encoded.Width}:{encoded.Height}:flags=fast_bilinear");

    private static string Size(CaptureRegion region) => string.Create(CultureInfo.InvariantCulture, $"{region.Width}x{region.Height}");

    private static string Text(int value) => value.ToString(CultureInfo.InvariantCulture);
}
