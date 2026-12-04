using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Synect.Application.Analytics;
using Synect.Application.Analytics.Counterparties;
using Synect.Application.Reconciliation;
using Synect.Domain.Reconciliation;
using Synect.Mcp.Hosting;
using Synect.Mcp.Responses;
using static Synect.Mcp.Tools.ToolText;

namespace Synect.Mcp.Tools;

internal static class ReconciliationText
{
    public const string Matching =
        " Matching is deterministic and explainable: every match has match_type (exact, one_to_many, many_to_one, partial), status" +
        " (proposed, confirmed, rejected), confidence 0-100 and reasons (codes with weights and parameters, e.g." +
        " DocumentNumberInPurpose, AmountEqual, DateInWindow, UniqueCandidate, AccountMismatch, Overpaid). Matches are POSSIBLE matches;" +
        " the accountant decides. Document direction: outgoing = we sell (paid by incoming payments), incoming = we buy (paid by outgoing payments).";

    public const string DocumentDirection = "Optional document direction: outgoing (we sell) or incoming (we buy).";
    public const string PaymentDirection = "Optional payment direction: incoming (money received) or outgoing (money paid).";
    public const string Status = "Optional match status: proposed, confirmed or rejected (default: proposed and confirmed).";
    public const string OptionalInn = "Optional counterparty INN (9 or 14 digits).";
}

/// <summary>
/// Block G, E3 and E11: the stored reconciliation of bank payments with Didox documents. Read only. Merged tools:
/// document_payment_status (paid / unpaid / partial / signed unpaid acts), payment_issues (payments that may need a check)
/// and matches (multi-document, amount differences, one match in detail).
/// </summary>
[McpServerToolType]
public sealed class ReconciliationTools(ToolRunner runner, Presenter p, ReconciliationQueries queries, CounterpartyAnalytics counterparties, TimeProvider time)
{
    private const ToolGroup Group = ToolGroup.Bank | ToolGroup.Documents | ToolGroup.Reconciliation;

    public const string PaymentStatus = "document_payment_status";
    public const string PaymentIssues = "payment_issues";
    public const string MatchesTool = "matches";

    /// <summary>Kinds of document_payment_status.</summary>
    public static readonly string[] PaymentStatusKinds = ["paid", "unpaid", "partial", "signed_unpaid_acts"];

    /// <summary>Kinds of payment_issues.</summary>
    public static readonly string[] PaymentIssueKinds = ["unmatched", "without_reference", "without_documents", "duplicates", "account_mismatches"];

    /// <summary>Kinds of matches.</summary>
    public static readonly string[] MatchKinds = ["multi_document", "amount_differences", "details"];

    private static readonly IReadOnlyDictionary<string, string> PaymentStatusKind = PaymentStatusKinds.ToDictionary(k => k, k => k);
    private static readonly IReadOnlyDictionary<string, string> PaymentIssueKind = PaymentIssueKinds.ToDictionary(k => k, k => k);
    private static readonly IReadOnlyDictionary<string, string> MatchKind = MatchKinds.ToDictionary(k => k, k => k);

