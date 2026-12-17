namespace ReceiptChecker.Services;

/// <summary>Kivra anger inköpstider i UTC; kvittodatum ska jämföras och visas i svensk tid.</summary>
public static class KivraTime
{
    private static readonly TimeZoneInfo Sweden = FindSweden();

    public static DateTimeOffset ToSwedish(DateTimeOffset value) => TimeZoneInfo.ConvertTime(value, Sweden);

    public static DateOnly SwedishDate(DateTimeOffset value) => DateOnly.FromDateTime(ToSwedish(value).DateTime);

    public static DateOnly Today(TimeProvider? clock = null) => SwedishDate((clock ?? TimeProvider.System).GetUtcNow());

    private static TimeZoneInfo FindSweden()
    {
        foreach (var id in new[] { "Europe/Stockholm", "W. Europe Standard Time" })
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById(id); }
            catch (Exception exception) when (exception is TimeZoneNotFoundException or InvalidTimeZoneException) { }
        }
        throw new InvalidOperationException("Svensk tidszon saknas på servern (tzdata).");
    }
}
