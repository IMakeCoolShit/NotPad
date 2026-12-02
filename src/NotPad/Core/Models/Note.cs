namespace NotPad.Core.Models;

/// <summary>One note: a tab's entire persisted state, body included.</summary>
/// <remarks>
/// <para>
/// A note is a database row from the instant it is created. There is no draft, scratch or
/// unsaved state anywhere in the app, which is what makes "data is persisted unless deleted
/// from the UI" true rather than aspirational. <see cref="IsOpen"/> is the only thing closing a
/// tab changes.
/// </para>
/// <para>
/// <b>Load this only when a note is actually being opened.</b> It carries the full document
/// text; listing the side panel uses <see cref="NoteSummary"/> instead, so showing 500 notes
/// does not materialise 500 documents.
/// </para>
/// </remarks>
internal sealed class Note
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public string Title { get; set; } = null!;

    /// <summary>True while the title follows the first line; a rename or a bound file clears it.</summary>
    public bool TitleIsAuto { get; set; }

    public string Content { get; set; } = null!;

    /// <summary>TextMate language id, or <c>plaintext</c>. Drives syntax highlighting.</summary>
    public string LanguageId { get; set; } = AppConstants.DEFAULT_LANGUAGE_ID;

    /// <summary>Absolute path of the disk file this note is bound to, or null for a database-only note.</summary>
    public string? LinkedFilePath { get; set; }

    /// <summary>Web name of the encoding the linked file was read with, so Save writes it back the same way.</summary>
    public string EncodingName { get; set; } = AppConstants.DEFAULT_ENCODING_NAME;

    public bool WordWrap { get; set; }

    /// <summary>False means the tab is closed. The note itself stays in the side panel forever.</summary>
    public bool IsOpen { get; set; } = true;

    public int TabOrder { get; set; }

    public int CaretOffset { get; set; }

    /// <summary>Collapsed regions as "start:end:folded" triples joined with semicolons, or null for none.</summary>
    public string? Folds { get; set; }

    /// <summary>Styles as "kind:start:end" triples joined with semicolons; null for a note never formatted.</summary>
    public string? Formatting { get; set; }

    /// <summary>Line functions as stored (see LineFunctionCodec), or null for none. Never part of Content.</summary>
    public string? LineFunctions { get; set; }

    public DateTime CreatedUtc { get; set; }

    public DateTime UpdatedUtc { get; set; }

    /// <summary>The folder the note is filed in, or null for unfiled. An id naming no folder also reads as unfiled.</summary>
    public Guid? FolderId { get; set; }

    /// <summary>Whether spelling is checked in this note, where the global switch is also on.</summary>
    public bool SpellCheck { get; set; } = true;
}
