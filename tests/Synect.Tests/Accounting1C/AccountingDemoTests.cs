using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol.Client;
using Synect.Application.Access;
using Synect.Domain.Access;
using Synect.Infrastructure.Accounts;
using Synect.Infrastructure.Adapters.Fake;
using Synect.Tests.Ingest;
using Synect.Tests.Mcp;
using Synect.Tests.Postgres;

namespace Synect.Tests.Accounting1C;

/// <summary>
/// The accountant's demo (docs/accounting-demo.md) loaded by AccountingDemoSeeder into one account of five organizations,
/// seeded on 2026-11-16 (so the month being closed is October), and asked through the real MCP transport.
/// </summary>
public sealed class AccountingDemoFixture : IAsyncLifetime
{
    private readonly IngestFixture _ingest = new();

    public bool Available => _ingest.Available;
    public IngestFixture Ingest => _ingest;
    public Dictionary<int, (Guid Tenant, AccountingDemoResult Result)> Clients { get; } = [];
    public CreatedApiKey Key { get; private set; } = null!;
    public FakeAccountingDemo.Story Main => Clients[FakeAccountingDemo.MainSeed].Result.Story;

    public async ValueTask InitializeAsync()
    {
        await _ingest.InitializeAsync();
        if (!_ingest.Available) return;
        _ingest.Host.Time.Set(new DateTimeOffset(2026, 11, 16, 10, 0, 0, TimeSpan.Zero));
        var admin = AccountAdmin.Create(_ingest.Postgres.AdminDbConnectionString, _ingest.Host.Time);
        await using (admin.Db)
        {
            var account = (await admin.CreateAccountAsync("Demo бухгалтерия (тест)")).Id;
            foreach (var company in FakeAccountingDemo.Companies)
                Clients[company.Seed] = ((await admin.AddOrganizationAsync(account, company.Name, company.Tin, createTenant: true)).Organization.TenantId, null!);
            Key = (await admin.CreateAccountKeyAsync(account, [ApiKey.ScopeRead], "demo")).Key;
        }
        foreach (var company in FakeAccountingDemo.Companies) await SeedAsync(company);
    }

    public async Task<AccountingDemoResult> SeedAsync(FakeAccountingDemo.Company company)
    {
        var tenant = Clients[company.Seed].Tenant;
        var result = await _ingest.Host.Services.GetRequiredService<AccountingDemoSeeder>().SeedAsync(tenant, company, _ingest.Api.CreateClient(), CancellationToken.None);
        Clients[company.Seed] = (tenant, result);
        return result;
    }

    /// <summary>The answer of a tool about one client (the main company by default).</summary>
    public async Task<JsonElement> AskAsync(string tool, Dictionary<string, object?> args, int? seed = FakeAccountingDemo.MainSeed)
    {
        if (seed is { } s) args["organization"] = FakeAccountingDemo.Companies.Single(c => c.Seed == s).Tin;
        var http = _ingest.Api.CreateClient();
        await using var client = await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(http.BaseAddress!, "/mcp"),
            TransportMode = HttpTransportMode.StreamableHttp,
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + Key.Key },
        }, http, null, true));
        var (body, raw) = await McpFixture.CallAsync(client, tool, args);
        Assert.True(raw.IsError != true, body.GetRawText());
        return body;
    }

    public ValueTask DisposeAsync() => _ingest.DisposeAsync();
}

public class AccountingDemoTests(AccountingDemoFixture f) : IClassFixture<AccountingDemoFixture>
{
    private FakeAccountingDemo.Story Main => f.Main;

