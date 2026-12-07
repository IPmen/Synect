using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using Synect.Application.Access;
using Synect.Application.Retail;
using Synect.Domain.Access;
using Synect.Domain.Retail;
using Synect.Tests.Infrastructure;
using Synect.Tests.Mcp;
using Synect.Tests.Postgres;

namespace Synect.Tests.Retail;

/// <summary>
/// retail_find_items and retail_prices through the real Api (MCP over HTTP, the Api on the test clock): search by barcode,
/// by every word in Russian, Uzbek and Latin spellings, fuzzy; different dosages do not match; prices per pharmacy with the
/// spread; the pharmacy parameter; retail_freshness with a chain that has a pharmacy without data; the audit log;
/// another organization sees nothing.
/// </summary>
public sealed class RetailToolsTests(RetailIsolationFixture f) : IClassFixture<RetailIsolationFixture>
{
    private sealed record Shop(Guid Tenant, CreatedApiKey Key, Guid Connection);

    private static readonly SemaphoreSlim Gate = new(1, 1);
    private static Shop? _shop;

    /// <summary>One pharmacy chain: A1 Чиланзар and A2 Юнусабад (CSV), A3 Чиланзар-2 without a connection.</summary>
    private async Task<Shop> ShopAsync()
    {
        await Gate.WaitAsync();
        try
        {
            if (_shop is { } existing && await f.Host.QueryAsync(existing.Tenant, db => db.RetailItems.AnyAsync())) return existing;
            var tenant = await f.Host.CreateTenantAsync("Chain " + Guid.NewGuid().ToString("N")[..6]);
            var connection = (await f.Host.InTenantAsync(tenant, sp => sp.GetRequiredService<RetailConnectionService>()
                .CreateConnectionAsync(RetailSources.CsvImport, "CSV", true, "test", CancellationToken.None))).ConnectionId;
            await f.Host.InTenantAsync(tenant, sp => sp.GetRequiredService<RetailConnectionService>()
                .CreateBranchAsync("A3", "Аптека Чиланзар-2", null, null, CancellationToken.None));
            var at = f.Host.Time.GetUtcNow();
            var result = await f.Host.InTenantAsync(tenant, sp => sp.GetRequiredService<RetailWriter>().WriteAsync(new RetailPackage
            {
                ConnectionId = connection,
                Branches = [new RetailBranchInput("A1", "Аптека Чиланзар"), new RetailBranchInput("A2", "Аптека Юнусабад")],
                Items =
                [
                    new RetailItemInput("i1", "Парацетамол таб. 500мг №10") { Barcodes = ["4780000000011"] },
                    new RetailItemInput("i2", "Ибупрофен 200мг капс."),
                    new RetailItemInput("i3", "Oʻtkir tabletka"),
                    new RetailItemInput("i4", "Парацетамол 200мг"),
                    new RetailItemInput("i5", "Аскорбинка") { IsDeleted = true },
                ],
                Prices =
                [
                    new RetailPriceInput("A1", "i1", 12_500_00, "UZS", at.AddDays(-3)),
                    new RetailPriceInput("A2", "i1", 13_000_00, "UZS", at.AddDays(-1)),
                    new RetailPriceInput("A2", "i2", 2_50, "USD", at.AddDays(-2)),
                ],
            }, CancellationToken.None));
            Assert.True(result.IsComplete, string.Join("; ", result.Rejected));
            var key = await f.Host.InTenantAsync(tenant, sp => sp.GetRequiredService<ApiKeyService>().CreateAsync("chain", [ApiKey.ScopeRead], CancellationToken.None));
            return _shop = new Shop(tenant, key, connection);
        }
        finally { Gate.Release(); }
    }

    private async Task<JsonElement> CallAsync(Shop shop, string tool, object args)
    {
        await using var client = await f.ClientAsync(f.Api, shop.Key.Key);
        return (await McpFixture.CallAsync(client, tool, args)).Body;
    }

    private static List<string> Names(JsonElement body) =>
        body.GetProperty("data").GetProperty("items").EnumerateArray()
            .Select(i => (i.TryGetProperty("item", out var nested) ? nested : i).GetProperty("name").GetProperty("untrusted_text").GetString()!).ToList();

