using System.Collections.Concurrent;
using System.Globalization;

namespace Synect.Infrastructure.Adapters.Fake;

/// <summary>
/// The demo clients of an accountant (docs/accounting-demo.md) for the fake bank and the fake Didox (profile "accounting" of
/// their scenarios): one wholesale company in detail and four small clients. Every company is one story built from its seed
/// and an anchor date (the day it was first seeded): invoices and acts with customers and suppliers, their payments, salaries,
/// taxes and fees, so the bank and Didox agree; <see cref="Story.ApplyTo1C"/> turns the 1C mirror of that data into the books
/// of an accountant who made a few mistakes. Everything that does not agree is planted, mostly in the month before the anchor
/// ("the month being closed"). Later days continue the story without new mistakes. Every name and TIN is invented.
/// </summary>
public static class FakeAccountingDemo
{
    public const string Profile = "accounting";

    /// <param name="Customer">True: we sell to it (outgoing documents, incoming money). False: we buy from it.</param>
    /// <param name="Cadence">A document every this many days; 0: monthly, on the 1st weekday.</param>
    /// <param name="BaseSum">Typical document total in sums, with VAT.</param>
    /// <param name="Delay">Paid this many days after the document, on a weekday.</param>
    public sealed record Party(string Tin, string Name, string Goods, bool Customer, int Cadence, long BaseSum, int Delay, string DocType = "002")
    {
        public string Account => $"20208000{Tin}001";
    }

    /// <param name="DailyTakings">Average card and cash takings of a day in sums (a cafe), 0 for none.</param>
    /// <param name="Payroll">Salaries of a month in sums (40% on the 10th, the rest on the 25th).</param>
    /// <param name="Reserve">Above this balance free money goes to a deposit in parts, so the balance does not only grow.</param>
    public sealed record Company(int Seed, string Tin, string Name, string Activity, long StartBalance, long Reserve, long Payroll, long DailyTakings,
        bool Has1C, IReadOnlyList<Party> Parties);

    private static Party Customer(int n, string name, string goods, int cadence, long sum, int delay, string type = "002") =>
        new($"3990{n:D5}", $"OOO \"{name}\"", goods, true, cadence, sum, delay, type);

    private static Party Supplier(int n, string name, string goods, int cadence, long sum, int delay, string type = "002") =>
        new($"3990{n:D5}", $"OOO \"{name}\"", goods, false, cadence, sum, delay, type);

    public const int MainSeed = 801;

