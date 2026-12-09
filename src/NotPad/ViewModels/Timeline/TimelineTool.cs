namespace NotPad.ViewModels.Timeline;

/// <summary>What a click on a clip does, as in every major editor's toolbar.</summary>
internal enum TimelineTool
{
    /// <summary>Clicks select clips; drags move and trim them (V).</summary>
    Select,

    /// <summary>A click on a V1 clip splits it there (B).</summary>
    Razor,
}
