using System.Globalization;
using Synect.Domain.Retail;
using Synect.Domain.Text;

namespace Synect.Application.Retail.Demo;

/// <summary>Settings of a demo chain (docs/retail/demo-data.md).</summary>
/// <param name="Seed">The same seed gives the same data.</param>
/// <param name="Days">Days of sales history, ending yesterday (400 by default: comparisons with last year work).</param>
/// <param name="LinesPerDay">Receipt lines a day of an ordinary store (the leader sells more, the outsider less).</param>
/// <param name="Kind">The chain: a pharmacy chain or a grocery chain (<see cref="RetailDemoKinds"/>).</param>
public sealed record RetailDemoOptions(int Seed = 42, int Days = 400, int LinesPerDay = 300, string Kind = RetailDemoKinds.Pharmacy);

/// <summary>The demo chains: each has its own source code (demo_*), connection name and default organization.</summary>
public static class RetailDemoKinds
{
    public const string Pharmacy = "pharmacy";
    public const string Grocery = "grocery";
    public static readonly IReadOnlyList<string> All = [Pharmacy, Grocery];

    public static string SourceCode(string kind) => kind switch
    {
        Pharmacy => RetailSources.DemoPharmacy,
        Grocery => RetailSources.DemoGrocery,
        _ => throw new ArgumentException($"Unknown demo chain '{kind}': {string.Join(", ", All)}."),
    };

    public static string ConnectionName(string kind) => kind == Grocery ? "Демо-магазины (касса)" : "Демо-аптеки (касса)";
}

/// <summary>A pharmacy of the demo chain.</summary>
/// <param name="Factor">Sales volume against an ordinary pharmacy (leader 1.6, outsider 0.45).</param>
/// <param name="HistoryDays">Days of sales history (null: all <see cref="RetailDemoOptions.Days"/>).</param>
public sealed record RetailDemoBranch(string Code, string Name, double Factor, bool Connected = true, int? HistoryDays = null, bool LastLoadFails = false,
    bool PartialCost = false);

/// <param name="Cold">Seasonal: sells more in its season (cold remedies in winter, drinks, ice cream and melons in summer).</param>
public sealed record RetailDemoItem(string SourceId, string Name, string Category, long PriceMinor, string Barcode, double Weight, bool Cold)
{
    /// <summary>Unit of the quantity: уп. for medicines; шт, or кг for weighed goods.</summary>
    public string Unit { get; init; } = "уп.";

    /// <summary>Sold by weight: fractional quantities in kilograms.</summary>
    public bool Weighed { get; init; }

    /// <summary>Shelf life in days (grocery); null: the pharmacy rules (5 to 25 months).</summary>
    public int? ShelfDays { get; init; }

    /// <summary>The base product (Чай, Парацетамол) the item is a variant of.</summary>
    public string Base { get; init; } = "";
}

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

    /// <summary>Base products bought together: with an item of the first, an item of the second is added to a good part of the receipts.</summary>
    public IReadOnlyList<(string Base, string With, double Chance)> BoughtTogether { get; init; } = [];

    /// <summary>Base products that sell much more in the rush before a major holiday, per holiday code (shops only).</summary>
    public IReadOnlyDictionary<string, string[]> HolidayRush { get; init; } = new Dictionary<string, string[]>();
}

