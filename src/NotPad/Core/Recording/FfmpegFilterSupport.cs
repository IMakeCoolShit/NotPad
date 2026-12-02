namespace NotPad.Core.Recording;

/// <summary>The GPU filters this ffmpeg build carries: the Desktop Duplication grabber and the D3D11 scaler.</summary>
internal sealed record FfmpegFilterSupport(bool DesktopDuplication, bool D3d11Scale)
{
    public static readonly FfmpegFilterSupport None = new(false, false);
}
