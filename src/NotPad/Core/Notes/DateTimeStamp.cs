using System.Globalization;

namespace NotPad.Core.Notes;

/// <summary>The F5 stamp: local time in the user's short format, plus the UTC offset.</summary>
/// <remarks>
/// One place, so the editor and the quick-note box never drift apart. The offset is there because
/// a note is read later and elsewhere; "10:34 PM" alone does not say which clock it came from.
/// </remarks>
internal static class DateTimeStamp
{
    private const string DATE_TIME_FORMAT = "g";
    private const string TIME_ZONE_FORMAT = "zzz";
    private const string TIME_ZONE_PREFIX = " UTC";

    public static string Now()
    {
        var now = DateTimeOffset.Now;
        return now.ToString(DATE_TIME_FORMAT, CultureInfo.CurrentCulture)
            + TIME_ZONE_PREFIX
            + now.ToString(TIME_ZONE_FORMAT, CultureInfo.InvariantCulture);
    }
}
