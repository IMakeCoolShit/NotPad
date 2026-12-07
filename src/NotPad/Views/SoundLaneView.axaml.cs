using Avalonia.Controls;
using NotPad.ViewModels;

namespace NotPad.Views;

/// <summary>The recording editor's sound section: its waveform, which seeks like the timeline, and the playback volume.</summary>
public partial class SoundLaneView : UserControl
{
    public SoundLaneView()
    {
        InitializeComponent();

        // A drag on the waveform pauses and resumes playback exactly as one on the timeline does.
        Waveform.SeekStarted += (_, _) => (DataContext as VideoEditorViewModel)?.BeginSeek();
        Waveform.SeekEnded += (_, _) => (DataContext as VideoEditorViewModel)?.EndSeek();
    }
}
