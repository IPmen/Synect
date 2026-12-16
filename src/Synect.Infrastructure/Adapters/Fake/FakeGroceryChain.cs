using System.Collections.Concurrent;
using System.Globalization;
using Synect.Application.Retail;

namespace Synect.Infrastructure.Adapters.Fake;

/// <summary>
/// The money of the demo grocery chain («Demo магазины», docs/retail/demo-data.md) for the fake bank and the fake Didox
/// (profile "grocery" of their scenarios): food suppliers send invoices (Didox, incoming) and are paid from the bank after
/// their terms; the shops' takings come in by card (the processing centre, the next day) and by cash collection; rent, power,
/// salaries, taxes and bank fees go out on their days. Deterministic by (seed, day), so the bank and Didox agree and the
/// Worker's scheduled loads add the next days of the same story. Planted for the finance tools: one supplier with every
/// fourth invoice unpaid (overdue payables), one invoice of the staples supplier paid twice (possible double payment).
/// Every name is invented.
/// </summary>
public static class FakeGroceryChain
{
    public const string Profile = "grocery";

    /// <param name="Cadence">An invoice every this many days.</param>
    /// <param name="BaseSum">Typical invoice total in sums (with VAT).</param>
    /// <param name="Delay">Payment terms: paid this many days after the invoice (the next weekday).</param>
    /// <param name="Summer">Sells much more in June-August (drinks, ice cream).</param>
    public sealed record Supplier(int Index, string Tin, string Name, string Goods, int Cadence, long BaseSum, int Delay, bool Summer, string DocType = "002");

    public static readonly IReadOnlyList<Supplier> Suppliers =
    [
        new(0, "307710011", "OOO \"TOSHKENT SUT MAHSULOTLARI\"", "молочная продукция", 2, 22_000_000, 7, false),
        new(1, "307710022", "OOO \"NON BARAKA\"", "хлеб и выпечка", 1, 5_000_000, 5, false),
        new(2, "307710033", "OOO \"GO'SHT SAVDO\"", "мясо и птица", 3, 31_000_000, 10, false),
        new(3, "307710044", "OOO \"YASHIL VODIY AGRO\"", "овощи и фрукты", 2, 19_000_000, 5, false),
        new(4, "307710055", "OOO \"BAKALEYA OPT\"", "бакалея", 7, 100_000_000, 14, false),
        new(5, "307710066", "OOO \"SOF ICHIMLIKLAR\"", "напитки", 5, 40_000_000, 14, true),
        new(6, "307710077", "OOO \"SHIRIN KONDITER\"", "кондитерские изделия", 7, 37_000_000, 21, false),
        new(7, "307710088", "OOO \"TOZA KIMYO SAVDO\"", "бытовая химия", 14, 32_000_000, 14, false),
        new(8, "307710099", "OOO \"ASL CHOY\"", "чай и кофе", 10, 15_000_000, 14, false),
        new(9, "307710110", "OOO \"MUZ QAYMOQ\"", "мороженое и заморозка", 4, 11_000_000, 10, true),
        // Services with a monthly invoice (rent: an act).
        new(10, "307710121", "OOO \"MARKAZ ARENDA\"", "аренда помещений", 0, 62_000_000, 4, false, "005"),
        new(11, "307710132", "AJ \"HUDUDIY ENERGIYA SAVDO\"", "электроэнергия", 0, 13_000_000, 12, false),
    ];

    /// <summary>The supplier whose every fourth invoice stays unpaid.</summary>
    public static Supplier OverdueSupplier => Suppliers[6];

    /// <summary>The supplier one of whose invoices (every 13th) is paid twice, two days apart.</summary>
    public static Supplier DoublePaidSupplier => Suppliers[4];

    public const string ProcessingTin = "307710200";
    public const string ProcessingName = "OOO \"UZ KARTA PROCESSING\"";

    public sealed record Invoice(Supplier Supplier, DateOnly Date, int Sequence, long TotalMinor, long VatMinor)
    {
        public string Number => $"{Supplier.Index + 1:D2}-{Sequence:D5}";
        public string DocId => $"gr{Supplier.Index:D2}{Date.DayNumber:D7}{Sequence:D5}";
        public bool Unpaid => Supplier == OverdueSupplier && Sequence % 4 == 0;
        public bool PaidTwice => Supplier == DoublePaidSupplier && Sequence % 13 == 0;
    }

