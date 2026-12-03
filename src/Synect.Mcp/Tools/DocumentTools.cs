using System.ComponentModel;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Synect.Application.Analytics;
using Synect.Mcp.Responses;
using static Synect.Mcp.Tools.ToolText;

namespace Synect.Mcp.Tools;

/// <summary>
/// Block V: Didox documents. Two tools: search_documents (lists of documents: search, awaiting a signature, rejected,
/// largest) and document_totals (counts by status, VAT). One analytics method per kind.
/// </summary>
[McpServerToolType]
public sealed class DocumentTools(ToolRunner runner, Presenter p, DocumentsAnalytics analytics, IOptions<AnalyticsOptions> analyticsOptions)
{
    private const ToolGroup Group = ToolGroup.Documents;

    public const string Search = "search_documents";
    public const string Totals = "document_totals";

    /// <summary>Kinds of search_documents.</summary>
    public static readonly string[] SearchKinds = ["search", "awaiting_our_signature", "awaiting_partner_signature", "rejected", "largest"];

    /// <summary>Kinds of document_totals.</summary>
    public static readonly string[] TotalsKinds = ["vat", "counts"];

    private static readonly IReadOnlyDictionary<string, string> SearchKind = SearchKinds.ToDictionary(k => k, k => k);
    private static readonly IReadOnlyDictionary<string, string> TotalsKind = TotalsKinds.ToDictionary(k => k, k => k);

