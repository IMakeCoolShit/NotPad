using Avalonia.Controls;
using Avalonia.Input;
using NotPad.ViewModels;
using NotPad.Views.Controls.Annotations;

namespace NotPad.Views;

public partial class ViewerWindow : Window
{
    public ViewerWindow()
    {
        InitializeComponent();
        WindowIconLoader.Apply(this);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);

        var viewModel = DataContext as ViewerWindowViewModel;
        DataContext = null;
        viewModel?.Dispose();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);

        if (e.Handled || DataContext is not ViewerWindowViewModel viewer)
        {
            return;
        }

        var image = viewer.ImageViewer;

        // Escape closes and the arrows walk the note's attachments. Both are what a person tries
        // first in any image viewer, and neither is worth a menu. With a tool in hand, Escape
        // puts the tool down first; the second press closes.
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            if (image is { IsAnnotating: true })
            {
                image.PutToolDownCommand.Execute(null);
            }
            else
            {
                Close();
            }

            return;
        }

        if (image != null && e.KeyModifiers == KeyModifiers.Control)
        {
            switch (e.Key)
            {
                case Key.Z:
                    e.Handled = true;
                    image.UndoCommand.Execute(null);
                    return;

                case Key.Y:
                    e.Handled = true;
                    image.RedoCommand.Execute(null);
                    return;

                case Key.S:
                    e.Handled = true;
                    image.SaveCommand.Execute(null);
                    return;

                default:
                    break;
            }
        }

        if (image is { CanEdit: true } && e.KeyModifiers == KeyModifiers.None && TryMapToolKey(e.Key, out var tool))
        {
            e.Handled = true;
            image.SelectToolCommand.Execute(tool.ToString());
            return;
        }

        switch (e.Key)
        {
            case Key.Left:
                e.Handled = true;
                viewer.PreviousCommand.Execute(null);
                break;

            case Key.Right:
                e.Handled = true;
                viewer.NextCommand.Execute(null);
                break;

            default:
                break;
        }
    }

    private static bool TryMapToolKey(Key key, out AnnotationTool tool)
    {
        tool = key switch
        {
            Key.A => AnnotationTool.Arrow,
            Key.R => AnnotationTool.Rectangle,
            Key.E => AnnotationTool.Ellipse,
            Key.P => AnnotationTool.Pen,
            Key.H => AnnotationTool.Highlight,
            Key.T => AnnotationTool.Text,
            Key.X => AnnotationTool.Redact,
            _ => AnnotationTool.None
        };

        return tool != AnnotationTool.None;
    }
}