    /// <summary>Takings of the chain on a day in sums: busier weekends and summer, the rush before a major holiday.</summary>
    public static long Revenue(int seed, DateOnly day)
    {
        var weekday = day.DayOfWeek switch { DayOfWeek.Saturday => 1.15, DayOfWeek.Sunday => 1.1, DayOfWeek.Friday => 1.05, _ => 1.0 };
        var season = day.Month is 6 or 7 or 8 ? 1.1 : 1.0;
        var holiday = RetailHolidays.RushOf(day, 3) is not null ? 1.4 : RetailHolidays.On(day) is not null ? 0.85 : 1.0;
        var noise = 0.92 + new Random(unchecked(seed * 31 + day.DayNumber)).NextDouble() * 0.16;
        return (long)Math.Round(95_000_000 * weekday * season * holiday * noise / 1000) * 1000;
    }

    /// <summary>The invoices dated on the day (incoming Didox documents of the chain).</summary>
    public static IReadOnlyList<Invoice> InvoicesOn(int seed, DateOnly day) =>
        Invoices.GetOrAdd((seed, day.DayNumber), _ => Suppliers.Select(s => InvoiceOf(seed, s, day)).Where(i => i is not null).Select(i => i!).ToList());

    private static readonly ConcurrentDictionary<(int, int), List<Invoice>> Invoices = new();
    private static readonly ConcurrentDictionary<(int, int), List<FakeBankOperation>> Operations = new();

    private static Invoice? InvoiceOf(int seed, Supplier s, DateOnly day)
    {
        int sequence;
        if (s.Cadence == 0)
        {
            // Monthly: rent on the 1st, power on the 3rd.
            if (day.Day != (s.Index == 10 ? 1 : 3)) return null;
            sequence = day.Year * 12 + day.Month - 2024 * 12;
        }
        else
        {
            if ((day.DayNumber + s.Index) % s.Cadence != 0) return null;
            sequence = (day.DayNumber + s.Index) / s.Cadence % 100_000;
        }
        var random = new Random(unchecked(seed * 7919 + s.Index * 104_729 + day.DayNumber));
        var factor = s.Cadence == 0 ? 1.0 : 0.85 + random.NextDouble() * 0.3;
        if (s.Summer) factor *= day.Month is 6 or 7 or 8 ? 1.8 : 0.8;
        // Goods bought for the holiday rush arrive in the days before it.
        if (s.Cadence > 0 && RetailHolidays.RushOf(day.AddDays(2), 3) is not null) factor *= 1.3;
        var total = (long)Math.Round(s.BaseSum * factor / 1000) * 1000 * 100;
        var vat = (long)Math.Round(total * 12m / 112m);
        return new Invoice(s, day, sequence, total, vat);
    }

    /// <summary>The operations of the chain's UZS account on a day (fake bank), in a stable order.</summary>
    public static IReadOnlyList<FakeBankOperation> BankOperations(int seed, DateOnly day) =>
        Operations.GetOrAdd((seed, day.DayNumber), _ => Build(seed, day));

    private static bool Weekend(DateOnly d) => d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday;

    /// <summary>What the chain keeps on the account after the monthly payout to the owner: 400 mln UZS (tiyin).</summary>
    public const long Reserve = 400_000_000_00;

    /// <summary>
    /// The monthly payout of the profit to the owner (on the 15th, or the next weekday): everything above
    /// <see cref="Reserve"/>, rounded down to 10 mln UZS, so that the balance stays like that of a real shop chain
    /// instead of growing with every month of history. Depends on the opening balance of the day, so it is not cached.
    /// </summary>
    public static FakeBankOperation? Dividend(DateOnly day, long opening)
    {
        if (PayDay(new DateOnly(day.Year, day.Month, 15)) != day) return null;
        var amount = (opening - Reserve) / 10_000_000_00 * 10_000_000_00;
        return amount <= 0 ? null : new FakeBankOperation
        {
            Key = $"g{day.DayNumber}-dividend", Day = day, Dir = 2, Amount = amount, Name = "Учредитель",
            Purpose = $"Выплата дивидендов учредителю за {Month(day.AddMonths(-1))}",
        };
    }

    /// <summary>The weekday a payment due on <paramref name="due"/> is made: weekends move to the Monday.</summary>
    private static DateOnly PayDay(DateOnly due) => due.DayOfWeek switch
    {
        DayOfWeek.Saturday => due.AddDays(2),
        DayOfWeek.Sunday => due.AddDays(1),
        _ => due,
    };

