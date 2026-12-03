using System.Globalization;
using Synect.Domain.Retail;
using Synect.Domain.Text;

namespace Synect.Application.Retail.Demo;

/// <summary>Settings of the demo pharmacy chain (docs/retail/demo-data.md).</summary>
/// <param name="Seed">The same seed gives the same data.</param>
/// <param name="Days">Days of sales history, ending yesterday (400 by default: comparisons with last year work).</param>
/// <param name="LinesPerDay">Receipt lines a day of an ordinary pharmacy (the leader sells more, the outsider less).</param>
public sealed record RetailDemoOptions(int Seed = 42, int Days = 400, int LinesPerDay = 300);

/// <summary>A pharmacy of the demo chain.</summary>
/// <param name="Factor">Sales volume against an ordinary pharmacy (leader 1.6, outsider 0.45).</param>
/// <param name="HistoryDays">Days of sales history (null: all <see cref="RetailDemoOptions.Days"/>).</param>
public sealed record RetailDemoBranch(string Code, string Name, double Factor, bool Connected = true, int? HistoryDays = null, bool LastLoadFails = false,
    bool PartialCost = false);

public sealed record RetailDemoItem(string SourceId, string Name, string Category, long PriceMinor, string Barcode, double Weight, bool Cold);

/// <summary>The planted patterns: which items and pharmacies show what (the tests look for each one).</summary>
public sealed record RetailDemoPatterns(
    IReadOnlyList<string> StaleItems, IReadOnlyList<string> FastItems, string ZeroStockItem, string ZeroStockBranch, string ReturnSpikeItem,
    string Leader, string Outsider, string PriceSpreadItem, string PartialCostBranch, string FailedBranch, string NotConnectedBranch, string ShortHistoryBranch)
{
    /// <summary>A stale item whose batch expired 20 days before the last day, in every pharmacy that has stock.</summary>
    public string ExpiredItem { get; init; } = "";

    /// <summary>A slow item with a batch of 40 expiring 30 days after the last day: most of it will not sell in time.</summary>
    public string ExpiringSlowItem { get; init; } = "";

    /// <summary>The pharmacy whose software sends no expiry dates (its stock is not checked).</summary>
    public string NoExpiryBranch { get; init; } = "";
}

/// <summary>
/// Deterministic demo data of a pharmacy chain in Tashkent (invented names): 5 pharmacies with a full history, one connected
/// 30 days ago and one without a connection; about 1 500 items; sales with winter colds and quiet Sundays; and the planted
/// patterns of <see cref="Patterns"/>. Every day of every pharmacy has its own random generator seeded by (seed, pharmacy,
/// day), so a later refresh writes exactly the days a full run would. Produces <see cref="RetailPackage"/>s for RetailWriter
/// only: the data takes the path of a real loader.
/// </summary>
public sealed class RetailDemoGenerator
{
    public const int ChunkDays = 31;
    public const int StaleDays = 120;
    private static readonly TimeSpan Tashkent = TimeSpan.FromHours(5);

    private readonly RetailDemoOptions _o;

    public RetailDemoGenerator(RetailDemoOptions options, DateOnly lastDay)
    {
        _o = options;
        LastDay = lastDay;
        FirstDay = lastDay.AddDays(-(options.Days - 1));
        Items = BuildCatalog();
        var stale = Items.Where((_, i) => i % 75 == 5).Select(i => i.SourceId).ToList();
        var fast = Items.Where((_, i) => i % 150 == 7).Select(i => i.SourceId).ToList();
        Patterns = new RetailDemoPatterns(stale, fast, ZeroStockItem: fast[0], ZeroStockBranch: "YUN", ReturnSpikeItem: Items[33].SourceId,
            Leader: "YUN", Outsider: "YAK", PriceSpreadItem: Items[12].SourceId, PartialCostBranch: "MIR", FailedBranch: "SER", NotConnectedBranch: "SHA",
            ShortHistoryBranch: "OLM")
        {
            ExpiredItem = stale[0], ExpiringSlowItem = Items[45].SourceId, NoExpiryBranch = "MIR",
        };
        _stale = stale.ToHashSet(StringComparer.Ordinal);
        _fast = fast.ToHashSet(StringComparer.Ordinal);
        // The fast items sell like the best sellers: three times the heaviest weight of the catalog.
        var heaviest = Items.Max(i => i.Weight);
        _weights = Items.Select(i => _fast.Contains(i.SourceId) ? heaviest * 3 : i.Weight).ToArray();
        _cumulative = Cumulative(false);
        _cumulativeWinter = Cumulative(true);
        _branchIndex = Branches.Select((b, i) => (b.Code, i)).ToDictionary(x => x.Code, x => x.i, StringComparer.Ordinal);
        _loadedIndex = Branches.Where(b => b.Connected).Select((b, i) => (b.Code, i)).ToDictionary(x => x.Code, x => x.i, StringComparer.Ordinal);
    }

