using Microsoft.Extensions.DependencyInjection;
using Synect.Application.Modules;
using Synect.Domain.Sync;
using Synect.Mcp.Modules;

namespace Synect.Tests.Modules;

/// <summary>
/// Guard of the connection kinds: every AdapterKind is either an accounting kind (ConnectionKinds.AccountingKinds, listed
/// explicitly) or belongs to exactly one of the modules built into the Api (SynectModules.BuiltIn). A new kind that is
/// neither fails here: its connections would otherwise be nobody's (or the accountant's by mistake).
/// </summary>
public class ConnectionKindGuardTests
{
    [Fact]
    public void Every_adapter_kind_is_accounting_or_belongs_to_exactly_one_built_in_module()
    {
        var catalog = new ModuleCatalog(SynectModules.BuiltIn());
        var problems = new List<string>();
        foreach (var kind in Enum.GetValues<AdapterKind>())
        {
            var owners = SynectModules.BuiltIn().Where(m => m.AdapterKinds.Contains(kind)).Select(m => m.Code).ToList();
            var accounting = ConnectionKinds.IsAccounting(kind);
            if (accounting && owners.Count > 0) problems.Add($"{kind}: accounting and owned by {string.Join(", ", owners)}");
            if (!accounting && owners.Count != 1) problems.Add($"{kind}: not accounting, owned by {owners.Count} modules (must be exactly one)");
            if (!accounting && catalog.ModuleFor(kind) != owners.SingleOrDefault()) problems.Add($"{kind}: the catalog disagrees");
        }
        Assert.True(problems.Count == 0, string.Join("\n", problems));
    }

    [Fact]
    public void The_accounting_kinds_are_the_bank_didox_1c_and_bank_statement_files()
    {
        Assert.Equal([AdapterKind.Bank, AdapterKind.Edo, AdapterKind.Accounting1C, AdapterKind.File], ConnectionKinds.AccountingKinds);
        Assert.False(ConnectionKinds.IsAccounting((AdapterKind)99));
    }

    [Fact]
    public void A_kind_cannot_belong_to_two_modules_and_a_module_cannot_claim_an_accounting_kind()
    {
        var future = (AdapterKind)99;
        Assert.Equal("a_kind", new ModuleCatalog([new KindModule("a_kind", future)]).ModuleFor(future));
        Assert.Contains("belongs to modules", Assert.Throws<InvalidOperationException>(() =>
            new ModuleCatalog([new KindModule("a_kind", future), new KindModule("b_kind", future)])).Message, StringComparison.Ordinal);
        Assert.Contains("accounting kind", Assert.Throws<InvalidOperationException>(() =>
            new ModuleCatalog([new KindModule("bank_kind", AdapterKind.Bank)])).Message, StringComparison.Ordinal);
    }

    private sealed class KindModule(string code, AdapterKind kind) : ISynectModule
    {
        public string Code => code;
        public IReadOnlyList<Type> ToolTypes => [];
        public IReadOnlyDictionary<string, string> ToolScopes => new Dictionary<string, string>();
        public IReadOnlyList<AdapterKind> AdapterKinds => [kind];
        public void ConfigureServices(IServiceCollection services) { }
    }
}
