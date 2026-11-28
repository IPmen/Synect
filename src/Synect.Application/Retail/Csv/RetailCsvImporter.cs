using System.Globalization;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Synect.Application.Abstractions;
using Synect.Domain.Retail;

namespace Synect.Application.Retail.Csv;

/// <summary>Options of one import (docs/retail/csv-import.md).</summary>
public sealed record RetailCsvOptions
{
    public char Delimiter { get; init; } = ',';

    /// <summary>Days of the sales window ending at the last sale day of the files; null = Retail:SalesWindowDays (7).</summary>
    public int? SalesWindowDays { get; init; }

    /// <summary>Write the valid rows even when some rows are invalid (the load is then incomplete). Personal data is refused anyway.</summary>
    public bool SkipInvalid { get; init; }
}

public sealed record RetailCsvIssue(string File, int Line, string Reason);

public sealed class RetailCsvReport
{
    public List<RetailCsvIssue> Errors { get; } = [];
    public List<RetailCsvIssue> Warnings { get; } = [];

    /// <summary>A column of personal data was found: nothing is written, whatever the options.</summary>
    public bool RefusedPersonalData { get; internal set; }

    public int ValidRows { get; internal set; }
    public int InvalidRows { get; internal set; }

    /// <summary>The package built from the valid rows (null when refused).</summary>
    public RetailPackage? Package { get; internal set; }

    /// <summary>Result of the writer; null when nothing was written.</summary>
    public RetailWriteResult? Write { get; internal set; }
}

/// <summary>
/// Retail files import: branches.csv, items.csv, prices.csv, stock.csv, sale_documents.csv, sale_lines.csv (UTF-8, header
/// row, delimiter configurable, amounts in sums with a point). Every row is checked first; with errors nothing is written
/// unless <see cref="RetailCsvOptions.SkipInvalid"/>. Writes only through <see cref="RetailWriter"/>.
/// </summary>
public sealed class RetailCsvImporter(RetailWriter writer, ISynectDbContext db, IOptions<RetailOptions> options, TimeProvider time)
{
    public const string Branches = "branches.csv";
    public const string Items = "items.csv";
    public const string Prices = "prices.csv";
    public const string Stock = "stock.csv";
    public const string Documents = "sale_documents.csv";
    public const string Lines = "sale_lines.csv";
    public const string DefaultCurrency = "UZS";

    public static readonly IReadOnlyList<string> FileNames = [Branches, Items, Prices, Stock, Documents, Lines];

    /// <summary>Columns per file; the ones marked * are required.</summary>
    public static readonly IReadOnlyDictionary<string, string[]> Columns = new Dictionary<string, string[]>
    {
        [Branches] = ["code*", "name*", "address", "source_ref", "timezone", "is_active"],
        [Items] = ["source_id*", "name*", "branch_code", "barcodes", "manufacturer", "form", "dosage", "pack_qty", "unit", "category", "is_deleted", "source_version"],
        [Prices] = ["branch_code*", "item_source_id*", "price*", "currency", "valid_from"],
        [Stock] = ["branch_code*", "item_source_id*", "quantity*", "cost", "currency", "as_of"],
        [Documents] = ["source_id*", "branch_code*", "sold_at*", "doc_kind*", "total*", "sale_date", "number", "currency", "source_version"],
        [Lines] = ["source_line_id*", "document_source_id*", "item_source_id*", "quantity*", "price*", "amount*", "discount", "cost", "currency", "source_version"],
    };

    /// <summary>Reads the files of <paramref name="directory"/> (missing files are left out of the load).</summary>
    public static IReadOnlyDictionary<string, string> ReadDirectory(string directory) =>
        FileNames.Where(f => File.Exists(Path.Combine(directory, f)))
            .ToDictionary(f => f, f => File.ReadAllText(Path.Combine(directory, f), Encoding.UTF8), StringComparer.Ordinal);

    public async Task<RetailCsvReport> ImportAsync(Guid connectionId, IReadOnlyDictionary<string, string> files, RetailCsvOptions o, CancellationToken ct)
    {
        // Time zones of the pharmacies already known for this connection (branches.csv overrides them).
        var zones = await db.InTransactionAsync(token => db.RetailBranches.AsNoTracking()
            .Where(b => b.ConnectionId == connectionId && b.Timezone != null).ToDictionaryAsync(b => b.Code, b => b.Timezone!, token), ct);
        var report = Parse(connectionId, files, o, zones);
        if (report.Package is null || report.RefusedPersonalData) return report;
        if (report.Errors.Count > 0 && !o.SkipInvalid) return report;
        report.Write = await writer.WriteAsync(report.Package, ct);
        return report;
    }

