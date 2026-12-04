using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Synect.Application.Analytics;
using Synect.Application.Analytics.Counterparties;
using Synect.Application.Reconciliation;
using Synect.Mcp.Responses;
using static Synect.Mcp.Tools.ToolText;

namespace Synect.Mcp.Tools;

/// <summary>
/// Block B and E3: counterparties. Merged tools: counterparty (one counterparty: payments, summary, balance estimate),
/// top_counterparties (top, concentration) and counterparty_changes (new, lost, two periods compared).
/// </summary>
[McpServerToolType]
public sealed class CounterpartyTools(ToolRunner runner, Presenter p, CounterpartyAnalytics analytics, ReconciliationQueries reconciliation, TimeProvider time)
{
    private const ToolGroup BankGroup = ToolGroup.Bank | ToolGroup.Counterparties;

    public const string Counterparty = "counterparty";
    public const string Top = "top_counterparties";
    public const string Changes = "counterparty_changes";

    /// <summary>Kinds of counterparty.</summary>
    public static readonly string[] CounterpartyKinds = ["payments", "summary", "balance_estimate"];

    /// <summary>Kinds of top_counterparties.</summary>
    public static readonly string[] TopKinds = ["top", "concentration"];

    /// <summary>Kinds of counterparty_changes.</summary>
    public static readonly string[] ChangeKinds = ["new", "lost", "compare_periods"];

    private static readonly IReadOnlyDictionary<string, string> CounterpartyKind = CounterpartyKinds.ToDictionary(k => k, k => k);
    private static readonly IReadOnlyDictionary<string, string> TopKind = TopKinds.ToDictionary(k => k, k => k);
    private static readonly IReadOnlyDictionary<string, string> ChangeKind = ChangeKinds.ToDictionary(k => k, k => k);

