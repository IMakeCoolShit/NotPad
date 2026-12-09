namespace NotPad.ViewModels.Timeline;

/// <summary>A named marker on the ruler, in result time.</summary>
/// <param name="Id">Which marker it is.</param>
/// <param name="AtResultMs">Where it is on the ruler.</param>
/// <param name="Name">What it is called.</param>
internal sealed record TimelineMarkerViewModel(Guid Id, double AtResultMs, string Name);
