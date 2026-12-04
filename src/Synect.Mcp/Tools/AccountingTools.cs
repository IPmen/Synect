using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Synect.Application.Accounting1C;
using Synect.Application.Analytics;
using Synect.Mcp.Responses;
using static Synect.Mcp.Tools.ToolText;

namespace Synect.Mcp.Tools;

internal static class AccountingText
{
    public const string About =
        " 1C data is what the 1C extension sent to Synect (see the 1C source in data_freshness); nothing is read from 1C itself and nothing is" +
        " written to 1C. Records marked deleted in 1C are left out unless asked for. Fields named accounting_* are the 1C side.";

    public const string Compare =
        " The comparison pairs records by fixed rules (amount, INN, dates within a few days, document number); every row is a POSSIBLE" +
        " discrepancy with its basis, not a confirmed error: present it so and let the accountant decide. Bank operations rejected by the bank" +
        " are excluded; currencies are never mixed.";

    public const string Differences =
        "bank, didox: optional kinds of differences, comma separated: missing_in_1c, missing_in_source (in 1C only), amount_differs, not_posted_in_1c. Default: all.";
}

/// <summary>
/// Questions about 1C data and its comparison with the bank statement and Didox. Read only. Merged tools: get_1c_documents
/// (sales and purchase documents, payment orders), get_1c_balances (settlements, bank accounts) and compare_with_1c (bank,
/// Didox, bank balances, one counterparty).
/// </summary>
[McpServerToolType]
public sealed class AccountingTools(ToolRunner runner, Presenter p, AccountingQueries queries, AccountingComparison comparison)
{
    private const ToolGroup Group = ToolGroup.Accounting;

    public static readonly IReadOnlyDictionary<string, AccountingDocumentState> States = new Dictionary<string, AccountingDocumentState>
    {
        ["active"] = AccountingDocumentState.Active,
        ["posted"] = AccountingDocumentState.Posted,
        ["unposted"] = AccountingDocumentState.Unposted,
        ["deleted"] = AccountingDocumentState.Deleted,
        ["all"] = AccountingDocumentState.All,
    };

    /// <summary>Kinds of get_1c_documents: a document kind, or payment orders.</summary>
    public static readonly IReadOnlyDictionary<string, string> Kinds = new Dictionary<string, string>
    {
        ["sales"] = "Sales",
        ["purchase"] = "Purchase",
        ["payment_orders"] = "PaymentOrders",
    };

    public const string Balances = "get_1c_balances";
    public const string Compare = "compare_with_1c";

    /// <summary>Kinds of get_1c_balances.</summary>
    public static readonly string[] BalanceKinds = ["settlements", "bank_accounts"];

    /// <summary>Kinds of compare_with_1c.</summary>
    public static readonly string[] CompareKinds = ["bank", "didox", "bank_balances", "counterparty"];

    private static readonly IReadOnlyDictionary<string, string> BalanceKind = BalanceKinds.ToDictionary(k => k, k => k);
    private static readonly IReadOnlyDictionary<string, string> CompareKind = CompareKinds.ToDictionary(k => k, k => k);

    public static readonly IReadOnlyDictionary<string, AccountingDifferenceKind> Differences = new Dictionary<string, AccountingDifferenceKind>
    {
        ["missing_in_1c"] = AccountingDifferenceKind.MissingIn1C,
        ["missing_in_source"] = AccountingDifferenceKind.MissingInSource,
        ["amount_differs"] = AccountingDifferenceKind.AmountDiffers,
        ["not_posted_in_1c"] = AccountingDifferenceKind.NotPostedIn1C,
    };

    private static string KindName(AccountingDifferenceKind kind, string source) => kind switch
    {
        AccountingDifferenceKind.MissingIn1C => "missing_in_1c",
        AccountingDifferenceKind.MissingInSource => "missing_in_" + source,
        AccountingDifferenceKind.AmountDiffers => "amount_differs",
        _ => "not_posted_in_1c",
    };