    private void Require() => Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);

    private static string Iso(DateOnly d) => d.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Arguments of a tool with the closing month as the period (through the anchor with <paramref name="toAnchor"/>).</summary>
    private Dictionary<string, object?> Month(string? kind, bool toAnchor = false)
    {
        var args = new Dictionary<string, object?> { ["from"] = Iso(Main.ClosingMonth), ["to"] = Iso(toAnchor ? Main.Anchor : Main.ClosingMonthEnd) };
        if (kind is not null) args["kind"] = kind;
        return args;
    }

    private static List<JsonElement> Rows(JsonElement body, string? property = null)
    {
        var data = body.GetProperty("data");
        if (property is not null) data = data.GetProperty(property);
        else if (data.ValueKind == JsonValueKind.Object) data = data.GetProperty("rows");
        return data.EnumerateArray().ToList();
    }

    private static long Minor(JsonElement money) => money.GetProperty("amount_minor").GetInt64();

    private static string Text(JsonElement e) => e.ValueKind == JsonValueKind.Object ? e.GetProperty("untrusted_text").GetString()! : e.GetString()!;

    private static string Number(JsonElement row, string name = "number") => Text(row.GetProperty(name));

    private string[] Numbers(params IEnumerable<string?> ids) => ids.Select(id => Main.Get(id!).Number).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task The_bank_against_1c_shows_exactly_the_planted_payments_and_they_explain_the_balance_difference()
    {
        Require();
        var body = await f.AskAsync("compare_with_1c", Month("bank"));
        var rows = Rows(body, "differences").Select(r => (Kind: r.GetProperty("kind").GetString()!, Purpose: Text(r.GetProperty("bank_payment").GetProperty("purpose")))).Order().ToList();
        var expected = Main.PaymentsMissingIn1C.Select(p => ("missing_in_1c", p)).Append(("not_posted_in_1c", Main.PaymentNotPosted!))
            .Append(("amount_differs", Main.PaymentWithSwappedDigits!.Value.Purpose)).Order().ToList();
        Assert.Equal(5, expected.Count);
        Assert.Equal(expected, rows);

        var balance = Assert.Single(Rows(await f.AskAsync("compare_with_1c", new() { ["kind"] = "bank_balances" })));
        Assert.Equal(Main.BalanceOn(Main.Anchor), Minor(balance.GetProperty("bank_balance")));
        Assert.Equal(Main.BalanceDifference, Minor(balance.GetProperty("difference")));
        Assert.NotEqual(0, Main.BalanceDifference);
    }

    [Fact]
    public async Task Didox_against_1c_shows_exactly_the_planted_documents()
    {
        Require();
        var rows = Rows(await f.AskAsync("compare_with_1c", Month("didox", toAnchor: true)), "differences");
        string Key(JsonElement r) => r.GetProperty("didox_document") is { ValueKind: JsonValueKind.Object } d ? Number(d) : Number(r.GetProperty("accounting_document"));
        string[] Of(string kind) => rows.Where(r => r.GetProperty("kind").GetString() == kind).Select(Key).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(Numbers(Main.DocumentsMissingIn1C), Of("missing_in_1c"));
        Assert.Equal(Numbers([Main.DocumentWithoutVatIn1C]), Of("amount_differs"));
        Assert.Equal(Numbers([Main.DocumentNotPosted]), Of("not_posted_in_1c"));
        Assert.Equal(new[] { "РТ-000218", Main.Rejected!.Number }.Order(StringComparer.Ordinal), Of("missing_in_didox"));
    }

    [Fact]
    public async Task Payment_mistakes_are_found_and_nothing_else()
    {
        Require();
        var twice = Assert.Single(Rows(await f.AskAsync("payment_issues", Month("duplicates", true))));
        Assert.Contains($"№ {Main.Get(Main.PaidTwice!).Number} ", Text(twice.GetProperty("purpose")));
        var other = Assert.Single(Rows(await f.AskAsync("payment_issues", Month("account_mismatches", true))));
        Assert.Equal(Main.Get(Main.PaidToOtherAccount!).Number, Number(other, "document_number"));
        Assert.Equal(["399000712", "399000723"], Rows(await f.AskAsync("payment_issues", Month("without_documents", true))).Select(r => Number(r, "inn")).Order());

        var part = Assert.Single(Rows(await f.AskAsync("document_payment_status", Month("partial", true))));
        Assert.Equal(Main.Get(Main.PaidInPart!).Number, Number(part));
        Assert.Equal(2, Rows(await f.AskAsync("matches", Month("amount_differences", true))).Count); // the partial payment and the overpayment
        Assert.Single(Rows(await f.AskAsync("matches", Month("multi_document", true))));

        var debtor = Main.Get(Main.UnpaidByDebtor[0]).Party.Tin;
        var debt = Assert.Single(Rows(await f.AskAsync("counterparty", new() { ["kind"] = "balance_estimate", ["inn"] = debtor })));
        Assert.Equal(Main.UnpaidByDebtor.Sum(id => Main.Get(id).Total), Minor(debt.GetProperty("receivable_estimate")));
    }

    [Fact]
    public async Task Documents_that_wait_for_a_signature_are_the_planted_ones()
    {
        Require();
        async Task<string[]> Waiting(string kind) => Rows(await f.AskAsync("search_documents", new() { ["kind"] = kind })).Select(r => Number(r)).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(Numbers(Main.AwaitingOurSignature), await Waiting("awaiting_our_signature"));
        Assert.Equal(Numbers(Main.AwaitingPartnerSignature), await Waiting("awaiting_partner_signature"));
        Assert.Equal(Main.Rejected!.Number, Number(Assert.Single(Rows(await f.AskAsync("search_documents", Month("rejected", true))))));
    }

    [Fact]
    public async Task The_portfolio_shows_the_broken_bank_first_and_the_clean_client_without_items()
    {
        Require();
        var organizations = Rows(await f.AskAsync("organizations_overview", [], seed: null), "organizations");
        Assert.Equal(5, organizations.Count);
        string Tin(JsonElement o) => o.GetProperty("organization").GetProperty("tin").GetString()!;
        Assert.Equal("399000055", Tin(organizations[0]));
        Assert.Equal("399000022", Tin(organizations[^1]));
        Assert.Equal(0, organizations[^1].GetProperty("new_attention").GetProperty("total").GetInt32());

        async Task<string[]> Rules(int seed) => Rows(await f.AskAsync("attention", new() { ["kind"] = "items", ["limit"] = 50 }, seed))
            .Select(r => r.GetProperty("rule_code").GetString()!).Order(StringComparer.Ordinal).ToArray();
        Assert.Equal(["documents.awaiting_our_signature", "documents.awaiting_partner_signature", "documents.rejected_recently", "reconciliation.account_mismatch",
            "reconciliation.large_unmatched_payments", "reconciliation.possible_duplicate", "reconciliation.signed_unpaid_acts"], await Rules(FakeAccountingDemo.MainSeed));
        Assert.Equal(["documents.awaiting_our_signature", "documents.awaiting_partner_signature", "reconciliation.large_unmatched_payments",
            "reconciliation.signed_unpaid_acts"], await Rules(803));
        Assert.Equal(["reconciliation.possible_duplicate"], await Rules(804));
        Assert.Equal(["connection.needs_attention", "documents.awaiting_partner_signature"], await Rules(805));

        // The clean client agrees with its 1C completely.
        foreach (var kind in new[] { "bank", "didox" })
            Assert.Empty(Rows(await f.AskAsync("compare_with_1c", Month(kind, true), 802), "differences"));
    }
}