    [Fact]
    public async Task Items_are_found_by_barcode_by_every_word_in_any_spelling_and_fuzzy()
    {
        Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);
        var shop = await ShopAsync();

        var barcode = await CallAsync(shop, "retail_find_items", new { query = "4780000000011" });
        Assert.Equal(["Парацетамол таб. 500мг №10"], Names(barcode));
        Assert.Equal("barcode", barcode.GetProperty("data").GetProperty("items")[0].GetProperty("matched_by").GetString());

        foreach (var q in new[] { "paratsetamol tab 500 mg n10", "Парацетамол 500", "парацетамол таблетки 500 мг x10" })
            Assert.Equal(["Парацетамол таб. 500мг №10"], Names(await CallAsync(shop, "retail_find_items", new { query = q })));
        Assert.Equal(["Парацетамол 200мг"], Names(await CallAsync(shop, "retail_find_items", new { query = "парацетамол 200мг" })));
        Assert.Equal(2, Names(await CallAsync(shop, "retail_find_items", new { query = "парацетамол" })).Count);
        Assert.Equal(["Oʻtkir tabletka"], Names(await CallAsync(shop, "retail_find_items", new { query = "Ўткир табл." })));
        Assert.Equal(["Oʻtkir tabletka"], Names(await CallAsync(shop, "retail_find_items", new { query = "O'tkir" })));

        var fuzzy = await CallAsync(shop, "retail_find_items", new { query = "ibuprofeen" });
        Assert.Equal(["Ибупрофен 200мг капс."], Names(fuzzy));
        Assert.Equal("fuzzy", fuzzy.GetProperty("data").GetProperty("items")[0].GetProperty("matched_by").GetString());