    [McpServerTool(Name = "get_1c_documents", Title = "1C documents", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Documents as recorded in 1C, newest first. kind: sales (реализация) or purchase (поступление) documents - default both - with number, " +
                 "date, counterparty, amount, VAT, posted or not, ESF number and status; payment_orders - payment orders (платёжные поручения) with the bank " +
                 "status as 1C shows it (prepared, sent, executed). Filters: period, counterparty INN, state (active = not deleted, posted, unposted, deleted, " +
                 "all); for documents also without_esf (no ESF data in 1C) and number. Examples: «Какие реализации проведены в 1С за октябрь?», «Какие " +
                 "документы в 1С не проведены?», «По каким документам в 1С нет ЭСФ?» (documents); «Какие платёжные поручения созданы в 1С и не " +
                 "отправлены?», «В каком статусе платёжка поставщику?» (payment_orders)." + AccountingText.About + InnHint + Common)]
    public Task<CallToolResult> GetDocuments(
        [Description("sales, purchase or payment_orders; default sales and purchase documents.")] string? kind = null,
        [Description("Optional period start, yyyy-MM-dd (give together with 'to'). " + Dates)] string? from = null,
        [Description("Optional period end, yyyy-MM-dd.")] string? to = null,
        [Description("Counterparty INN, 9 or 14 digits.")] string? inn = null,
        [Description("active (default: not deleted), posted, unposted, deleted or all.")] string state = "active",
        [Description("Documents: true = only documents without ESF data (no ESF number and no Didox id) in 1C.")] bool without_esf = false,
        [Description("Documents: document number or ESF number, exact.")] string? number = null,
        [Description(Limit)] int? limit = null,
        [Description(CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync("get_1c_documents", Group, async (a, ct) =>
        {
            var k = string.IsNullOrWhiteSpace(kind) ? null : a.Enum("kind", kind, Kinds);
            if (k == "PaymentOrders")
            {
                a.OnlyFor("payment_orders", ("without_esf", without_esf ? true : null), ("number", number));
                var ordersPeriod = a.OptionalPeriod("from", from, "to", to);
                var tin = a.OptionalInn("inn", inn);
                var orders = await queries.GetPaymentOrdersAsync(ordersPeriod, tin, a.Enum("state", state, States), a.Page(limit, cursor), ct);
                return ToolOutputs.Page(orders, o => new
                {
                    Ref = p.Code(o.Ref),
                    Number = p.Code(o.Number),
                    o.Date,
                    o.Posted,
                    o.IsDeleted,
                    CounterpartyInn = o.CounterpartyTin,
                    CounterpartyName = p.Untrusted(o.CounterpartyName),
                    BankAccountNumber = p.Account(o.BankAccountNumber),
                    Amount = p.Money(o.Amount, o.Currency),
                    Purpose = p.Untrusted(o.Purpose),
                    BankStatus = p.Untrusted(o.BankStatus),
                    ModifiedInAccountingAt = o.ModifiedAt,
                });
            }
            var filter = new AccountingDocumentFilter(
                Period: a.OptionalPeriod("from", from, "to", to),
                Kind: k,
                CounterpartyTin: a.OptionalInn("inn", inn),
                State: a.Enum("state", state, States),
                WithoutEsf: without_esf,
                Number: a.OptionalText("number", number));
            var r = await queries.GetDocumentsAsync(filter, a.Page(limit, cursor), ct);
            return ToolOutputs.Page(r, d => new
            {
                Ref = p.Code(d.Ref),
                Kind = d.DocKind,
                DocType = p.Untrusted(d.DocType),
                Number = p.Code(d.Number),
                d.Date,
                d.Posted,
                d.IsDeleted,
                CounterpartyInn = d.CounterpartyTin,
                CounterpartyName = p.Untrusted(d.CounterpartyName),
                ContractNumber = p.Code(d.ContractNumber),
                Total = p.Money(d.AmountTotal, d.Currency),
                Vat = d.VatAmount is { } vat ? p.Money(vat, d.Currency) : null,
                EsfNumber = p.Code(d.EsfNumber),
                d.EsfDate,
                EsfStatus = p.Code(d.EsfStatus),
                d.DueDate,
                Comment = p.Untrusted(d.Comment),
                ModifiedInAccountingAt = d.ModifiedAt,
            });
        }, cancellationToken);

    [McpServerTool(Name = Balances, Title = "Balances by 1C", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Balances by the accounting records of 1C from the latest 1C export on or before the date. kind: " +
                 "settlements - receivables and payables (дебиторская и кредиторская задолженность) per counterparty and currency, largest first, with totals " +
                 "per currency; net > 0: the counterparty owes us (receivable), net < 0: we owe (payable); this is the accounting debt of 1C, unlike counterparty " +
                 "with kind = balance_estimate (an estimate from Didox and bank data); " +
                 "bank_accounts - balances of the organization's bank accounts as 1C shows them (for the bank's own figures use bank_balances). " +
                 "settlements also take inn and limit. Examples: «Какая дебиторка по 1С?», «Кому мы должны по данным учёта?», «Кредиторская задолженность на " +
                 "конец октября» (settlements); «Какой остаток по расчётному счёту в 1С?» (bank_accounts)." + AccountingText.About + InnHint + Common)]
    public Task<CallToolResult> GetBalances(
        [Description("settlements or bank_accounts.")] string kind,
        [Description("Balance date, yyyy-MM-dd; the latest 1C export on or before it is used. Default: the latest export.")] string? date = null,
        [Description("settlements: counterparty INN, 9 or 14 digits; default all counterparties.")] string? inn = null,
        [Description("settlements: " + Limit)] int? limit = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(Balances, Group, async (a, ct) =>
        {
            var k = a.Enum("kind", kind, BalanceKind);
            return (k == "settlements" ? await SettlementsAsync(a, date, inn, limit, ct) : await BankAccountsAsync(a.OnlyFor(k, ("inn", inn), ("limit", limit)), date, ct))
                with { FormatKey = $"{Balances}:{k}" };
        }, cancellationToken);

    [McpServerTool(Name = Compare, Title = "Synect data against 1C", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Compares the sources with 1C. kind: " +
                 "bank - the bank statement against the bank documents of 1C for a period: payments not in 1C (missing_in_1c), 1C documents with no bank " +
                 "payment (missing_in_bank), different amounts (amount_differs), entered but not posted in 1C (not_posted_in_1c); " +
                 "didox - Didox documents (counted statuses) against 1C sales and purchase documents, with the same kinds (missing_in_didox instead of missing_in_bank); " +
                 "bank_balances - per bank account the balance by 1C against the bank's closing balance of the same date, with the difference and a status " +
                 "(equal, differs, no_1c_balance, no_bank_data); " +
                 "counterparty - for one INN and a period, turnovers by the sources against posted 1C documents per currency, the differences and the 1C " +
                 "settlement balance at the period end (whether settlements agree, not a signed act of reconciliation). " +
                 "bank and didox take from, to, differences; their summary counts every kind for the whole period; bank_balances takes date; counterparty " +
                 "takes inn, from, to. Examples: «Какие платежи из выписки не проведены в 1С?», «Сходится ли банк с 1С за октябрь?» (bank); «Какие " +
                 "счета-фактуры из Didox не введены в 1С?» (didox); «Совпадает ли остаток в 1С с банком?» (bank_balances); «Сходятся ли взаиморасчёты с " +
                 "контрагентом с ИНН 303333333 за октябрь?» (counterparty)." + AccountingText.Compare + AccountingText.About + InnHint + Common)]
    public Task<CallToolResult> CompareWith1C(
        [Description("bank, didox, bank_balances or counterparty.")] string kind,
        [Description("bank, didox, counterparty: period start, yyyy-MM-dd. " + Dates)] string? from = null,
        [Description("bank, didox, counterparty: period end, yyyy-MM-dd.")] string? to = null,
        [Description(AccountingText.Differences)] string? differences = null,
        [Description("counterparty: counterparty INN, 9 or 14 digits.")] string? inn = null,
        [Description("bank_balances: balance date, yyyy-MM-dd; the latest 1C export on or before it is used. Default: the latest export.")] string? date = null,
        [Description("bank, didox: " + Limit)] int? limit = null,
        [Description(CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(Compare, IsKind(kind, "didox") ? Group | ToolGroup.Documents : IsKind(kind, "bank_balances") ? Group | ToolGroup.Bank : Group, async (a, ct) =>
        {
            var k = a.Enum("kind", kind, CompareKind);
            var output = k switch
            {
                "bank" => await CompareBankAsync(a.OnlyFor(k, ("inn", inn), ("date", date)), from, to, differences, limit, cursor, ct),
                "didox" => await CompareDidoxAsync(a.OnlyFor(k, ("inn", inn), ("date", date)), from, to, differences, limit, cursor, ct),
                "bank_balances" => await CompareBankBalancesAsync(
                    a.OnlyFor(k, ("from", from), ("to", to), ("differences", differences), ("inn", inn), ("limit", limit), ("cursor", cursor)), date, ct),
                _ => await CompareCounterpartyAsync(a.OnlyFor(k, ("differences", differences), ("date", date), ("limit", limit), ("cursor", cursor)), inn, from, to, ct),
            };
            return output with { FormatKey = $"{Compare}:{k}" };
        }, cancellationToken);

    // ---- Kinds ----

    private async Task<ToolOutput> SettlementsAsync(ToolArgs a, string? date, string? inn, int? limit, CancellationToken ct)
    {
        var asOf = a.OptionalDate("date", date);
        var tin = a.OptionalInn("inn", inn);
        var rows = a.Limit(limit);
        var r = await queries.GetSettlementBalancesAsync(asOf, tin, ct);
        var notes = r.Data.AsOfDate is null ? new[] { "1C has sent no settlement balances on or before this date; there is nothing to show." } : null;
        return new ToolOutput(new
        {
            BalanceDate = r.Data.AsOfDate,
            Totals = r.Data.Totals.Select(t => new
            {
                Receivable = p.Money(t.Receivable, t.Currency),
                Payable = p.Money(t.Payable, t.Currency),
                t.Counterparties,
            }).ToList(),
            Counterparties = r.Data.Rows.Take(rows).Select(x => new
            {
                CounterpartyInn = x.CounterpartyTin,
                CounterpartyName = p.Untrusted(x.CounterpartyName),
                CounterpartyRef = p.Code(x.CounterpartyRef),
                Side = x.Net > 0 ? "receivable" : x.Net < 0 ? "payable" : "settled",
                Net = p.Money(x.Net, x.Currency),
                Debit = p.Money(x.Debit, x.Currency),
                Credit = p.Money(x.Credit, x.Currency),
                GlAccounts = p.Code(x.GlAccounts),
            }).ToList(),
        }, Math.Min(r.Data.Rows.Count, rows), r.Freshness, null, r.Data.Rows.Count > rows, notes);
    }

    private async Task<ToolOutput> BankAccountsAsync(ToolArgs a, string? date, CancellationToken ct)
    {
        var r = await queries.GetBankAccountBalancesAsync(a.OptionalDate("date", date), ct);
        return ToolOutputs.List(r.Data, runner.Options.MaxLimit, r.Freshness, b => new
        {
            AccountNumber = p.Account(b.AccountNumber),
            BankName = p.Untrusted(b.BankName),
            BalanceDate = b.AsOfDate,
            Balance = p.Money(b.Balance, b.Currency ?? "UZS"),
            TurnoverDebit = b.TurnoverDebit is { } td ? p.Money(td, b.Currency ?? "UZS") : null,
            TurnoverCredit = b.TurnoverCredit is { } tc ? p.Money(tc, b.Currency ?? "UZS") : null,
        });
    }

    private async Task<ToolOutput> CompareBankAsync(ToolArgs a, string? from, string? to, string? differences, int? limit, string? cursor, CancellationToken ct)
    {
        var period = a.DatePeriod("from", from, "to", to);
        var r = await comparison.CompareBankAsync(period, a.EnumList("differences", differences, Differences), a.Page(limit, cursor), ct);
        var rows = r.Data.Rows.Items.Select(x => new
        {
            Kind = KindName(x.Kind, "bank"),
            x.Date,
            x.MatchedBy,
            AmountDifference = x.AmountDifference is { } diff ? p.Money(diff, (x.Accounting?.Currency ?? x.Source!.Currency)) : null,
            BankPayment = x.Source is { } b ? new
            {
                b.Id,
                b.Date,
                Direction = b.Direction.ToLowerInvariant(),
                Amount = p.Money(b.Amount, b.Currency),
                b.CounterpartyInn,
                CounterpartyName = p.Untrusted(b.CounterpartyName),
                Purpose = p.Untrusted(b.Purpose),
                DocumentNumber = p.Code(b.DocumentNumber),
                AccountNumber = p.Account(b.AccountNumber),
            } : null,
            AccountingDocument = x.Accounting is { } d ? new
            {
                Ref = p.Code(d.Ref),
                Number = p.Code(d.Number),
                d.Date,
                Direction = d.Direction == "Receipt" ? "incoming" : "outgoing",
                Amount = p.Money(d.Amount, d.Currency),
                CounterpartyInn = d.CounterpartyTin,
                d.Posted,
                Purpose = p.Untrusted(d.Purpose),
                AccountNumber = p.Account(d.BankAccountNumber),
            } : null,
        }).ToList();
        return new ToolOutput(new { Summary = Summary(r.Data.Matched, r.Data.Counts, "bank"), Differences = rows }, rows.Count, r.Freshness, r.Data.Rows.NextCursor);
    }

    private async Task<ToolOutput> CompareDidoxAsync(ToolArgs a, string? from, string? to, string? differences, int? limit, string? cursor, CancellationToken ct)
    {
        var period = a.DatePeriod("from", from, "to", to);
        var r = await comparison.CompareDocumentsAsync(period, a.EnumList("differences", differences, Differences), a.Page(limit, cursor), ct);
        var rows = r.Data.Rows.Items.Select(x => new
        {
            Kind = KindName(x.Kind, "didox"),
            x.Date,
            x.MatchedBy,
            AmountDifference = x.AmountDifference is { } diff ? p.Money(diff, (x.Accounting?.Currency ?? x.Source!.Currency)) : null,
            DidoxDocument = x.Source is { } d ? new
            {
                d.Id,
                ExternalId = p.Code(d.ExternalId),
                Number = p.Code(d.Number),
                d.Date,
                Owner = d.Owner.ToLowerInvariant(),
                DocType = p.Code(d.DocType),
                Status = p.Code(d.Status),
                d.CounterpartyInn,
                CounterpartyName = p.Untrusted(d.CounterpartyName),
                Total = p.Money(d.Total, d.Currency),
            } : null,
            AccountingDocument = x.Accounting is { } c ? new
            {
                Ref = p.Code(c.Ref),
                Number = p.Code(c.Number),
                EsfNumber = p.Code(c.EsfNumber),
                c.Date,
                Kind = c.DocKind.ToLowerInvariant(),
                Total = p.Money(c.Total, c.Currency),
                CounterpartyInn = c.CounterpartyTin,
                c.Posted,
            } : null,
        }).ToList();
        return new ToolOutput(new { Summary = Summary(r.Data.Matched, r.Data.Counts, "didox"), Differences = rows }, rows.Count, r.Freshness, r.Data.Rows.NextCursor);
    }

    private async Task<ToolOutput> CompareBankBalancesAsync(ToolArgs a, string? date, CancellationToken ct)
    {
        var r = await comparison.CompareBankBalancesAsync(a.OptionalDate("date", date), ct);
        return ToolOutputs.List(r.Data, runner.Options.MaxLimit, r.Freshness, b =>
        {
            var currency = b.Currency ?? "UZS";
            return new
            {
                AccountNumber = p.Account(b.AccountNumber),
                b.Status,
                AccountingBalance = b.AccountingBalance is { } x ? p.Money(x, currency) : null,
                AccountingBalanceDate = b.AccountingDate,
                BankBalance = b.BankBalance is { } y ? p.Money(y, currency) : null,
                BankBalanceDate = b.BankDate,
                Difference = b.Difference is { } d ? p.Money(d, currency) : null,
            };
        }, ["difference = balance by 1C minus the bank's balance."]);
    }

    private async Task<ToolOutput> CompareCounterpartyAsync(ToolArgs a, string? inn, string? from, string? to, CancellationToken ct)
    {
        var tin = a.Inn("inn", inn);
        var period = a.DatePeriod("from", from, "to", to);
        var r = await comparison.CompareCounterpartyAsync(tin, period, ct);
        var lines = r.Data.Lines.Select(l => new
        {
            l.Line,
            ComparedWith = l.SourceName,
            Source = p.Money(l.Source, l.Currency),
            l.SourceCount,
            Accounting = p.Money(l.Accounting, l.Currency),
            AccountingCount = l.AccountingCount,
            Difference = p.Money(l.Difference, l.Currency),
            Agrees = l.Difference == 0,
        }).ToList();
        return new ToolOutput(new
        {
            CounterpartyInn = tin,
            Agrees = lines.All(l => l.Agrees),
            Lines = lines,
            AccountingBalanceDate = r.Data.BalanceDate,
            AccountingBalance = r.Data.AccountingBalances.Select(b => new
            {
                Side = b.Net > 0 ? "receivable" : b.Net < 0 ? "payable" : "settled",
                Net = p.Money(b.Net, b.Currency),
                Debit = p.Money(b.Debit, b.Currency),
                Credit = p.Money(b.Credit, b.Currency),
            }).ToList(),
        }, lines.Count, r.Freshness, Notes: ["difference = amount by 1C minus the amount by the source (Didox or bank); 1C figures count posted, not deleted documents only."]);
    }

    private static bool IsKind(string? kind, string expected) => string.Equals(kind?.Trim(), expected, StringComparison.OrdinalIgnoreCase);

    private object Summary(int matched, IReadOnlyList<ComparisonCount> counts, string source) => new
    {
        MatchedWithoutDifference = matched,
        Differences = counts.Select(c => new { Kind = KindName(c.Kind, source), c.Count, Totals = p.Totals(c.Totals) }).ToList(),
        TotalDifferences = counts.Sum(c => c.Count),
    };
}
