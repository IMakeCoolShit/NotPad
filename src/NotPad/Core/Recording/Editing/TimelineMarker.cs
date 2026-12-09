namespace NotPad.Core.Recording.Editing;

/// <summary>
/// A marker on the timeline's ruler, as major editors have them: a named moment to come back to. It is in source time,
/// so it stays on its moment of the recording when parts before it are cut or moved, and it changes nothing that is
/// played or saved.
/// </summary>
/// <param name="Id">Which marker it is.</param>
/// <param name="AtMs">Where it is, in source time.</param>
/// <param name="Name">What it is called: "Marker 1" unless renamed.</param>
internal sealed record TimelineMarker(Guid Id, long AtMs, string Name);
