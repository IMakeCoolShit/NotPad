using System.Text.RegularExpressions;
using NotPad.Core;
using NotPad.Core.Data;
using NotPad.Core.Notes;
using NotPad.Core.Services;
using NotPad.Services;

namespace NotPad.ViewModels;

/// <summary>Today's note and the "Template: " notes that it and the template menus are made from.</summary>
/// <remarks>
/// <para>
/// Templates are ordinary notes whose title starts with <see cref="AppConstants.TEMPLATE_TITLE_PREFIX"/>,
/// so they are edited, searched and synced like any other note. Every use reads the template fresh,
/// so an edit applies at once.
/// </para>
/// <para>
/// Today's note is found by title (<see cref="AppConstants.DAILY_NOTE_TITLE_FORMAT"/>, local date).
/// Opening is single-flight, so a double press makes one note. Two app instances pressing at the same
/// instant can still make two; both are kept and the newest is the one found from then on.
/// </para>
/// <para>
/// The clipboard is read only when a template uses <c>{{clipboard}}</c>, so an ordinary daily note
/// never touches whatever the user last copied.
/// </para>
/// <para>
/// A note made from a template carries the template's line functions, moved onto the expanded text by line
/// (<see cref="LineFunctionCodec.Remap"/>): a line a placeholder changed loses its function, as any edited line does.
/// </para>
/// </remarks>
internal sealed partial class DailyNoteCoordinator(
    INoteService notes,
    INoteRepository rows,
    INoteListCommands shell,
    IClipboardService clipboard,
    TimeProvider time,
    Action<string> showStatus,
    ILogSink log) : IDisposable
{
    /// <remarks>No typed <c>- [ ]</c>: todos are line functions, and typed checkboxes are plain text.</remarks>
    private const string DEFAULT_DAILY_TEMPLATE = "# {{date}} ({{weekday}})\n\n## Notes\n\n\n## Todo\n\n";
    private const string NEW_TEMPLATE_NAME = "New template";
    private const string NEW_TEMPLATE_BODY = "{{date}} {{time}}\n";
    private const string NEW_TEMPLATE_HINT = "Rename the note after \"Template: \" to name it.";
    private const string TEMPLATE_MISSING_MESSAGE = "That template no longer exists.";
    private const string TEMPLATE_TARGET_CHANGED_MESSAGE = "The note changed before the template was ready; nothing was inserted.";

    private readonly SemaphoreSlim _openToday = new(1, 1);

    /// <summary>Files a note made from a template in the folder the user is looking at; set by the shell, null files nothing.</summary>
    public Func<Guid, CancellationToken, Task>? FileNewNote { get; init; }

    [GeneratedRegex(@"\{\{\s*clipboard\s*\}\}", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ClipboardVariable();

    /// <summary>The name a template note goes by: its title without the prefix.</summary>
    public static string TemplateNameOf(string title) =>
        title.StartsWith(AppConstants.TEMPLATE_TITLE_PREFIX, StringComparison.OrdinalIgnoreCase)
            ? title[AppConstants.TEMPLATE_TITLE_PREFIX.Length..].Trim()
            : title;

    /// <summary>Opens today's note, creating it from the daily template (made on first use) when there is none.</summary>
    public async Task<Guid> OpenTodayAsync(CancellationToken cancellationToken)
    {
        await _openToday.WaitAsync(cancellationToken);
        try
        {
            var now = LocalNow();
            var title = DailyNoteNames.TitleFor(DateOnly.FromDateTime(now.DateTime));

            var existing = await notes.FindByTitleAsync(title, cancellationToken);
            if (existing != null)
            {
                await shell.OpenNoteAsync(existing.Id);
                log.Info($"DailyNoteCoordinator - opened - NoteId={existing.Id}");
                return existing.Id;
            }

            var templateTitle = AppConstants.TEMPLATE_TITLE_PREFIX + AppConstants.DAILY_TEMPLATE_NAME;
            var template = await notes.FindByTitleAsync(templateTitle, cancellationToken)
                ?? await notes.CreateWithContentAsync(templateTitle, DEFAULT_DAILY_TEMPLATE, openTab: false, cancellationToken);

            var content = await ExpandAsync(template.Content, title, now);
            var created = await notes.CreateWithContentAsync(
                title, content, LineFunctionCodec.Remap(template.Content, template.LineFunctions, content), openTab: true, cancellationToken);
            await shell.OpenNoteAsync(created.Id);
            log.Info($"DailyNoteCoordinator - created - NoteId={created.Id} TemplateId={template.Id}");
            return created.Id;
        }
        finally
        {
            _openToday.Release();
        }
    }

    /// <summary>Inserts the expanded template at the caret of the current editor.</summary>
    /// <param name="isTargetCurrent">Whether the note the insert was asked for is still the one in the editor.</param>
    /// <returns>False when the template no longer exists, or another note is showing by the time it is ready.</returns>
    public async Task<bool> InsertTemplateAsync(
        Guid templateId, IMainWindowView view, string currentTitle, Func<bool> isTargetCurrent, CancellationToken cancellationToken)
    {
        var template = await rows.GetAsync(templateId, cancellationToken);
        if (template == null)
        {
            showStatus(TEMPLATE_MISSING_MESSAGE);
            return false;
        }

        var content = await ExpandAsync(template.Content, currentTitle, LocalNow());

        // The user may have switched notes during the reads; the text belongs to the note it was asked for.
        if (!isTargetCurrent())
        {
            showStatus(TEMPLATE_TARGET_CHANGED_MESSAGE);
            return false;
        }

        view.InsertTextAtCaret(content, LineFunctionCodec.Remap(template.Content, template.LineFunctions, content));
        log.Info($"DailyNoteCoordinator - template inserted - TemplateId={templateId}");
        return true;
    }

    /// <summary>Creates and opens a new note from a template; its title follows its first line as usual.</summary>
    /// <returns>The new note's id, or null when the template no longer exists.</returns>
    public async Task<Guid?> CreateFromTemplateAsync(Guid templateId, CancellationToken cancellationToken)
    {
        var template = await rows.GetAsync(templateId, cancellationToken);
        if (template == null)
        {
            showStatus(TEMPLATE_MISSING_MESSAGE);
            return null;
        }

        var content = await ExpandAsync(template.Content, TemplateNameOf(template.Title), LocalNow());
        var created = await notes.CreateWithContentAsync(
            null, content, LineFunctionCodec.Remap(template.Content, template.LineFunctions, content), openTab: true, cancellationToken);
        if (FileNewNote != null)
        {
            await FileNewNote(created.Id, cancellationToken);
        }

        await shell.OpenNoteAsync(created.Id);
        log.Info($"DailyNoteCoordinator - note created from template - NoteId={created.Id} TemplateId={templateId}");
        return created.Id;
    }

    /// <summary>Creates and opens a starter template for the user to rename and fill in.</summary>
    public async Task<Guid> CreateTemplateAsync(CancellationToken cancellationToken)
    {
        var created = await notes.CreateWithContentAsync(
            AppConstants.TEMPLATE_TITLE_PREFIX + NEW_TEMPLATE_NAME, NEW_TEMPLATE_BODY, openTab: true, cancellationToken);
        await shell.OpenNoteAsync(created.Id);
        showStatus(NEW_TEMPLATE_HINT);
        log.Info($"DailyNoteCoordinator - template created - NoteId={created.Id}");
        return created.Id;
    }

    public void Dispose() => _openToday.Dispose();

    /// <summary>Now, in the time zone the machine is in at this moment.</summary>
    /// <remarks>.NET caches the local zone for the process's life; dropped first, so a zone changed while running is seen.</remarks>
    private DateTimeOffset LocalNow()
    {
        TimeZoneInfo.ClearCachedData();
        return time.GetLocalNow();
    }

    private async Task<string> ExpandAsync(string template, string title, DateTimeOffset now)
    {
        var clipboardText = ClipboardVariable().IsMatch(template) ? await clipboard.TryGetTextAsync() : null;
        return TemplateExpander.Expand(template, new TemplateContext(now, title, clipboardText));
    }
}
