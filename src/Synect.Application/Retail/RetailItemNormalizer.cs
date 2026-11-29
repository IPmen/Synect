using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Synect.Domain.Counterparties;

namespace Synect.Application.Retail;

/// <summary>Normalized search fields of an item (docs/retail/search.md).</summary>
/// <param name="SearchKey">Words of the name in plain lower-case Latin, the form as its code, then the dosages and the pack.</param>
/// <param name="FormNorm">tab, caps, sol, amp, syr, ung; null when none is named.</param>
/// <param name="DosageNorm">First dosage, e.g. "500mg", "2.5ml", "1000iu"; null when none.</param>
/// <param name="PackQty">Items per pack (№10, N10, x10, 10 шт); null when none.</param>
public sealed record NormalizedItem(string SearchKey, string? FormNorm, string? DosageNorm, decimal? PackQty);

/// <summary>
/// Pharmacy normalization of item names and search queries (retail module; the shared text normalization is used as is).
/// Order: the pack and the dosages are taken from the RAW text first (the shared normalization turns x into h and splits
/// "№10" and "2,5"), then the rest goes through CounterpartyNameNormalizer.NormalizeText (lower case, Russian and Uzbek
/// Cyrillic to Latin, apostrophes of o‘ g‘ dropped, kh/x→h, q→k), then the dosage forms are replaced by their codes. Units
/// are never converted (1 g stays "1g", not "1000mg").
/// </summary>
public static class RetailItemNormalizer
{
    /// <summary>Changes whenever a rule changes, so that the writer recomputes the stored fields (it is part of the item hash).</summary>
    public const int Version = 1;

    // "№10", "N10", "n 10", "x10", "х10" (Cyrillic), "×10" — not inside a word.
    private static readonly Regex PackPrefix = new(@"(?<![\p{L}\p{N}])(?:№|n|x|х|×)\s*(\d{1,4})(?![\p{L}\p{N}.,])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // "10 шт", "10шт.", "10 dona", "10 ta".
    private static readonly Regex PackSuffix = new(@"(?<![\p{L}\p{N}.,])(\d{1,4})\s*(?:шт|sht|dona|ta)\b\.?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // "500мг", "500 mg", "2,5 мл", "0.5g", "1000 МЕ" — a number followed by a unit that is not the start of a longer word.
    private static readonly Regex Dosage = new(@"(?<![\p{L}\p{N}.,])(\d+(?:[.,]\d+)?)\s*(мкг|mcg|µg|μg|мг|mg|mq|мл|ml|г|g|ме|iu|хб|xb)(?![\p{L}])\.?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Dictionary<string, string> Units = new(StringComparer.Ordinal)
    {
        ["мкг"] = "mcg", ["mcg"] = "mcg", ["µg"] = "mcg", ["μg"] = "mcg",
        ["мг"] = "mg", ["mg"] = "mg", ["mq"] = "mg",
        ["мл"] = "ml", ["ml"] = "ml",
        ["г"] = "g", ["g"] = "g",
        ["ме"] = "iu", ["iu"] = "iu", ["хб"] = "iu", ["xb"] = "iu",
    };

    // "р-р", "р/р" (solution) before the shared normalization splits them into letters.
    private static readonly Regex SolutionShort = new(@"(?<![\p{L}])р\s*[-/]\s*р(?![\p{L}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Words after the shared normalization (plain Latin) → form code.</summary>
    private static readonly Dictionary<string, string> Forms = new(StringComparer.Ordinal)
    {
        ["tab"] = "tab", ["tabl"] = "tab", ["tablet"] = "tab", ["tabletka"] = "tab", ["tabletki"] = "tab", ["tabletok"] = "tab",
        ["tablets"] = "tab", ["tabletkalar"] = "tab",
        ["kaps"] = "caps", ["caps"] = "caps", ["kapsula"] = "caps", ["kapsuli"] = "caps", ["kapsul"] = "caps", ["kapsulalar"] = "caps",
        ["capsule"] = "caps", ["capsules"] = "caps",
        ["rastvor"] = "sol", ["eritma"] = "sol", ["solution"] = "sol", ["sol"] = "sol", ["rr"] = "sol",
        ["amp"] = "amp", ["ampula"] = "amp", ["ampuli"] = "amp", ["ampul"] = "amp", ["ampulalar"] = "amp",
        ["sirop"] = "syr", ["sirup"] = "syr", ["syrup"] = "syr", ["syr"] = "syr",
        ["maz"] = "ung", ["malham"] = "ung", ["ointment"] = "ung", ["ung"] = "ung",
    };

    public static NormalizedItem Normalize(string? name)
    {
        var text = name ?? string.Empty;
        decimal? pack = null;
        var dosages = new List<string>();

        text = PackPrefix.Replace(text, m => { pack ??= decimal.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture); return " "; });
        text = PackSuffix.Replace(text, m => { pack ??= decimal.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture); return " "; });
        text = Dosage.Replace(text, m =>
        {
            var number = decimal.Parse(m.Groups[1].Value.Replace(',', '.'), CultureInfo.InvariantCulture);
            dosages.Add(number.ToString("0.######", CultureInfo.InvariantCulture) + Units[m.Groups[2].Value.ToLowerInvariant()]);
            return " ";
        });
        text = SolutionShort.Replace(text, " rr ");

        string? form = null;
        var words = new List<string>();
        foreach (var word in CounterpartyNameNormalizer.NormalizeText(text).Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (Forms.TryGetValue(word, out var code))
            {
                form ??= code;
                words.Add(code);
            }
            else words.Add(word);
        }
        var key = new StringBuilder(string.Join(' ', words));
        foreach (var d in dosages) key.Append(' ').Append(d);
        if (pack is { } p) key.Append(" n").Append(p.ToString("0", CultureInfo.InvariantCulture));
        return new NormalizedItem(key.ToString().Trim(), form, dosages.FirstOrDefault(), pack);
    }

    /// <summary>
    /// Tokens of a search query, normalized like item names: every token must occur in search_key (ILIKE '%token%'), in any
    /// order, so "парацетамол 500" finds "paratsetamol tab 500mg n10".
    /// </summary>
    public static IReadOnlyList<string> QueryTokens(string? query) =>
        Normalize(query).SearchKey.Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToList();
}
