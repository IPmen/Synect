using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Synect.Tests.Infrastructure;
using Synect.Tests.Mcp;
using Synect.Tests.Postgres;

namespace Synect.Tests.Safety;

/// <summary>
/// Snapshots of the answers of EVERY MCP tool and every kind of a merged tool (McpToolTests.Cases) on the deterministic seed data
/// (McpFixture: tenant A of AnalyticsFixture), called with McpToolTests.ValidArgs through the real Streamable HTTP host with a
/// read-only key. The writing tools (request_data_refresh, decide_match, update_attention_item) answer
/// with the scope refusal and change nothing. Purpose: a safety net before the retail module and the module registry are
/// added (docs/retail-module-design-2026-11-28.md): any change of an existing answer shows up as a snapshot diff.
///
/// Volatile values are normalized: GUIDs become &lt;guid-N&gt; in order of first appearance within one answer, and the API runs
/// on a fixed clock (the clock of the seed data). Snapshots live next to this file (Snapshots/tools/{case}.json; a case is a tool or "tool.kind").
/// A missing snapshot is written and the test fails once ("review and commit"); SYNECT_UPDATE_SNAPSHOTS=1 rewrites all.
/// </summary>
public class ToolSnapshotTests(McpFixture f) : IClassFixture<McpFixture>
{
    private static readonly Regex Guids = new("[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}", RegexOptions.Compiled);

    private static readonly JsonSerializerOptions Pretty = new()
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static bool Update => Environment.GetEnvironmentVariable("SYNECT_UPDATE_SNAPSHOTS") == "1";

    private static string SnapshotDirectory([CallerFilePath] string path = "") =>
        Path.Combine(Path.GetDirectoryName(path)!, "Snapshots", "tools");

    private WebApplicationFactory<Program> FixedClockApi()
    {
        var clock = new TestTimeProvider(f.Host.Time.Now);
        return f.CreateApi(services =>
        {
            services.RemoveAll<TimeProvider>();
            services.AddSingleton<TimeProvider>(clock);
        });
    }

