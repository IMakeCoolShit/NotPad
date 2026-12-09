using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using NotPad.ViewModels;

namespace NotPad.Views;

/// <summary>
/// A Changes entry's kind to its icon. The shapes are the editor window's own icon resources, handed in where the
/// converter is declared, so every icon is drawn in one place.
/// </summary>
internal sealed class VideoEditorChangeIconConverter : IValueConverter
{
    public Geometry? TrimmedStart { get; set; }

    public Geometry? TrimmedEnd { get; set; }

    public Geometry? Cut { get; set; }

    public Geometry? Muted { get; set; }

    public Geometry? Split { get; set; }

    public Geometry? HiddenArea { get; set; }

    public Geometry? Crop { get; set; }

    public Geometry? Text { get; set; }

    public Geometry? FadeIn { get; set; }

    public Geometry? FadeOut { get; set; }

    public Geometry? SpedUp { get; set; }

    public Geometry? Arrow { get; set; }

    public Geometry? Box { get; set; }

    public Geometry? Zoom { get; set; }

    public Geometry? NoiseReduced { get; set; }

    public Geometry? VolumeEvened { get; set; }

    public Geometry? MovedPart { get; set; }

    public Geometry? Clip { get; set; }

    public Geometry? Voice { get; set; }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            EditorChangeKind.TrimmedStart => TrimmedStart,
            EditorChangeKind.TrimmedEnd => TrimmedEnd,
            EditorChangeKind.Cut => Cut,
            EditorChangeKind.Muted => Muted,
            EditorChangeKind.Split => Split,
            EditorChangeKind.HiddenArea => HiddenArea,
            EditorChangeKind.Crop or EditorChangeKind.FrameAim => Crop,
            EditorChangeKind.Text => Text,
            EditorChangeKind.FadeIn => FadeIn,
            EditorChangeKind.FadeOut => FadeOut,
            EditorChangeKind.SpedUp => SpedUp,
            EditorChangeKind.Arrow => Arrow,
            EditorChangeKind.Box => Box,
            EditorChangeKind.Zoom => Zoom,
            EditorChangeKind.NoiseReduced => NoiseReduced,
            EditorChangeKind.VolumeEvened or EditorChangeKind.Volume => VolumeEvened,
            EditorChangeKind.SoundFadeIn => FadeIn,
            EditorChangeKind.SoundFadeOut => FadeOut,
            EditorChangeKind.Transition => Split,
            EditorChangeKind.MovedPart => MovedPart,
            EditorChangeKind.Music => VolumeEvened,
            EditorChangeKind.Clip => Clip,
            EditorChangeKind.Voice => Voice,
            EditorChangeKind.TrackHidden => HiddenArea,
            EditorChangeKind.TrackMuted => Muted,
            _ => null
        };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException("Change icons are shown, never edited.");
}