    private static string Date(DateOnly d) => d.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);

    private static List<FakeBankOperation> Build(int seed, DateOnly day)
    {
        var ops = new List<FakeBankOperation>();
        var key = 0;
        void Add(int dir, long amount, string? inn, string name, string purpose) =>
            ops.Add(new FakeBankOperation { Key = $"g{day.DayNumber}-{key++}", Day = day, Dir = dir, Amount = amount, Inn = inn, Name = name, Purpose = purpose,
                Account = inn is { Length: > 0 } ? $"20208000{long.Parse(inn, CultureInfo.InvariantCulture) % 1_000_000_000:D9}001" : null });

        // Takings of yesterday: about 55% by card (the processing centre), about 42% in cash (collection, not on Sundays).
        var yesterday = day.AddDays(-1);
        Add(1, Revenue(seed, yesterday) * 55, ProcessingTin, ProcessingName, $"Возмещение по операциям с банковскими картами в магазинах за {Date(yesterday)}");
        if (day.DayOfWeek != DayOfWeek.Sunday)
        {
            var cash = Revenue(seed, yesterday) * 42 + (day.DayOfWeek == DayOfWeek.Monday ? Revenue(seed, day.AddDays(-2)) * 42 : 0);
            Add(1, cash, null, "Инкассация", $"Сдача наличной выручки магазинов{(day.DayOfWeek == DayOfWeek.Monday ? $" за {Date(day.AddDays(-2))}-{Date(yesterday)}" : $" за {Date(yesterday)}")}");
        }
        if (Weekend(day)) return ops;

        // Supplier invoices due today (and due over the weekend, on Monday); the planted unpaid and double payments.
        var dues = day.DayOfWeek == DayOfWeek.Monday ? new[] { day.AddDays(-2), day.AddDays(-1), day } : new[] { day };
        foreach (var s in Suppliers)
        {
            foreach (var due in dues)
            {
                if (InvoicesOn(seed, due.AddDays(-s.Delay)).FirstOrDefault(i => i.Supplier == s) is { Unpaid: false } invoice)
                    Add(2, invoice.TotalMinor, s.Tin, s.Name, PaymentPurpose(invoice));
                // The double payment: the same invoice again two weekdays later.
                if (InvoicesOn(seed, due.AddDays(-s.Delay - 2)).FirstOrDefault(i => i.Supplier == s) is { PaidTwice: true } twice
                    && PayDay(twice.Date.AddDays(s.Delay)) != day)
                    Add(2, twice.TotalMinor, s.Tin, s.Name, PaymentPurpose(twice));
            }
        }

        // Salaries (advance on the 10th, the rest on the 25th), taxes on the 20th, the bank fee on the 1st: on the weekday on or after.
        bool On(int dayOfMonth) => PayDay(new DateOnly(day.Year, day.Month, dayOfMonth)) == day;
        var month = Month(day);
        if (On(10)) Add(2, 41_000_000_00, null, "Зарплатный проект", $"Перечисление аванса по заработной плате сотрудникам магазинов за {month}");
        if (On(25)) Add(2, 58_000_000_00, null, "Зарплатный проект", $"Перечисление заработной платы сотрудникам магазинов за {month}");
        if (On(20)) Add(2, 34_000_000_00, null, "Государственный бюджет", $"НДС и налог на доходы физических лиц за {Month(day.AddMonths(-1))}");
        if (On(1))
            Add(2, 450_000_00, null, "BANK FEE", "Комиссия банка за расчётно-кассовое обслуживание");
        return ops;
    }

    private static readonly string[] Months = ["январь", "февраль", "март", "апрель", "май", "июнь", "июль", "август", "сентябрь", "октябрь", "ноябрь", "декабрь"];

    private static string Month(DateOnly d) => $"{Months[d.Month - 1]} {d.Year}";

    private static string PaymentPurpose(Invoice i) =>
        $"Оплата за {i.Supplier.Goods} по {(i.Supplier.DocType == "005" ? "акту" : "счёт-фактуре")} № {i.Number} от {Date(i.Date)}, в т.ч. НДС 12%";

    /// <summary>The Didox documents of the chain dated from <paramref name="from"/> to <paramref name="to"/> (incoming, signed).</summary>
    public static List<FakeDidoxDocument> Documents(int seed, DateOnly from, DateOnly to)
    {
        var list = new List<FakeDidoxDocument>();
        for (var d = from; d <= to; d = d.AddDays(1))
            foreach (var i in InvoicesOn(seed, d))
            {
                var created = new DateTimeOffset(d.ToDateTime(new TimeOnly(10, 0)), TimeSpan.FromHours(5)).AddMinutes(i.Supplier.Index * 7);
                list.Add(new FakeDidoxDocument
                {
                    DocId = i.DocId,
                    DocType = i.Supplier.DocType,
                    Owner = 0,
                    Status = 3,
                    Name = i.Number,
                    DocDate = d,
                    PartnerTin = i.Supplier.Tin,
                    PartnerCompany = i.Supplier.Name,
                    ContractNumber = $"Д-{i.Supplier.Index + 1:D2}/2025",
                    ContractDate = new DateOnly(2025, 1, 10),
                    TotalSum = i.TotalMinor / 100m,
                    TotalVatSum = i.VatMinor / 100m,
                    Created = created,
                    Updated = created.AddHours(3),
                });
            }
        return list;
    }
}
