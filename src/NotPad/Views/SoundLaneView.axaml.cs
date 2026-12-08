using Avalonia.Controls;
using NotPad.ViewModels;

namespace NotPad.Views;

/// <summary>The recording editor's sound lane: its waveform, which seeks like the timeline, and each part's volume line.</summary>
public partial class SoundLaneView : UserControl
{
    public SoundLaneView()
    {
        InitializeComponent();

        // A drag on the waveform pauses and resumes playback exactly as one on the timeline does.
        Waveform.SeekStarted += (_, _) => (DataContext as VideoEditorViewModel)?.BeginSeek();
        Waveform.SeekEnded += (_, _) => (DataContext as VideoEditorViewModel)?.EndSeek();

        // The volume line and its fade handles change the edit, one undo step per drag.
        Waveform.PartFadeDragged += (_, e) => (DataContext as VideoEditorViewModel)?.SetPartFade(e.EdgeMs, e.Edge, e.LengthMs);
        Waveform.PartVolumeDragged += (_, e) => (DataContext as VideoEditorViewModel)?.SetPartVolume(e.Part, e.Gain);
    }
}