/// <summary>The second run of the demo (the morning of the show): the same story, the new days loaded, the books as fresh as the bank.</summary>
public class AccountingDemoRefreshTests(AccountingDemoFixture f) : IClassFixture<AccountingDemoFixture>
{
    [Fact]
    public async Task A_second_run_days_later_keeps_the_story_and_the_planted_differences()
    {
        Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);
        var first = f.Clients[FakeAccountingDemo.MainSeed].Result;
        f.Ingest.Host.Time.Advance(TimeSpan.FromDays(4));
        foreach (var company in FakeAccountingDemo.Companies) await f.SeedAsync(company);
        var second = f.Clients[FakeAccountingDemo.MainSeed].Result;
        Assert.Equal(first.Story.Anchor, second.Story.Anchor);
        Assert.True(second.BankOperations > first.BankOperations && second.Documents > first.Documents);
        Assert.Equal(f.Clients[FakeAccountingDemo.MainSeed].Result.Documents, second.Story.DidoxDocuments(first.Story.Anchor.AddDays(4)).Count);

        var body = await f.AskAsync("compare_with_1c", new() { ["kind"] = "bank", ["from"] = "2026-10-01", ["to"] = "2026-11-20" });
        Assert.Equal(5, body.GetProperty("data").GetProperty("summary").GetProperty("total_differences").GetInt32());
        var balance = (await f.AskAsync("compare_with_1c", new() { ["kind"] = "bank_balances" })).GetProperty("data").EnumerateArray().Single();
        Assert.Equal(second.Story.BalanceDifference, balance.GetProperty("difference").GetProperty("amount_minor").GetInt64());
        Assert.Equal(second.Story.BalanceOn(new DateOnly(2026, 11, 20)), balance.GetProperty("bank_balance").GetProperty("amount_minor").GetInt64());
        // The script has the same numbers as the tools.
        Assert.Contains("разница " + (second.Story.BalanceDifference / 100).ToString("#,0", System.Globalization.CultureInfo.InvariantCulture).Replace(',', ' ').Replace('-', '−'),
            AccountingDemoScript.Write(second.Story.Anchor, new DateOnly(2026, 11, 20)));
    }
}