        // A deleted item is not shown; nothing found is said.
        var none = await CallAsync(shop, "retail_find_items", new { query = "аскорбинка" });
        Assert.Empty(Names(none));
        Assert.Contains(none.GetProperty("notes").EnumerateArray(), n => n.GetString() == "No item matches the query in these pharmacies.");
    }

    [Fact]
    public async Task Prices_are_listed_per_pharmacy_with_the_spread_per_currency()
    {
        Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);
        var shop = await ShopAsync();

        var body = await CallAsync(shop, "retail_prices", new { item = "парацетамол 500" });
        var item = Assert.Single(body.GetProperty("data").GetProperty("items").EnumerateArray());
        var prices = item.GetProperty("prices").EnumerateArray().ToList();
        Assert.Equal(["A1", "A2"], prices.Select(p => p.GetProperty("branch").GetString()));
        Assert.Equal([1_250_000L, 1_300_000L], prices.Select(p => p.GetProperty("price").GetProperty("amount_minor").GetInt64()));
        var spread = Assert.Single(item.GetProperty("spread").EnumerateArray());
        Assert.Equal("UZS", spread.GetProperty("currency").GetString());
        Assert.Equal(1_250_000L, spread.GetProperty("min").GetProperty("amount_minor").GetInt64());
        Assert.Equal(1_300_000L, spread.GetProperty("max").GetProperty("amount_minor").GetInt64());
        Assert.Equal(2, spread.GetProperty("branches").GetInt32());

        // One pharmacy only; a price in another currency stays in its own currency.
        var a2 = await CallAsync(shop, "retail_prices", new { item = "ибупрофен", branch = "Юнусабад" });
        var usd = Assert.Single(a2.GetProperty("data").GetProperty("items")[0].GetProperty("spread").EnumerateArray());
        Assert.Equal("USD", usd.GetProperty("currency").GetString());
        Assert.Equal(250L, usd.GetProperty("min").GetProperty("amount_minor").GetInt64());
    }

    [Fact]
    public async Task An_ambiguous_or_unknown_pharmacy_is_an_error_with_the_candidates()
    {
        Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);
        var shop = await ShopAsync();

        var ambiguous = await CallAsync(shop, "retail_find_items", new { query = "парацетамол", branch = "чиланзар" });
        Assert.Equal("invalid_argument", ambiguous.GetProperty("error").GetProperty("code").GetString());
        var message = ambiguous.GetProperty("error").GetProperty("message").GetString()!;
        Assert.Contains("ambiguous", message, StringComparison.Ordinal);
        Assert.Contains("A1 (Аптека Чиланзар)", message, StringComparison.Ordinal);
        Assert.Contains("A3 (Аптека Чиланзар-2)", message, StringComparison.Ordinal);

        var unknown = await CallAsync(shop, "retail_prices", new { item = "парацетамол", branch = "Сергели" });
        Assert.Contains("No pharmacy matches 'Сергели'", unknown.GetProperty("error").GetProperty("message").GetString(), StringComparison.Ordinal);

        // Exact code and exact name pick one pharmacy even when another name contains it.
        Assert.Single(Names(await CallAsync(shop, "retail_prices", new { item = "парацетамол 500", branch = "a1" })));
        Assert.Single(Names(await CallAsync(shop, "retail_prices", new { item = "парацетамол 500", branch = "Аптека Чиланзар" })));
    }

    [Fact]
    public async Task Every_answer_has_retail_freshness_and_a_chain_without_data_of_one_pharmacy_says_so()
    {
        Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);
        var shop = await ShopAsync();

        var body = await CallAsync(shop, "retail_find_items", new { query = "парацетамол" });
        var freshness = body.GetProperty("data").GetProperty("retail_freshness").EnumerateArray().ToList();
        Assert.Equal(["A1:fresh", "A2:fresh", "A3:not_connected"], freshness.Select(e => $"{e.GetProperty("branch").GetString()}:{e.GetProperty("state").GetString()}"));
        Assert.All(freshness, e => Assert.Equal("items", e.GetProperty("group").GetString()));
        var notes = body.GetProperty("notes").EnumerateArray().Select(n => n.GetString()!).ToList();
        Assert.Contains(notes, n => n.StartsWith("Totals include 2 of 3 pharmacies; not included (no data): Аптека Чиланзар-2 (A3).", StringComparison.Ordinal));
        Assert.Contains(notes, n => n == "The pharmacy Аптека Чиланзар-2 (A3) has no connected source: there is no data for it.");
        // Accounting freshness is not part of a module answer.
        Assert.Equal(JsonValueKind.Null, body.GetProperty("data_freshness").ValueKind);

        var one = await CallAsync(shop, "retail_prices", new { item = "парацетамол 500", branch = "A1" });
        Assert.Equal(["A1:fresh"], one.GetProperty("data").GetProperty("retail_freshness").EnumerateArray()
            .Select(e => $"{e.GetProperty("branch").GetString()}:{e.GetProperty("state").GetString()}"));
    }

    [Fact]
    public async Task Calls_are_audited_and_another_organization_sees_none_of_the_items()
    {
        Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);
        var shop = await ShopAsync();
        await CallAsync(shop, "retail_find_items", new { query = "парацетамол" });
        await CallAsync(shop, "retail_prices", new { item = "парацетамол" });
        var audited = await f.Host.QueryAsync(shop.Tenant, db => db.ToolAuditLogs.Where(l => l.Tool.StartsWith("retail_")).Select(l => l.Tool).Distinct().ToListAsync());
        Assert.Contains("retail_find_items", audited);
        Assert.Contains("retail_prices", audited);

        // A second pharmacy organization with the module but other data: none of the first one's items.
        var other = await f.Host.CreateTenantAsync("Other chain " + Guid.NewGuid().ToString("N")[..6]);
        await f.Host.InTenantAsync(other, sp => sp.GetRequiredService<RetailConnectionService>()
            .CreateConnectionAsync(RetailSources.CsvImport, "CSV", true, "test", CancellationToken.None));
        var key = await f.Host.InTenantAsync(other, sp => sp.GetRequiredService<ApiKeyService>().CreateAsync("other", [ApiKey.ScopeRead], CancellationToken.None));
        var body = await CallAsync(new Shop(other, key, Guid.Empty), "retail_find_items", new { query = "4780000000011" });
        Assert.Empty(Names(body));
        Assert.Contains(body.GetProperty("notes").EnumerateArray(), n => n.GetString() == "No item matches the query in these pharmacies.");
    }
}
