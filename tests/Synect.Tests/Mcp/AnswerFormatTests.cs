using System.Text.Json;
using Synect.Mcp.Hosting;
using Synect.Mcp.Responses;

namespace Synect.Tests.Mcp;

/// <summary>The answer standard: every tool has a presentation hint, and the hint is consistent with the data it labels.</summary>
public class AnswerFormatTests
{
    /// <summary>The tools named by AnswerFormats.ByTool ("tool" or "tool:kind").</summary>
    public static List<string> CoreTools() => AnswerFormats.ByTool.Keys.Select(k => k.Split(':')[0]).Distinct().Order().ToList();

    [Fact]
    public void Every_tool_has_a_presentation_hint_and_no_hint_is_left_over()
    {
        Assert.Equal(McpToolTests.AllTools.Order(), CoreTools());
        // A merged tool has a presentation for every kind and none for the tool alone.
        foreach (var (tool, kinds) in new[]
                 {
                     ("search_documents", Synect.Mcp.Tools.DocumentTools.SearchKinds), ("document_totals", Synect.Mcp.Tools.DocumentTools.TotalsKinds),
                     ("document_payment_status", Synect.Mcp.Tools.ReconciliationTools.PaymentStatusKinds),
                     ("bank_balances", Synect.Mcp.Tools.MoneyTools.BalanceKinds),
                     ("counterparty", Synect.Mcp.Tools.CounterpartyTools.CounterpartyKinds), ("top_counterparties", Synect.Mcp.Tools.CounterpartyTools.TopKinds),
                     ("counterparty_changes", Synect.Mcp.Tools.CounterpartyTools.ChangeKinds),
                     ("get_1c_balances", Synect.Mcp.Tools.AccountingTools.BalanceKinds), ("compare_with_1c", Synect.Mcp.Tools.AccountingTools.CompareKinds),
                     ("get_1c_goods", Synect.Mcp.Tools.CatalogTools.GoodsKinds), ("attention", Synect.Mcp.Tools.AttentionTools.Kinds), ("organizations_overview", Synect.Mcp.Tools.PortfolioTools.Kinds), ("bank_operations", Synect.Mcp.Tools.MoneyTools.OperationKinds),
                     ("payment_issues", Synect.Mcp.Tools.ReconciliationTools.PaymentIssueKinds), ("matches", Synect.Mcp.Tools.ReconciliationTools.MatchKinds),
                 })
        {
            Assert.False(AnswerFormats.ByTool.ContainsKey(tool));
            Assert.Equal(kinds.Select(k => $"{tool}:{k}").Order(), AnswerFormats.ByTool.Keys.Where(k => k.StartsWith(tool + ":", StringComparison.Ordinal)).Order());
        }
    }

    [Fact]
    public void Lists_show_a_few_rows_first_and_whole_answers_have_no_row_limit()
    {
        foreach (var (tool, f) in AnswerFormats.ByTool)
        {
            var isList = f.View is AnswerView.Table or AnswerView.Documents or AnswerView.Issues or AnswerView.Comparison;
            Assert.True(isList == f.ShowRows is not null, tool);
            Assert.True((f.View == AnswerView.Chart) == f.Chart is not null, tool);
            if (f.View == AnswerView.Issues) Assert.Equal(AnswerFormats.IssueRows, f.ShowRows);
        }
    }

    [Theory]
    // Findings of rules are never presented as facts.
    [InlineData("payment_issues:unmatched", "possible_discrepancy")]
    [InlineData("payment_issues:duplicates", "possible_discrepancy")]
    [InlineData("compare_with_1c:bank", "possible_discrepancy")]
    [InlineData("attention:items", "possible_discrepancy")]
    [InlineData("document_payment_status:paid", "possible_match")]
    [InlineData("matches:details", "possible_match")]
    // Debt by bank and Didox is an estimate; debt by 1C is the accounting figure.
    [InlineData("counterparty:balance_estimate", "estimate")]
    [InlineData("get_1c_balances:settlements", "fact")]
    [InlineData("bank_balances:current", "fact")]
    public void Basis_tells_facts_from_estimates_and_findings(string tool, string basis)
    {
        var block = Serialize(AnswerFormats.Block(tool, 1, false));
        Assert.Equal(basis, block.GetProperty("basis").GetString());
    }

