using Avalonia;
using Avalonia.Media;

namespace NotPad.Views.Controls.Annotations;

/// <summary>What the pointer draws on a screenshot.</summary>
internal enum AnnotationTool
{
    None,
    Arrow,
    Rectangle,
    Ellipse,
    Pen,
    Highlight,
    Text,
    Redact
}

/// <summary>One mark on a screenshot, in image pixels. Mutable while it is being dragged out.</summary>
/// <remarks>
/// Coordinates are image pixels, never screen pixels, so a mark drawn at 40% zoom lands on the
/// same spot of the saved picture as one drawn at 200%. Thickness and font size are in image
/// pixels for the same reason.
/// </remarks>
internal abstract class Annotation
{
    public Color Color { get; init; }

    public double Thickness { get; init; }
}

internal sealed class ArrowAnnotation : Annotation
{
    public Point Start { get; set; }

    public Point End { get; set; }
}

/// <summary>A rectangle, an ellipse, or a translucent highlight, all defined by one box.</summary>
internal sealed class ShapeAnnotation : Annotation
{
    public AnnotationTool Kind { get; init; }

    public Rect Bounds { get; set; }
}

internal sealed class PenAnnotation : Annotation
{
    public List<Point> Points { get; } = [];
}

internal sealed class TextAnnotation : Annotation
{
    public Point Origin { get; init; }

    public string Text { get; init; } = string.Empty;

    public double FontSize { get; init; }
}

/// <summary>A pixelated patch: the one mark that changes the picture underneath instead of sitting on it.</summary>
internal sealed class RedactAnnotation : Annotation
{
    public Rect Bounds { get; set; }

    public int BlockSize { get; init; }

    /// <summary>The averaged blocks, computed once from the picture and kept until the box moves.</summary>
    public IReadOnlyList<(Rect Block, Color Color)>? Blocks { get; set; }
}
