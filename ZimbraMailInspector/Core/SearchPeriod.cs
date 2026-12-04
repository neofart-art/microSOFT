using System.Globalization;

namespace ZimbraInspector;

public static class SearchPeriod
{
    public const string DefaultZone = "Europe/Moscow";

    public static TimeZoneInfo Zone(string? name) =>
        TimeZoneInfo.FindSystemTimeZoneById(string.IsNullOrWhiteSpace(name) ? DefaultZone : name.Trim());

    public static DateTimeOffset Read(DateTime? date, string input, TimeZoneInfo zone, bool end)
    {
        if (date is null || !TimeOnly.TryParseExact(input.Trim(), ["H:mm", "HH:mm"], CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var time))
            throw new ArgumentException("Введите корректную дату и время");
        var local = date.Value.Date.Add(time.ToTimeSpan());
        if (end) local = local.AddMinutes(1).AddTicks(-1);
        if (zone.IsInvalidTime(local) || zone.IsAmbiguousTime(local))
            throw new ArgumentException("Введите корректную дату и время");
        return new(local, zone.GetUtcOffset(local));
    }

    public static void Validate(DateTimeOffset start, DateTimeOffset end)
    {
        if (end < start) throw new ArgumentException("Конец периода раньше начала");
        if (end - start > TimeSpan.FromDays(31)) throw new ArgumentException("Период поиска не должен превышать 31 день");
    }
}
