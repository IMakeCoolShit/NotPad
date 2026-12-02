using System.Globalization;

namespace NotPad.Core.Notes;

/// <summary>The title of a day's note: the local date as <c>yyyy-MM-dd</c>, culture-free so it sorts and matches everywhere.</summary>
internal static class DailyNoteNames
{
    public static string TitleFor(DateOnly date) =>
        date.ToString(AppConstants.DAILY_NOTE_TITLE_FORMAT, CultureInfo.InvariantCulture);

    public static bool IsDailyTitle(string title) =>
        DateOnly.TryParseExact(title, AppConstants.DAILY_NOTE_TITLE_FORMAT, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
}
