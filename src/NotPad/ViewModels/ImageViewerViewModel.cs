using System.Globalization;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using NotPad.Views.Controls.Annotations;

namespace NotPad.ViewModels;

/// <summary>One colour on the annotation strip.</summary>
internal sealed partial class ColorSwatchViewModel(Color color, string name) : ObservableObject
{
    public Color Color => color;

    public string Name => name;

    public IBrush Brush { get; } = new SolidColorBrush(color);

    [ObservableProperty]
    public partial bool IsSelected { get; set; }
}

/// <summary>A picture in the viewer: zoom and pan, plus the marks being drawn on it.</summary>
/// <remarks>
/// The marks stay here, unsaved, until the owner is asked to save; this class never touches a
/// file. The owner hands in two delegates for that and one for asking the user for a line of
/// text, so the class stays testable without a window or a store.
/// </remarks>
internal sealed partial class ImageViewerViewModel(WriteableBitmap image) : ObservableObject, IDisposable
{
    internal const double MIN_ZOOM = 0.1d;
    internal const double MAX_ZOOM = 16.0d;

    private const double ZOOM_STEP = 1.25d;

    private bool _disposed;

    public WriteableBitmap Image => image;

    public int PixelWidth => image.PixelSize.Width;

    public int PixelHeight => image.PixelSize.Height;

    [ObservableProperty]
    public partial double Zoom { get; set; } = 1.0d;

    [ObservableProperty]
    public partial double OffsetX { get; set; }

    [ObservableProperty]
    public partial double OffsetY { get; set; }

    [ObservableProperty]
    public partial bool IsFitToWindow { get; set; } = true;

    /// <summary>The scale fit mode shows the picture at. Reported by the view, which alone knows the window size.</summary>
    public double FittedScale { get; set; } = 1.0d;

    /// <summary>The scale on screen: in fit mode that is the fitted scale, not the last manual zoom.</summary>
    private double DisplayedScale => IsFitToWindow ? FittedScale : Zoom;

    public string DimensionsText => string.Create(CultureInfo.InvariantCulture, $"{PixelWidth} x {PixelHeight}");

    public string ZoomText => IsFitToWindow
        ? "Fit"
        : string.Create(CultureInfo.InvariantCulture, $"{Zoom * 100:0}%");

    // ---- Annotation ----

    public AnnotationDocument Annotations { get; } = new();

    public IReadOnlyList<ColorSwatchViewModel> Palette { get; } =
    [
        new(Color.Parse("#FF3B30"), "Red"),
        new(Color.Parse("#FF9500"), "Orange"),
        new(Color.Parse("#FFD60A"), "Yellow"),
        new(Color.Parse("#34C759"), "Green"),
        new(Color.Parse("#5EA0FF"), "Blue"),
        new(Color.Parse("#FFFFFF"), "White"),
        new(Color.Parse("#111318"), "Black")
    ];

    [ObservableProperty]
    public partial AnnotationTool ActiveTool { get; set; }

    [ObservableProperty]
    public partial Color AnnotationColor { get; set; } = Color.Parse("#FF3B30");

    /// <summary>Whether this picture can be written back: false for a file that is gone, or not an image.</summary>
    [ObservableProperty]
    public partial bool CanEdit { get; set; } = true;

    /// <summary>An untouched copy exists on disk, so "Revert to original" has something to restore.</summary>
    [ObservableProperty]
    public partial bool HasOriginal { get; set; }

    [ObservableProperty]
    public partial bool IsSaving { get; set; }

    /// <summary>Set by the owner: composes the marks into the file. Null while nothing owns this picture.</summary>
    public Func<Task>? SaveHandler { get; set; }

    public Func<Task>? RevertHandler { get; set; }

    /// <summary>Set by the owner: asks the user for a label. Null answers cancel the text tool's click.</summary>
    public Func<Task<string?>>? TextPrompt { get; set; }

    public bool IsAnnotating => ActiveTool != AnnotationTool.None;

    public bool HasAnnotations => Annotations.Items.Count > 0;

    public bool CanUndo => Annotations.CanUndo;

    public bool CanRedo => Annotations.CanRedo;

