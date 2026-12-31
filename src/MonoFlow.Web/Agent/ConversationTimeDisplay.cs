using System.Globalization;

namespace MonoFlow.Web;

public static class ConversationTimeDisplay
{
    private static readonly TimeZoneInfo Zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Shanghai");
    internal static DateTime Utc(DateTime value) => value.Kind == DateTimeKind.Local
        ? value.ToUniversalTime() : DateTime.SpecifyKind(value, DateTimeKind.Utc);
    internal static DateTime Local(DateTime value) => TimeZoneInfo.ConvertTimeFromUtc(Utc(value), Zone);

    public static bool StartsGroup(DateTime? previous, DateTime current) =>
        current != default && (previous is not DateTime prior ||
            Local(current).Date > Local(prior).Date || Utc(current) - Utc(prior) >= TimeSpan.FromMinutes(5));

    public static string Relative(DateTime value, DateTime now, UiText text, bool includeClock)
    {
        var local = Local(value);
        var today = Local(now).Date;
        var age = (today - local.Date).Days;
        var clock = local.ToString("HH:mm");
        if (age == 0) return clock;
        var date = age switch
        {
            1 => text["昨天"],
            _ when local.Year != today.Year => local.ToString("yyyy-MM-dd"),
            >= 2 and < 7 => local.ToString("dddd", CultureInfo.GetCultureInfo(text.Language)),
            _ => local.ToString("MM-dd")
        };
        return includeClock ? $"{date} {clock}" : date;
    }
}