    private readonly double[] _cumulative;
    private readonly double[] _cumulativeWinter;
    private readonly Dictionary<string, int> _branchIndex;
    private readonly Dictionary<string, int> _loadedIndex;

    private double[] Cumulative(bool winter)
    {
        var result = new double[Items.Count];
        var sum = 0.0;
        for (var i = 0; i < Items.Count; i++) result[i] = sum += _weights[i] * (winter && Items[i].Cold ? 2.0 : 1.0);
        return result;
    }

    public DateOnly FirstDay { get; }
    public DateOnly LastDay { get; }
    public IReadOnlyList<RetailDemoItem> Items { get; }
    public RetailDemoPatterns Patterns { get; }

    private readonly HashSet<string> _stale;
    private readonly HashSet<string> _fast;
    private readonly double[] _weights;

    public IReadOnlyList<RetailDemoBranch> Branches { get; } =
    [
        new("YUN", "Демо-аптека Юнусабад", 1.6),
        new("CHI", "Демо-аптека Чиланзар", 1.0),
        new("MIR", "Демо-аптека Мирабад", 1.0, PartialCost: true),
        new("YAK", "Демо-аптека Яккасарай", 0.45),
        new("SER", "Демо-аптека Сергели", 1.0, LastLoadFails: true),
        new("OLM", "Демо-аптека Олмазор", 1.0, HistoryDays: 30),
        new("SHA", "Демо-аптека Шайхантахур", 1.0, Connected: false),
    ];

    private IEnumerable<RetailDemoBranch> Loaded => Branches.Where(b => b.Connected);

    // ---- catalog ---------------------------------------------------------------------------------------------------

