namespace NotPad.Core.Recording;

/// <summary>One live audio input: what it is, and the ffmpeg arguments that open it (format options through <c>-i</c>).</summary>
internal sealed record AudioInput(AudioInputKind Kind, IReadOnlyList<string> InputArguments);
