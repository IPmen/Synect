using System.Text.RegularExpressions;
using Synect.Mcp.Modules;
using Synect.Mcp.Modules.Retail;
using Synect.Mcp.Responses;
using Synect.Tests.Mcp;
using Synect.Tests.Postgres;

namespace Synect.Tests.Retail;

/// <summary>
/// The retail tools in the model's view: every one has a presentation (from the module, AnswerFormats.ByTool untouched),
/// and the pharmacy owner's questions of docs/tool-selection-eval.md (rows R…) name tools that exist for a key with the module
/// and whose descriptions have Russian, Uzbek Latin and Uzbek Cyrillic examples.
/// </summary>
public sealed class RetailToolSelectionEvalTests(RetailSalesFixture f) : IClassFixture<RetailSalesFixture>
{
    private static readonly Dictionary<string, object> Calls = new()
    {
        ["retail_find_items"] = new { query = "парацетамол" },
        ["retail_prices"] = new { item = "парацетамол" },
        ["retail_sales_summary"] = new { from = "2026-11-01", to = "2026-11-06" },
        ["retail_top_items"] = new { from = "2026-11-01", to = "2026-11-06" },
        ["retail_item_sales"] = new { item = "парацетамол", from = "2026-11-01", to = "2026-11-06" },
        ["retail_compare_branches"] = new { from = "2026-11-01", to = "2026-11-06" },
        ["retail_returns"] = new { from = "2026-11-01", to = "2026-11-06" },
        ["retail_stock"] = new { },
        ["retail_stale_stock"] = new { },
        ["retail_stock_cover"] = new { },
        ["retail_expiring_stock"] = new { },
        ["retail_purchase_prices"] = new { from = "2026-05-01", to = "2026-11-06" },
        ["retail_basket"] = new { from = "2026-11-01", to = "2026-11-06" },
        ["retail_holiday_sales"] = new { from = "2026-10-01", to = "2026-11-06" },
    };

    [Fact]
    public async Task Every_retail_tool_has_a_presentation_from_its_module()
    {
        Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);
        var tools = new RetailMcpModule().ToolTypes.SelectMany(ModuleCatalog.ToolNames).Order().ToList();
        Assert.Equal(Calls.Keys.Order(), tools);
        Assert.Equal(Synect.Tests.Mcp.AnswerFormatTests.CoreTools().Count, AnswerFormats.ByTool.Keys.Select(k => k.Split(':')[0]).Distinct().Count());
        foreach (var tool in tools)
        {
            Assert.DoesNotContain(tool, AnswerFormats.ByTool.Keys);
            var body = await f.CallAsync(tool, Calls[tool]);
            var presentation = body.GetProperty("presentation");
            Assert.Equal(AnswerFormats.For(tool)!.View.ToString().ToLowerInvariant(), presentation.GetProperty("view").GetString());
            Assert.False(string.IsNullOrEmpty(presentation.GetProperty("how").GetString()));
        }
        Assert.Contains("по данным кассы за N дней", AnswerFormats.For("retail_stale_stock")!.Hint, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Pharmacy_owner_questions_name_existing_tools_with_russian_and_uzbek_examples()
    {
        Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);
        var root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Synect.slnx"))) root = Path.GetDirectoryName(root) ?? throw new InvalidOperationException("Repository root not found.");
        var rows = File.ReadAllLines(Path.Combine(root, "docs", "tool-selection-eval.md")).Where(l => Regex.IsMatch(l, @"^\| R\d+ \|")).ToList();
        Assert.Equal(15, rows.Count);
        var expected = rows.SelectMany(r => Regex.Matches(r.Split('|')[4], "`([a-z_]+)`").Select(m => m.Groups[1].Value)).Distinct().ToList();
        Assert.Equal(11, expected.Count);
        Assert.Superset(new HashSet<string> { "ru", "uz-Latn", "uz-Cyrl", "mix" }, rows.Select(r => r.Split('|')[3].Trim()).ToHashSet());

        await using var client = await f.Inner.ClientAsync(f.Inner.Api, f.Key.Key);
        var tools = (await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken)).ToDictionary(t => t.Name, t => t.Description ?? "");
        foreach (var tool in expected)
        {
            Assert.True(tools.TryGetValue(tool, out var description), $"{tool} is not listed for a key with the module");
            var examples = Regex.Matches(description, "«([^»]+)»").Select(m => m.Groups[1].Value).ToList();
            Assert.True(examples.Any(IsRussian), $"{tool}: no Russian example");
            Assert.True(examples.Any(IsUzbekCyrillic), $"{tool}: no Uzbek Cyrillic example");
            Assert.True(examples.Any(IsUzbekLatin), $"{tool}: no Uzbek Latin example");
        }
    }

    [Fact]
    public async Task The_pharmacy_rules_are_in_the_retail_tool_descriptions_only_and_not_in_the_server_instructions()
    {
        Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);
        await using var client = await f.Inner.ClientAsync(f.Inner.Api, f.Key.Key);
        var tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        var retail = tools.Where(t => t.Name.StartsWith("retail_", StringComparison.Ordinal)).ToList();
        Assert.Equal(14, retail.Count);
        Assert.All(retail, t => Assert.Contains(RetailText.Rules, t.Description, StringComparison.Ordinal));
        // Every core tool but get_1c_goods, which the retail module supersedes (its goods are in retail_*).
        Assert.Equal(Synect.Tests.Mcp.McpToolTests.AllTools.Length - 1, tools.Count - retail.Count);
        Assert.DoesNotContain(tools, t => t.Name == "get_1c_goods");
        Assert.All(tools.Except(retail), t => Assert.DoesNotContain("retail_freshness", t.Description ?? "", StringComparison.Ordinal));
        // The shared server instructions name no pharmacy rule and no retail tool.
        var instructions = client.ServerInstructions ?? "";
        Assert.DoesNotContain("retail", instructions, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Аптек", instructions, StringComparison.OrdinalIgnoreCase);
    }

    // The same language markers as the 40-question test (McpAccountTests).
    private static bool HasCyrillic(string s) => s.Any(c => c is >= 'Ѐ' and <= 'ӿ');

    private static bool IsUzbekCyrillic(string s) => s.IndexOfAny(['ў', 'қ', 'ғ', 'ҳ', 'Ў', 'Қ', 'Ғ', 'Ҳ']) >= 0;

    private static bool IsRussian(string s) => HasCyrillic(s) && !IsUzbekCyrillic(s);

    private static bool IsUzbekLatin(string s) =>
        !HasCyrillic(s) && (s.IndexOfAny(['\'', 'ʻ', 'ʼ', '‘', '’', '`']) >= 0 || s.Contains('q', StringComparison.OrdinalIgnoreCase)
                            || Regex.IsMatch(s, "(lar|ni|da|dagi|mi)\\b"));
}