    [McpServerTool(Name = Counterparty, Title = "One counterparty", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Money and documents with a counterparty by INN (B1, B3, B4, E3). kind: " +
                 "payments - payments to and from it in a period: totals per currency and the operations, newest first; " +
                 "summary - Didox documents (counted statuses) and payments in a period with the open difference: receivable = our outgoing documents - their " +
                 "payments, payable = their documents - our payments, in the Didox currency; compares totals by INN and does NOT match payments with documents; " +
                 "balance_estimate - ESTIMATE without 1C of what it owes us and we owe it up to as_of, from documents minus the payments MATCHED to them (possible " +
                 "matches), with unmatched payment totals and the number of unpaid and partially paid documents; without inn: every counterparty with documents. " +
                 "payments and summary need inn, from and to (summary also date_basis); balance_estimate takes inn (optional) and as_of. " +
                 "For the accounting debt by 1C use get_1c_balances (kind = settlements). " +
                 "Examples: «Сколько мы заплатили ООО Альфа в октябре?» (payments); «Сверка с контрагентом за год», «Какой долг перед поставщиком 302000002?» (summary); " +
                 "«Сколько нам должна Альфа по документам и оплатам?», «Какой примерный долг перед поставщиками?» (balance_estimate)." + InnHint + Common)]
    public Task<CallToolResult> GetCounterparty(
        [Description("payments, summary or balance_estimate.")] string kind,
        [Description("Counterparty INN: 9 digits (organisation) or 14 digits (individual). Required except for balance_estimate.")] string? inn = null,
        [Description("payments, summary: period start, yyyy-MM-dd. " + Dates)] string? from = null,
        [Description("payments, summary: period end, yyyy-MM-dd.")] string? to = null,
        [Description("summary: " + DateBasisText)] string date_basis = "document_date",
        [Description("balance_estimate: optional date (yyyy-MM-dd, default today): documents and payments up to this date.")] string? as_of = null,
        [Description("payments, balance_estimate: " + Limit)] int? limit = null,
        [Description(CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(Counterparty, GroupOf(kind), async (a, ct) =>
        {
            var k = a.Enum("kind", kind, CounterpartyKind);
            var basisGiven = date_basis is { } db && !string.Equals(db.Trim(), "document_date", StringComparison.OrdinalIgnoreCase) ? date_basis : null;
            var output = k switch
            {
                "payments" => await PaymentsAsync(a.OnlyFor(k, ("date_basis", basisGiven), ("as_of", as_of)), inn, from, to, limit, cursor, ct),
                "summary" => await SummaryAsync(a.OnlyFor(k, ("as_of", as_of), ("limit", limit), ("cursor", cursor)), inn, from, to, date_basis, ct),
                _ => await BalanceEstimateAsync(a.OnlyFor(k, ("from", from), ("to", to), ("date_basis", basisGiven)), inn, as_of, limit, cursor, ct),
            };
            return output with { FormatKey = $"{Counterparty}:{k}" };
        }, cancellationToken);

    [McpServerTool(Name = Top, Title = "Top counterparties", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("The largest counterparties by incoming or outgoing payments of a period, per currency (B2, B9). kind: " +
                 "top (default) - the top counterparties with amounts and payment counts, payments without an INN shown separately; " +
                 "concentration - share of the largest counterparty and of the top 3 and top 5. " +
                 "Examples: «Кому мы больше всего платим?», «Топ-5 клиентов по поступлениям за год» (top); «Насколько мы зависим от крупнейшего клиента?», " +
                 "«Какая доля у топ-3 поставщиков?» (concentration)." + Common)]
    public Task<CallToolResult> GetTopCounterparties(
        [Description("Period start, yyyy-MM-dd. " + Dates)] string from,
        [Description("Period end, yyyy-MM-dd.")] string to,
        [Description("incoming (who pays us) or outgoing (whom we pay).")] string direction,
        [Description("top (default) or concentration.")] string? kind = null,
        [Description("top: how many counterparties per currency, 1-50 (default 10).")] int? top = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(Top, BankGroup, async (a, ct) =>
        {
            var k = a.Enum("kind", kind ?? "top", TopKind);
            var period = a.DatePeriod("from", from, "to", to);
            var dir = a.Enum("direction", direction, ToolEnums.Direction);
            if (k == "concentration")
            {
                a.OnlyFor(k, ("top", top));
                var c = await analytics.GetConcentrationAsync(period, dir, ct);
                return new ToolOutput(c.Data.Select(x => new
                {
                    x.Currency,
                    Total = p.Money(x.Total, x.Currency),
                    x.Counterparties,
                    x.TopInn,
                    TopName = p.Untrusted(x.TopName),
                    x.TopShare,
                    x.Top3Share,
                    x.Top5Share,
                    WithoutInn = p.Money(x.WithoutInnAmount, x.Currency),
                }).ToList(), c.Data.Count, c.Freshness, FormatKey: $"{Top}:{k}");
            }
            var n = a.Int("top", top, 10, 1, 50);
            var r = await analytics.GetTopAsync(period, dir, n, ct);
            var rows = r.Data.Sum(x => x.Top.Count);
            return new ToolOutput(r.Data.Select(x => new
            {
                x.Currency,
                Total = p.Money(x.Total, x.Currency),
                Top = x.Top.Select(t => new { t.Rank, t.Inn, Name = p.Untrusted(t.Name), Amount = p.Money(t.Amount, x.Currency), t.Count }).ToList(),
                WithoutInn = new { Amount = p.Money(x.WithoutInnAmount, x.Currency), Count = x.WithoutInnCount },
            }).ToList(), rows, r.Freshness, FormatKey: $"{Top}:{k}");
        }, cancellationToken);

    [McpServerTool(Name = Changes, Title = "Counterparty changes", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("How the set of counterparties and their turnover changed (B5, B6). kind: " +
                 "new - counterparties active in the period and never before; lost - active in the previous period of the same length, not in this one; " +
                 "compare_periods - turnover per counterparty and currency in two periods (A and B) with the change, all counterparties or one INN. " +
                 "new and lost take from and to; compare_periods takes from_a, to_a, from_b, to_b and inn. " +
                 "Examples: «Какие новые контрагенты появились в октябре?» (new); «Кого из клиентов мы потеряли за квартал?» (lost); " +
                 "«Сравни оплаты контрагентам за сентябрь и октябрь», «Как изменились поступления от Альфы по сравнению с прошлым годом?» (compare_periods)." + InnHint + Common)]
    public Task<CallToolResult> GetCounterpartyChanges(
        [Description("new, lost or compare_periods.")] string kind,
        [Description("new, lost: period start, yyyy-MM-dd. " + Dates)] string? from = null,
        [Description("new, lost: period end, yyyy-MM-dd.")] string? to = null,
        [Description("compare_periods: period A start, yyyy-MM-dd.")] string? from_a = null,
        [Description("compare_periods: period A end, yyyy-MM-dd.")] string? to_a = null,
        [Description("compare_periods: period B start, yyyy-MM-dd.")] string? from_b = null,
        [Description("compare_periods: period B end, yyyy-MM-dd.")] string? to_b = null,
        [Description("compare_periods: optional counterparty INN (9 or 14 digits).")] string? inn = null,
        [Description(Limit)] int? limit = null,
        [Description(CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(Changes, IsKind(kind, "compare_periods") ? BankGroup : BankGroup | ToolGroup.Documents, async (a, ct) =>
        {
            var k = a.Enum("kind", kind, ChangeKind);
            if (k == "compare_periods")
            {
                a.OnlyFor(k, ("from", from), ("to", to));
                var pa = a.DatePeriod("from_a", from_a, "to_a", to_a, echo: false);
                var pb = a.DatePeriod("from_b", from_b, "to_b", to_b, echo: false);
                a.SetPeriodEcho(new { A = new { pa.From, pa.To }, B = new { pb.From, pb.To } });
                var i = a.OptionalInn("inn", inn);
                var c = await analytics.CompareAsync(pa, pb, i, a.Page(limit, cursor), ct);
                return ToolOutputs.Page(c, x => new
                {
                    x.Inn,
                    Name = p.Untrusted(x.Name),
                    x.Currency,
                    IncomingA = p.Money(x.IncomingA, x.Currency),
                    IncomingB = p.Money(x.IncomingB, x.Currency),
                    IncomingChange = p.Money(x.IncomingDelta, x.Currency),
                    OutgoingA = p.Money(x.OutgoingA, x.Currency),
                    OutgoingB = p.Money(x.OutgoingB, x.Currency),
                    OutgoingChange = p.Money(x.OutgoingDelta, x.Currency),
                }) with { FormatKey = $"{Changes}:{k}" };
            }
            a.OnlyFor(k, ("from_a", from_a), ("to_a", to_a), ("from_b", from_b), ("to_b", to_b), ("inn", inn));
            var period = a.DatePeriod("from", from, "to", to);
            var r = await analytics.GetChangesAsync(period, ToolEnums.ChangeKind[k], a.Page(limit, cursor), ct);
            var page = r.Data.Counterparties;
            var notes = new List<string>
            {
                r.Data.HistoryStartsAt is { } start
                    ? $"Accuracy is limited by the depth of loaded history: data starts in {start:yyyy-MM}; activity before that is unknown."
                    : "No counterparty history is loaded, so new/lost cannot be determined.",
            };
            if (r.Data.LimitedByHistory)
                notes.Add("The loaded history does not reach before this period: 'new' counterparties may have been active earlier, and 'lost' ones cannot be judged reliably.");
            return new ToolOutput(new
            {
                Kind = ToolEnums.ChangeKind[k],
                r.Data.HistoryStartsAt,
                r.Data.LimitedByHistory,
                Counterparties = page.Items.Select(c => new { c.Inn, Name = p.Untrusted(c.Name), c.FirstMonth, c.LastMonth }).ToList(),
            }, page.Items.Count, r.Freshness, page.NextCursor, Notes: notes, FormatKey: $"{Changes}:{k}");
        }, cancellationToken);

    // ---- Kinds of counterparty ----

    private async Task<ToolOutput> PaymentsAsync(ToolArgs a, string? inn, string? from, string? to, int? limit, string? cursor, CancellationToken ct)
    {
        var i = a.Inn("inn", inn);
        var period = a.DatePeriod("from", from, "to", to);
        var r = await analytics.GetPaymentsAsync(i, period, a.Page(limit, cursor), ct);
        var ops = r.Data.Operations;
        return new ToolOutput(new
        {
            Inn = r.Data.Inn,
            TotalsByCurrency = r.Data.Totals.Select(t => new { t.Currency, Totals = p.DirectionTotal(t) }).ToList(),
            Operations = ops.Items.Select(p.Operation).ToList(),
        }, ops.Items.Count, r.Freshness, ops.NextCursor);
    }

    private async Task<ToolOutput> SummaryAsync(ToolArgs a, string? inn, string? from, string? to, string date_basis, CancellationToken ct)
    {
        var i = a.Inn("inn", inn);
        var period = a.DatePeriod("from", from, "to", to);
        var basis = a.Enum("date_basis", date_basis, ToolEnums.DateBasis);
        var r = await analytics.GetSummaryAsync(i, period, basis, ct);
        var s = r.Data;
        object Docs(EdoOwnerTotals t) => new { t.Count, Total = p.Money(t.TotalSum, s.EdoCurrency), Vat = p.Money(t.TotalVatSum, s.EdoCurrency) };
        return new ToolOutput(new
        {
            s.Inn,
            Name = p.Untrusted(s.Name),
            IncomingDocuments = Docs(s.IncomingDocuments),
            OutgoingDocuments = Docs(s.OutgoingDocuments),
            PaymentsByCurrency = s.Payments.Select(t => new { t.Currency, Totals = p.DirectionTotal(t) }).ToList(),
            Receivable = p.Money(s.Receivable, s.EdoCurrency),
            Payable = p.Money(s.Payable, s.EdoCurrency),
        }, 1, r.Freshness, Notes:
        [
            $"Receivable and payable compare Didox documents with bank payments in {s.EdoCurrency} only; payments in other currencies are listed but not netted.",
            "The difference covers only the period; balances from before the period are not included.",
            runner.Options.Notes.NotReconciliation,
        ]);
    }

    private async Task<ToolOutput> BalanceEstimateAsync(ToolArgs a, string? inn, string? as_of, int? limit, string? cursor, CancellationToken ct)
    {
        var i = a.OptionalInn("inn", inn);
        var date = a.OptionalDate("as_of", as_of) ?? Today();
        a.SetPeriodEcho(new { AsOf = date });
        var r = await reconciliation.GetBalanceEstimatesAsync(i, date, a.Page(limit, cursor), ct);
        return ToolOutputs.Page(r, x => new
        {
            x.Inn,
            CounterpartyName = p.Untrusted(x.CounterpartyName),
            x.AsOf,
            OutgoingDocuments = p.Money(x.OutgoingDocuments, x.Currency),
            MatchedIncomingPayments = p.Money(x.MatchedIncomingPayments, x.Currency),
            ReceivableEstimate = p.Money(x.Receivable, x.Currency),
            IncomingDocuments = p.Money(x.IncomingDocuments, x.Currency),
            MatchedOutgoingPayments = p.Money(x.MatchedOutgoingPayments, x.Currency),
            PayableEstimate = p.Money(x.Payable, x.Currency),
            UnmatchedIncomingPayments = p.Money(x.UnmatchedIncomingPayments, x.Currency),
            UnmatchedOutgoingPayments = p.Money(x.UnmatchedOutgoingPayments, x.Currency),
            x.UnpaidDocuments,
            x.PartiallyPaidDocuments,
        }, ["This is an ESTIMATE from bank and Didox data, not the accounting debt (Это оценка по данным банка и Didox, а не бухгалтерский долг): no 1C, no opening balances, unmatched payments are not netted."]);
    }

    // ---- Shared ----

    /// <summary>The notes of the answer follow the data a kind reads (picked from the raw kind, before validation).</summary>
    private static ToolGroup GroupOf(string? kind) =>
        IsKind(kind, "payments") ? BankGroup
        : IsKind(kind, "balance_estimate") ? ToolGroup.Bank | ToolGroup.Documents | ToolGroup.Reconciliation
        : BankGroup | ToolGroup.Documents;

    private static bool IsKind(string? kind, string expected) => string.Equals(kind?.Trim(), expected, StringComparison.OrdinalIgnoreCase);

    private DateOnly Today() => DateOnly.FromDateTime(time.GetUtcNow().ToOffset(TimeSpan.FromHours(5)).DateTime);
}
