using System.ComponentModel;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Synect.Application.Analytics;
using Synect.Application.Analytics.Banking;
using Synect.Mcp.Responses;
using static Synect.Mcp.Tools.ToolText;

namespace Synect.Mcp.Tools;

/// <summary>
/// Block A: money on accounts and cash flows. Merged tools: bank_balances (current, history, stats, idle accounts) and
/// bank_operations (largest, one day). One analytics method per kind.
/// </summary>
[McpServerToolType]
public sealed class MoneyTools(ToolRunner runner, Presenter p, BalancesAnalytics balances, FlowsAnalytics flows, IntegrityAnalytics integrity)
{
    private const ToolGroup Group = ToolGroup.Bank;

    public const string Balances = "bank_balances";
    public const string Operations = "bank_operations";

    /// <summary>Kinds of bank_balances.</summary>
    public static readonly string[] BalanceKinds = ["current", "history", "stats", "idle"];

    /// <summary>Kinds of bank_operations.</summary>
    public static readonly string[] OperationKinds = ["largest", "day"];

    private static readonly IReadOnlyDictionary<string, string> BalanceKind = BalanceKinds.ToDictionary(k => k, k => k);
    private static readonly IReadOnlyDictionary<string, string> OperationKind = OperationKinds.ToDictionary(k => k, k => k);

