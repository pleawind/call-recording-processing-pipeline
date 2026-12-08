using System.Globalization;

namespace CallPipeline.Core.Extraction;

// The model answers with wall-clock times in Istanbul ("2026-11-04T15:00"). This turns them into absolute
// times and drops anything that cannot be right, so a bad answer ends in follow-up, not a wrong booking.
public static class RequestedTime
{
    public static readonly TimeZoneInfo Istanbul = TimeZoneInfo.FindSystemTimeZoneById("Europe/Istanbul");

    public static (DateTimeOffset? Start, DateTimeOffset? End) Resolve(string? start, string? end, DateTimeOffset callTime)
    {
        var s = Parse(start);
        if (s is null || s < callTime)
            return (null, null);
        var e = Parse(end);
        return (s, e > s ? e : null);
    }

    // "2026-11-03T14:00 (Tuesday)": the weekday lets the model resolve "salı", "yarın", "haftaya".
    public static string Local(DateTimeOffset time) =>
        TimeZoneInfo.ConvertTime(time, Istanbul).ToString("yyyy-MM-dd'T'HH:mm (dddd)", CultureInfo.InvariantCulture);

    private static DateTimeOffset? Parse(string? value)
    {
        if (!DateTime.TryParseExact(value, ["yyyy-MM-dd'T'HH:mm", "yyyy-MM-dd'T'HH:mm:ss"],
                CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            return null;
        return new DateTimeOffset(local, Istanbul.GetUtcOffset(local));
    }
}
