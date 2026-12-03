using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Synect.Tests.Postgres;

namespace Synect.Tests.Retail;

/// <summary>
/// Snapshots of the answers of the 11 retail tools on the sales chain of <see cref="RetailSalesFixture"/> (fixed clock), in
/// Snapshots/retail/{tool}.json next to this file. Ids are replaced by "id-1", "id-2"… in order of appearance, so that a
/// snapshot depends on the answer, not on the generated UUIDs. A missing snapshot is written and the test fails once (review
/// it); a different answer writes {tool}.received.json and fails.
/// </summary>
public sealed partial class RetailSnapshotTests(RetailSalesFixture f) : IClassFixture<RetailSalesFixture>
{
    private static readonly object Period = new { from = "2026-11-01", to = "2026-11-06" };

    public static TheoryData<string, string> Calls => new()
    {
        { "retail_find_items", """{"query":"парацетамол"}""" },
        { "retail_prices", """{"item":"парацетамол"}""" },
        { "retail_sales_summary", """{"from":"2026-11-01","to":"2026-11-06","group_by":"day","compare_to":"previous_period"}""" },
        { "retail_top_items", """{"from":"2026-11-01","to":"2026-11-06","metric":"revenue"}""" },
        { "retail_item_sales", """{"item":"парацетамол","from":"2026-11-01","to":"2026-11-06","granularity":"day"}""" },
        { "retail_compare_branches", """{"from":"2026-11-01","to":"2026-11-06","metric":"revenue"}""" },
        { "retail_returns", """{"from":"2026-11-01","to":"2026-11-06","group_by":"item"}""" },
        { "retail_stock", """{}""" },
        { "retail_stale_stock", """{"days_without_sales":2}""" },
        { "retail_stock_cover", """{"window_days":7}""" },
        { "retail_expiring_stock", """{"within_days":30}""" },
    };

    private static string Directory([CallerFilePath] string path = "") => Path.Combine(Path.GetDirectoryName(path)!, "Snapshots", "retail");

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task The_answer_matches_its_snapshot(string tool, string args)
    {
        Assert.SkipUnless(f.Available, PostgresFixture.SkipReason);
        var body = await f.CallAsync(tool, JsonSerializer.Deserialize<Dictionary<string, object>>(args)!);
        var actual = Normalize(body);
        var file = Path.Combine(Directory(), tool + ".json");
        var received = Path.Combine(Directory(), tool + ".received.json");
        if (!File.Exists(file))
        {
            System.IO.Directory.CreateDirectory(Directory());
            await File.WriteAllTextAsync(file, actual);
            Assert.Fail($"Snapshot {tool}.json was created; review it and run again.");
        }
        var expected = (await File.ReadAllTextAsync(file)).Replace("\r\n", "\n", StringComparison.Ordinal);
        if (expected != actual)
        {
            await File.WriteAllTextAsync(received, actual);
            Assert.Fail($"The answer of {tool} differs from Snapshots/retail/{tool}.json; see {tool}.received.json.");
        }
        if (File.Exists(received)) File.Delete(received);
    }

    /// <summary>Indented JSON with every UUID replaced by id-N in order of appearance.</summary>
    private static string Normalize(JsonElement body)
    {
        var text = JsonNode.Parse(body.GetRawText())!.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        text = UuidPattern().Replace(text, m => ids.TryGetValue(m.Value, out var id) ? id : ids[m.Value] = $"id-{ids.Count + 1}");
        return text.Replace("\r\n", "\n", StringComparison.Ordinal) + "\n";
    }

    [GeneratedRegex("[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}", RegexOptions.IgnoreCase)]
    private static partial Regex UuidPattern();
}