    public static readonly IReadOnlyList<Company> Companies =
    [
        new(MainSeed, "399000011", "Demo ООО «Oltin Qadam Savdo»", "оптовая торговля товарами для дома", 420_000_000, 300_000_000, 72_000_000, 0, true,
        [
            Customer(101, "ALFA UY MARKET", "товары для дома", 5, 62_000_000, 12),
            Customer(112, "SAMARQAND DO'KONLARI", "товары для дома", 7, 48_000_000, 14),
            Customer(123, "OILA BOZORI", "посуду", 7, 35_000_000, 10),
            Customer(134, "FARG'ONA OPT SAVDO", "товары для дома", 9, 74_000_000, 18),
            Customer(145, "ZAMON MARKET", "посуду", 14, 41_000_000, 14),
            Customer(156, "CHORSU SAVDO UYI", "хозяйственные товары", 10, 28_000_000, 9),
            Customer(167, "HAYOT SUPERMARKET", "товары для дома", 6, 54_000_000, 15),
            Customer(178, "BUXORO SAVDO MARKAZI", "товары для дома", 12, 66_000_000, 20),
            Customer(189, "MILLIY OSHXONA JIHOZ", "посуду", 10, 16_000_000, 7),
            Customer(190, "YANGI KUN MARKET", "хозяйственные товары", 8, 23_000_000, 10),
            Supplier(201, "GLOBAL UY IMPORT", "товары для дома", 7, 152_000_000, 14),
            Supplier(212, "TOSHKENT PLASTIK", "изделия из пластика", 8, 66_000_000, 12),
            Supplier(223, "CHINNI IDISH ZAVODI", "посуду", 10, 92_000_000, 16),
            Supplier(234, "QADOQ SERVIS", "упаковку", 12, 21_500_000, 8),
            Supplier(245, "TEZKOR LOGISTIKA", "доставку товара", 10, 14_000_000, 6, "005"),
            Supplier(256, "OMBOR MARKAZI", "аренду склада", 0, 38_000_000, 5, "005"),
            Supplier(267, "ALOQA TELEKOM BIZNES", "услуги связи", 0, 2_400_000, 9, "005"),
        ]),
        new(802, "399000022", "Demo ООО «Shirin Taom»", "кафе", 60_000_000, 50_000_000, 46_000_000, 8_200_000, true,
        [
            Supplier(301, "MAYIN GO'SHT", "мясо", 5, 13_000_000, 5),
            Supplier(312, "BOG' MEVALARI", "овощи и фрукты", 4, 4_800_000, 4),
            Supplier(323, "ICHIMLIK SAVDO", "напитки", 9, 9_500_000, 10),
            Supplier(334, "SHAHAR IJARA", "аренду помещения", 0, 24_000_000, 4, "005"),
        ]),
        new(803, "399000033", "Demo ООО «Mustahkam Uy Qurilish»", "строительство", 520_000_000, 390_000_000, 46_000_000, 0, true,
        [
            Customer(401, "YANGI MAHALLA INVEST", "строительные работы", 15, 172_000_000, 10, "005"),
            Customer(412, "BIZNES MARKAZ QURILISH", "отделочные работы", 20, 96_000_000, 12, "005"),
            Supplier(423, "SEMENT SAVDO BAZASI", "цемент", 8, 37_000_000, 7),
            Supplier(434, "METALL PROFIL UZ", "металлопрокат", 12, 63_000_000, 10),
            Supplier(445, "KRAN TEXNIKA IJARA", "аренду спецтехники", 10, 17_000_000, 6, "005"),
        ]),
        new(804, "399000044", "Demo ООО «Toza Non Savdo»", "пекарня", 130_000_000, 100_000_000, 38_000_000, 0, true,
        [
            Customer(501, "MAHALLA DO'KONI", "хлеб и выпечку", 3, 9_800_000, 5),
            Customer(512, "UNIVERSAM SHARQ", "хлеб и выпечку", 4, 14_500_000, 8),
            Customer(523, "MAKTAB OSHXONASI", "хлеб и выпечку", 7, 11_000_000, 10),
            Supplier(534, "UN KOMBINATI", "муку", 7, 34_000_000, 9),
            Supplier(545, "SHAKAR OPT BAZA", "сахар и масло", 12, 16_000_000, 8),
        ]),
        new(805, "399000055", "Demo ООО «Tez Yuk Trans»", "грузоперевозки", 120_000_000, 100_000_000, 34_000_000, 0, false,
        [
            Customer(601, "VODIY EKSPORT", "перевозку грузов", 6, 22_000_000, 9, "005"),
            Customer(612, "TRANZIT SERVIS PLYUS", "перевозку грузов", 9, 19_000_000, 11, "005"),
            Supplier(623, "YOQILG'I TA'MINOT", "дизельное топливо", 6, 13_500_000, 5),
            Supplier(634, "SHINA MARKAZI", "шины и запчасти", 15, 11_000_000, 8),
        ]),
    ];

    /// <summary>A Didox document of the story.</summary>
    public sealed record Document(string Id, Party Party, string Number, DateOnly Date, long Total, int Status = 3, string? Comment = null)
    {
        public long Vat => (long)Math.Round(Total * 12m / 112m / 100m) * 100;
        public bool Act => Party.DocType == "005";
        public DateOnly UpdatedOn { get; init; } = Date;
    }

    private static readonly ConcurrentDictionary<(int, DateOnly), Story> Stories = new();

    /// <summary>
    /// The anchor for a demo first seeded on <paramref name="today"/>: the same day, but in the first week of a month the
    /// last day of the previous one (the month before would have too few days behind it for the planted cases).
    /// </summary>
    public static DateOnly AnchorFor(DateOnly today) => today.Day >= 8 ? today : new DateOnly(today.Year, today.Month, 1).AddDays(-1);

    public static Story Of(int seed, DateOnly anchor) => Stories.GetOrAdd((seed, anchor), k => new Story(Companies.Single(c => c.Seed == k.Item1), k.Item2));