    [McpServerTool(Name = Balances, Title = "Bank account balances", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Balances of the bank accounts (A1, A2, A4, A11, A9). kind: " +
                 "current (default) - closing balance of every account and totals per currency: the latest known, or at the end of 'date'; " +
                 "history - closing balance per account and day over a period, days without bank data carry the previous balance forward (is_carried_forward); " +
                 "stats - average, minimum (with its date) and maximum daily closing balance per account over a period; " +
                 "idle - accounts without any operation for more than 'days' days. " +
                 "current takes date; history from, to, account_id; stats from, to; idle days. " +
                 "Examples: «Сколько денег на счетах?», «Какой был остаток на 1 октября?» (current); «Как менялся остаток в октябре?» (history); " +
                 "«Какой средний остаток за квартал?», «Когда остаток был минимальным?» (stats); «По каким счетам не было движения 90 дней?» (idle)." + Common)]
    public Task<CallToolResult> BankBalances(
        [Description("current (default), history, stats or idle.")] string? kind = null,
        [Description("current: optional date yyyy-MM-dd, balance at the end of that day; omit for the latest balance.")] string? date = null,
        [Description("history, stats: period start, yyyy-MM-dd. " + Dates)] string? from = null,
        [Description("history, stats: period end, yyyy-MM-dd.")] string? to = null,
        [Description("history: optional account_id to limit to one account.")] string? account_id = null,
        [Description("idle: days without operations, 1-3650 (default 30).")] int? days = null,
        [Description(Limit)] int? limit = null,
        [Description(CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(Balances, Group, async (a, ct) =>
        {
            var k = a.Enum("kind", kind ?? "current", BalanceKind);
            switch (k)
            {
                case "history":
                {
                    a.OnlyFor(k, ("date", date), ("days", days));
                    var period = a.DatePeriod("from", from, "to", to);
                    var account = a.OptionalGuid("account_id", account_id);
                    var r = await balances.GetHistoryAsync(period, account, a.Page(limit, cursor), ct);
                    return ToolOutputs.Page(r, x => new
                    {
                        x.AccountId,
                        x.Date,
                        Balance = x.Balance is { } b ? p.Money(b, x.Currency) : null,
                        x.IsDayClosed,
                        x.IsCarriedForward,
                        x.SourceDate,
                    }) with { FormatKey = $"{Balances}:{k}" };
                }
                case "stats":
                {
                    a.OnlyFor(k, ("date", date), ("account_id", account_id), ("days", days), ("cursor", cursor));
                    var period = a.DatePeriod("from", from, "to", to);
                    var rows = a.Limit(limit);
                    var r = await balances.GetStatsAsync(period, ct);
                    return ToolOutputs.List(r.Data, rows, r.Freshness, s => new
                    {
                        s.AccountId,
                        AccountNumber = p.Account(s.AccountNumber),
                        DaysWithData = s.Days,
                        Average = p.Money(s.Average, s.Currency),
                        Minimum = p.Money(s.Minimum, s.Currency),
                        s.MinimumDate,
                        Maximum = p.Money(s.Maximum, s.Currency),
                    }) with { FormatKey = $"{Balances}:{k}" };
                }
                case "idle":
                {
                    a.OnlyFor(k, ("date", date), ("from", from), ("to", to), ("account_id", account_id));
                    var d = a.Int("days", days, 30, 1, 3650);
                    var r = await flows.GetIdleAccountsAsync(d, a.Page(limit, cursor), ct);
                    return ToolOutputs.Page(r, x => new
                    {
                        x.AccountId,
                        AccountNumber = p.Account(x.AccountNumber),
                        AccountName = p.Untrusted(x.AccountName),
                        x.Currency,
                        x.LastMovementDate,
                        x.DaysIdle,
                    }) with { FormatKey = $"{Balances}:{k}" };
                }
                default:
                {
                    a.OnlyFor(k, ("from", from), ("to", to), ("account_id", account_id), ("days", days), ("limit", limit), ("cursor", cursor));
                    var on = a.OptionalDate("date", date);
                    if (on is { } d) a.SetPeriodEcho(new { Date = d });
                    var r = on is { } day ? await balances.GetOnDateAsync(day, ct) : await balances.GetCurrentAsync(ct);
                    if (on is null) a.SetPeriodEcho(new { Date = r.Data.AsOf, Latest = true });
                    var accounts = r.Data.Accounts.Take(runner.Options.MaxLimit).Select(p.AccountBalance).ToList();
                    return new ToolOutput(new { r.Data.AsOf, Accounts = accounts, TotalsByCurrency = p.Totals(r.Data.TotalsByCurrency) },
                        accounts.Count, r.Freshness, Truncated: r.Data.Accounts.Count > runner.Options.MaxLimit, FormatKey: $"{Balances}:{k}");
                }
            }
        }, cancellationToken);

    [McpServerTool(Name = Operations, Title = "Bank operations", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Bank operations (A5, A6). kind: " +
                 "largest - the largest operations of a period, per currency by amount descending, optionally only incoming or outgoing or one currency; " +
                 "day - all operations of one day with their status (final, bank state, day closed), optionally of one account. " +
                 "largest takes from, to, direction, currency; day takes date, account_id. " +
                 "Examples: «Самые крупные платежи за месяц», «Топ-10 поступлений в долларах» (largest); «Что прошло по счёту вчера?», " +
                 "«Прошёл ли платёж сегодня?» (day)." + Common)]
    public Task<CallToolResult> BankOperations(
        [Description("largest or day.")] string kind,
        [Description("largest: period start, yyyy-MM-dd. " + Dates)] string? from = null,
        [Description("largest: period end, yyyy-MM-dd.")] string? to = null,
        [Description("day: the day, yyyy-MM-dd (local date).")] string? date = null,
        [Description("largest: optional incoming or outgoing.")] string? direction = null,
        [Description("largest: optional currency code exactly as shown in other answers (e.g. UZS, USD or a numeric code such as 840).")] string? currency = null,
        [Description("day: optional account_id to limit to one account.")] string? account_id = null,
        [Description(Limit)] int? limit = null,
        [Description(CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(Operations, Group, async (a, ct) =>
        {
            var k = a.Enum("kind", kind, OperationKind);
            if (k == "day")
            {
                a.OnlyFor(k, ("from", from), ("to", to), ("direction", direction), ("currency", currency));
                var day = a.Date("date", date);
                a.SetPeriodEcho(new { Date = day });
                var account = a.OptionalGuid("account_id", account_id);
                var r = await flows.GetDayAsync(day, account, a.Page(limit, cursor), ct);
                return ToolOutputs.Page(r, p.Operation) with { FormatKey = $"{Operations}:{k}" };
            }
            a.OnlyFor(k, ("date", date), ("account_id", account_id));
            var period = a.DatePeriod("from", from, "to", to);
            var dir = a.OptionalEnum("direction", direction, ToolEnums.Direction);
            var cur = a.OptionalCurrency("currency", currency);
            var largest = await flows.GetLargestAsync(period, dir, cur, a.Page(limit, cursor), ct);
            return ToolOutputs.Page(largest, p.Operation) with { FormatKey = $"{Operations}:{k}" };
        }, cancellationToken);

    [McpServerTool(Name = "get_cash_flow", Title = "Cash flow", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Incoming, outgoing and net money per day, ISO week or month and currency (A3). " +
                 "Examples: «Сколько пришло и ушло денег за октябрь?», «Движение денег по неделям», «Чистый поток за год по месяцам»." + Common)]
    public Task<CallToolResult> GetCashFlow(
        [Description("Period start, yyyy-MM-dd. " + Dates)] string from,
        [Description("Period end, yyyy-MM-dd.")] string to,
        [Description("Bucket size: day, week or month (default month).")] string granularity = "month",
        [Description("Optional account_id to limit to one account.")] string? account_id = null,
        [Description(Limit)] int? limit = null,
        [Description(CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync("get_cash_flow", Group, async (a, ct) =>
        {
            var period = a.DatePeriod("from", from, "to", to);
            var g = a.Enum("granularity", granularity, ToolEnums.Granularity);
            var account = a.OptionalGuid("account_id", account_id);
            var r = await flows.GetCashFlowAsync(period, g, account, a.Page(limit, cursor), ct);
            return ToolOutputs.Page(r, b => new
            {
                b.BucketStart,
                Incoming = p.Money(b.Incoming, b.Currency),
                Outgoing = p.Money(b.Outgoing, b.Currency),
                Net = p.Money(b.Net, b.Currency),
                OperationCount = b.Count,
            });
        }, cancellationToken);

    [McpServerTool(Name = "check_balance_integrity", Title = "Balance integrity check", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Checks stored bank days of a period: opening + credit - debit = closing, carry-over to the next day, missing days, and day totals " +
                 "against stored operations. Returns only discrepancies (A7, A10). " +
                 "Examples: «Сходятся ли остатки?», «Есть ли пропущенные дни в выписке?», «Проверь целостность данных банка за октябрь»." + Common)]
    public Task<CallToolResult> CheckBalanceIntegrity(
        [Description("Period start, yyyy-MM-dd. " + Dates)] string from,
        [Description("Period end, yyyy-MM-dd.")] string to,
        [Description("Optional account_id to limit to one account.")] string? account_id = null,
        [Description(Limit)] int? limit = null,
        [Description(CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync("check_balance_integrity", Group, async (a, ct) =>
        {
            var period = a.DatePeriod("from", from, "to", to);
            var account = a.OptionalGuid("account_id", account_id);
            var r = await integrity.CheckBalancesAsync(period, account, a.Page(limit, cursor), ct);
            var notes = r.Data.Items.Count == 0 && r.Data.NextCursor is null
                ? new[] { "No discrepancies were found among the stored bank days of the period." }
                : null;
            return ToolOutputs.Page(r, x => new
            {
                x.AccountId,
                AccountNumber = p.Account(x.AccountNumber),
                x.Date,
                x.Kind,
                Expected = x.Kind == BalanceDiscrepancyKind.MissingDays ? null : p.Money(x.Expected, x.Currency),
                Actual = x.Kind == BalanceDiscrepancyKind.MissingDays ? null : p.Money(x.Actual, x.Currency),
                DaysToNextStoredDay = x.Kind == BalanceDiscrepancyKind.MissingDays ? x.Actual : (long?)null,
                x.IsDayClosed,
                x.NextDate,
            }, notes);
        }, cancellationToken);
}