    [McpServerTool(Name = PaymentStatus, Title = "Payment state of documents", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Didox documents (invoices, acts) of the period by their payment state in the reconciliation with bank payments (G1, G2, G3, G6). kind: " +
                 "paid - fully covered by matched payments, with the paid amount, last payment date and matches; " +
                 "unpaid - no matched payment at all, with the closest candidate payment when there is one (a hint, never a match); " +
                 "partial - paid in part, with the remaining amount; " +
                 "signed_unpaid_acts - signed acts (type 005, status 3) not fully paid, with paid and remaining amounts. " +
                 "Examples: «Какие счета-фактуры за октябрь оплачены?» (paid); «Что нам не оплатили за сентябрь?», «Какие входящие счета мы ещё не оплатили?» (unpaid); " +
                 "«Сколько осталось оплатить по счетам Альфы?» (partial); «Какие подписанные акты ещё не оплачены?» (signed_unpaid_acts)." +
                 ReconciliationText.Matching + InnHint + Common)]
    public Task<CallToolResult> DocumentPaymentStatus(
        [Description("paid, unpaid, partial or signed_unpaid_acts.")] string kind,
        [Description("Period start (document date), yyyy-MM-dd. " + Dates)] string from,
        [Description("Period end, yyyy-MM-dd.")] string to,
        [Description(ReconciliationText.OptionalInn)] string? inn = null,
        [Description(ReconciliationText.DocumentDirection)] string? direction = null,
        [Description(Limit)] int? limit = null,
        [Description(CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(PaymentStatus, Group, async (a, ct) =>
        {
            var k = a.Enum("kind", kind, PaymentStatusKind);
            Func<DocumentFilter, PageRequest?, CancellationToken, Task<AnalyticsResult<Page<ReconciledDocument>>>> query = k switch
            {
                "paid" => queries.GetPaidDocumentsAsync,
                "unpaid" => queries.GetUnpaidDocumentsAsync,
                "partial" => queries.GetPartiallyPaidDocumentsAsync,
                _ => queries.GetSignedUnpaidActsAsync,
            };
            return (await DocumentsAsync(a, from, to, inn, direction, limit, cursor, query, ct)) with { FormatKey = $"{PaymentStatus}:{k}" };
        }, cancellationToken);

    [McpServerTool(Name = PaymentIssues, Title = "Payments to check", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Bank payments of the period that may need a check (G4, G5, G9, B8, G12, G11). kind: " +
                 "unmatched - in no proposed or confirmed match: flag without_inn, excluded_reason (without_inn, currency_not_reconciled), whether the counterparty " +
                 "has documents at all and the closest candidate document; with direction = outgoing, expenses without a counterparty document; " +
                 "without_reference - the purpose names neither a document nor a contract number (Russian and Uzbek words), with whether it is matched anyway; " +
                 "without_documents - outgoing payments to INNs with no Didox document at all: checks that documents exist and does NOT match payments with documents; " +
                 "duplicates - pairs to or from one counterparty with the same direction, currency and amount that may be a double payment (the same document in both " +
                 "purposes, the same purpose within 30 days, or dates within 3 days), with confidence and reasons; " +
                 "account_mismatches - matched payments for incoming documents sent to an account other than the sellerAccount of the document. " +
                 "inn: every kind but without_documents; direction: unmatched and without_reference; without_inn: unmatched. " +
                 "Examples: «Какие поступления не сопоставлены с документами?», «Какие расходы прошли без документа?» (unmatched); " +
                 "«Платежи без номера счёта в назначении» (without_reference); «Каким контрагентам мы платили без документов?» (without_documents); " +
                 "«Не оплатили ли мы один счёт дважды?» (duplicates); «Платили ли мы на счёт, которого нет в счёте-фактуре?» (account_mismatches)." +
                 ReconciliationText.Matching + InnHint + Common)]
    public Task<CallToolResult> GetPaymentIssues(
        [Description("unmatched, without_reference, without_documents, duplicates or account_mismatches.")] string kind,
        [Description("Period start (payment date; duplicates: date of the later payment), yyyy-MM-dd. " + Dates)] string from,
        [Description("Period end, yyyy-MM-dd.")] string to,
        [Description(ReconciliationText.OptionalInn)] string? inn = null,
        [Description("unmatched, without_reference: " + ReconciliationText.PaymentDirection)] string? direction = null,
        [Description("unmatched: payments without a counterparty INN: include (default), only or exclude.")] string without_inn = "include",
        [Description(Limit)] int? limit = null,
        [Description(CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        // Payments without documents compare totals by INN (no reconciliation), so they carry the bank and counterparty notes.
        runner.RunAsync(PaymentIssues, IsKind(kind, "without_documents") ? ToolGroup.Bank | ToolGroup.Counterparties | ToolGroup.Documents : Group, async (a, ct) =>
        {
            var k = a.Enum("kind", kind, PaymentIssueKind);
            var noInnGiven = without_inn is { } wi && !string.Equals(wi.Trim(), "include", StringComparison.OrdinalIgnoreCase) ? without_inn : null;
            switch (k)
            {
                case "without_reference": a.OnlyFor(k, ("without_inn", noInnGiven)); break;
                case "without_documents": a.OnlyFor(k, ("inn", inn), ("direction", direction), ("without_inn", noInnGiven)); break;
                case "duplicates" or "account_mismatches": a.OnlyFor(k, ("direction", direction), ("without_inn", noInnGiven)); break;
            }
            var output = k switch
            {
                "unmatched" => await UnmatchedAsync(a, from, to, direction, inn, without_inn, limit, cursor, ct),
                "without_reference" => await WithoutReferenceAsync(a, from, to, direction, inn, limit, cursor, ct),
                "without_documents" => await WithoutDocumentsAsync(a, from, to, limit, cursor, ct),
                "duplicates" => await DuplicatesAsync(a, from, to, inn, limit, cursor, ct),
                _ => await AccountMismatchesAsync(a, from, to, inn, limit, cursor, ct),
            };
            return output with { FormatKey = $"{PaymentIssues}:{k}" };
        }, cancellationToken);

    [McpServerTool(Name = MatchesTool, Title = "Reconciliation matches", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Matches of payments with documents (G7, G8) and one match in detail. kind: " +
                 "multi_document - one payment covers several documents (one_to_many) or several payments cover one document (many_to_one), with all payments, " +
                 "documents and allocations; " +
                 "amount_differences - the payments and the documents differ in total: partial payments (difference < 0) and overpayments (difference > 0, reason Overpaid); " +
                 "details - everything about one match by match_id (from another reconciliation answer): payments and documents with allocated amounts, reasons, " +
                 "confidence, status and decision, rules version. multi_document and amount_differences take the period, inn and status; details only match_id. " +
                 "Examples: «Какие платежи закрывают сразу несколько счетов?» (multi_document); «Есть ли переплаты?», «Где сумма платежа не совпадает с суммой счёта?» " +
                 "(amount_differences); «Почему этот платёж сопоставлен с этим счётом?» (details)." +
                 ReconciliationText.Matching + InnHint + Common)]
    public Task<CallToolResult> GetMatches(
        [Description("multi_document, amount_differences or details.")] string kind,
        [Description("Period start (first payment date of the match), yyyy-MM-dd; not for details. " + Dates)] string? from = null,
        [Description("Period end, yyyy-MM-dd.")] string? to = null,
        [Description(ReconciliationText.OptionalInn)] string? inn = null,
        [Description(ReconciliationText.Status)] string? status = null,
        [Description("details: match_id returned by another reconciliation answer.")] string? match_id = null,
        [Description(Limit)] int? limit = null,
        [Description(CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(MatchesTool, Group, async (a, ct) =>
        {
            var k = a.Enum("kind", kind, MatchKind);
            if (k == "details")
            {
                a.OnlyFor(k, ("from", from), ("to", to), ("inn", inn), ("status", status), ("limit", limit), ("cursor", cursor));
                return (await DetailsAsync(a, match_id, ct)) with { FormatKey = $"{MatchesTool}:{k}" };
            }
            a.OnlyFor(k, ("match_id", match_id));
            var period = a.DatePeriod("from", from, "to", to);
            var i = a.OptionalInn("inn", inn);
            var s = a.OptionalEnum("status", status, ToolEnums.MatchStatus);
            var r = k == "multi_document"
                ? await queries.GetMultiDocumentMatchesAsync(period, i, s, a.Page(limit, cursor), ct)
                : await queries.GetAmountDifferencesAsync(period, i, s, a.Page(limit, cursor), ct);
            return ToolOutputs.Page(r, Match) with { FormatKey = $"{MatchesTool}:{k}" };
        }, cancellationToken);

    [McpServerTool(Name = "get_payment_delay_stats", Title = "Days from document to payment", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("In how many days on average documents (ESF, acts) get paid: days from the document date to the payment date over matched payments of the period. " +
                 "Returns the average, minimum and maximum per counterparty and document direction, and overall figures per direction for the whole filter " +
                 "(average over all payment-document links and the average of the counterparties' averages). Covers E11 (how fast a client pays our ESF: " +
                 "direction = outgoing) and G10 (both directions; incoming = how fast we pay suppliers). Days are counted from the DOCUMENT date, not the signing date. " +
                 "Examples: «За сколько дней в среднем клиент оплачивает ЭСФ?», «Через сколько дней в среднем нам платят клиенты?», " +
                 "«Как быстро мы оплачиваем счета поставщиков?», «Mijozlar o'rtacha necha kunda to'laydi?»." +
                 ReconciliationText.Matching + InnHint + Common)]
    public Task<CallToolResult> GetPaymentDelayStats(
        [Description("Period start (payment date), yyyy-MM-dd. " + Dates)] string from,
        [Description("Period end, yyyy-MM-dd.")] string to,
        [Description(ReconciliationText.OptionalInn)] string? inn = null,
        [Description(ReconciliationText.DocumentDirection + " For E11 (clients paying us) use outgoing.")] string? direction = null,
        [Description(Limit)] int? limit = null,
        [Description(CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync("get_payment_delay_stats", Group, async (a, ct) =>
        {
            var period = a.DatePeriod("from", from, "to", to);
            var i = a.OptionalInn("inn", inn);
            var dir = a.OptionalEnum("direction", direction, ToolEnums.Owner);
            var r = await queries.GetPaymentDelayStatsAsync(period, i, dir, a.Page(limit, cursor), ct);
            var page = r.Data.Counterparties;
            return new ToolOutput(new
            {
                Counterparties = page.Items.Select(x => new
                {
                    x.Inn,
                    CounterpartyName = p.Untrusted(x.CounterpartyName),
                    x.DocumentDirection,
                    PaymentDirection = ReconciliationQueries.PaymentDirectionFor(x.DocumentDirection),
                    x.Documents,
                    PaymentDocumentLinks = x.Links,
                    x.AverageDays,
                    x.MinDays,
                    x.MaxDays,
                }).ToList(),
                Overall = r.Data.Overall.Select(x => new
                {
                    x.DocumentDirection,
                    PaymentDirection = ReconciliationQueries.PaymentDirectionFor(x.DocumentDirection),
                    x.Counterparties,
                    x.Documents,
                    PaymentDocumentLinks = x.Links,
                    x.AverageDays,
                    x.AverageOfCounterparties,
                    x.MinDays,
                    x.MaxDays,
                }).ToList(),
            }, page.Items.Count, r.Freshness, page.NextCursor, Notes:
            [
                "Days are counted from the DOCUMENT date, not the signing date: the Didox document list does not give a confirmed signing date " +
                "(Считается от даты документа, а не от даты подписания).",
                "Negative days mean the payment came before the document date (prepayment).",
                "overall covers every counterparty of the filter (not only this page): average_days weighs every payment-document link, " +
                "average_of_counterparties weighs every counterparty equally.",
            ]);
        }, cancellationToken);

    [McpServerTool(Name = "get_counterparty_balance_estimate", Title = "Counterparty balance estimate", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("ESTIMATE of what a counterparty owes us and what we owe it without 1C (E3): documents (paid types, counted statuses, UZS) up to as_of minus the payments matched to them; " +
                 "receivable = our outgoing documents - matched incoming payments, payable = incoming documents - matched outgoing payments; also unmatched payment totals and " +
                 "the number of unpaid and partially paid documents. With inn: one counterparty (E3). Without inn: every counterparty with documents, by INN " +
                 "(an extension of E3 to all counterparties, not E11; for how fast clients pay use get_payment_delay_stats). " +
                 "Examples: «Сколько нам должна Альфа по документам и оплатам?», «Какой примерный долг перед поставщиками?», «Kontragent bo'yicha qarzdorlik qancha?»." +
                 ReconciliationText.Matching + InnHint + Common)]
    public Task<CallToolResult> GetCounterpartyBalanceEstimate(
        [Description(ReconciliationText.OptionalInn + " Without it: all counterparties with documents.")] string? inn = null,
        [Description("Optional date (yyyy-MM-dd, default today): documents and payments up to this date.")] string? as_of = null,
        [Description(Limit)] int? limit = null,
        [Description(CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync("get_counterparty_balance_estimate", Group, async (a, ct) =>
        {
            var i = a.OptionalInn("inn", inn);
            var date = a.OptionalDate("as_of", as_of) ?? Today();
            a.SetPeriodEcho(new { AsOf = date });
            var r = await queries.GetBalanceEstimatesAsync(i, date, a.Page(limit, cursor), ct);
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
        }, cancellationToken);

    // ---- Kinds of payment_issues ----

    private async Task<ToolOutput> UnmatchedAsync(ToolArgs a, string from, string to, string? direction, string? inn, string without_inn, int? limit, string? cursor, CancellationToken ct)
    {
        var period = a.DatePeriod("from", from, "to", to);
        var dir = a.OptionalEnum("direction", direction, ToolEnums.PaymentDirection);
        var i = a.OptionalInn("inn", inn);
        var noInn = a.Enum("without_inn", without_inn, ToolEnums.WithoutInn);
        var filter = new PaymentFilter(period, i, dir, noInn);
        var (r, summary) = await ListSummary.FirstPageAsync((pg, c) => queries.GetUnmatchedPaymentsAsync(filter, pg, c), a.Page(limit, cursor),
            runner.Options.MaxLimit, u => new ListSummary.Item(u.Currency, u.Amount, Group: UnmatchedGroup(u)), ct);
        return ToolOutputs.Page(r, summary, u => new
        {
            u.Id,
            u.AccountId,
            AccountNumber = p.Account(u.AccountNumber),
            u.PostingDate,
            u.PaymentDirection,
            u.ExpectedDocumentDirection,
            Amount = p.Money(u.Amount, u.Currency),
            u.Inn,
            CounterpartyName = p.Untrusted(u.CounterpartyName),
            CounterpartyAccount = p.Account(u.CounterpartyAccount),
            Purpose = p.Untrusted(u.Purpose),
            u.WithoutInn,
            u.ExcludedReason,
            u.CounterpartyHasDocuments,
            NearestCandidate = Hint(u.NearestCandidate),
        }, [ReconciliationNotes.Hints]);
    }

    private async Task<ToolOutput> WithoutReferenceAsync(ToolArgs a, string from, string to, string? direction, string? inn, int? limit, string? cursor, CancellationToken ct)
    {
        var period = a.DatePeriod("from", from, "to", to);
        var dir = a.OptionalEnum("direction", direction, ToolEnums.PaymentDirection);
        var i = a.OptionalInn("inn", inn);
        var filter = new PaymentFilter(period, i, dir);
        var (r, summary) = await ListSummary.FirstPageAsync((pg, c) => queries.GetPaymentsWithoutReferenceAsync(filter, pg, c), a.Page(limit, cursor),
            runner.Options.MaxLimit, x => new ListSummary.Item(x.Currency, x.Amount), ct);
        return ToolOutputs.Page(r, summary, x => new
        {
            x.Id,
            AccountNumber = p.Account(x.AccountNumber),
            x.PostingDate,
            x.PaymentDirection,
            Amount = p.Money(x.Amount, x.Currency),
            x.Inn,
            CounterpartyName = p.Untrusted(x.CounterpartyName),
            Purpose = p.Untrusted(x.Purpose),
            x.Matched,
        }, ["The purpose is checked for document and contract numbers with a word list (Russian, Uzbek Latin and Cyrillic); unusual spellings may be missed."]);
    }

    private async Task<ToolOutput> WithoutDocumentsAsync(ToolArgs a, string from, string to, int? limit, string? cursor, CancellationToken ct)
    {
        var period = a.DatePeriod("from", from, "to", to);
        var r = await counterparties.GetPaymentsWithoutDocumentsAsync(period, a.Page(limit, cursor), ct);
        return ToolOutputs.Page(r, u => new
        {
            u.Inn,
            Name = p.Untrusted(u.Name),
            Amount = p.Money(u.Amount, u.Currency),
            u.Count,
            u.FirstDate,
            u.LastDate,
        }, [runner.Options.Notes.NotReconciliation]);
    }

    private async Task<ToolOutput> DuplicatesAsync(ToolArgs a, string from, string to, string? inn, int? limit, string? cursor, CancellationToken ct)
    {
        var period = a.DatePeriod("from", from, "to", to);
        var i = a.OptionalInn("inn", inn);
        var (r, summary) = await ListSummary.FirstPageAsync((pg, c) => queries.GetPossibleDuplicatePaymentsAsync(period, i, pg, c), a.Page(limit, cursor),
            runner.Options.MaxLimit, x => new ListSummary.Item(x.Currency, x.Amount), ct);
        return ToolOutputs.Page(r, summary, x => new
        {
            x.PaymentId,
            x.PostingDate,
            x.EarlierPaymentId,
            x.EarlierPostingDate,
            x.PaymentDirection,
            Amount = p.Money(x.Amount, x.Currency),
            x.Inn,
            CounterpartyName = p.Untrusted(x.CounterpartyName),
            Purpose = p.Untrusted(x.Purpose),
            EarlierPurpose = p.Untrusted(x.EarlierPurpose),
            x.Confidence,
            x.Reasons,
            x.PaymentMatched,
            x.EarlierPaymentMatched,
        }, ["A possible double payment is a pattern in the data, not a confirmed error; the accountant checks it."]);
    }

    private async Task<ToolOutput> AccountMismatchesAsync(ToolArgs a, string from, string to, string? inn, int? limit, string? cursor, CancellationToken ct)
    {
        var period = a.DatePeriod("from", from, "to", to);
        var i = a.OptionalInn("inn", inn);
        var (r, summary) = await ListSummary.FirstPageAsync((pg, c) => queries.GetAccountMismatchesAsync(period, i, pg, c), a.Page(limit, cursor),
            runner.Options.MaxLimit, x => new ListSummary.Item(x.Currency, x.Amount), ct);
        return ToolOutputs.Page(r, summary, x => new
        {
            x.MatchId,
            x.Status,
            x.Confidence,
            x.Inn,
            CounterpartyName = p.Untrusted(x.CounterpartyName),
            x.PaymentId,
            x.PostingDate,
            Amount = p.Money(x.Amount, x.Currency),
            PaymentAccount = p.Account(x.PaymentAccount),
            x.DocumentId,
            DocumentNumber = p.Code(x.DocumentNumber),
            x.DocumentDate,
            SellerAccount = p.Account(x.SellerAccount),
        }, ["Only documents that carry sellerAccount can be checked; account numbers are compared by their digits."]);
    }

    private async Task<ToolOutput> DetailsAsync(ToolArgs a, string? match_id, CancellationToken ct)
    {
        var id = a.RequiredGuid("match_id", match_id);
        var r = await queries.GetMatchDetailsAsync(id, ct);
        if (r.Data is not { } d)
            return new ToolOutput(null, 0, r.Freshness, Notes: ["No match with this match_id exists for the client (it may have been recalculated); call the list tool again."]);
        return new ToolOutput(new
        {
            Match = Match(d.Match),
            d.RunId,
            d.RulesVersion,
            d.RunFinishedAt,
            DecidedByKeyId = d.DecidedByKey,
        }, 1, r.Freshness);
    }

    // ---- Shared ----

    /// <summary>Whether the raw kind argument names this kind (before validation, to pick the notes of the answer).</summary>
    private static bool IsKind(string? kind, string expected) => string.Equals(kind?.Trim(), expected, StringComparison.OrdinalIgnoreCase);

    /// <summary>Why a payment is unmatched, for the summary: the exclusion reason, else whether the counterparty has documents at all.</summary>
    private static string UnmatchedGroup(UnmatchedPayment u) =>
        u.ExcludedReason ?? (u.CounterpartyHasDocuments ? "no_matching_document" : "counterparty_has_no_documents");

    private async Task<ToolOutput> DocumentsAsync(
        ToolArgs a, string from, string to, string? inn, string? direction, int? limit, string? cursor,
        Func<DocumentFilter, PageRequest?, CancellationToken, Task<AnalyticsResult<Page<ReconciledDocument>>>> query, CancellationToken ct)
    {
        var period = a.DatePeriod("from", from, "to", to);
        var i = a.OptionalInn("inn", inn);
        var dir = a.OptionalEnum("direction", direction, ToolEnums.Owner);
        var filter = new DocumentFilter(period, i, dir);
        var (r, summary) = await ListSummary.FirstPageAsync((pg, c) => query(filter, pg, c), a.Page(limit, cursor), runner.Options.MaxLimit,
            d => new ListSummary.Item(d.Currency, d.Amount, d.RemainingAmount), ct);
        return ToolOutputs.Page(r, summary, d => new
        {
            d.Id,
            Number = p.Code(d.Number),
            DocType = p.Code(d.DocType),
            d.Status,
            d.DocumentDirection,
            d.ExpectedPaymentDirection,
            d.DocumentDate,
            d.Inn,
            CounterpartyName = p.Untrusted(d.CounterpartyName),
            ContractNumber = p.Code(d.ContractNumber),
            Amount = p.Money(d.Amount, d.Currency),
            Paid = p.Money(d.PaidAmount, d.Currency),
            Remaining = p.Money(d.RemainingAmount, d.Currency),
            d.LastPaymentDate,
            PaymentState = d.State,
            Matches = d.Matches.Select(m => new { m.MatchId, m.Type, m.Status, m.Confidence, m.Reasons, Allocated = p.Money(m.AllocatedAmount, d.Currency) }).ToList(),
            NearestCandidate = Hint(d.NearestCandidate),
        }, [ReconciliationNotes.Hints]);
    }

    private object Match(MatchSummary m) => new
    {
        MatchId = m.Id,
        m.Type,
        m.Status,
        m.Confidence,
        m.Reasons,
        m.Inn,
        CounterpartyName = p.Untrusted(m.CounterpartyName),
        m.DocumentDirection,
        m.PaymentDirection,
        PaymentsTotal = p.Money(m.PaymentsTotal, m.Currency),
        DocumentsTotal = p.Money(m.DocumentsTotal, m.Currency),
        Difference = p.Money(m.Difference, m.Currency),
        m.FirstPaymentDate,
        m.LastPaymentDate,
        m.CreatedAt,
        m.DecidedAt,
        DecisionComment = p.Untrusted(m.DecisionComment),
        Payments = m.Payments.Select(x => new
        {
            x.Id,
            AccountNumber = p.Account(x.AccountNumber),
            x.PostingDate,
            x.Direction,
            Amount = p.Money(x.Amount, x.Currency),
            Allocated = p.Money(x.AllocatedAmount, x.Currency),
            CounterpartyAccount = p.Account(x.CounterpartyAccount),
            Purpose = p.Untrusted(x.Purpose),
        }).ToList(),
        Documents = m.Documents.Select(x => new
        {
            x.Id,
            Number = p.Code(x.Number),
            DocType = p.Code(x.DocType),
            x.Status,
            x.Direction,
            x.DocumentDate,
            Amount = p.Money(x.Amount, x.Currency),
            Allocated = p.Money(x.AllocatedAmount, x.Currency),
            ContractNumber = p.Code(x.ContractNumber),
            SellerAccount = p.Account(x.SellerAccount),
        }).ToList(),
    };

    private object? Hint(CandidateHint? h) => h is null ? null : new
    {
        h.Kind,
        h.Id,
        h.Confidence,
        h.Reasons,
        DocumentNumber = p.Code(h.DocumentNumber),
        h.Date,
        Amount = h.Amount is { } amount && h.Currency is { } c ? p.Money(amount, c) : null,
    };

    private DateOnly Today() => DateOnly.FromDateTime(time.GetUtcNow().ToOffset(TimeSpan.FromHours(5)).DateTime);
}

internal static class ReconciliationNotes
{
    public const string Hints =
        "nearest_candidate is a hint below the automatic threshold (Reconciliation:AutoMatchThreshold), not a match; ambiguous candidates are never matched automatically.";
}

/// <summary>decide_match: changes only Synect's own reconciliation data (never a source); scope review.</summary>
[McpServerToolType]
public sealed class ReviewTools(ToolRunner runner, ReconciliationReviewService review, McpCaller caller, ReconciliationQueries queries)
{
    public const string DecideMatch = "decide_match";

    private static readonly IReadOnlyDictionary<string, bool> Decisions = new Dictionary<string, bool> { ["confirm"] = true, ["reject"] = false };

    [McpServerTool(Name = DecideMatch, Title = "Confirm or reject a match", ReadOnly = false, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Records the accountant's decision on a match (by match_id), with an optional comment: decision = confirm or reject. A proposed match can be " +
                 "confirmed or rejected, and an earlier decision can be changed. Changes only Synect's reconciliation data, never Didox, the bank or 1C. " +
                 "A confirmed match is never changed or removed by recalculation; rejected payment-document pairs are not proposed again while the match stays " +
                 "rejected; every decision is kept in the decision history. Requires the review scope; call it only when the user explicitly asks to confirm " +
                 "or reject this match. Examples: «Подтверди это сопоставление», «Да, этот платёж оплачивает счёт СФ-101» (confirm); " +
                 "«Отклони это сопоставление, это другой платёж», «Я ошибся, отмени подтверждение» (reject)." + Common)]
    public Task<CallToolResult> Decide(
        [Description("confirm or reject.")] string decision,
        [Description("match_id returned by a reconciliation answer.")] string match_id,
        [Description("Optional comment of the accountant (at most 1000 characters).")] string? comment = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(DecideMatch, ToolGroup.Reconciliation, async (a, ct) =>
        {
            var confirm = a.Enum("decision", decision, Decisions);
            var id = a.RequiredGuid("match_id", match_id);
            var text = a.OptionalComment("comment", comment, ReconciliationMatch.MaxCommentLength);
            var result = confirm
                ? await review.ConfirmAsync(id, caller.ApiKeyId, text, ct)
                : await review.RejectAsync(id, caller.ApiKeyId, text, ct);
            if (result.Outcome == ReviewOutcome.NotFound)
                throw new ToolArgumentException("No match with this match_id exists for the client. Take match_id from a reconciliation tool.");
            if (result.Outcome == ReviewOutcome.Conflict)
                throw new ToolArgumentException("The match cannot be confirmed: its payments or documents are already fully used by other confirmed matches (" +
                    string.Join(", ", result.ConflictingMatches!) + "). Reject one of them first if the user wants this match instead.");
            var changed = result.Outcome != ReviewOutcome.Unchanged;
            caller.AuditDetails = JsonSerializer.Serialize(new
            {
                match_id = id,
                decision = confirm ? "confirm" : "reject",
                previous_status = result.PreviousStatus?.ToString(),
                new_status = result.Status?.ToString(),
                changed,
                decision_id = result.DecisionId,
            });
            var freshness = (await queries.GetMatchDetailsAsync(id, ct)).Freshness;
            return new ToolOutput(new
            {
                MatchId = id,
                Result = result.Outcome,
                result.Status,
                result.PreviousStatus,
                result.DecidedAt,
            }, 1, freshness, Notes:
            [
                !changed ? "The match already had this status; nothing changed."
                    : result.PreviousStatus == MatchStatus.Proposed ? $"The match is now {result.Status.ToString()!.ToLowerInvariant()}."
                    : $"The decision changed from {result.PreviousStatus.ToString()!.ToLowerInvariant()} to {result.Status.ToString()!.ToLowerInvariant()}; " +
                      "the counterparty was recalculated, and the earlier decision stays in the decision history.",
                "Only Synect's reconciliation data changed; no source system (Didox, bank, 1C) was contacted.",
            ]);
        }, cancellationToken);
}