    [McpServerTool(Name = Search, Title = "Didox documents", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Lists Didox documents (V1, V2, V4, V5, V6). kind: " +
                 "search (default) - by number (exact or prefix), counterparty INN, contract number, type, status, direction and period, all optional, newest first; " +
                 "awaiting_our_signature - incoming documents waiting for our signature (status 2), oldest first with age in days; " +
                 "awaiting_partner_signature - outgoing documents waiting for the partner's signature (status 1), oldest first with age in days; " +
                 "rejected - rejected in the period (status 4) with the rejection comment; " +
                 "largest - the largest documents of the period (counted statuses) by total sum, optionally incoming or outgoing. " +
                 "awaiting_* take only limit and cursor; rejected takes the period; largest the period and owner. " +
                 "Examples: «Найди счёт-фактуру INV-002», «Документы по договору C-1» (search); «Какие документы нам нужно подписать?» (awaiting_our_signature); " +
                 "«Кто не подписал наши акты?» (awaiting_partner_signature); «Какие документы отклонили в октябре и почему?» (rejected); " +
                 "«Самые крупные счета-фактуры за квартал» (largest)." + InnHint + Common)]
    public Task<CallToolResult> SearchDocuments(
        [Description("search (default), awaiting_our_signature, awaiting_partner_signature, rejected or largest.")] string? kind = null,
        [Description("search: document number, exact or prefix.")] string? number = null,
        [Description("search: counterparty INN, 9 or 14 digits.")] string? inn = null,
        [Description("search: contract number, exact or prefix.")] string? contract_number = null,
        [Description("search: Didox document type code, e.g. 002 (invoice).")] string? doc_type = null,
        [Description("search: Didox status code: 0 draft, 1 awaiting partner signature, 2 awaiting our signature, 3 signed, 4 rejected, 8 signed by agent.")] string? status = null,
        [Description("search, largest: incoming or outgoing.")] string? owner = null,
        [Description("Period start, yyyy-MM-dd (required for rejected and largest; optional for search, with 'to'). " + Dates)] string? from = null,
        [Description("Period end, yyyy-MM-dd.")] string? to = null,
        [Description(DateBasisText)] string date_basis = "document_date",
        [Description(Limit)] int? limit = null,
        [Description(CursorText)] string? cursor = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(Search, Group, async (a, ct) =>
        {
            var k = a.Enum("kind", kind ?? "search", SearchKind);
            var basisGiven = date_basis is { } db && !string.Equals(db.Trim(), "document_date", StringComparison.OrdinalIgnoreCase) ? date_basis : null;
            switch (k)
            {
                case "awaiting_our_signature" or "awaiting_partner_signature":
                {
                    a.OnlyFor(k, ("number", number), ("inn", inn), ("contract_number", contract_number), ("doc_type", doc_type), ("status", status),
                        ("owner", owner), ("from", from), ("to", to), ("date_basis", basisGiven));
                    var ours = k == "awaiting_our_signature";
                    var (r, summary) = await ListSummary.FirstPageAsync(
                        (pg, c) => ours ? analytics.GetAwaitingOurSignatureAsync(pg, c) : analytics.GetAwaitingPartnerSignatureAsync(pg, c),
                        a.Page(limit, cursor), runner.Options.MaxLimit, d => new ListSummary.Item(d.Currency, d.TotalSum), ct);
                    return ToolOutputs.Page(r, summary, p.Document) with { FormatKey = $"{Search}:{k}" };
                }
                case "rejected":
                {
                    a.OnlyFor(k, ("number", number), ("inn", inn), ("contract_number", contract_number), ("doc_type", doc_type), ("status", status), ("owner", owner));
                    var period = a.DatePeriod("from", from, "to", to);
                    var basis = a.Enum("date_basis", date_basis, ToolEnums.DateBasis);
                    var (r, summary) = await ListSummary.FirstPageAsync((pg, c) => analytics.GetRejectedAsync(period, basis, pg, c), a.Page(limit, cursor), runner.Options.MaxLimit,
                        d => new ListSummary.Item(d.Currency, d.TotalSum), ct);
                    return ToolOutputs.Page(r, summary, p.Document) with { FormatKey = $"{Search}:{k}" };
                }
                case "largest":
                {
                    a.OnlyFor(k, ("number", number), ("inn", inn), ("contract_number", contract_number), ("doc_type", doc_type), ("status", status));
                    var period = a.DatePeriod("from", from, "to", to);
                    var basis = a.Enum("date_basis", date_basis, ToolEnums.DateBasis);
                    var o = a.OptionalEnum("owner", owner, ToolEnums.Owner);
                    var r = await analytics.GetLargestAsync(period, basis, o, a.Page(limit, cursor), ct);
                    return ToolOutputs.Page(r, p.Document) with { FormatKey = $"{Search}:{k}" };
                }
                default:
                {
                    var filter = new DocumentSearch(
                        Number: a.OptionalText("number", number),
                        CounterpartyInn: a.OptionalInn("inn", inn),
                        ContractNumber: a.OptionalText("contract_number", contract_number),
                        DocType: a.OptionalCode("doc_type", doc_type),
                        Status: a.OptionalCode("status", status),
                        Owner: a.OptionalEnum("owner", owner, ToolEnums.Owner),
                        Period: a.OptionalPeriod("from", from, "to", to),
                        Basis: a.Enum("date_basis", date_basis, ToolEnums.DateBasis));
                    var r = await analytics.SearchAsync(filter, a.Page(limit, cursor), ct);
                    return ToolOutputs.Page(r, p.Document) with { FormatKey = $"{Search}:{k}" };
                }
            }
        }, cancellationToken);

    [McpServerTool(Name = Totals, Title = "Didox document totals and VAT", ReadOnly = true, Destructive = false, Idempotent = true, OpenWorld = false)]
    [Description("Totals of Didox documents for a period (V3, V7). kind: " +
                 "vat - VAT and totals of incoming (purchase) and outgoing (sales) documents over counted statuses, signed (statuses 3 and 8) apart from " +
                 "awaiting a signature, with the outgoing minus incoming difference; " +
                 "counts - number and total sum of documents by status, document type and direction (all statuses). " +
                 "Examples: «Какой НДС к зачёту за октябрь?», «Сколько НДС в неподписанных документах?» (vat); " +
                 "«Сколько документов мы выставили в октябре?», «Сколько документов в каждом статусе?» (counts)." + Common)]
    public Task<CallToolResult> DocumentTotals(
        [Description("vat or counts.")] string kind,
        [Description("Period start, yyyy-MM-dd. " + Dates)] string from,
        [Description("Period end, yyyy-MM-dd.")] string to,
        [Description(DateBasisText)] string date_basis = "document_date",
        [Description("counts: " + Limit)] int? limit = null,
        CancellationToken cancellationToken = default) =>
        runner.RunAsync(Totals, Group, async (a, ct) =>
        {
            var k = a.Enum("kind", kind, TotalsKind);
            var period = a.DatePeriod("from", from, "to", to);
            var basis = a.Enum("date_basis", date_basis, ToolEnums.DateBasis);
            if (k == "counts")
            {
                var rows = a.Limit(limit);
                var counts = await analytics.GetCountsAsync(period, basis, ct);
                var currency = analyticsOptions.Value.Edo.Currency;
                return ToolOutputs.List(counts.Data, rows, counts.Freshness, c => new
                {
                    c.Owner,
                    c.Status,
                    c.StatusName,
                    DocType = p.Code(c.DocType),
                    c.Count,
                    Total = p.Money(c.TotalSum, currency),
                }) with { FormatKey = $"{Totals}:{k}" };
            }
            a.OnlyFor(k, ("limit", limit));
            return (await VatAsync(period, basis, ct)) with { FormatKey = $"{Totals}:{k}" };
        }, cancellationToken);

    private async Task<ToolOutput> VatAsync(DatePeriod period, DateBasis basis, CancellationToken ct)
    {
        var r = await analytics.GetVatReportAsync(period, basis, ct);
        object Sum(IEnumerable<VatStatusLine> lines, string currency)
        {
            var l = lines.ToList();
            return new
            {
                Count = l.Sum(x => x.Count),
                Total = p.Money(l.Sum(x => x.TotalSum), currency),
                Vat = p.Money(l.Sum(x => x.TotalVatSum), currency),
                WithoutVat = p.Money(l.Sum(x => x.TotalDeliverySum), currency),
            };
        }
        var byOwner = r.Data.Totals.Select(t =>
        {
            var lines = r.Data.ByStatus.Where(l => l.Owner == t.Owner).ToList();
            return new
            {
                t.Owner,
                CountedTotal = new
                {
                    t.Count,
                    Total = p.Money(t.TotalSum, t.Currency),
                    Vat = p.Money(t.TotalVatSum, t.Currency),
                    WithoutVat = p.Money(t.TotalDeliverySum, t.Currency),
                },
                Signed = Sum(lines.Where(l => l.Group == VatStatusGroup.Signed), t.Currency),
                AwaitingSignature = Sum(lines.Where(l => l.Group == VatStatusGroup.AwaitingSignature), t.Currency),
                ByStatus = lines.Select(l => new
                {
                    l.Status,
                    l.StatusName,
                    l.Group,
                    CountedInTotal = l.IsCounted,
                    l.Count,
                    Total = p.Money(l.TotalSum, l.Currency),
                    Vat = p.Money(l.TotalVatSum, l.Currency),
                    WithoutVat = p.Money(l.TotalDeliverySum, l.Currency),
                }).ToList(),
            };
        }).ToList();
        // Outgoing minus incoming VAT per currency, computed here so that the model never subtracts by itself.
        long VatOf(Synect.Domain.Edo.EdoDocumentOwner owner, string currency, VatStatusGroup? group) => group is { } g
            ? r.Data.ByStatus.Where(l => l.Owner == owner && l.Currency == currency && l.Group == g).Sum(l => l.TotalVatSum)
            : r.Data.Totals.Where(t => t.Owner == owner && t.Currency == currency).Sum(t => t.TotalVatSum);
        var vatDifference = r.Data.Totals.Select(t => t.Currency).Distinct().Order(StringComparer.Ordinal).Select(c => new
        {
            Currency = c,
            CountedTotal = p.Money(VatOf(Synect.Domain.Edo.EdoDocumentOwner.Outgoing, c, null) - VatOf(Synect.Domain.Edo.EdoDocumentOwner.Incoming, c, null), c),
            Signed = p.Money(VatOf(Synect.Domain.Edo.EdoDocumentOwner.Outgoing, c, VatStatusGroup.Signed) - VatOf(Synect.Domain.Edo.EdoDocumentOwner.Incoming, c, VatStatusGroup.Signed), c),
            AwaitingSignature = p.Money(VatOf(Synect.Domain.Edo.EdoDocumentOwner.Outgoing, c, VatStatusGroup.AwaitingSignature) - VatOf(Synect.Domain.Edo.EdoDocumentOwner.Incoming, c, VatStatusGroup.AwaitingSignature), c),
        }).ToList();
        return new ToolOutput(new { ByOwner = byOwner, VatDifferenceOutgoingMinusIncoming = vatDifference, r.Data.CountedStatuses }, r.Data.ByStatus.Count, r.Freshness, Notes:
        [
            "signed = statuses 3 and 8; awaiting_signature = statuses 1, 2, 6 and 60. Only signed documents are final for VAT; documents awaiting a signature may still be rejected.",
            "incoming = documents received from suppliers (purchase VAT); outgoing = documents issued to customers (sales VAT).",
        ]);
    }
}
