namespace NotPad.ViewModels.Timeline;

/// <summary>A named marker on the ruler, in result time.</summary>
/// <param name="Id">Which marker it is.</param>
/// <param name="AtResultMs">Where it is on the ruler: for one in a stretch cut away, at the cut it went at.</param>
/// <param name="Name">What it is called.</param>
/// <param name="IsInCut">True when its moment was cut away: it stands at the cut, drawn hollow, until the stretch is brought back.</param>
internal sealed record TimelineMarkerViewModel(Guid Id, double AtResultMs, string Name, bool IsInCut = false);