    private static readonly (string Name, string Category, string Form, string[] Doses, long Price, bool Cold)[] Bases =
    [
        ("Парацетамол", "Жаропонижающие", "таб.", ["200мг", "500мг"], 2_500_00, true), ("Ибупрофен", "Обезболивающие", "таб.", ["200мг", "400мг"], 6_000_00, true),
        ("Нурофен", "Обезболивающие", "капс.", ["200мг", "400мг"], 24_000_00, true), ("Цитрамон", "Обезболивающие", "таб.", ["240мг"], 3_000_00, false),
        ("Анальгин", "Обезболивающие", "таб.", ["500мг"], 2_000_00, false), ("Аспирин", "Жаропонижающие", "таб.", ["100мг", "500мг"], 7_000_00, true),
        ("Амоксициллин", "Антибиотики", "капс.", ["250мг", "500мг"], 12_000_00, true), ("Азитромицин", "Антибиотики", "таб.", ["250мг", "500мг"], 18_000_00, true),
        ("Цефтриаксон", "Антибиотики", "амп.", ["1г"], 9_000_00, true), ("Ципрофлоксацин", "Антибиотики", "таб.", ["250мг", "500мг"], 8_000_00, false),
        ("Амброксол", "От кашля", "сироп", ["15мг/5мл", "30мг"], 11_000_00, true), ("Бромгексин", "От кашля", "таб.", ["8мг"], 4_000_00, true),
        ("Лазолван", "От кашля", "сироп", ["15мг/5мл"], 32_000_00, true), ("Мукалтин", "От кашля", "таб.", ["50мг"], 1_500_00, true),
        ("Називин", "От насморка", "р-р", ["0,05%", "0,1%"], 21_000_00, true), ("Ксилометазолин", "От насморка", "р-р", ["0,1%"], 9_000_00, true),
        ("Аквамарис", "От насморка", "р-р", ["30мл"], 35_000_00, true), ("Терафлю", "От простуды", "пак.", ["№10"], 48_000_00, true),
        ("Колдрекс", "От простуды", "пак.", ["№5"], 39_000_00, true), ("Арбидол", "Противовирусные", "капс.", ["100мг"], 54_000_00, true),
        ("Ингавирин", "Противовирусные", "капс.", ["90мг"], 72_000_00, true), ("Витамин C", "Витамины", "таб.", ["500мг", "1000мг"], 15_000_00, true),
        ("Аскорбиновая кислота", "Витамины", "таб.", ["25мг"], 1_000_00, true), ("Витамин D3", "Витамины", "капс.", ["1000 МЕ", "2000 МЕ"], 45_000_00, false),
        ("Компливит", "Витамины", "таб.", ["№30"], 38_000_00, false), ("Магне B6", "Витамины", "таб.", ["470мг"], 62_000_00, false),
        ("Омепразол", "ЖКТ", "капс.", ["20мг"], 9_000_00, false), ("Мезим", "ЖКТ", "таб.", ["10000 ЕД"], 28_000_00, false),
        ("Смекта", "ЖКТ", "пак.", ["3г"], 26_000_00, false), ("Лоперамид", "ЖКТ", "капс.", ["2мг"], 3_500_00, false),
        ("Активированный уголь", "ЖКТ", "таб.", ["250мг"], 1_200_00, false), ("Но-шпа", "Спазмолитики", "таб.", ["40мг"], 22_000_00, false),
        ("Дротаверин", "Спазмолитики", "таб.", ["40мг"], 3_000_00, false), ("Лоратадин", "Противоаллергические", "таб.", ["10мг"], 4_500_00, false),
        ("Цетиризин", "Противоаллергические", "таб.", ["10мг"], 6_000_00, false), ("Супрастин", "Противоаллергические", "таб.", ["25мг"], 19_000_00, false),
        ("Валидол", "Сердечные", "таб.", ["60мг"], 2_500_00, false), ("Корвалол", "Сердечные", "капли", ["25мл"], 8_000_00, false),
        ("Эналаприл", "Сердечные", "таб.", ["5мг", "10мг"], 5_000_00, false), ("Амлодипин", "Сердечные", "таб.", ["5мг", "10мг"], 7_000_00, false),
        ("Метформин", "Диабет", "таб.", ["500мг", "850мг"], 9_000_00, false), ("Левомеколь", "Мази", "мазь", ["40г"], 17_000_00, false),
        ("Диклофенак", "Мази", "мазь", ["1%", "5%"], 12_000_00, false), ("Пантенол", "Мази", "мазь", ["5%"], 29_000_00, false),
        ("Хлоргексидин", "Антисептики", "р-р", ["0,05%"], 3_000_00, false), ("Перекись водорода", "Антисептики", "р-р", ["3%"], 1_500_00, false),
        ("Йод", "Антисептики", "р-р", ["5%"], 2_000_00, false), ("Бинт стерильный", "Перевязка", "шт", ["7x14"], 2_500_00, false),
        ("Лейкопластырь", "Перевязка", "шт", ["2x500"], 4_000_00, false), ("Термометр", "Медтехника", "шт", ["цифровой"], 35_000_00, false),
    ];

    private static readonly string[] Packs = ["№10", "№20", "№30", "№50"];

