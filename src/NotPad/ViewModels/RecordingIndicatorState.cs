namespace NotPad.ViewModels;

/// <summary>Everything the REC pill shows, sent as one value so text and mode never disagree.</summary>
internal readonly record struct RecordingIndicatorState(string ElapsedText, RecordingIndicatorMode Mode);