    private static readonly string[] Months = ["январь", "февраль", "март", "апрель", "май", "июнь", "июль", "август", "сентябрь", "октябрь", "ноябрь", "декабрь"];

    private static DateOnly Workday(DateOnly d) => d.DayOfWeek switch { DayOfWeek.Saturday => d.AddDays(2), DayOfWeek.Sunday => d.AddDays(1), _ => d };

    private static string Ru(DateOnly d) => d.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);

    /// <summary>The whole history of one company, built once: from 12 months before the anchor's month to 200 days after the anchor.</summary>
    public sealed class Story
    {
        private const int DaysAfter = 200;
        private readonly Dictionary<DateOnly, List<FakeBankOperation>> _byDay = [];
        private readonly Random _random;

        public Company Company { get; }
        public DateOnly Anchor { get; }
        public DateOnly Start { get; }

        /// <summary>The first day of the month before the anchor: the month being closed, where most mistakes are.</summary>
        public DateOnly ClosingMonth { get; }
        public DateOnly ClosingMonthEnd => ClosingMonth.AddMonths(1).AddDays(-1);

        public List<Document> Documents { get; } = [];

        // ---- What was planted: the right answers of the demo -------------------------------------------------------------

        public List<string> UnpaidByDebtor { get; } = [];
        public string? PaidTwice { get; private set; }
        public string? PaidToOtherAccount { get; private set; }
        public string? PaidInPart { get; private set; }
        public string? Overpaid { get; private set; }
        public List<string> PaidTogether { get; } = [];
        public string? UnpaidAct { get; private set; }
        public List<string> AwaitingOurSignature { get; } = [];
        public List<string> AwaitingPartnerSignature { get; } = [];
        public Document? Rejected { get; private set; }

        /// <summary>Purposes of the bank operations that are not entered in 1C, not posted there, or entered with another amount.</summary>
        public List<string> PaymentsMissingIn1C { get; } = [];
        public string? PaymentNotPosted { get; private set; }
        public (string Purpose, long Bank, long Books)? PaymentWithSwappedDigits { get; private set; }
        public List<string> DocumentsMissingIn1C { get; } = [];
        public string? DocumentWithoutVatIn1C { get; private set; }
        public string? DocumentNotPosted { get; private set; }
        public bool SaleWithoutEsf { get; private set; }

        /// <summary>1C bank balance minus the bank's: exactly what the planted bank mistakes add up to.</summary>
        public long BalanceDifference { get; private set; }

        internal Story(Company company, DateOnly anchor)
        {
            Company = company;
            Anchor = anchor;
            ClosingMonth = new DateOnly(anchor.Year, anchor.Month, 1).AddMonths(-1);
            Start = ClosingMonth.AddMonths(-11);
            _random = new Random(company.Seed * 7919);
            var end = anchor.AddDays(DaysAfter);
            AddDocuments(end);
            PlantDocumentStates();
            AddPayments(end);
            AddEveryday(end);
            PlantBookMistakes();
        }

        public long StartBalance => Company.StartBalance * 100;

        /// <summary>Balance of the bank account at the end of a day, in tiyin.</summary>
        public long BalanceOn(DateOnly day) => StartBalance + _byDay.Where(x => x.Key <= day).SelectMany(x => x.Value).Sum(Signed);

        public (long In, long Out) Flow(DateOnly from, DateOnly to)
        {
            var list = _byDay.Where(x => x.Key >= from && x.Key <= to).SelectMany(x => x.Value).ToList();
            return (list.Where(o => o.Dir == 1).Sum(o => o.Amount), list.Where(o => o.Dir == 2).Sum(o => o.Amount));
        }

        /// <summary>The bank operations whose purpose is exactly <paramref name="purpose"/>, oldest first.</summary>
        public List<FakeBankOperation> WithPurpose(string purpose) => Operations.Where(o => o.Purpose == purpose).OrderBy(o => o.Day).ToList();

        /// <summary>The bank operations of one counterparty, oldest first.</summary>
        public List<FakeBankOperation> With(string tin) => Operations.Where(o => o.Inn == tin).OrderBy(o => o.Day).ToList();

        public IReadOnlyList<FakeBankOperation> OperationsOn(DateOnly day) => _byDay.TryGetValue(day, out var list) ? list : [];

        private IEnumerable<FakeBankOperation> Operations => _byDay.Values.SelectMany(x => x);

        public Document Get(string id) => Documents.Single(d => d.Id == id);

        // ---- Documents ---------------------------------------------------------------------------------------------------

        private void AddDocuments(DateOnly end)
        {
            var dated = new List<(DateOnly Date, int Party, long Total)>();
            for (var p = 0; p < Company.Parties.Count; p++)
            {
                var party = Company.Parties[p];
                if (party.Cadence == 0)
                {
                    for (var m = Start; m <= end; m = m.AddMonths(1)) dated.Add((Workday(m), p, party.BaseSum * 100));
                    continue;
                }
                for (var d = Start.AddDays(p % party.Cadence); d <= end; d = d.AddDays(party.Cadence))
                    dated.Add((Workday(d), p, (long)Math.Round(party.BaseSum * (0.82 + _random.NextDouble() * 0.36) / 10_000) * 10_000 * 100));
            }
            var ours = 1000;
            var theirs = new int[Company.Parties.Count];
            foreach (var (date, p, total) in dated.OrderBy(x => x.Date).ThenBy(x => x.Party))
            {
                var party = Company.Parties[p];
                // Our documents have one numbering; every supplier has its own.
                var number = party.Customer ? $"{++ours}" : $"{(char)('A' + p)}-{100 + p * 37 + ++theirs[p]}";
                Documents.Add(new Document($"ac{Company.Seed}{Documents.Count:D5}", party, number, date, total));
            }
        }

        /// <summary>The n-th document (0 = first) of a party in the month that starts on <paramref name="month"/>.</summary>
        private Document Nth(int party, DateOnly month, int n = 0) =>
            Documents.Where(d => d.Party == Company.Parties[party] && d.Date >= month && d.Date < month.AddMonths(1)).ElementAt(n);

        /// <summary>The last document of a party dated at least <paramref name="days"/> before the anchor.</summary>
        private Document LastBefore(int party, int days) => Documents.Last(d => d.Party == Company.Parties[party] && d.Date <= Anchor.AddDays(-days));

        private Document Set(Document d, int status, DateOnly? updated = null, string? comment = null) =>
            Documents[Documents.FindIndex(x => x.Id == d.Id)] = d with { Status = status, Comment = comment, UpdatedOn = updated ?? d.Date };

        private void AwaitOurs(int party, int days) => AwaitingOurSignature.Add(Set(LastBefore(party, days), 2).Id);

        private void AwaitPartner(int party, int days) => AwaitingPartnerSignature.Add(Set(LastBefore(party, days), 1).Id);

        private void PlantDocumentStates()
        {
            switch (Company.Seed)
            {
                case MainSeed:
                    AwaitOurs(11, 7);
                    AwaitOurs(13, 8);
                    AwaitOurs(14, 9);
                    AwaitPartner(9, 17);
                    Rejected = Set(LastBefore(8, 3), 4, Anchor.AddDays(-2), "Отклонено покупателем: неверная сумма НДС");
                    break;
                case 803:
                    AwaitOurs(2, 8);
                    AwaitOurs(3, 10);
                    AwaitOurs(4, 12);
                    AwaitPartner(1, 18);
                    break;
                case 805:
                    AwaitPartner(0, 16);
                    break;
            }
        }

        // ---- Payments ----------------------------------------------------------------------------------------------------

        private void Add(DateOnly day, int dir, long amount, string? tin, string name, string purpose, string? account = null)
        {
            if (!_byDay.TryGetValue(day, out var list)) _byDay[day] = list = [];
            list.Add(new FakeBankOperation { Key = $"a{day.DayNumber}-{list.Count}", Day = day, Dir = dir, Amount = amount, Inn = tin, Name = name, Account = account, Purpose = purpose });
        }

        private static string Reference(Document d) => $"{(d.Act ? "акту" : "счёт-фактуре")} № {d.Number} от {Ru(d.Date)}";

        private static string Purpose(Document d) => $"Оплата за {d.Party.Goods} по {Reference(d)}, в т.ч. НДС 12%";

        private void Pay(Document d, DateOnly day, long? amount = null, string? purpose = null, string? account = null) =>
            Add(day, d.Party.Customer ? 1 : 2, amount ?? d.Total, d.Party.Tin, d.Party.Name, purpose ?? Purpose(d), account ?? d.Party.Account);

        private void AddPayments(DateOnly end)
        {
            var special = new Dictionary<string, Action<Document, DateOnly>>();
            void Never(Document d) => special[d.Id] = (_, _) => { };
            var before = ClosingMonth.AddMonths(-1);

            // Documents nobody signed yet, and the rejected one, are not paid.
            foreach (var d in Documents.Where(d => d.Status != 3).ToList()) Never(d);

            if (Company.Seed == MainSeed)
            {
                // A customer stopped paying: every invoice since the middle of the month before the closing one.
                foreach (var d in Documents.Where(d => d.Party == Company.Parties[4] && d.Date >= before.AddDays(9) && d.Date <= Anchor))
                {
                    UnpaidByDebtor.Add(d.Id);
                    Never(d);
                }
                var part = Nth(2, ClosingMonth, 1);
                PaidInPart = part.Id;
                special[part.Id] = (d, day) => Pay(d, day, d.Total / 10 * 6);
                var over = Nth(6, ClosingMonth);
                Overpaid = over.Id;
                special[over.Id] = (d, day) => Pay(d, day, d.Total + 1_000_000_00);
                // One payment for three invoices, on the day the last of them is due.
                var three = new[] { Nth(3, before, 1), Nth(3, before, 2), Nth(3, ClosingMonth) };
                PaidTogether.AddRange(three.Select(d => d.Id));
                Never(three[0]);
                Never(three[1]);
                special[three[2].Id] = (d, day) => Pay(d, day, three.Sum(x => x.Total),
                    $"Оплата за {d.Party.Goods} по счетам-фактурам № {three[0].Number}, № {three[1].Number}, № {three[2].Number}, в т.ч. НДС 12%");
                // Payments without a number: found by the amount.
                foreach (var d in Documents.Where(d => d.Party == Company.Parties[5] && d.Date >= before))
                    special.TryAdd(d.Id, (x, day) => Pay(x, day, purpose: $"Оплата за {x.Party.Goods}, в т.ч. НДС 12%"));
                // Paid to an account that is not in the invoice.
                var other = Nth(11, ClosingMonth, 1);
                PaidToOtherAccount = other.Id;
                special[other.Id] = (d, day) => Pay(d, day, account: "20208000399000777402");
                Twice(Nth(13, ClosingMonth));
                var act = Nth(14, before, 1);
                UnpaidAct = act.Id;
                Never(act);
                // Money with no Didox document at all: an advance from a new customer, advertising and consulting.
                Add(Workday(ClosingMonth.AddDays(17)), 1, 85_000_000_00, "399000701", "OOO \"SIRDARYO ULGURJI\"",
                    $"Предоплата за товары для дома по договору № 41 от {Ru(Workday(ClosingMonth.AddDays(15)))}", "20208000399000701001");
                Add(Workday(ClosingMonth.AddDays(11)), 2, 18_500_000_00, "399000712", "OOO \"REKLAMA PLYUS\"",
                    $"Оплата за рекламные услуги по договору № 17 от {Ru(Workday(ClosingMonth.AddDays(2)))}", "20208000399000712001");
                Add(Workday(ClosingMonth.AddDays(23)), 2, 64_000_000_00, "399000723", "OOO \"KONSALT GRUPP SERVIS\"",
                    $"Оплата за консультационные услуги по договору № 8 от {Ru(Workday(ClosingMonth.AddDays(8)))}", "20208000399000723001");
            }
            if (Company.Seed == 803)
            {
                var act = Nth(1, before);
                UnpaidAct = act.Id;
                Never(act);
                Add(Workday(ClosingMonth.AddDays(13)), 2, 57_000_000_00, "399000734", "OOO \"QURILISH BRIGADA SERVIS\"",
                    $"Оплата за монтажные работы по договору № 23 от {Ru(Workday(ClosingMonth.AddDays(3)))}", "20208000399000734001");
            }
            if (Company.Seed == 804) Twice(Nth(3, ClosingMonth, 1));

            foreach (var d in Documents.ToList())
            {
                // Some pay a little later than agreed.
                var due = Workday(d.Date.AddDays(d.Party.Delay + (d.Party.Cadence == 0 ? 0 : _random.Next(0, 4))));
                if (due > end) continue;
                if (special.TryGetValue(d.Id, out var pay)) pay(d, due); else Pay(d, due);
            }

            void Twice(Document d)
            {
                PaidTwice = d.Id;
                special[d.Id] = (x, day) =>
                {
                    Pay(x, day);
                    Pay(x, Workday(day.AddDays(2)));
                };
            }
        }

        /// <summary>Takings, salaries, taxes, fees, and a deposit of what is above the reserve.</summary>
        private void AddEveryday(DateOnly end)
        {
            var balance = StartBalance;
            for (var d = Start; d <= end; d = d.AddDays(1))
            {
                bool On(int day) => Workday(new DateOnly(d.Year, d.Month, day)) == d;
                if (Company.DailyTakings > 0)
                {
                    var takings = (long)(Company.DailyTakings * (d.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? 1.25 : 0.95) * (0.9 + _random.NextDouble() * 0.2) / 1000) * 1000 * 100;
                    Add(d, 1, takings * 6 / 10, null, "Процессинговый центр", $"Возмещение по операциям с банковскими картами за {Ru(d.AddDays(-1))}");
                    Add(d, 1, takings * 4 / 10, null, "Инкассация", $"Сдача наличной выручки за {Ru(d.AddDays(-1))}");
                }
                var month = $"{Months[d.Month - 1]} {d.Year}";
                var previous = new DateOnly(d.Year, d.Month, 1).AddMonths(-1);
                var previousMonth = $"{Months[previous.Month - 1]} {previous.Year}";
                if (On(1)) Add(d, 2, 380_000_00, null, "Банк", $"Комиссия банка за обслуживание счёта за {previousMonth}");
                if (On(10)) Add(d, 2, Company.Payroll * 40, null, "Зарплатный проект", $"Аванс по заработной плате за {month}");
                if (On(25)) Add(d, 2, Company.Payroll * 60, null, "Зарплатный проект", $"Заработная плата за {month}");
                if (On(15)) Add(d, 2, Company.Payroll * 24, null, "Государственный бюджет", $"НДФЛ и социальный налог за {previousMonth}");
                // VAT of the previous month by its documents, so it agrees with the VAT question of the demo.
                if (On(20) && previous >= Start && VatToPay(previous) is > 0 and var vat)
                {
                    // A large tax goes in two payments: each below Attention:LargePaymentMinor, as it needs no document.
                    var first = vat >= 49_000_000_00 ? 30_000_000_00 : vat;
                    Add(d, 2, first, null, "Государственный бюджет", $"НДС за {previousMonth}");
                    if (vat > first) Add(d, 2, vat - first, null, "Государственный бюджет", $"НДС за {previousMonth}, доплата");
                }
                balance += OperationsOn(d).Sum(o => o.Dir == 1 ? o.Amount : -o.Amount);
                // Below Attention:LargePaymentMinor: a deposit is not a payment without a document.
                const long part = 48_000_000_00;
                if (d.DayOfWeek is DayOfWeek.Tuesday or DayOfWeek.Friday && balance > Company.Reserve * 100 + part)
                {
                    Add(d, 2, part, null, "Депозитный счёт", $"Размещение свободных средств на депозит {Ru(d)}");
                    balance -= part;
                }
            }
        }

        /// <summary>VAT of sales minus VAT of purchases of a month, without the rejected document.</summary>
        public long VatToPay(DateOnly month) => Documents.Where(d => d.Status != 4 && d.Date >= month && d.Date < month.AddMonths(1))
            .Sum(d => d.Party.Customer ? d.Vat : -d.Vat);

        // ---- Books (1C) --------------------------------------------------------------------------------------------------

        /// <summary>The first ordinary payment of a party in the closing month (its purpose is unique, so 1C has exactly one like it).</summary>
        private FakeBankOperation ClosingPayment(int party) =>
            Operations.Where(o => o.Inn == Company.Parties[party].Tin && o.Day >= ClosingMonth.AddDays(3) && o.Day <= ClosingMonthEnd)
                .OrderBy(o => o.Day).First(o => Operations.Count(x => x.Purpose == o.Purpose) == 1);

        private static long Signed(FakeBankOperation o) => o.Dir == 1 ? o.Amount : -o.Amount;

        private void PlantBookMistakes()
        {
            void Missing(FakeBankOperation o)
            {
                PaymentsMissingIn1C.Add(o.Purpose!);
                BalanceDifference -= Signed(o);
            }
            if (Company.Seed == MainSeed)
            {
                Missing(ClosingPayment(12));
                Missing(ClosingPayment(7));
                Missing(Operations.Single(o => o.Name == "Банк" && o.Day >= ClosingMonth && o.Day <= ClosingMonthEnd));
                var swapped = ClosingPayment(10);
                var books = SwapDigits(swapped.Amount);
                PaymentWithSwappedDigits = (swapped.Purpose!, swapped.Amount, books);
                BalanceDifference += swapped.Amount - books; // money out: by the books another amount left the account
                var unposted = ClosingPayment(0);
                PaymentNotPosted = unposted.Purpose;
                BalanceDifference -= Signed(unposted);
                DocumentsMissingIn1C.AddRange([Nth(11, ClosingMonth, 2).Id, Nth(13, ClosingMonth, 1).Id, Nth(1, ClosingMonth, 2).Id]);
                DocumentWithoutVatIn1C = Nth(10, ClosingMonth, 1).Id;
                DocumentNotPosted = Nth(9, ClosingMonth, 1).Id;
                SaleWithoutEsf = true;
            }
            if (Company.Seed == 803)
            {
                Missing(ClosingPayment(2));
                DocumentsMissingIn1C.Add(Nth(3, ClosingMonth).Id);
            }
            if (Company.Seed == 804) DocumentsMissingIn1C.Add(Nth(4, ClosingMonth).Id);
        }

        /// <summary>The classic typing mistake: the first two different neighbouring digits after the leading one change places.</summary>
        private static long SwapDigits(long minor)
        {
            var digits = (minor / 100).ToString(CultureInfo.InvariantCulture).ToCharArray();
            for (var i = 1; i < digits.Length - 1; i++)
                if (digits[i] != digits[i + 1])
                {
                    (digits[i], digits[i + 1]) = (digits[i + 1], digits[i]);
                    break;
                }
            return long.Parse(new string(digits), CultureInfo.InvariantCulture) * 100;
        }

        /// <summary>Turns the mirror of the loaded bank and Didox data into this company's 1C: readable names and the planted mistakes.</summary>
        public void ApplyTo1C(OneCMirrorData data)
        {
            var byId = Documents.ToDictionary(d => d.Id);
            foreach (var a in data.BankAccounts) a["bank_name"] = "Kapital Bank";
            for (var i = 0; i < data.BankDocuments.Count; i++) data.BankDocuments[i]["number"] = $"{i + 1:D6}";
            for (var i = 0; i < data.PaymentOrders.Count; i++) data.PaymentOrders[i]["number"] = $"{i + 1:D6}";
            foreach (var d in data.Documents)
                if (byId.TryGetValue((string)d["esf_id"]!, out var doc))
                    Line(d)["name"] = char.ToUpperInvariant(doc.Party.Goods[0]) + doc.Party.Goods[1..];

            data.BankDocuments.RemoveAll(b => PaymentsMissingIn1C.Contains((string?)b["purpose"] ?? ""));
            if (PaymentWithSwappedDigits is { } swapped) data.BankDocuments.Single(b => (string?)b["purpose"] == swapped.Purpose)["amount"] = OneCMirror.Money(swapped.Books);
            if (PaymentNotPosted is { } unposted) data.BankDocuments.Single(b => (string?)b["purpose"] == unposted)["posted"] = false;
            data.Documents.RemoveAll(d => DocumentsMissingIn1C.Contains((string)d["esf_id"]!));
            if (DocumentWithoutVatIn1C is { } noVat)
            {
                var d = data.Documents.Single(x => (string?)x["esf_id"] == noVat);
                var net = OneCMirror.Money(Get(noVat).Total - Get(noVat).Vat);
                d["amount_total"] = net;
                d["vat_amount"] = "0.00";
                Line(d)["amount"] = net;
            }
            if (DocumentNotPosted is { } draft) data.Documents.Single(x => (string?)x["esf_id"] == draft)["posted"] = false;
            // The books still hold the sale whose ЭСФ the customer rejected, and one sale for which no ЭСФ was made.
            if (Rejected is { } rejected) data.Documents.Add(Sale("rejected", rejected.Party, rejected.Number, rejected.Date, rejected.Total, rejected.Number));
            if (SaleWithoutEsf) data.Documents.Add(Sale("without-esf", Company.Parties[8], "РТ-000218", Workday(ClosingMonth.AddDays(24)), 19_360_000_00, null));
            if (Company.Seed == MainSeed)
            {
                var due = Documents.Last(d => d.Party == Company.Parties[10] && d.Date <= Anchor);
                data.PaymentOrders.Add(new()
                {
                    ["ref"] = $"po-{Company.Seed}-prepared", ["number"] = "000912", ["date"] = Iso(Anchor.AddDays(-1)), ["posted"] = false,
                    ["counterparty_tin"] = due.Party.Tin, ["amount"] = OneCMirror.Money(due.Total), ["currency"] = "UZS", ["purpose"] = Purpose(due),
                    ["bank_status"] = "Подготовлено", ["modified_at"] = Iso(Anchor.AddDays(-1)) + "T12:00:00",
                });
            }
            foreach (var b in data.BankAccountBalances)
                b["balance"] = OneCMirror.Money(data.BankBalances[((string)b["bank_account_ref"]!)["ba-".Length..]] + BalanceDifference);
            OneCMirror.RecalculateSettlements(data);
        }

        private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

        private static Dictionary<string, object?> Line(Dictionary<string, object?> document) => ((Dictionary<string, object?>[])document["lines"]!)[0];

        private Dictionary<string, object?> Sale(string key, Party p, string number, DateOnly date, long total, string? esf) => new()
        {
            ["ref"] = $"doc-{Company.Seed}-{key}", ["doc_kind"] = "Sales", ["doc_type"] = "РеализацияТоваровУслуг", ["number"] = number, ["date"] = Iso(date),
            ["posted"] = true, ["counterparty_ref"] = "cp-" + p.Tin, ["counterparty_tin"] = p.Tin, ["currency"] = "UZS", ["amount_total"] = OneCMirror.Money(total),
            ["vat_amount"] = OneCMirror.Money((long)Math.Round(total * 12m / 112m)), ["esf_number"] = esf, ["esf_date"] = esf is null ? null : Iso(date),
            ["modified_at"] = Iso(date) + "T12:00:00",
        };

        // ---- Didox -------------------------------------------------------------------------------------------------------

        /// <summary>The Didox documents dated up to <paramref name="today"/>.</summary>
        public List<FakeDidoxDocument> DidoxDocuments(DateOnly today) => Documents.Where(d => d.Date <= today).Select((d, i) =>
        {
            var created = new DateTimeOffset(d.Date.ToDateTime(new TimeOnly(9, 0)), TimeSpan.FromHours(5)).AddMinutes(i % 60);
            return new FakeDidoxDocument
            {
                DocId = d.Id, DocType = d.Party.DocType, Owner = d.Party.Customer ? 1 : 0, Status = d.Status, StatusComment = d.Comment, Name = d.Number,
                DocDate = d.Date, PartnerTin = d.Party.Tin, PartnerCompany = d.Party.Name,
                ContractNumber = $"{Company.Parties.ToList().IndexOf(d.Party) + 1:D2}/2025", ContractDate = new DateOnly(2025, 1, 15),
                TotalSum = d.Total / 100m, TotalVatSum = d.Vat / 100m, SellerAccount = d.Party.Customer ? null : d.Party.Account,
                Created = created, Updated = d.UpdatedOn == d.Date ? created.AddHours(3) : created.AddDays(d.UpdatedOn.DayNumber - d.Date.DayNumber),
            };
        }).ToList();
    }
}
