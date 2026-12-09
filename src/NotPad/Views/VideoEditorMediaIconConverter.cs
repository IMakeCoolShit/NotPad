using System.Globalization;
using Avalonia.Data.Converters;
using Avalonia.Media;
using NotPad.ViewModels.Media;

namespace NotPad.Views;

/// <summary>
/// A media panel page (<see cref="MediaTab"/>) or tile (<see cref="MediaAssetViewModel"/>) to its icon. The shapes are
/// the editor window's own icon resources, handed in where the converter is declared, so every icon is drawn in one place.
/// </summary>
internal sealed class VideoEditorMediaIconConverter : IValueConverter
{
    public Geometry? Media { get; set; }

    public Geometry? Import { get; set; }

    public Geometry? Audio { get; set; }

    public Geometry? Voice { get; set; }

    public Geometry? Text { get; set; }

    public Geometry? Transitions { get; set; }

    public Geometry? Effects { get; set; }

    public Geometry? Changes { get; set; }

    public Geometry? Hide { get; set; }

    public Geometry? Arrow { get; set; }

    public Geometry? Box { get; set; }

    public Geometry? Zoom { get; set; }

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            MediaTab.Media => Media,
            MediaTab.Audio => Audio,
            MediaTab.Text => Text,
            MediaTab.Transitions => Transitions,
            MediaTab.Effects => Effects,
            MediaTab.Changes => Changes,
            MediaAssetViewModel asset => asset.Kind switch
            {
                MediaAssetKind.ImportClip => Import,
                MediaAssetKind.MusicFile => Audio,
                MediaAssetKind.VoiceFile or MediaAssetKind.RecordVoice => Voice,
                MediaAssetKind.TextStyle or MediaAssetKind.TitleCard or MediaAssetKind.EndCard => Text,
                MediaAssetKind.Transition => Transitions,
                MediaAssetKind.Blur or MediaAssetKind.BlackBox => Hide,
                MediaAssetKind.Arrow => Arrow,
                MediaAssetKind.Box => Box,
                MediaAssetKind.Zoom => Zoom,
                _ => Media
            },
            _ => null
        };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException("Icons are shown, never edited.");
}