    [Fact]
    public async Task Every_tool_has_a_snapshot_and_no_snapshot_is_left_without_a_tool()
    {
        Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);
        await using var client = await f.ClientAsync(f.KeyA);
        var listed = (await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken)).Select(t => t.Name).Order().ToList();

        Assert.Equal(McpToolTests.AllTools.Order(), listed);
        var snapshots = Directory.Exists(SnapshotDirectory())
            ? Directory.GetFiles(SnapshotDirectory(), "*.json").Select(p => Path.GetFileNameWithoutExtension(p)!).Order(StringComparer.Ordinal).ToList()
            : [];
        Assert.Equal(McpToolTests.Cases().Select(c => c.Case).Order(StringComparer.Ordinal), snapshots);
    }

    [Fact]
    public async Task Answers_of_every_tool_match_their_snapshots()
    {
        Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);
        var api = FixedClockApi();
        await using var client = await f.ClientAsync(f.KeyA, api);
        Directory.CreateDirectory(SnapshotDirectory());

        var written = new List<string>();
        var changed = new List<string>();
        foreach (var (tool, name, validArgs) in McpToolTests.Cases().OrderBy(c => c.Case, StringComparer.Ordinal))
        {
            var args = ArgOverrides.TryGetValue(tool, out var custom) ? custom : validArgs;
            var (body, _) = await McpFixture.CallAsync(client, name, args);
            var actual = Normalize(body);
            var path = Path.Combine(SnapshotDirectory(), tool + ".json");
            if (Update || !File.Exists(path))
            {
                await File.WriteAllTextAsync(path, actual, new UTF8Encoding(false), TestContext.Current.CancellationToken);
                written.Add(tool);
                continue;
            }
            var expected = (await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken)).ReplaceLineEndings("\n");
            if (expected != actual)
            {
                await File.WriteAllTextAsync(path + ".received", actual, new UTF8Encoding(false), TestContext.Current.CancellationToken);
                changed.Add(tool);
            }
        }

        Assert.True(changed.Count == 0,
            $"Answers changed for {changed.Count} tool(s): {string.Join(", ", changed)}. Compare Snapshots/tools/<tool>.json with <tool>.json.received; " +
            "if the change is intended, run with SYNECT_UPDATE_SNAPSHOTS=1 and commit.");
        Assert.True(Update || written.Count == 0,
            $"Snapshots written for {written.Count} tool(s): {string.Join(", ", written)}. Review them and commit, then run again.");
    }

    /// <summary>
    /// Tools whose rows with equal sort keys (two bank payments of the same day) are ordered by the generated row id
    /// (UUIDv7, different in every test database): their arrays are compared as sets. The order is stable within one database,
    /// but not reproducible across databases (noted in the design report, section 11).
    /// </summary>
    private static readonly HashSet<string> TiesOrderedByGeneratedId =
    [
        "compare_bank_with_1c", "payment_issues:unmatched",
        // Rows of different accounts on the same day: ordered by the account id.
        "check_balance_integrity", "bank_balances:history", "get_counterparty_payments", "bank_operations:day",
    ];

    /// <summary>
    /// Arguments that differ from McpToolTests.ValidArgs: bank_balances (kind history) pages 93 rows (3 accounts x 31 days) with the
    /// default limit of 50, and which rows land on the first page depends on the account id order; one page holds them all.
    /// </summary>
    private static readonly Dictionary<string, object?> ArgOverrides = new()
    {
        ["bank_balances.history"] = new { kind = "history", from = "2026-10-01", to = "2026-10-31", limit = 200 },
    };

    /// <summary>Test connection names end with a random suffix (TestHost.CreateConnectionAsync: "... (fake) 1a2b3c").</summary>
    private static readonly Regex FakeConnectionSuffix = new(@"\(fake\) [0-9a-f]{6}\b", RegexOptions.Compiled);

    /// <summary>
    /// Indented JSON with GUIDs replaced by &lt;guid-N&gt; (first appearance order), random test connection suffixes and opaque
    /// cursors masked (a cursor encodes a row id; only null versus present is kept), and \n line endings.
    /// </summary>
    public static string Normalize(JsonElement body)
    {
        var tool = body.TryGetProperty("tool", out var t) ? t.GetString() ?? "" : "";
        // A kind of a merged tool is named "tool:kind".
        if (body.TryGetProperty("request", out var req) && req.ValueKind == JsonValueKind.Object && req.TryGetProperty("kind", out var kind))
            tool = $"{tool}:{kind.GetString()}";
        var node = JsonNode.Parse(FakeConnectionSuffix.Replace(body.GetRawText(), "(fake) <suffix>"))!;
        MaskCursors(node);
        if (TiesOrderedByGeneratedId.Contains(tool)) SortObjectArrays(node);

        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var text = Guids.Replace(node.ToJsonString(Pretty), m =>
        {
            if (!map.TryGetValue(m.Value, out var name)) map[m.Value] = name = $"<guid-{map.Count + 1}>";
            return name;
        });
        return text.ReplaceLineEndings("\n") + "\n";
    }

    private static void MaskCursors(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (name, value) in o.ToList())
                {
                    if (name.EndsWith("cursor", StringComparison.Ordinal) && value is JsonValue v && v.TryGetValue<string>(out _))
                        o[name] = "<cursor>";
                    else MaskCursors(value);
                }
                break;
            case JsonArray a:
                foreach (var item in a) MaskCursors(item);
                break;
        }
    }

    private static void SortObjectArrays(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                foreach (var (_, value) in o.ToList()) SortObjectArrays(value);
                break;
            case JsonArray a:
                foreach (var item in a) SortObjectArrays(item);
                if (a.Count > 1 && a.All(i => i is JsonObject))
                {
                    var sorted = a.Select(i => i!.DeepClone()).OrderBy(i => Guids.Replace(i.ToJsonString(), "<guid>"), StringComparer.Ordinal).ToList();
                    a.Clear();
                    foreach (var item in sorted) a.Add(item);
                }
                break;
        }
    }
}
