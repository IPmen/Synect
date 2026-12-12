namespace Synect.Application.Retail;

/// <summary>One holiday of one year: its days (From..To; Ramadan is a month), and whether the dates are an estimate.</summary>
/// <param name="Major">Shopping changes visibly before it (the demo plants a rush before these).</param>
/// <param name="Estimated">The dates follow the moon and are set each year by decree; these are the expected ones.</param>
public sealed record RetailHoliday(string Code, string Name, DateOnly From, DateOnly To, bool Major, bool Estimated)
{
    public int Year => From.Year;
}

/// <summary>
/// The holidays of Uzbekistan that change shopping (retail_holiday_sales, the demo data): the fixed public holidays and the
/// Islamic ones, whose dates move by about 11 days a year (Ramadan, Ramazan hayit, Qurbon hayit). The Islamic dates are set
/// each year by decree; past years here are the decreed dates, later years the expected ones (<see cref="RetailHoliday.Estimated"/>).
/// </summary>
public static class RetailHolidays
{
    public const string NewYear = "new_year";
    public const string WomensDay = "womens_day";
    public const string Navruz = "navruz";
    public const string RemembranceDay = "remembrance_day";
    public const string IndependenceDay = "independence_day";
    public const string TeachersDay = "teachers_day";
    public const string ConstitutionDay = "constitution_day";
    public const string Ramadan = "ramadan";
    public const string RamazanHayit = "ramazan_hayit";
    public const string QurbonHayit = "qurbon_hayit";

    private static readonly (string Code, string Name, int Month, int Day, bool Major)[] Fixed =
    [
        (NewYear, "Новый год", 1, 1, true),
        (WomensDay, "8 Марта", 3, 8, true),
        (Navruz, "Навруз", 3, 21, true),
        (RemembranceDay, "День памяти и почестей", 5, 9, false),
        (IndependenceDay, "День независимости", 9, 1, true),
        (TeachersDay, "День учителя", 10, 1, false),
        (ConstitutionDay, "День Конституции", 12, 8, false),
    ];

    /// <summary>Ramadan (first and last day of the fast), Ramazan hayit, Qurbon hayit per year; the last year decreed so far.</summary>
    private static readonly (int Year, DateOnly RamadanFrom, DateOnly RamadanTo, DateOnly Ramazan, DateOnly Qurbon)[] Islamic =
    [
        (2023, new(2023, 3, 23), new(2023, 4, 20), new(2023, 4, 21), new(2023, 6, 28)),
        (2024, new(2024, 3, 11), new(2024, 4, 9), new(2024, 4, 10), new(2024, 6, 16)),
        (2025, new(2025, 3, 1), new(2025, 3, 29), new(2025, 3, 30), new(2025, 6, 6)),
        (2026, new(2026, 2, 18), new(2026, 3, 19), new(2026, 3, 20), new(2026, 5, 27)),
        (2027, new(2027, 2, 8), new(2027, 3, 9), new(2027, 3, 10), new(2027, 5, 16)),
        (2028, new(2028, 1, 28), new(2028, 2, 26), new(2028, 2, 27), new(2028, 5, 5)),
    ];

    private const int LastDecreedYear = 2026;

    public static IReadOnlyList<string> Codes { get; } =
        [NewYear, WomensDay, Navruz, RemembranceDay, IndependenceDay, TeachersDay, ConstitutionDay, Ramadan, RamazanHayit, QurbonHayit];

    public static int FirstYear => Islamic[0].Year;
    public static int LastYear => Islamic[^1].Year;

    /// <summary>The holidays whose days touch the period, in date order (years outside the table have only the fixed holidays).</summary>
    public static IReadOnlyList<RetailHoliday> In(DateOnly from, DateOnly to)
    {
        var list = new List<RetailHoliday>();
        for (var year = from.Year; year <= to.Year; year++)
        {
            foreach (var f in Fixed)
            {
                var day = new DateOnly(year, f.Month, f.Day);
                list.Add(new RetailHoliday(f.Code, f.Name, day, day, f.Major, false));
            }
            foreach (var i in Islamic.Where(i => i.Year == year))
            {
                var estimated = year > LastDecreedYear;
                list.Add(new RetailHoliday(Ramadan, "Рамадан", i.RamadanFrom, i.RamadanTo, false, estimated));
                list.Add(new RetailHoliday(RamazanHayit, "Рамазан хайит", i.Ramazan, i.Ramazan, true, estimated));
                list.Add(new RetailHoliday(QurbonHayit, "Курбан хайит", i.Qurbon, i.Qurbon, true, estimated));
            }
        }
        return list.Where(h => h.To >= from && h.From <= to).OrderBy(h => h.From).ThenBy(h => h.Code, StringComparer.Ordinal).ToList();
    }

    /// <summary>The major holiday whose rush (<paramref name="daysBefore"/> days before it) contains the day, if any.</summary>
    public static RetailHoliday? RushOf(DateOnly day, int daysBefore) =>
        In(day, day.AddDays(daysBefore)).FirstOrDefault(h => h.Major && day < h.From && day >= h.From.AddDays(-daysBefore));

    /// <summary>The major holiday on the day, if any.</summary>
    public static RetailHoliday? On(DateOnly day) => In(day, day).FirstOrDefault(h => h.Major);
}