/// <summary>
/// Deterministic demo data of a pharmacy chain or a grocery chain in Tashkent (invented names, <see cref="RetailDemoOptions.Kind"/>):
/// 5 stores with a full history, one connected 30 days ago and one without a connection; about 1 500 items; sales with their
/// season (winter colds in pharmacies, summer drinks and melons in shops) and their week (quiet Sundays in pharmacies, busy
/// weekends in shops); short shelf lives and weighed goods in shops; and the planted patterns of <see cref="Patterns"/>. Every day of every pharmacy has its own random generator seeded by (seed, pharmacy,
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
        _grocery = RetailDemoKinds.SourceCode(options.Kind) == RetailSources.DemoGrocery;
        LastDay = lastDay;
        FirstDay = lastDay.AddDays(-(options.Days - 1));
        Branches = BuildBranches();
        Items = _grocery ? BuildGroceryCatalog() : BuildCatalog();
        // Stale items keep their stock for months: in a shop only goods with a long shelf life (no milk or bread among them).
        var stale = Items.Where(i => i.ShelfDays is null or >= 180).Where((_, i) => i % 75 == 5).Select(i => i.SourceId).ToList();
        var fast = Items.Where((_, i) => i % 150 == 7).Select(i => i.SourceId).ToList();
        // The batch that will not sell in time: a slow medicine with 30 days left, or slow dairy with 5 days left.
        var slow = _grocery
            ? Items.Where((x, i) => i >= 45 && x.ShelfDays <= 14 && !x.Weighed && i % 97 > 60 && !fast.Contains(x.SourceId)).First().SourceId
            : Items[45].SourceId;
        Patterns = new RetailDemoPatterns(stale, fast, ZeroStockItem: fast[0], ZeroStockBranch: "YUN", ReturnSpikeItem: Items[33].SourceId,
            Leader: "YUN", Outsider: "YAK", PriceSpreadItem: Items[12].SourceId, PartialCostBranch: "MIR", FailedBranch: "SER", NotConnectedBranch: "SHA",
            ShortHistoryBranch: "OLM")
        {
            ExpiredItem = stale[0], ExpiringSlowItem = slow, NoExpiryBranch = "MIR",
            BoughtTogether = _grocery
                ? [("Чай", "Сахар", 0.4), ("Пельмени", "Сметана", 0.45), ("Хлеб", "Молоко", 0.3)]
                : [("Бинт стерильный", "Перекись водорода", 0.45), ("Терафлю", "Витамин C", 0.35)],
            HolidayRush = _grocery ? GroceryRush : new Dictionary<string, string[]>(),
        };
        _byBase = Items.Select((x, i) => (x.Base, i)).GroupBy(x => x.Base, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Select(x => x.i).ToArray(), StringComparer.Ordinal);
        _stale = stale.ToHashSet(StringComparer.Ordinal);
        _fast = fast.ToHashSet(StringComparer.Ordinal);
        // The fast items sell like the best sellers: three times the heaviest weight of the catalog.
        var heaviest = Items.Max(i => i.Weight);
        _weights = Items.Select(i => _fast.Contains(i.SourceId) ? heaviest * 3 : i.Weight).ToArray();
        _cumulative = Cumulative(false);
        _cumulativeSeason = Cumulative(true);
        _branchIndex = Branches.Select((b, i) => (b.Code, i)).ToDictionary(x => x.Code, x => x.i, StringComparer.Ordinal);
        _loadedIndex = Branches.Where(b => b.Connected).Select((b, i) => (b.Code, i)).ToDictionary(x => x.Code, x => x.i, StringComparer.Ordinal);
    }

    private readonly bool _grocery;
    private readonly Dictionary<string, int[]> _byBase;
    private readonly double[] _cumulative;
    private readonly double[] _cumulativeSeason;
    private readonly Dictionary<string, int> _branchIndex;
    private readonly Dictionary<string, int> _loadedIndex;

    /// <summary>
    /// Cumulative item weights in or out of the season: cold remedies sell twice as much in winter; drinks, ice cream and melons
    /// three times as much in summer and a third as much the rest of the year.
    /// </summary>
    private double[] Cumulative(bool season)
    {
        var result = new double[Items.Count];
        var sum = 0.0;
        var factor = _grocery ? (season ? 3.0 : 0.33) : (season ? 2.0 : 1.0);
        for (var i = 0; i < Items.Count; i++) result[i] = sum += _weights[i] * (Items[i].Cold ? factor : 1.0);
        return result;
    }

    /// <summary>The season: winter (December to February) in pharmacies, summer (June to August) in shops.</summary>
    private bool InSeason(DateOnly day) => _grocery ? day.Month is 6 or 7 or 8 : day.Month is 12 or 1 or 2;

    /// <summary>Margin of the demo: cost is 68% of the price in pharmacies, 78% in shops.</summary>
    private decimal CostShare => _grocery ? 0.78m : 0.68m;

    public DateOnly FirstDay { get; }
    public DateOnly LastDay { get; }
    public IReadOnlyList<RetailDemoItem> Items { get; }
    public RetailDemoPatterns Patterns { get; }

    private readonly HashSet<string> _stale;
    private readonly HashSet<string> _fast;
    private readonly double[] _weights;

    public IReadOnlyList<RetailDemoBranch> Branches { get; }

    private List<RetailDemoBranch> BuildBranches()
    {
        var kind = _grocery ? "Демо-маркет" : "Демо-аптека";
        return
        [
            new("YUN", $"{kind} Юнусабад", 1.6),
            new("CHI", $"{kind} Чиланзар", 1.0),
            new("MIR", $"{kind} Мирабад", 1.0, PartialCost: true),
            new("YAK", $"{kind} Яккасарай", 0.45),
            new("SER", $"{kind} Сергели", 1.0, LastLoadFails: true),
            new("OLM", $"{kind} Олмазор", 1.0, HistoryDays: 30),
            new("SHA", $"{kind} Шайхантахур", 1.0, Connected: false),
        ];
    }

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
                        Math.Pow(1.0 / (1 + (index % 97)), 0.6) * (0.5 + random.NextDouble()), b.Cold) { Base = b.Name });
                }
            }
            round++;
        }
        return items;
    }

    private static readonly string[] Makers = ["Узфарм", "Nobel", "Remedy", "Jurabek", "Merrymed", "Dentafill", "Pharm Luxe", "Biofarm", "Asia Pharm", "Vita"];

    /// <summary>Grocery bases: name, category, variants, price (per kg for weighed goods), seasonal, weighed, shelf life in days.</summary>
    private static readonly (string Name, string Category, string[] Variants, long Price, bool Seasonal, bool Weighed, int ShelfDays)[] GroceryBases =
    [
        ("Молоко", "Молочные продукты", ["2,5% 1л", "3,2% 1л", "3,2% 0,5л"], 12_000_00, false, false, 7),
        ("Кефир", "Молочные продукты", ["1% 1л", "2,5% 0,5л"], 11_000_00, false, false, 7),
        ("Йогурт", "Молочные продукты", ["клубника 120г", "персик 120г", "натуральный 250г"], 7_000_00, false, false, 14),
        ("Творог", "Молочные продукты", ["5% 200г", "9% 400г"], 16_000_00, false, false, 7),
        ("Сметана", "Молочные продукты", ["15% 200г", "20% 400г"], 13_000_00, false, false, 10),
        ("Сыр", "Сыры", ["российский", "голландский"], 95_000_00, false, true, 60),
        ("Сыр плавленый", "Сыры", ["90г"], 6_000_00, false, false, 90),
        ("Масло сливочное", "Молочные продукты", ["72,5% 200г", "82,5% 180г"], 28_000_00, false, false, 45),
        ("Яйца", "Яйца", ["С1 №10", "С0 №10"], 18_000_00, false, false, 25),
        ("Хлеб", "Хлеб и выпечка", ["белый 500г", "ржаной 400г"], 4_000_00, false, false, 3),
        ("Лепёшка", "Хлеб и выпечка", ["традиционная", "с кунжутом"], 4_000_00, false, false, 2),
        ("Батон", "Хлеб и выпечка", ["нарезной 400г"], 5_000_00, false, false, 4),
        ("Печенье", "Кондитерские изделия", ["овсяное 300г", "сахарное 250г"], 14_000_00, false, false, 180),
        ("Шоколад", "Кондитерские изделия", ["молочный 90г", "горький 90г"], 15_000_00, false, false, 365),
        ("Конфеты", "Кондитерские изделия", ["ассорти"], 70_000_00, false, true, 180),
        ("Мороженое", "Замороженные продукты", ["пломбир 80г", "эскимо 70г"], 6_000_00, true, false, 180),
        ("Пельмени", "Замороженные продукты", ["800г"], 35_000_00, false, false, 120),
        ("Курица", "Мясо и птица", ["тушка", "филе"], 38_000_00, false, true, 5),
        ("Говядина", "Мясо и птица", ["мякоть"], 120_000_00, false, true, 4),
        ("Баранина", "Мясо и птица", ["на кости"], 130_000_00, false, true, 4),
        ("Фарш", "Мясо и птица", ["говяжий"], 110_000_00, false, true, 3),
        ("Колбаса", "Колбасы", ["варёная 500г", "копчёная 400г"], 45_000_00, false, false, 30),
        ("Сосиски", "Колбасы", ["молочные 500г"], 32_000_00, false, false, 20),
        ("Картофель", "Овощи и фрукты", ["молодой", "мытый"], 6_000_00, false, true, 60),
        ("Лук", "Овощи и фрукты", ["репчатый"], 5_000_00, false, true, 60),
        ("Морковь", "Овощи и фрукты", ["жёлтая", "красная"], 5_000_00, false, true, 30),
        ("Помидоры", "Овощи и фрукты", ["розовые", "черри"], 18_000_00, false, true, 7),
        ("Огурцы", "Овощи и фрукты", ["короткие"], 15_000_00, false, true, 7),
        ("Яблоки", "Овощи и фрукты", ["красные", "зелёные"], 16_000_00, false, true, 45),
        ("Бананы", "Овощи и фрукты", ["Эквадор"], 22_000_00, false, true, 7),
        ("Арбуз", "Овощи и фрукты", ["местный"], 3_000_00, true, true, 14),
        ("Дыня", "Овощи и фрукты", ["торпеда"], 6_000_00, true, true, 14),
        ("Виноград", "Овощи и фрукты", ["кишмиш"], 25_000_00, true, true, 7),
        ("Рис", "Бакалея", ["лазер 1кг", "девзира 1кг"], 22_000_00, false, false, 540),
        ("Гречка", "Бакалея", ["900г"], 18_000_00, false, false, 540),
        ("Макароны", "Бакалея", ["спагетти 400г", "рожки 450г"], 9_000_00, false, false, 720),
        ("Мука", "Бакалея", ["высший сорт 2кг"], 16_000_00, false, false, 365),
        ("Сахар", "Бакалея", ["1кг"], 14_000_00, false, false, 720),
        ("Соль", "Бакалея", ["1кг"], 3_000_00, false, false, 1000),
        ("Масло подсолнечное", "Бакалея", ["1л", "5л"], 24_000_00, false, false, 365),
        ("Чай", "Чай и кофе", ["зелёный 100г", "чёрный 100г"], 18_000_00, false, false, 720),
        ("Кофе", "Чай и кофе", ["растворимый 95г"], 65_000_00, false, false, 540),
        ("Вода", "Напитки", ["негазированная 1,5л", "газированная 0,5л"], 4_000_00, true, false, 365),
        ("Сок", "Напитки", ["яблочный 1л", "персиковый 1л"], 16_000_00, true, false, 270),
        ("Газированный напиток", "Напитки", ["кола 1,5л", "лимонад 1л"], 12_000_00, true, false, 270),
        ("Квас", "Напитки", ["1,5л"], 11_000_00, true, false, 60),
        ("Консервы", "Консервы", ["тушёнка 325г", "горошек 400г"], 25_000_00, false, false, 900),
        ("Шампунь", "Бытовая химия", ["400мл"], 35_000_00, false, false, 1000),
        ("Мыло", "Бытовая химия", ["90г"], 6_000_00, false, false, 1000),
        ("Стиральный порошок", "Бытовая химия", ["3кг"], 75_000_00, false, false, 1000),
        ("Средство для посуды", "Бытовая химия", ["500мл"], 15_000_00, false, false, 1000),
        ("Туалетная бумага", "Бытовая химия", ["№4"], 14_000_00, false, false, 1000),
    ];

    /// <summary>What shops sell much more of in the 3 days before a major holiday.</summary>
    private static readonly Dictionary<string, string[]> GroceryRush = new(StringComparer.Ordinal)
    {
        [RetailHolidays.NewYear] = ["Конфеты", "Шоколад", "Газированный напиток", "Сок", "Колбаса"],
        [RetailHolidays.WomensDay] = ["Конфеты", "Шоколад", "Печенье", "Сок"],
        [RetailHolidays.Navruz] = ["Рис", "Морковь", "Баранина", "Масло подсолнечное", "Мука"],
        [RetailHolidays.RamazanHayit] = ["Мука", "Масло подсолнечное", "Сахар", "Конфеты", "Печенье"],
        [RetailHolidays.QurbonHayit] = ["Рис", "Морковь", "Лук", "Масло подсолнечное", "Чай"],
        [RetailHolidays.IndependenceDay] = ["Рис", "Морковь", "Говядина", "Масло подсолнечное", "Газированный напиток"],
    };

    private static readonly string[] Brands = ["Bahor", "Lazzat", "Toza", "Shirin", "Asl", "Oltin", "Dala", "Yashil", "Sof", "Nur"];

    /// <summary>
    /// 1 500 grocery items: the bases with their variants, then again under invented brands with other prices. Weighed goods
    /// (meat, vegetables, fruit, cheese) cost per kg and sell in kg. Every third name in Latin, as in the pharmacy catalog.
    /// </summary>
    private List<RetailDemoItem> BuildGroceryCatalog()
    {
        var items = new List<RetailDemoItem>();
        var random = new Random(_o.Seed);
        var round = 0;
        while (items.Count < 1500)
        {
            foreach (var b in GroceryBases)
            {
                foreach (var variant in b.Variants)
                {
                    if (items.Count >= 1500) break;
                    var brand = round == 0 ? "" : $" ({Brands[(round - 1) % Brands.Length]})";
                    var ru = b.Weighed ? $"{b.Name} {variant}, кг{brand}" : $"{b.Name} {variant}{brand}";
                    var name = items.Count % 3 == 2 ? Capitalize(LatinTransliterator.ToLatinLower(ru)) : ru;
                    var index = items.Count;
                    var price = (long)Math.Round(b.Price * (1 + 0.08 * (round % 6)) * (0.9 + random.NextDouble() * 0.3) / 100) * 100;
                    items.Add(new RetailDemoItem($"G{index:D5}", name, b.Category, price, Ean13($"479{_o.Seed % 100:D2}{index:D7}"),
                        Math.Pow(1.0 / (1 + (index % 97)), 0.6) * (0.5 + random.NextDouble()), b.Seasonal)
                    {
                        Unit = b.Weighed ? "кг" : "шт", Weighed = b.Weighed, ShelfDays = b.ShelfDays, Base = b.Name,
                    });
                }
            }
            round++;
        }
        return items;
    }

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
            Items = Items.Select(i => new RetailItemInput(i.SourceId, i.Name) { Barcodes = [i.Barcode], Category = i.Category, Unit = i.Unit }).ToList(),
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
        var season = InSeason(day);
        // Pharmacies are quiet at the weekend; shops are busier then.
        var weekday = _grocery
            ? day.DayOfWeek switch { DayOfWeek.Saturday => 1.15, DayOfWeek.Sunday => 1.1, DayOfWeek.Friday => 1.05, _ => 1.0 }
            : day.DayOfWeek == DayOfWeek.Sunday ? 0.65 : day.DayOfWeek == DayOfWeek.Saturday ? 0.85 : 1.0;
        var boost = season ? (_grocery ? 1.1 : 1.25) : 1.0;
        // Holidays: a rush in the 3 days before a major one (shops much more), quieter on the day itself.
        var rush = RetailHolidays.RushOf(day, 3);
        var holiday = rush is null ? RetailHolidays.On(day) : null;
        var festive = rush is not null && Patterns.HolidayRush.TryGetValue(rush.Code, out var bases) ? bases.SelectMany(x => _byBase.GetValueOrDefault(x) ?? []).ToArray() : [];
        var holidayFactor = rush is not null ? (_grocery ? 1.4 : 1.1) : holiday is not null ? (_grocery ? 0.85 : 0.7) : 1.0;
        var target = (int)Math.Round(_o.LinesPerDay * b.Factor * weekday * boost * holidayFactor * (0.9 + random.NextDouble() * 0.2));
        var recent = day > LastDay.AddDays(-StaleDays);
        var spike = day > LastDay.AddDays(-30);
        var count = 0;
        var receipt = 0;
        while (count < target)
        {
            receipt++;
            var id = $"{b.Code}-{day:yyyyMMdd}-{receipt:D4}";
            var size = 1 + random.Next(_grocery ? 6 : 4);
            var picked = new List<(RetailDemoItem Item, decimal Qty)>();
            for (var k = 0; k < size; k++)
            {
                // Before a holiday a third of the picks are its festive goods (plov: rice, carrots, mutton; sweets for the New Year).
                var index = festive.Length > 0 && random.NextDouble() < 0.33 ? festive[random.Next(festive.Length)] : Pick(random, season);
                if (!Keeps(bi, index)) continue; // not in this pharmacy's range
                var item = Items[index];
                if (recent && _stale.Contains(item.SourceId)) continue; // stale items: no sale in the last 120 days
                if (picked.Any(p => p.Item.SourceId == item.SourceId)) continue;
                // Weighed goods: 0.3 to 2.5 kg to the gram; the rest: one piece, sometimes two or three.
                picked.Add((item, item.Weighed ? Math.Round((decimal)(0.3 + random.NextDouble() * 2.2), 3)
                    : 1 + (random.NextDouble() < 0.15 ? random.Next(1, 3) : 0)));
            }
            if (picked.Count == 0) continue;
            // Bought together: with an item of the first base, often one of the second (one of its three most common variants).
            foreach (var (pairBase, with, chance) in Patterns.BoughtTogether)
            {
                if (!picked.Any(p => p.Item.Base == pairBase) || random.NextDouble() >= chance) continue;
                var options = _byBase[with];
                var partner = options[random.Next(Math.Min(3, options.Length))];
                var partnerItem = Items[partner];
                if (!Keeps(bi, partner) || (recent && _stale.Contains(partnerItem.SourceId)) || picked.Any(p => p.Item.SourceId == partnerItem.SourceId)) continue;
                picked.Add((partnerItem, partnerItem.Weighed ? Math.Round((decimal)(0.3 + random.NextDouble() * 2.2), 3) : 1));
            }
            var soldAt = At(day, Hour(random), random.Next(60));
            var docLines = picked.Select((p, n) => Line(b, id, n, p.Item, p.Qty, random)).ToList();
            docs.Add(new RetailDocumentInput(id, b.Code, day, soldAt, RetailDocKind.Sale, docLines.Sum(l => l.AmountMinor), "UZS"));
            lines.AddRange(docLines);
            count += docLines.Count;

            // Returns: about 1% of receipts return their first line (0.5% in shops); the return spike item is returned a third of the time.
            var first = picked[0].Item;
            var spikeReturn = spike && first.SourceId == Patterns.ReturnSpikeItem && random.NextDouble() < 0.35;
            if (spikeReturn || random.NextDouble() < (_grocery ? 0.005 : 0.01))
            {
                var rid = id + "-R";
                var rl = Line(b, rid, 0, first, picked[0].Qty < 1 ? picked[0].Qty : 1m, random);
                docs.Add(new RetailDocumentInput(rid, b.Code, day, soldAt.AddMinutes(Math.Min(30, 59 - soldAt.Minute)), RetailDocKind.Return, rl.AmountMinor, "UZS"));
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

    /// <summary>
    /// Receipts per hour of an ordinary day (relative weights from the opening hour): pharmacies 08:00-21:59 with a morning
    /// peak at 10-11 and the evening peak at 18-19 after work; shops 07:00-22:59, quieter mornings and the evening peak at 18-20.
    /// </summary>
    private static readonly (int Open, double[] Weights) PharmacyHours = (8, [4, 7, 9, 9, 7, 6, 5, 5, 6, 8, 10, 9, 6, 3]);

    private static readonly (int Open, double[] Weights) GroceryHours = (7, [3, 5, 6, 6, 6, 7, 7, 6, 6, 7, 9, 11, 12, 10, 7, 4]);

    private int Hour(Random random)
    {
        var (open, weights) = _grocery ? GroceryHours : PharmacyHours;
        var x = random.NextDouble() * weights.Sum();
        for (var i = 0; i < weights.Length; i++)
            if ((x -= weights[i]) < 0) return open + i;
        return open + weights.Length - 1;
    }

    private RetailLineInput Line(RetailDemoBranch b, string doc, int n, RetailDemoItem item, decimal qty, Random random)
    {
        var price = PriceIn(b, item);
        // Whole sums (weighed goods: price per kg times kg, rounded to a sum).
        var amount = (long)(Math.Round(price * qty / 100m) * 100);
        // The store with partial cost sends no cost for about half of its lines.
        long? cost = b.PartialCost && random.NextDouble() < 0.5 ? null : (long)Math.Round(amount * CostShare);
        return new RetailLineInput($"{doc}-{n + 1}", doc, item.SourceId, qty, price, amount, "UZS") { CostMinor = cost };
    }

    private long PriceIn(RetailDemoBranch b, RetailDemoItem item)
    {
        var index = int.Parse(item.SourceId.AsSpan(1), CultureInfo.InvariantCulture);
        var bi = _loadedIndex[b.Code];
        var factor = item.SourceId == Patterns.PriceSpreadItem ? b.Code switch { "YUN" => 0.8, "YAK" => 1.4, _ => 1.0 }
            : index % 5 == 0 ? 1 + ((bi * 7 + index) % 7 - 3) * 0.04 : 1.0;
        return (long)Math.Round(item.PriceMinor * factor / 100) * 100;
    }

    private int Pick(Random random, bool season)
    {
        // Weighted choice of an item index; seasonal items sell more in their season (Cumulative).
        var cumulative = season ? _cumulativeSeason : _cumulative;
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
            if (item.Weighed && qty > 0 && !_fast.Contains(item.SourceId)) qty += random.Next(10) / 10m; // kg to 100 g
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
            new(item.SourceId, q, b.PartialCost ? null : (long)Math.Round(PriceIn(b, item) * q * CostShare), b.PartialCost ? null : "UZS") { Series = series, ExpiryDate = expiry };
        if (b.Code == Patterns.NoExpiryBranch) { yield return Row(qty, null, null); yield break; }
        if (_grocery)
        {
            foreach (var row in GroceryBatches(bi, index, qty, Row)) yield return row;
            yield break;
        }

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

    /// <summary>
    /// Grocery batches by shelf life, fixed per store and item like the pharmacy ones. Perishables (up to 30 days): the earliest
    /// batch expires within the shelf life, about 8% already 1 to 3 days ago (to write off); longer shelf lives: the earliest
    /// batch within a third of the shelf life to its end, about 3% within 10 to 50 days. About 40% of the items in two batches.
    /// Planted: the expired item (20 days ago), the slow dairy batch (40 pieces in 5 days and a later one), the fast items (one
    /// batch at the end of the shelf life, at least 2 days).
    /// </summary>
    private IEnumerable<RetailStockRow> GroceryBatches(int bi, int index, decimal qty, Func<decimal, string?, DateOnly?, RetailStockRow> row)
    {
        var item = Items[index];
        var shelf = item.ShelfDays ?? 365;
        var random = new Random(unchecked(_o.Seed * 131 + bi * 7_919 + index * 31));
        var lot = $"P{(index * 37 + bi * 11) % 9000 + 1000}";
        if (item.SourceId == Patterns.ExpiredItem) { yield return row(qty, lot + "-1", LastDay.AddDays(-20)); yield break; }
        if (item.SourceId == Patterns.ExpiringSlowItem)
        {
            yield return row(40m, lot + "-1", LastDay.AddDays(5));
            yield return row(qty, lot + "-2", LastDay.AddDays(12));
            yield break;
        }
        if (_fast.Contains(item.SourceId)) { yield return row(qty, lot + "-1", LastDay.AddDays(Math.Max(2, Math.Min(365, shelf)))); yield break; }

        DateOnly first;
        if (shelf <= 30)
            first = random.NextDouble() < 0.08 ? LastDay.AddDays(-(1 + random.Next(3))) : LastDay.AddDays(1 + random.Next(shelf));
        else
            first = LastDay.AddDays(random.NextDouble() < 0.03 ? 10 + random.Next(40) : shelf / 3 + random.Next(Math.Max(1, shelf - shelf / 3)));
        if (random.NextDouble() < 0.4 && qty >= 2)
        {
            var early = Math.Max(item.Weighed ? 0.5m : 1m, Math.Round(qty / 3, item.Weighed ? 1 : 0));
            yield return row(early, lot + "-1", first);
            yield return row(qty - early, lot + "-2", first.AddDays(Math.Max(1, shelf / 2)));
        }
        else yield return row(qty, lot + "-1", first);
    }

    private static DateTimeOffset At(DateOnly day, int hour, int minute = 0) => new(day.ToDateTime(new TimeOnly(hour, minute)), Tashkent);
}
