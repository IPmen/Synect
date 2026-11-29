using Synect.Application.Retail;

namespace Synect.Tests.Retail;

/// <summary>
/// Pharmacy normalization of item names and queries (docs/retail/search.md). "Finds" means what retail_find_items does at its
/// token step: every token of the query occurs in the search_key of the item.
/// </summary>
public class RetailItemNormalizerTests
{
    private static bool Finds(string query, string itemName)
    {
        var key = RetailItemNormalizer.Normalize(itemName).SearchKey;
        return RetailItemNormalizer.QueryTokens(query).All(t => key.Contains(t, StringComparison.Ordinal));
    }

    [Fact]
    public void A_cyrillic_and_a_latin_spelling_give_the_same_key_and_fields()
    {
        var ru = RetailItemNormalizer.Normalize("Парацетамол таб. 500мг №10");
        var lat = RetailItemNormalizer.Normalize("paratsetamol tab 500 mg n10");

        Assert.Equal("paratsetamol tab 500mg n10", ru.SearchKey);
        Assert.Equal(ru, lat);
        Assert.Equal("tab", ru.FormNorm);
        Assert.Equal("500mg", ru.DosageNorm);
        Assert.Equal(10m, ru.PackQty);
        Assert.True(Finds("Парацетамол таб. 500мг №10", "paratsetamol tab 500 mg n10"));
        Assert.True(Finds("paratsetamol tab 500 mg n10", "Парацетамол таб. 500мг №10"));
        Assert.True(Finds("парацетамол 500", "Парацетамол таб. 500мг №10"));
    }

    [Theory]
    [InlineData("Парацетамол 500мг x10", 10)]
    [InlineData("Парацетамол 500мг х10", 10)]   // Cyrillic х
    [InlineData("Парацетамол 500мг N 20", 20)]
    [InlineData("Парацетамол 500мг, 30 шт.", 30)]
    [InlineData("Paratsetamol 500 mg 12 dona", 12)]
    [InlineData("Парацетамол 500мг ×6", 6)]
    public void Every_pack_spelling_is_the_pack(string name, int pack)
    {
        var n = RetailItemNormalizer.Normalize(name);
        Assert.Equal(pack, n.PackQty);
        Assert.Equal("500mg", n.DosageNorm);
        Assert.EndsWith($" n{pack}", n.SearchKey, StringComparison.Ordinal);
        Assert.DoesNotContain("h1", n.SearchKey, StringComparison.Ordinal); // x10 is not turned into h10
    }

    [Theory]
    [InlineData("Витамин D3 1000 МЕ", "1000iu")]
    [InlineData("Vitamin D3 1000 IU", "1000iu")]
    [InlineData("Цианокобаламин 500 мкг", "500mcg")]
    [InlineData("Cyanocobalamin 500 µg", "500mcg")]
    [InlineData("Амоксициллин 250мг/5мл", "250mg")]
    [InlineData("Сироп 2,5 мл", "2.5ml")]
    [InlineData("Мазь 1 г", "1g")]
    [InlineData("Ibuprofen 200 mq", "200mg")]
    public void Dosages_are_normalized_without_converting_units(string name, string dosage) =>
        Assert.Equal(dosage, RetailItemNormalizer.Normalize(name).DosageNorm);

    [Theory]
    [InlineData("Ибупрофен табл.", "tab")]
    [InlineData("Ibuprofen tabletka", "tab")]
    [InlineData("Омепразол капс.", "caps")]
    [InlineData("Omeprazol kapsula", "caps")]
    [InlineData("Натрия хлорид р-р 0,9%", "sol")]
    [InlineData("Natriy xlorid eritma", "sol")]
    [InlineData("Дексаметазон амп.", "amp")]
    [InlineData("Deksametazon ampula", "amp")]
    [InlineData("Амброксол сироп", "syr")]
    [InlineData("Ambroksol sirop", "syr")]
    [InlineData("Левомеколь мазь", "ung")]
    [InlineData("Levomekol malham", "ung")]
    public void Dosage_forms_get_their_code(string name, string form) =>
        Assert.Equal(form, RetailItemNormalizer.Normalize(name).FormNorm);

    [Theory]
    [InlineData("Oʻtkir tabletka", "Ўткир табл.")]       // oʻ (U+02BB) and ў
    [InlineData("O‘tkir tabletka", "O'tkir tab")]        // o‘ (U+2018) and o'
    [InlineData("G‘ozal sirop", "Ғозал сироп")]          // g‘ and ғ
    [InlineData("Qizil malham", "Қизил мазь")]           // q and қ
    [InlineData("Hayot kapsula", "Ҳаёт капс.")]          // h and ҳ
    public void Uzbek_letters_and_apostrophes_find_each_other(string a, string b)
    {
        Assert.Equal(RetailItemNormalizer.Normalize(a).SearchKey, RetailItemNormalizer.Normalize(b).SearchKey);
        Assert.True(Finds(a, b));
        Assert.True(Finds(b, a));
    }

    [Fact]
    public void Different_dosages_do_not_match_and_units_are_not_converted()
    {
        Assert.False(Finds("Парацетамол 200мг", "Парацетамол таб. 500мг №10"));
        Assert.False(Finds("Парацетамол 500мг №20", "Парацетамол таб. 500мг №10"));
        // 0.5 g and 500 mg are the same amount, but the rules do not convert units.
        Assert.False(Finds("Парацетамол 0,5 г", "Парацетамол 500мг"));
    }

    [Fact]
    public void A_unit_at_the_start_of_a_longer_word_is_not_a_dosage()
    {
        var n = RetailItemNormalizer.Normalize("Мгновенный 5 гранул");
        Assert.Null(n.DosageNorm);
        Assert.Contains("mgnovenniy", n.SearchKey, StringComparison.Ordinal);
    }
}
