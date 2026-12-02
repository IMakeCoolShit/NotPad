using System.Globalization;
using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;

namespace NotPad.Views.Controls.Annotations;

/// <summary>Draws marks onto a drawing context whose coordinate space is image pixels.</summary>
/// <remarks>
/// The same code paints the live overlay in the viewer and the final picture on save, which is
/// what guarantees that what the user saw is what went into the file. The caller sets up the
/// transform; this class never asks what the zoom is.
/// </remarks>
internal static class AnnotationRenderer
{
    private const double ARROW_HEAD_LENGTH_FACTOR = 4.5;
    private const double ARROW_HEAD_WIDTH_FACTOR = 2.2;
    private const double MIN_ARROW_LENGTH = 3;
    private const byte HIGHLIGHT_ALPHA = 0x60;
    private const byte TEXT_BACKING_ALPHA = 0xB4;
    private const double TEXT_PADDING_FACTOR = 0.35;
    private const double TEXT_CORNER_FACTOR = 0.3;
    private const int BYTES_PER_PIXEL = 4;

    private static readonly Typeface _textTypeface = new("fonts:Inter#Inter, Segoe UI, sans-serif", FontStyle.Normal, FontWeight.SemiBold);
    private static readonly Color _textBacking = Color.FromArgb(TEXT_BACKING_ALPHA, 0x0B, 0x0D, 0x12);

    public static void Draw(DrawingContext context, Annotation annotation, WriteableBitmap? source)
    {
        switch (annotation)
        {
            case ArrowAnnotation arrow:
                DrawArrow(context, arrow);
                break;

            case ShapeAnnotation shape:
                DrawShape(context, shape);
                break;

            case PenAnnotation pen:
                DrawPen(context, pen);
                break;

            case TextAnnotation text:
                DrawText(context, text);
                break;

            case RedactAnnotation redact:
                DrawRedact(context, redact, source);
                break;

            default:
                break;
        }
    }

    private static Pen MakePen(Annotation annotation) =>
        new(new SolidColorBrush(annotation.Color), annotation.Thickness, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);

    private static void DrawArrow(DrawingContext context, ArrowAnnotation arrow)
    {
        var vector = arrow.End - arrow.Start;
        var length = Math.Sqrt((vector.X * vector.X) + (vector.Y * vector.Y));
        if (length < MIN_ARROW_LENGTH)
        {
            return;
        }

        var pen = MakePen(arrow);
        var unit = new Point(vector.X / length, vector.Y / length);
        var headLength = Math.Min(length, arrow.Thickness * ARROW_HEAD_LENGTH_FACTOR);
        var headWidth = arrow.Thickness * ARROW_HEAD_WIDTH_FACTOR;

        // The shaft stops short of the tip so the round cap never pokes out past the head.
        var shaftEnd = new Point(arrow.End.X - (unit.X * headLength * 0.8), arrow.End.Y - (unit.Y * headLength * 0.8));
        context.DrawLine(pen, arrow.Start, shaftEnd);

        var baseCentre = new Point(arrow.End.X - (unit.X * headLength), arrow.End.Y - (unit.Y * headLength));
        var normal = new Point(-unit.Y, unit.X);
        var left = new Point(baseCentre.X + (normal.X * headWidth), baseCentre.Y + (normal.Y * headWidth));
        var right = new Point(baseCentre.X - (normal.X * headWidth), baseCentre.Y - (normal.Y * headWidth));

        StreamGeometry head = new();
        using (var figure = head.Open())
        {
            figure.BeginFigure(arrow.End, isFilled: true);
            figure.LineTo(left);
            figure.LineTo(right);
            figure.EndFigure(isClosed: true);
        }

        context.DrawGeometry(new SolidColorBrush(arrow.Color), null, head);
    }

    private static void DrawShape(DrawingContext context, ShapeAnnotation shape)
    {
        var bounds = shape.Bounds.Normalize();

        switch (shape.Kind)
        {
            case AnnotationTool.Rectangle:
                context.DrawRectangle(null, MakePen(shape), bounds, shape.Thickness * 0.5, shape.Thickness * 0.5);
                break;

            case AnnotationTool.Ellipse:
                context.DrawEllipse(null, MakePen(shape), bounds.Center, bounds.Width / 2, bounds.Height / 2);
                break;

            case AnnotationTool.Highlight:
                var tint = Color.FromArgb(HIGHLIGHT_ALPHA, shape.Color.R, shape.Color.G, shape.Color.B);
                context.FillRectangle(new SolidColorBrush(tint), bounds, (float)(shape.Thickness * 0.5));
                break;

            default:
                break;
        }
    }