    private List<RetailDemoItem> BuildCatalog()
    {
        var items = new List<RetailDemoItem>();
        var random = new Random(_o.Seed);
        var round = 0;
        while (items.Count < 1500)
        {
            foreach (var b in Bases)
            {
                foreach (var dose in b.Doses)
                {
                    if (items.Count >= 1500) break;
                    var pack = Packs[(round + items.Count) % Packs.Length];
                    var maker = round == 0 ? "" : $" ({Makers[(round - 1) % Makers.Length]})";
                    var ru = $"{b.Name} {b.Form} {dose} {pack}{maker}";
                    // Every third item is named in Latin, as some pharmacy software does ("Paratsetamol tab. 500mg №10").
                    var name = items.Count % 3 == 2 ? Capitalize(LatinTransliterator.ToLatinLower(ru)) : ru;
                    var index = items.Count;
                    var price = (long)Math.Round(b.Price * (1 + 0.15 * round) * (0.9 + random.NextDouble() * 0.3) / 100) * 100;
                    items.Add(new RetailDemoItem($"D{index:D5}", name, b.Category, price, Ean13($"478{_o.Seed % 100:D2}{index:D7}"),
                        Math.Pow(1.0 / (1 + (index % 97)), 0.6) * (0.5 + random.NextDouble()), b.Cold));
                }
            }
            round++;
        }
        return items;
    }

    private static readonly string[] Makers = ["Узфарм", "Nobel", "Remedy", "Jurabek", "Merrymed", "Dentafill", "Pharm Luxe", "Biofarm", "Asia Pharm", "Vita"];

