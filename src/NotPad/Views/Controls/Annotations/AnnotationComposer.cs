using Avalonia;
using Avalonia.Media.Imaging;

namespace NotPad.Views.Controls.Annotations;

/// <summary>Burns the marks into the picture and hands back a PNG, ready for the attachment store.</summary>
/// <remarks>
/// Rendered at the picture's own pixel size, never the window's, so the saved file is the full
/// screenshot with the marks on it and not a screenshot of the viewer. Runs on the UI thread,
/// which is where Avalonia's render targets live; a screenshot takes a few tens of milliseconds.
/// </remarks>
internal static class AnnotationComposer
{
    private static readonly Vector _dpi = new(96, 96);

    public static byte[] ToPng(WriteableBitmap source, IReadOnlyList<Annotation> annotations)
    {
        using RenderTargetBitmap target = new(source.PixelSize, _dpi);

        using (var context = target.CreateDrawingContext())
        {
            Rect full = new(0, 0, source.PixelSize.Width, source.PixelSize.Height);
            context.DrawImage(source, full, full);

            foreach (var annotation in annotations)
            {
                AnnotationRenderer.Draw(context, annotation, source);
            }
        }

        using MemoryStream stream = new();
        target.Save(stream, PngBitmapEncoderOptions.Default);
        return stream.ToArray();
    }
}