    public string ToolHint => ActiveTool switch
    {
        AnnotationTool.Arrow => "Drag from the tail to the tip.",
        AnnotationTool.Rectangle => "Drag a box.",
        AnnotationTool.Ellipse => "Drag an oval.",
        AnnotationTool.Pen => "Draw freehand.",
        AnnotationTool.Highlight => "Drag over the words to highlight.",
        AnnotationTool.Text => "Click where the label should go.",
        AnnotationTool.Redact => "Drag over anything that must not be readable.",
        _ => "Pick a tool to mark up the picture. Drag pans, wheel zooms."
    };

    public void AttachAnnotationEvents()
    {
        Annotations.Changed -= OnAnnotationsChanged;
        Annotations.Changed += OnAnnotationsChanged;
        SelectSwatch(AnnotationColor);
    }

    /// <summary>The text tool's click: asks for a line and drops it at the point, in the current colour.</summary>
    public async Task AddTextAsync(Point origin, double fontSize)
    {
        var prompt = TextPrompt;
        if (prompt == null)
        {
            return;
        }

        var text = await prompt();
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        Annotations.Add(new TextAnnotation
        {
            Color = AnnotationColor,
            Thickness = 0,
            Origin = origin,
            Text = text.Trim(),
            FontSize = fontSize
        });
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Annotations.Changed -= OnAnnotationsChanged;
        image.Dispose();
    }

    partial void OnZoomChanged(double value) => OnPropertyChanged(nameof(ZoomText));

    partial void OnIsFitToWindowChanged(bool value) => OnPropertyChanged(nameof(ZoomText));

    partial void OnActiveToolChanged(AnnotationTool value)
    {
        OnPropertyChanged(nameof(IsAnnotating));
        OnPropertyChanged(nameof(ToolHint));
    }

    partial void OnAnnotationColorChanged(Color value) => SelectSwatch(value);

    private void OnAnnotationsChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(HasAnnotations));
        OnPropertyChanged(nameof(CanUndo));
        OnPropertyChanged(nameof(CanRedo));
    }

    private void SelectSwatch(Color color)
    {
        foreach (var swatch in Palette)
        {
            swatch.IsSelected = swatch.Color == color;
        }
    }

    [RelayCommand]
    private void SelectTool(string? name)
    {
        if (!Enum.TryParse<AnnotationTool>(name, ignoreCase: true, out var tool))
        {
            return;
        }

        // The same button twice puts the tool down, so the strip works without a "done" button.
        ActiveTool = ActiveTool == tool ? AnnotationTool.None : tool;
    }

    [RelayCommand]
    private void SetColor(ColorSwatchViewModel? swatch)
    {
        if (swatch != null)
        {
            AnnotationColor = swatch.Color;
        }
    }

    [RelayCommand]
    private void Undo() => Annotations.Undo();

    [RelayCommand]
    private void Redo() => Annotations.Redo();

    [RelayCommand]
    private void ClearAnnotations() => Annotations.Clear();

    [RelayCommand]
    private void PutToolDown() => ActiveTool = AnnotationTool.None;

    [RelayCommand]
    private async Task SaveAsync()
    {
        var handler = SaveHandler;
        if (handler == null || !HasAnnotations || IsSaving)
        {
            return;
        }

        IsSaving = true;
        try
        {
            await handler();
        }
        finally
        {
            IsSaving = false;
        }
    }

    [RelayCommand]
    private async Task RevertAsync()
    {
        var handler = RevertHandler;
        if (handler == null || !HasOriginal || IsSaving)
        {
            return;
        }

        IsSaving = true;
        try
        {
            await handler();
        }
        finally
        {
            IsSaving = false;
        }
    }

    [RelayCommand]
    private void ZoomIn() => ApplyZoom(DisplayedScale * ZOOM_STEP);

    [RelayCommand]
    private void ZoomOut() => ApplyZoom(DisplayedScale / ZOOM_STEP);

    [RelayCommand]
    private void ActualSize()
    {
        IsFitToWindow = false;
        OffsetX = 0;
        OffsetY = 0;
        Zoom = 1.0d;
    }

    [RelayCommand]
    private void FitToWindow()
    {
        OffsetX = 0;
        OffsetY = 0;
        IsFitToWindow = true;
    }

    private void ApplyZoom(double zoom)
    {
        // Leaving fit mode on while the zoom changes would make the buttons look broken: the
        // number would move and the picture would not.
        IsFitToWindow = false;
        Zoom = Math.Clamp(zoom, MIN_ZOOM, MAX_ZOOM);
    }
}
