using NotPad.Core.Notes;
using Xunit;

namespace NotPad.Tests;

/// <summary>Template variable expansion and daily-note titles.</summary>
/// <remarks>Guards culture-free formats, case and spacing tolerance, unknown variables surviving, and single-pass expansion.</remarks>
public sealed class TemplateExpanderTests
{
    private static readonly TemplateContext _context = new(
        new DateTimeOffset(2026, 3, 9, 7, 5, 0, TimeSpan.FromHours(2)), "My note", "pasted {{date}}");

    [Theory]
    [InlineData("{{date}}", "2026-03-09")]
    [InlineData("{{time}}", "07:05")]
    [InlineData("{{datetime}}", "2026-03-09 07:05")]
    [InlineData("{{weekday}}", "Monday")]
    [InlineData("{{title}}", "My note")]
    [InlineData("{{ DATE }} / {{Title}}", "2026-03-09 / My note")]
    public void Expand_KnownVariables_AreReplaced(string template, string expected) =>
        Assert.Equal(expected, TemplateExpander.Expand(template, _context));

    [Fact]
    public void Expand_UnknownVariable_IsLeftVerbatim() =>
        Assert.Equal("{{handlebars}} {{ x }}", TemplateExpander.Expand("{{handlebars}} {{ x }}", _context));

    [Fact]
    public void Expand_ClipboardContainingAVariable_IsNotExpandedAgain() =>
        Assert.Equal("pasted {{date}}", TemplateExpander.Expand("{{clipboard}}", _context));

    [Fact]
    public void Expand_NoClipboardText_ExpandsToEmpty() =>
        Assert.Equal("[]", TemplateExpander.Expand("[{{clipboard}}]", _context with { Clipboard = null }));

    [Fact]
    public void DailyNoteNames_TitleFor_IsIsoDateAndRecognised()
    {
        var title = DailyNoteNames.TitleFor(new DateOnly(2026, 11, 1));

        Assert.Equal("2026-11-01", title);
        Assert.True(DailyNoteNames.IsDailyTitle(title));
        Assert.False(DailyNoteNames.IsDailyTitle("2026-13-01"));
        Assert.False(DailyNoteNames.IsDailyTitle("Inbox"));
    }
}
