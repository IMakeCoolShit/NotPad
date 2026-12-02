using Avalonia;
using Avalonia.Media;
using NotPad.Views.Controls.Annotations;
using Xunit;

namespace NotPad.Tests;

/// <summary>The undo and redo rules of the markup layer: the ones a drawing program must not get wrong.</summary>
public sealed class AnnotationDocumentTests
{
    private static ArrowAnnotation Arrow() => new() { Color = Colors.Red, Thickness = 3, Start = new Point(0, 0), End = new Point(10, 10) };

    [Fact]
    public void Undo_ThenRedo_RoundTrips()
    {
        AnnotationDocument document = new();
        var first = Arrow();
        var second = Arrow();
        document.Add(first);
        document.Add(second);

        document.Undo();
        Assert.Single(document.Items);
        Assert.True(document.CanRedo);

        document.Redo();
        Assert.Equal(2, document.Items.Count);
        Assert.Same(second, document.Items[1]);
        Assert.False(document.CanRedo);
    }

    [Fact]
    public void Add_AfterUndo_DropsTheRedoStack()
    {
        AnnotationDocument document = new();
        document.Add(Arrow());
        document.Undo();

        document.Add(Arrow());

        Assert.False(document.CanRedo);
        Assert.Single(document.Items);
    }

    [Fact]
    public void Changed_FiresOnEveryMutationAndNotOnNoOps()
    {
        AnnotationDocument document = new();
        var fired = 0;
        document.Changed += (_, _) => fired++;

        document.Undo();
        document.Redo();
        document.Clear();
        Assert.Equal(0, fired);

        document.Add(Arrow());
        document.Undo();
        document.Redo();
        document.Clear();
        Assert.Equal(4, fired);
    }
}