    private static string Capitalize(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>EAN-13 with its check digit from 12 digits.</summary>
    private static string Ean13(string twelve)
    {
        var sum = twelve.Select((c, i) => (c - '0') * (i % 2 == 0 ? 1 : 3)).Sum();
        return twelve + ((10 - sum % 10) % 10).ToString(CultureInfo.InvariantCulture);
    }

    // ---- packages ----------------------------------------------------------------------------------------------------

    /// <summary>
    /// The packages of a load from <paramref name="from"/> to the last day: pharmacies, catalog and prices first (always, they
    /// are idempotent), then sales in windows of <see cref="ChunkDays"/> days; the last window also carries the stock. The
    /// last load of the failing pharmacy fails: an empty stock snapshot (its stock stays a week old) and a line with an item
    /// unknown to the source.
    /// </summary>
    public IEnumerable<RetailPackage> Packages(Guid connectionId, DateOnly? from = null)
    {
        var start = from is { } f && f > FirstDay ? f : FirstDay;
        yield return new RetailPackage
        {
            ConnectionId = connectionId,
            Branches = Loaded.Select(b => new RetailBranchInput(b.Code, b.Name) { Timezone = "Asia/Tashkent" }).ToList(),
            Items = Items.Select(i => new RetailItemInput(i.SourceId, i.Name) { Barcodes = [i.Barcode], Category = i.Category, Unit = "уп." }).ToList(),
            Prices = Prices(),
        };
        // A week before the end every pharmacy sends a stock snapshot (the failing pharmacy's stock stays at this one).
        var weekAgo = LastDay.AddDays(-7);
        if (weekAgo >= start)
            yield return new RetailPackage { ConnectionId = connectionId, Stock = Loaded.Select(b => Stock(b, weekAgo)).ToList() };
        for (var chunkStart = start; chunkStart <= LastDay; chunkStart = chunkStart.AddDays(ChunkDays))
        {
            var chunkEnd = chunkStart.AddDays(ChunkDays - 1) > LastDay ? LastDay : chunkStart.AddDays(ChunkDays - 1);
            var last = chunkEnd == LastDay;
            var stock = last
                ? Loaded.Select(b => b.LastLoadFails ? new RetailStockSnapshot(b.Code, At(LastDay, 21), []) : Stock(b, LastDay)).ToList()
                : [];
            yield return new RetailPackage { ConnectionId = connectionId, Sales = Sales(chunkStart, chunkEnd, failLast: last), Stock = stock };
        }
    }

    private List<RetailPriceInput> Prices()
    {
        var result = new List<RetailPriceInput>();
        var validFrom = At(FirstDay.AddDays(-1), 8);
        foreach (var (item, index) in Items.Select((x, i) => (x, i)))
            foreach (var (b, bi) in Loaded.Select((x, i) => (x, i)))
            {
                // A fifth of the items cost differently in different pharmacies; one item differs a lot (the price spread).
                var factor = item.SourceId == Patterns.PriceSpreadItem ? b.Code switch { "YUN" => 0.8, "YAK" => 1.4, _ => 1.0 }
                    : index % 5 == 0 ? 1 + ((bi * 7 + index) % 7 - 3) * 0.04 : 1.0;
                result.Add(new RetailPriceInput(b.Code, item.SourceId, (long)Math.Round(item.PriceMinor * factor / 100) * 100, "UZS", validFrom));
            }
        return result;
    }

    private RetailSalesInput Sales(DateOnly from, DateOnly to, bool failLast)
    {
        var docs = new List<RetailDocumentInput>();
        var lines = new List<RetailLineInput>();
        foreach (var b in Loaded)
        {
            var historyStart = b.HistoryDays is { } h ? LastDay.AddDays(-(h - 1)) : FirstDay;
            for (var day = from; day <= to; day = day.AddDays(1))
                if (day >= historyStart) Day(b, day, docs, lines);
            if (failLast && b.LastLoadFails)
            {
                // The source names an item it never sent: the line is rejected and the pharmacy's sales load fails.
                var doc = new RetailDocumentInput($"{b.Code}-{to:yyyyMMdd}-X", b.Code, to, At(to, 20), RetailDocKind.Sale, 5_000_00, "UZS");
                docs.Add(doc);
                lines.Add(new RetailLineInput(doc.SourceId + "-1", doc.SourceId, "UNKNOWN-ITEM", 1m, 5_000_00, 5_000_00, "UZS"));
            }
        }
        // Every pharmacy is in every window, also before its first day: a refresh then removes days a run on an earlier day wrote.
        return new RetailSalesInput(from, to, Loaded.Select(b => b.Code).ToList()) { Documents = docs, Lines = lines };
    }

    /// <summary>
    /// One day of one pharmacy: receipts of 1-4 lines, about 1% returns, the return spike in the last 30 days. A pharmacy sells
    /// only the items it keeps (<see cref="Keeps"/>), so sales with no stock are the planted zero-stock item only.
    /// </summary>
    private void Day(RetailDemoBranch b, DateOnly day, List<RetailDocumentInput> docs, List<RetailLineInput> lines)
    {
        var bi = _branchIndex[b.Code];
        var random = new Random(unchecked(_o.Seed * 1_000_003 + _branchIndex[b.Code] * 10_007 + day.DayNumber));
        var winter = day.Month is 12 or 1 or 2;
        var weekday = day.DayOfWeek == DayOfWeek.Sunday ? 0.65 : day.DayOfWeek == DayOfWeek.Saturday ? 0.85 : 1.0;
        var target = (int)Math.Round(_o.LinesPerDay * b.Factor * weekday * (winter ? 1.25 : 1.0) * (0.9 + random.NextDouble() * 0.2));
        var recent = day > LastDay.AddDays(-StaleDays);
        var spike = day > LastDay.AddDays(-30);
        var count = 0;
        var receipt = 0;
        while (count < target)
        {
            receipt++;
            var id = $"{b.Code}-{day:yyyyMMdd}-{receipt:D4}";
            var size = 1 + random.Next(4);
            var picked = new List<(RetailDemoItem Item, decimal Qty)>();
            for (var k = 0; k < size; k++)
            {
                var index = Pick(random, winter);
                if (!Keeps(bi, index)) continue; // not in this pharmacy's range
                var item = Items[index];
                if (recent && _stale.Contains(item.SourceId)) continue; // stale items: no sale in the last 120 days
                if (picked.Any(p => p.Item.SourceId == item.SourceId)) continue;
                picked.Add((item, 1 + (random.NextDouble() < 0.15 ? random.Next(1, 3) : 0)));
            }
            if (picked.Count == 0) continue;
            var soldAt = At(day, 8 + random.Next(14), random.Next(60));
            var docLines = picked.Select((p, n) => Line(b, id, n, p.Item, p.Qty, random)).ToList();
            docs.Add(new RetailDocumentInput(id, b.Code, day, soldAt, RetailDocKind.Sale, docLines.Sum(l => l.AmountMinor), "UZS"));
            lines.AddRange(docLines);
            count += docLines.Count;

            // Returns: about 1% of receipts return their first line; the return spike item is returned a third of the time.
            var first = picked[0].Item;
            var spikeReturn = spike && first.SourceId == Patterns.ReturnSpikeItem && random.NextDouble() < 0.35;
            if (spikeReturn || random.NextDouble() < 0.01)
            {
                var rid = id + "-R";
                var rl = Line(b, rid, 0, first, 1m, random);
                docs.Add(new RetailDocumentInput(rid, b.Code, day, soldAt.AddMinutes(30), RetailDocKind.Return, rl.AmountMinor, "UZS"));
                lines.Add(rl);
                count++;
            }
        }
        // The spike item sells every day in the last 30 days, so that its returns show.
        if (spike)
        {
            var sid = $"{b.Code}-{day:yyyyMMdd}-S";
            var item = Items.Single(i => i.SourceId == Patterns.ReturnSpikeItem);
            var l = Line(b, sid, 0, item, 2m, random);
            docs.Add(new RetailDocumentInput(sid, b.Code, day, At(day, 12), RetailDocKind.Sale, l.AmountMinor, "UZS"));
            lines.Add(l);
            var r = Line(b, sid + "-R", 0, item, 1m, random);
            docs.Add(new RetailDocumentInput(sid + "-R", b.Code, day, At(day, 18), RetailDocKind.Return, r.AmountMinor, "UZS"));
            lines.Add(r);
        }
    }

    private RetailLineInput Line(RetailDemoBranch b, string doc, int n, RetailDemoItem item, decimal qty, Random random)
    {
        var price = PriceIn(b, item);
        var amount = (long)(price * qty);
        // The pharmacy with partial cost sends no cost for about half of its lines.
        long? cost = b.PartialCost && random.NextDouble() < 0.5 ? null : (long)Math.Round(amount * 0.68);
        return new RetailLineInput($"{doc}-{n + 1}", doc, item.SourceId, qty, price, amount, "UZS") { CostMinor = cost };
    }

    private long PriceIn(RetailDemoBranch b, RetailDemoItem item)
    {
        var index = int.Parse(item.SourceId[1..], CultureInfo.InvariantCulture);
        var bi = _loadedIndex[b.Code];
        var factor = item.SourceId == Patterns.PriceSpreadItem ? b.Code switch { "YUN" => 0.8, "YAK" => 1.4, _ => 1.0 }
            : index % 5 == 0 ? 1 + ((bi * 7 + index) % 7 - 3) * 0.04 : 1.0;
        return (long)Math.Round(item.PriceMinor * factor / 100) * 100;
    }

    private int Pick(Random random, bool winter)
    {
        // Weighted choice of an item index; cold remedies sell twice as much in winter.
        var cumulative = winter ? _cumulativeWinter : _cumulative;
        var index = Array.BinarySearch(cumulative, random.NextDouble() * cumulative[^1]);
        return Math.Min(index < 0 ? ~index : index, Items.Count - 1);
    }

    /// <summary>
    /// Whether a pharmacy keeps an item in its range: the same every day, about 92% of the catalog. The planted items (stale,
    /// fast, return spike, price spread) are kept everywhere. The zero-stock item is a fast item: kept and sold, but with no stock.
    /// </summary>
    private bool Keeps(int branchIndex, int index)
    {
        var id = Items[index].SourceId;
        return _fast.Contains(id) || _stale.Contains(id) || id == Patterns.ReturnSpikeItem || id == Patterns.PriceSpreadItem || id == Patterns.ExpiringSlowItem
               || new Random(unchecked(_o.Seed * 31 + branchIndex * 1_009 + index)).NextDouble() < 0.92;
    }

    /// <summary>
    /// Stock of a pharmacy at a day's end. Which items a pharmacy keeps does not change from day to day (about 92% of the
    /// catalog; a snapshot never looks like a mass deletion), the quantities do. The stale items have stock; the fast items
    /// about three days of their sales (cover below 7 days); the zero-stock item has none in its pharmacy. Stock comes in
    /// batches with expiry dates (<see cref="Batches"/>), except in the pharmacy without expiry dates.
    /// </summary>
    private RetailStockSnapshot Stock(RetailDemoBranch b, DateOnly day)
    {
        var bi = _branchIndex[b.Code];
        var random = new Random(unchecked(_o.Seed * 7_919 + bi * 104_729 + day.DayNumber));
        var total = _weights.Sum();
        var rows = new List<RetailStockRow>();
        for (var index = 0; index < Items.Count; index++)
        {
            var item = Items[index];
            if (b.Code == Patterns.ZeroStockBranch && item.SourceId == Patterns.ZeroStockItem) { rows.Add(new RetailStockRow(item.SourceId, 0m)); continue; }
            var kept = Keeps(bi, index);
            decimal qty = _fast.Contains(item.SourceId) ? Math.Max(1, (int)Math.Round(_o.LinesPerDay * b.Factor * _weights[index] / total * 1.2 * 3))
                : _stale.Contains(item.SourceId) ? 10 + random.Next(20)
                : kept ? 3 + random.Next(60) : 0;
            if (qty > 0) rows.AddRange(Batches(b, bi, index, qty));
        }
        return new RetailStockSnapshot(b.Code, At(day, 21), rows);
    }

    /// <summary>
    /// The batches of one item in one pharmacy. Series and expiry dates depend on the pharmacy and the item, not on the day, so
    /// that daily snapshots keep their batches: one batch, or two (the earlier with a third of the stock) for about 40% of the
    /// items; expiry 5 to 25 months after the last day, about 3% within 20 to 90 days. Planted: the
    /// expired item (one batch, expired 20 days ago), the slow expiring item (40 units in 30 days and a later batch), the fast
    /// items (one batch in a year). The pharmacy without expiry dates sends one row per item with no series.
    /// </summary>
    private IEnumerable<RetailStockRow> Batches(RetailDemoBranch b, int bi, int index, decimal qty)
    {
        var item = Items[index];
        RetailStockRow Row(decimal q, string? series, DateOnly? expiry) =>
            new(item.SourceId, q, b.PartialCost ? null : (long)Math.Round(PriceIn(b, item) * q * 0.68m), b.PartialCost ? null : "UZS") { Series = series, ExpiryDate = expiry };
        if (b.Code == Patterns.NoExpiryBranch) { yield return Row(qty, null, null); yield break; }

        var random = new Random(unchecked(_o.Seed * 131 + bi * 7_919 + index * 31));
        var lot = $"L{(index * 37 + bi * 11) % 9000 + 1000}";
        if (item.SourceId == Patterns.ExpiredItem) { yield return Row(qty, lot + "-1", LastDay.AddDays(-20)); yield break; }
        if (item.SourceId == Patterns.ExpiringSlowItem)
        {
            yield return Row(40m, lot + "-1", LastDay.AddDays(30));
            yield return Row(qty, lot + "-2", LastDay.AddDays(400));
            yield break;
        }
        if (_fast.Contains(item.SourceId)) { yield return Row(qty, lot + "-1", LastDay.AddDays(365)); yield break; }

        var soon = random.NextDouble() < 0.03;
        var first = LastDay.AddDays(soon ? 20 + random.Next(70) : 150 + random.Next(600));
        // Whether an item comes in two batches does not depend on the day's quantity (at least 3 units), else a rerun of an older
        // snapshot would remove and add batches.
        if (random.NextDouble() < 0.4)
        {
            var early = Math.Max(1, Math.Round(qty / 3));
            yield return Row(early, lot + "-1", first);
            yield return Row(qty - early, lot + "-2", first.AddDays(90 + random.Next(270)));
        }
        else yield return Row(qty, lot + "-1", first);
    }

    private static DateTimeOffset At(DateOnly day, int hour, int minute = 0) => new(day.ToDateTime(new TimeOnly(hour, minute)), Tashkent);
}