    /// <summary>
    /// Checks every row and builds the package of the valid ones; writes nothing. Local times (without an offset) and the
    /// business day of a receipt are read in the time zone of its pharmacy: the timezone column of branches.csv, else
    /// <paramref name="knownTimezones"/> (from retail_branches), else Retail:DefaultTimezone (Asia/Tashkent).
    /// </summary>
    public RetailCsvReport Parse(Guid connectionId, IReadOnlyDictionary<string, string> files, RetailCsvOptions o,
        IReadOnlyDictionary<string, string>? knownTimezones = null)
    {
        var report = new RetailCsvReport();
        var now = time.GetUtcNow();
        var offset = options.Value.DayOffset;
        var defaultZone = Zone(options.Value.DefaultTimezone) ?? throw new InvalidOperationException($"Retail:DefaultTimezone '{options.Value.DefaultTimezone}' is not a known time zone.");
        var tables = new Dictionary<string, CsvTable>(StringComparer.Ordinal);
        foreach (var (name, text) in files)
        {
            if (!Columns.ContainsKey(name)) { report.Warnings.Add(new RetailCsvIssue(name, 0, "unknown file ignored")); continue; }
            var table = CsvTable.Read(name, text, o.Delimiter, report);
            if (table is null) continue;
            if (PersonalData.Find(table.Header) is { Count: > 0 } pii)
            {
                report.RefusedPersonalData = true;
                foreach (var column in pii)
                    report.Errors.Add(new RetailCsvIssue(name, 1, $"column '{column}' looks like personal data (names, phones, cards, passports, patients, doctors, prescriptions are not accepted); the import is refused"));
                continue;
            }
            var known = Columns[name].Select(c => c.TrimEnd('*')).ToHashSet(StringComparer.Ordinal);
            foreach (var column in table.Header.Where(h => !known.Contains(h)))
                report.Warnings.Add(new RetailCsvIssue(name, 1, $"unknown column '{column}' ignored"));
            var missing = Columns[name].Where(c => c.EndsWith('*')).Select(c => c.TrimEnd('*')).Where(c => !table.Header.Contains(c)).ToList();
            if (missing.Count > 0)
            {
                report.Errors.Add(new RetailCsvIssue(name, 1, "required column missing: " + string.Join(", ", missing)));
                continue;
            }
            tables[name] = table;
        }
        if (report.RefusedPersonalData) return report;

        var rows = new Rows(report);
        var branches = rows.Each(tables, Branches, r => new RetailBranchInput(r.Required("code"), r.Required("name"))
        {
            Address = r.Optional("address"), SourceRef = r.Optional("source_ref"), IsActive = r.Bool("is_active") ?? true,
            Timezone = r.Optional("timezone") is { } tz ? (Zone(tz) is not null ? tz : throw new RowException($"timezone '{tz}' is not a known IANA time zone (e.g. Asia/Tashkent)")) : null,
        });
        var zoneIds = new Dictionary<string, string>(knownTimezones ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        foreach (var b in branches.Where(b => b.Value.Timezone is not null)) zoneIds[b.Value.Code] = b.Value.Timezone!;
        TimeZoneInfo ZoneOf(string branchCode) => zoneIds.TryGetValue(branchCode, out var id) && Zone(id) is { } z ? z : defaultZone;
        var items = rows.Each(tables, Items, r => new RetailItemInput(r.Required("source_id"), r.Required("name"))
        {
            BranchCode = r.Optional("branch_code"),
            SearchKey = SearchKey(r.Required("name"), r.Optional("form"), r.Optional("dosage")),
            Barcodes = (r.Optional("barcodes") ?? "").Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries),
            Manufacturer = r.Optional("manufacturer"), FormNorm = r.Optional("form"), DosageNorm = r.Optional("dosage"), PackQty = r.Decimal("pack_qty"),
            Unit = r.Optional("unit"), Category = r.Optional("category"), IsDeleted = r.Bool("is_deleted") ?? false, SourceVersion = r.Optional("source_version"),
        });
        var prices = rows.Each(tables, Prices, r => new RetailPriceInput(r.Required("branch_code"), r.Required("item_source_id"), r.MoneyRequired("price"),
            r.Currency("currency"), r.Time("valid_from", ZoneOf(r.Required("branch_code"))) ?? now));
        var stockRows = rows.Each(tables, Stock, r => (Branch: r.Required("branch_code"), AsOf: r.Time("as_of", ZoneOf(r.Required("branch_code"))) ?? now,
            Row: new RetailStockRow(r.Required("item_source_id"), r.DecimalRequired("quantity"), r.Money("cost"), r.Has("cost") ? r.Currency("currency") : r.Optional("currency"))));
        var documents = rows.Each(tables, Documents, r =>
        {
            // The business day is the one the file names (sale_date, e.g. a night shift counted to the day it opened), else the
            // date of sold_at in the pharmacy's time zone; never the UTC date.
            var zone = ZoneOf(r.Required("branch_code"));
            var soldAt = r.Time("sold_at", zone) ?? throw new RowException("sold_at is required");
            return new RetailDocumentInput(r.Required("source_id"), r.Required("branch_code"),
                r.Date("sale_date") ?? DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(soldAt, zone).DateTime), soldAt, r.Kind("doc_kind"), r.MoneyRequired("total"), r.Currency("currency"))
            {
                Number = r.Optional("number"), SourceVersion = r.Optional("source_version"),
            };
        });
        var lines = rows.Each(tables, Lines, r => new RetailLineInput(r.Required("source_line_id"), r.Required("document_source_id"), r.Required("item_source_id"),
            r.DecimalRequired("quantity"), r.MoneyRequired("price"), r.MoneyRequired("amount"), r.Currency("currency"))
        {
            DiscountMinor = r.Money("discount") ?? 0, CostMinor = r.Money("cost"), SourceVersion = r.Optional("source_version"),
        });

