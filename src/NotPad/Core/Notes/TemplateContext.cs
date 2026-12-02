namespace NotPad.Core.Notes;

/// <summary>The values a template's variables expand to.</summary>
/// <param name="Now">Local time, for <c>{{date}}</c>, <c>{{time}}</c>, <c>{{datetime}}</c> and <c>{{weekday}}</c>.</param>
/// <param name="Title">The title of the note being created or written into.</param>
/// <param name="Clipboard">The clipboard's text, or null when it holds none.</param>
internal sealed record TemplateContext(DateTimeOffset Now, string Title, string? Clipboard);