    [Fact]
    public void More_on_request_only_when_the_answer_has_more_rows_than_shown()
    {
        Assert.False(Serialize(AnswerFormats.Block("payment_issues:unmatched", 5, false)).GetProperty("more_on_request").GetBoolean());
        Assert.True(Serialize(AnswerFormats.Block("payment_issues:unmatched", 6, false)).GetProperty("more_on_request").GetBoolean());
        Assert.True(Serialize(AnswerFormats.Block("bank_operations:largest", 3, true)).GetProperty("more_on_request").GetBoolean());
        // A figure is shown whole.
        var kpi = Serialize(AnswerFormats.Block("bank_balances:current", 40, false));
        Assert.Equal("kpi", kpi.GetProperty("view").GetString());
        Assert.False(kpi.GetProperty("more_on_request").GetBoolean());
        Assert.Equal(JsonValueKind.Null, kpi.GetProperty("show_rows").ValueKind);
        Assert.Null(AnswerFormats.Block("no_such_tool", 1, false));
    }

    [Fact]
    public void Chart_answers_name_the_chart_kind()
    {
        Assert.Equal("line", Serialize(AnswerFormats.Block("bank_balances:history", 30, false)).GetProperty("chart").GetString());
        Assert.Equal("bar", Serialize(AnswerFormats.Block("get_cash_flow", 5, false)).GetProperty("chart").GetString());
    }

    [Fact]
    public void Every_answer_carries_its_instruction_because_clients_may_drop_the_server_instructions()
    {
        var cash = Serialize(AnswerFormats.Block("get_cash_flow", 5, false)).GetProperty("how").GetString()!;
        Assert.Contains("came in, what went out and the net", cash);
        Assert.Contains("never with a line about looking up", cash);
        var issues = Serialize(AnswerFormats.Block("payment_issues:unmatched", 50, true)).GetProperty("how").GetString()!;
        Assert.Contains("'summary'", issues);
        Assert.Contains("Offer the rest in one line", issues);
        Assert.Contains("possible discrepancy", issues);
        Assert.DoesNotContain("Offer the rest", Serialize(AnswerFormats.Block("payment_issues:unmatched", 3, false)).GetProperty("how").GetString());
    }

    [Fact]
    public void Server_instructions_carry_the_answer_standard()
    {
        var s = McpServiceCollection.AnswerStandard;
        foreach (var part in new[]
                 {
                     "never to the job title", "no preamble", "100-150 words", "'presentation' block", "more_on_request",
                     "possible_discrepancy", "period and the currency", "Можно проверить:", "never tell the user to pay",
                 })
            Assert.Contains(part, s);
    }

    [Fact]
    public void Server_instructions_fit_what_clients_keep_and_start_with_the_safety_rules()
    {
        var s = McpServiceCollection.ServerInstructions;
        // Claude Code cuts server instructions at about 4 000 characters: everything must fit, the most important first.
        Assert.True(s.Length <= McpServiceCollection.InstructionsMaxLength, $"{s.Length} characters");
        Assert.True(s.IndexOf("SECURITY", StringComparison.Ordinal) < s.IndexOf("ANSWER STANDARD", StringComparison.Ordinal));
        foreach (var part in new[] { "never choose yourself", "untrusted_text", "never added", "find_counterparties first", "attention (kind = summary)", "review scope" })
            Assert.Contains(part, s);
    }

    private static JsonElement Serialize(object? block) => JsonSerializer.SerializeToElement(block, ToolJson.Options);
}