        // Sales window: N days ending at the last sale day of the files.
        RetailSalesInput? sales = null;
        if (tables.ContainsKey(Documents) || tables.ContainsKey(Lines))
        {
            var days = Math.Max(1, o.SalesWindowDays ?? options.Value.SalesWindowDays);
            var to = documents.Count > 0 ? documents.Max(d => d.Value.SaleDate) : DateOnly.FromDateTime(now.ToOffset(offset).DateTime);
            var from = to.AddDays(-(days - 1));
            foreach (var d in documents.Where(d => d.Value.SaleDate < from).ToList())
            {
                rows.Fail(Documents, d.Line, $"sale date {d.Value.SaleDate:yyyy-MM-dd} is outside the sales window {from:yyyy-MM-dd}..{to:yyyy-MM-dd} (--sales-window-days)");
                documents.Remove(d);
            }
            var docIds = documents.Select(d => d.Value.SourceId).ToHashSet(StringComparer.Ordinal);
            foreach (var l in lines.Where(l => !docIds.Contains(l.Value.DocumentSourceId)).ToList())
            {
                rows.Fail(Lines, l.Line, $"receipt '{l.Value.DocumentSourceId}' is not in {Documents}");
                lines.Remove(l);
            }
            // The window covers the pharmacies of branches.csv, else the pharmacies of the receipts.
            var covered = branches.Count > 0 ? branches.Select(b => b.Value.Code) : documents.Select(d => d.Value.BranchCode);
            sales = new RetailSalesInput(from, to, covered.Distinct(StringComparer.Ordinal).ToList())
            {
                Documents = documents.Select(d => d.Value).ToList(),
                Lines = lines.Select(l => l.Value).ToList(),
            };
        }