    private static void DrawPen(DrawingContext context, PenAnnotation pen)
    {
        if (pen.Points.Count == 0)
        {
            return;
        }

        if (pen.Points.Count == 1)
        {
            // A click without a drag is a dot, not nothing.
            context.DrawEllipse(new SolidColorBrush(pen.Color), null, pen.Points[0], pen.Thickness / 2, pen.Thickness / 2);
            return;
        }

        StreamGeometry path = new();
        using (var figure = path.Open())
        {
            figure.BeginFigure(pen.Points[0], isFilled: false);
            for (var index = 1; index < pen.Points.Count; index++)
            {
                figure.LineTo(pen.Points[index]);
            }

            figure.EndFigure(isClosed: false);
        }

        context.DrawGeometry(null, MakePen(pen), path);
    }

    private static void DrawText(DrawingContext context, TextAnnotation text)
    {
        if (string.IsNullOrWhiteSpace(text.Text))
        {
            return;
        }

        FormattedText formatted = new(
            text.Text,
            CultureInfo.CurrentCulture,
            FlowDirection.LeftToRight,
            _textTypeface,
            text.FontSize,
            new SolidColorBrush(text.Color));

        var padding = text.FontSize * TEXT_PADDING_FACTOR;
        Rect backing = new(
            text.Origin.X - padding,
            text.Origin.Y - (padding / 2),
            formatted.Width + (padding * 2),
            formatted.Height + padding);

        // A dark plate behind the text: a label over a busy screenshot is unreadable without one.
        context.FillRectangle(new SolidColorBrush(_textBacking), backing, (float)(text.FontSize * TEXT_CORNER_FACTOR));
        context.DrawText(formatted, text.Origin);
    }

    private static void DrawRedact(DrawingContext context, RedactAnnotation redact, WriteableBitmap? source)
    {
        var bounds = redact.Bounds.Normalize();
        if (bounds.Width < 1 || bounds.Height < 1)
        {
            return;
        }

        redact.Blocks ??= source == null ? [] : SampleBlocks(source, bounds, redact.BlockSize);

        if (redact.Blocks.Count == 0)
        {
            // No picture to sample (should not happen), so at least hide what is underneath.
            context.FillRectangle(Brushes.Black, bounds);
            return;
        }

        foreach (var (block, color) in redact.Blocks)
        {
            context.FillRectangle(new SolidColorBrush(color), block);
        }
    }

    /// <summary>Averages the picture under the box in square blocks, so it reads as a mosaic.</summary>
    private static List<(Rect Block, Color Color)> SampleBlocks(WriteableBitmap source, Rect bounds, int blockSize)
    {
        var size = source.PixelSize;
        var left = Math.Clamp((int)Math.Floor(bounds.X), 0, size.Width);
        var top = Math.Clamp((int)Math.Floor(bounds.Y), 0, size.Height);
        var right = Math.Clamp((int)Math.Ceiling(bounds.Right), 0, size.Width);
        var bottom = Math.Clamp((int)Math.Ceiling(bounds.Bottom), 0, size.Height);

        List<(Rect, Color)> blocks = [];
        if (right <= left || bottom <= top)
        {
            return blocks;
        }

        var block = Math.Max(2, blockSize);
        var width = right - left;
        var rowBuffer = new byte[width * BYTES_PER_PIXEL];

        using var framebuffer = source.Lock();

        for (var blockTop = top; blockTop < bottom; blockTop += block)
        {
            var blockBottom = Math.Min(blockTop + block, bottom);
            var columns = (width + block - 1) / block;
            var sums = new long[columns * 3];
            var counts = new int[columns];

            for (var y = blockTop; y < blockBottom; y++)
            {
                Marshal.Copy(framebuffer.Address + (y * framebuffer.RowBytes) + (left * BYTES_PER_PIXEL), rowBuffer, 0, rowBuffer.Length);

                for (var x = 0; x < width; x++)
                {
                    var column = x / block;
                    var offset = x * BYTES_PER_PIXEL;
                    sums[column * 3] += rowBuffer[offset];
                    sums[(column * 3) + 1] += rowBuffer[offset + 1];
                    sums[(column * 3) + 2] += rowBuffer[offset + 2];
                    counts[column]++;
                }
            }

            for (var column = 0; column < columns; column++)
            {
                if (counts[column] == 0)
                {
                    continue;
                }

                var blockLeft = left + (column * block);
                var blockRight = Math.Min(blockLeft + block, right);
                var color = Color.FromRgb(
                    (byte)(sums[(column * 3) + 2] / counts[column]),
                    (byte)(sums[(column * 3) + 1] / counts[column]),
                    (byte)(sums[column * 3] / counts[column]));

                blocks.Add((new Rect(blockLeft, blockTop, blockRight - blockLeft, blockBottom - blockTop), color));
            }
        }

        return blocks;
    }
}
