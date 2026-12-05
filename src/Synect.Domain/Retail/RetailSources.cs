namespace Synect.Domain.Retail;

/// <summary>
/// Source codes of retail connections (<see cref="Sync.AdapterKind.Retail"/>). The core never branches on them; they only name
/// where the data of a connection comes from. <see cref="Fom"/> is reserved for the future FOM loader: a connection with it
/// cannot be created yet.
/// </summary>
public static class RetailSources
{
    /// <summary>Files imported by hand (docs/retail/csv-import.md).</summary>
    public const string CsvImport = "csv_import";

    /// <summary>Demo data of a pharmacy chain (no generator yet).</summary>
    public const string DemoPharmacy = "demo_pharmacy";

    /// <summary>Demo data of a grocery shop (no generator yet).</summary>
    public const string DemoGrocery = "demo_grocery";

    /// <summary>
    /// The 1C catalog of the organization (goods, warehouses, stock, prices) put into the retail model by
    /// Application.Retail.OneCRetailProjection; no receipts.
    /// </summary>
    public const string OneC = "1c_catalog";

    /// <summary>FOM pharmacy software; reserved (no loader yet).</summary>
    public const string Fom = "fom";

    /// <summary>Codes a retail connection may be created with now.</summary>
    public static readonly IReadOnlyList<string> Usable = [CsvImport, DemoPharmacy, DemoGrocery, OneC];

    /// <summary>Known but not usable yet.</summary>
    public static readonly IReadOnlyList<string> Reserved = [Fom];
}