        report.Package = new RetailPackage
        {
            ConnectionId = connectionId,
            Branches = branches.Select(b => b.Value).ToList(),
            Items = items.Select(i => i.Value).ToList(),
            Prices = prices.Select(p => p.Value).ToList(),
            Stock = stockRows.GroupBy(s => s.Value.Branch, StringComparer.Ordinal)
                .Select(g => new RetailStockSnapshot(g.Key, g.Max(s => s.Value.AsOf), g.Select(s => s.Value.Row).ToList())).ToList(),
            Sales = sales,
            SkippedBeforeWrite = report.InvalidRows,
        };
        report.ValidRows = branches.Count + items.Count + prices.Count + stockRows.Count + documents.Count + lines.Count;
        return report;
    }

    /// <summary>
    /// The time zone of an IANA id. Linux (production) reads tzdata; on a host without IANA data (Windows with
    /// InvariantGlobalization, see Directory.Build.props) the zones below, which have no daylight saving time, are built from
    /// their fixed offset.
    /// </summary>
    internal static TimeZoneInfo? Zone(string id)
    {
        if (TimeZoneInfo.TryFindSystemTimeZoneById(id, out var zone)) return zone;
        return FixedZones.TryGetValue(id, out var hours) ? TimeZoneInfo.CreateCustomTimeZone(id, TimeSpan.FromHours(hours), id, id) : null;
    }

    private static readonly Dictionary<string, int> FixedZones = new(StringComparer.Ordinal)
    {
        ["Asia/Tashkent"] = 5, ["Asia/Samarkand"] = 5, ["Asia/Dushanbe"] = 5, ["Asia/Ashgabat"] = 5, ["Asia/Almaty"] = 5,
        ["Asia/Bishkek"] = 6, ["Europe/Moscow"] = 3, ["UTC"] = 0, ["Etc/UTC"] = 0,
    };

    /// <summary>Lower-case name, form and dosage, single spaces (the full pharmacy normalization comes with the search).</summary>
    private static string SearchKey(string name, string? form, string? dosage) =>
        string.Join(' ', new[] { name, form, dosage }.Where(x => !string.IsNullOrWhiteSpace(x))
            .SelectMany(x => x!.ToLowerInvariant().Split(' ', StringSplitOptions.RemoveEmptyEntries)));

    // ---- Rows --------------------------------------------------------------------------------------------------

    private sealed class RowException(string message) : Exception(message);

    private sealed record Parsed<T>(int Line, T Value);

    private sealed class Rows(RetailCsvReport report)
    {
        public List<Parsed<T>> Each<T>(Dictionary<string, CsvTable> tables, string file, Func<Row, T> parse)
        {
            var result = new List<Parsed<T>>();
            if (!tables.TryGetValue(file, out var table)) return result;
            foreach (var (line, fields) in table.Rows)
            {
                try { result.Add(new Parsed<T>(line, parse(new Row(table.Header, fields)))); }
                catch (RowException ex) { Fail(file, line, ex.Message); }
            }
            return result;
        }

        public void Fail(string file, int line, string reason)
        {
            report.Errors.Add(new RetailCsvIssue(file, line, reason));
            report.InvalidRows++;
        }
    }

    private sealed class Row(IReadOnlyList<string> header, IReadOnlyList<string> fields)
    {
        public bool Has(string column) => Optional(column) is not null;

        public string? Optional(string column)
        {
            var i = IndexOf(column);
            if (i < 0 || i >= fields.Count) return null;
            var v = fields[i].Trim();
            return v.Length == 0 ? null : v;
        }

        public string Required(string column) => Optional(column) ?? throw new RowException($"{column} is required");

        public decimal? Decimal(string column) =>
            Optional(column) is not { } v ? null
            : decimal.TryParse(v, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var d) ? d
            : throw new RowException($"{column} '{v}' is not a number (use a point: 12.5)");

        public decimal DecimalRequired(string column) => Decimal(column) ?? throw new RowException($"{column} is required");

        /// <summary>Sums with a point (1250.50) → tiyin, rounded by <see cref="RetailMoney"/>.</summary>
        public long? Money(string column) =>
            Optional(column) is not { } v ? null : RetailMoney.TryParse(v) ?? throw new RowException($"{column} '{v}' is not an amount in sums (use a point: 1250.50)");

        public long MoneyRequired(string column) => Money(column) ?? throw new RowException($"{column} is required");

        public string Currency(string column)
        {
            var v = Optional(column)?.ToUpperInvariant() ?? DefaultCurrency;
            return RetailMoney.IsCurrency(v) ? v : throw new RowException($"{column} '{v}' is not a three-letter currency code (UZS)");
        }

        public bool? Bool(string column) => Optional(column)?.ToLowerInvariant() switch
        {
            null => null,
            "true" or "1" or "yes" => true,
            "false" or "0" or "no" => false,
            var v => throw new RowException($"{column} '{v}' is not true/false"),
        };

        public DateOnly? Date(string column) =>
            Optional(column) is not { } v ? null
            : DateOnly.TryParseExact(v, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) ? d
            : throw new RowException($"{column} '{v}' is not a date (yyyy-MM-dd)");

        /// <summary>ISO 8601; without an offset the time is local to the pharmacy (<paramref name="zone"/>).</summary>
        public DateTimeOffset? Time(string column, TimeZoneInfo zone)
        {
            if (Optional(column) is not { } v) return null;
            var hasOffset = v.EndsWith('Z') || (v.Length > 6 && v[^6] is '+' or '-' && v[^3] == ':');
            if (hasOffset && DateTimeOffset.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.None, out var withOffset)) return withOffset;
            if (!hasOffset && DateTime.TryParse(v, CultureInfo.InvariantCulture, DateTimeStyles.None, out var local))
            {
                var unspecified = DateTime.SpecifyKind(local, DateTimeKind.Unspecified);
                return new DateTimeOffset(unspecified, zone.GetUtcOffset(unspecified));
            }
            throw new RowException($"{column} '{v}' is not a date and time (2026-11-20T14:05:00 or with an offset)");
        }

        public RetailDocKind Kind(string column) => Required(column).ToLowerInvariant() switch
        {
            "sale" => RetailDocKind.Sale,
            "return" => RetailDocKind.Return,
            "storno" => RetailDocKind.Storno,
            var v => throw new RowException($"{column} '{v}' is not sale, return or storno"),
        };

        private int IndexOf(string column)
        {
            for (var i = 0; i < header.Count; i++) if (header[i] == column) return i;
            return -1;
        }
    }
}

/// <summary>Column names that look like personal data (matched by words of the header, Latin and Cyrillic).</summary>
public static class PersonalData
{
    private static readonly string[] Words =
    [
        "fio", "fullname", "firstname", "lastname", "surname", "middlename", "patronymic", "phone", "telephone", "tel", "mobile", "email", "mail",
        "card", "pan", "passport", "pinfl", "birth", "birthday", "dob", "patient", "doctor", "physician", "prescription", "recipe", "rx",
        "customer", "client", "buyer", "cashier",
    ];

    private static readonly string[] CyrillicStems =
    [
        "фио", "фамил", "имя", "отчеств", "телефон", "тел", "почт", "карт", "паспорт", "пинфл", "рожд", "пациент", "врач", "доктор",
        "рецепт", "покупател", "клиент", "кассир",
    ];

    public static List<string> Find(IEnumerable<string> header) => header.Where(Looks).ToList();

    public static bool Looks(string column)
    {
        var text = column.ToLowerInvariant();
        var words = text.Split(['_', '-', ' ', '.'], StringSplitOptions.RemoveEmptyEntries);
        if (words.Any(w => Words.Contains(w)) || Words.Contains(text.Replace("_", "", StringComparison.Ordinal))) return true;
        return words.Any(w => CyrillicStems.Any(s => w.StartsWith(s, StringComparison.Ordinal)));
    }
}

/// <summary>Minimal CSV reader: header row, quotes ("" inside quotes), CRLF or LF, a BOM is skipped.</summary>
internal sealed class CsvTable
{
    public List<string> Header { get; private init; } = [];
    public List<(int Line, List<string> Fields)> Rows { get; } = [];

    public static CsvTable? Read(string file, string text, char delimiter, RetailCsvReport report)
    {
        var records = Split(text.TrimStart('﻿'), delimiter, out var error);
        if (error is not null) { report.Errors.Add(new RetailCsvIssue(file, error.Value.Line, error.Value.Reason)); return null; }
        if (records.Count == 0) { report.Errors.Add(new RetailCsvIssue(file, 1, "the file is empty (a header row is required)")); return null; }
        var table = new CsvTable { Header = records[0].Fields.Select(h => h.Trim().ToLowerInvariant()).ToList() };
        foreach (var r in records.Skip(1))
        {
            if (r.Fields.All(string.IsNullOrWhiteSpace)) continue;
            if (r.Fields.Count != table.Header.Count)
            {
                report.Errors.Add(new RetailCsvIssue(file, r.Line, $"{r.Fields.Count} fields, the header has {table.Header.Count}"));
                report.InvalidRows++;
                continue;
            }
            table.Rows.Add(r);
        }
        return table;
    }

    private static List<(int Line, List<string> Fields)> Split(string text, char delimiter, out (int Line, string Reason)? error)
    {
        error = null;
        var result = new List<(int, List<string>)>();
        var fields = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;
        var line = 1;
        var recordLine = 1;
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (inQuotes)
            {
                if (c == '"' && i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                else if (c == '"') inQuotes = false;
                else { if (c == '\n') line++; field.Append(c); }
                continue;
            }
            if (c == '"' && field.Length == 0) inQuotes = true;
            else if (c == delimiter) { fields.Add(field.ToString()); field.Clear(); }
            else if (c is '\r' or '\n')
            {
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                fields.Add(field.ToString()); field.Clear();
                result.Add((recordLine, fields));
                fields = [];
                line++;
                recordLine = line;
            }
            else field.Append(c);
        }
        if (inQuotes) { error = (recordLine, "a quoted field is not closed"); return result; }
        if (field.Length > 0 || fields.Count > 0) { fields.Add(field.ToString()); result.Add((recordLine, fields)); }
        return result;
    }
}
