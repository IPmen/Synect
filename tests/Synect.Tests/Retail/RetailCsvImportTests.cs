using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Synect.Application.Retail;
using Synect.Application.Retail.Csv;
using Synect.Domain.Retail;
using Synect.Tests.Infrastructure;

namespace Synect.Tests.Retail;

/// <summary>
/// The retail file import (docs/retail/csv-import.md): errors per file and line with nothing written, refusal of personal
/// data columns, sums converted to tiyin, unknown columns as warnings, --skip-invalid, the delimiter, and a repeated import
/// that changes nothing.
/// </summary>
public sealed class RetailCsvImportTests : IAsyncLifetime
{
    private TestHost _host = null!;
    private Guid _tenant, _connection;

    public async ValueTask InitializeAsync()
    {
        _host = await TestHost.CreateSqliteAsync();
        _tenant = await _host.CreateTenantAsync("Retail CSV");
        _connection = (await _host.InTenantAsync(_tenant, sp => sp.GetRequiredService<RetailConnectionService>()
            .CreateConnectionAsync(RetailSources.CsvImport, "CSV", true, "test", CancellationToken.None))).ConnectionId;
    }

    public ValueTask DisposeAsync() => _host.DisposeAsync();

    private static Dictionary<string, string> Files() => new()
    {
        [RetailCsvImporter.Branches] = "code,name,address\nA1,Аптека 1,\"ул. Навои, 5\"\n",
        [RetailCsvImporter.Items] = "source_id,name,form,dosage,barcodes,pack_qty\ni1,Парацетамол,табл.,500 мг,4780000000011;4780000000028,10\ni2,Ибупрофен,,,,\n",
        [RetailCsvImporter.Prices] = "branch_code,item_source_id,price,valid_from\nA1,i1,12500.50,2026-11-01\n",
        [RetailCsvImporter.Stock] = "branch_code,item_source_id,quantity,cost,currency\nA1,i1,12.375,1000.005,UZS\nA1,i2,3,,\n",
        [RetailCsvImporter.Documents] = "source_id,branch_code,sold_at,doc_kind,total\nd1,A1,2026-11-06T10:15:00,sale,25001.00\nr1,A1,2026-11-06T11:00:00+05:00,return,12500.50\n",
        [RetailCsvImporter.Lines] = "source_line_id,document_source_id,item_source_id,quantity,price,amount\nl1,d1,i1,2,12500.50,25001.00\nl2,r1,i1,1,12500.50,12500.50\n",
    };

    private Task<RetailCsvReport> ImportAsync(IReadOnlyDictionary<string, string> files, RetailCsvOptions? options = null) =>
        _host.InTenantAsync(_tenant, sp => sp.GetRequiredService<RetailCsvImporter>().ImportAsync(_connection, files, options ?? new RetailCsvOptions(), CancellationToken.None));

    [Fact]
    public async Task Valid_files_are_written_with_sums_in_tiyin_and_a_repeat_changes_nothing()
    {
        var report = await ImportAsync(Files());

        Assert.Empty(report.Errors);
        var write = Assert.IsType<RetailWriteResult>(report.Write);
        Assert.True(write.IsComplete, string.Join("; ", write.Rejected));
        Assert.Equal(1_250_050, await _host.QueryAsync(_tenant, db => db.RetailPrices.Select(p => p.PriceMinor).SingleAsync()));
        Assert.Equal(100_001, await _host.QueryAsync(_tenant, db => db.RetailStock.Where(s => s.CostMinor != null).Select(s => s.CostMinor).SingleAsync()));
        Assert.Equal(12.375m, (await _host.QueryAsync(_tenant, db => db.RetailStock.ToListAsync())).Max(s => s.Quantity));
        var docs = await _host.QueryAsync(_tenant, db => db.RetailSaleDocuments.OrderBy(d => d.SourceId).ToListAsync());
        Assert.Equal([2_500_100, -1_250_050], docs.Select(d => d.TotalMinor));
        // No offset: Tashkent time; the business day is the Tashkent date.
        Assert.Equal(new DateTimeOffset(2026, 11, 6, 5, 15, 0, TimeSpan.Zero), docs[0].SoldAt);
        Assert.Equal(new DateOnly(2026, 11, 6), docs[0].SaleDate);
        var item = await _host.QueryAsync(_tenant, db => db.RetailItems.SingleAsync(i => i.SourceId == "i1"));
        Assert.Equal(["4780000000011", "4780000000028"], item.Barcodes);
        Assert.Equal("paratsetamol tab 500mg n10", item.SearchKey);
        Assert.Equal("tab", item.FormNorm);
        Assert.Equal("500mg", item.DosageNorm);
        Assert.Equal("ул. Навои, 5", await _host.QueryAsync(_tenant, db => db.RetailBranches.Select(b => b.Address).SingleAsync()));

        // An hour later (stock without as_of gets the import time): still nothing changes.
        _host.Time.Advance(TimeSpan.FromHours(1));
        var again = await ImportAsync(Files());
        Assert.Equal(0, again.Write!.Changed);
        Assert.Empty(again.Write.AffectedDays);
    }

    [Fact]
    public async Task Row_errors_name_the_file_and_line_and_nothing_is_written()
    {
        var files = Files();
        files[RetailCsvImporter.Prices] = "branch_code,item_source_id,price\nA1,i1,12 500\nA1,,100\n";
        files[RetailCsvImporter.Lines] += "l3,nope,i1,1,1,1\n";
        files[RetailCsvImporter.Documents] += "d9,A1,2026-11-06T10:15:00,refund,1\nd10,A1,2026-10-01T10:00:00,sale,1\n";

        var report = await ImportAsync(files);

        Assert.Null(report.Write);
        Assert.Contains(report.Errors, e => e is { File: RetailCsvImporter.Prices, Line: 2 } && e.Reason.Contains("not an amount", StringComparison.Ordinal));
        Assert.Contains(report.Errors, e => e is { File: RetailCsvImporter.Prices, Line: 3 } && e.Reason.Contains("item_source_id is required", StringComparison.Ordinal));
        Assert.Contains(report.Errors, e => e is { File: RetailCsvImporter.Lines, Line: 4 } && e.Reason.Contains("'nope'", StringComparison.Ordinal));
        Assert.Contains(report.Errors, e => e is { File: RetailCsvImporter.Documents, Line: 4 } && e.Reason.Contains("not sale, return or storno", StringComparison.Ordinal));
        Assert.Contains(report.Errors, e => e is { File: RetailCsvImporter.Documents, Line: 5 } && e.Reason.Contains("outside the sales window", StringComparison.Ordinal));
        Assert.Equal(0, await _host.CountAsync(_tenant, db => db.RetailItems));
        Assert.Equal(0, await _host.CountAsync(_tenant, db => db.SyncRuns));

        // --skip-invalid writes the valid rows; the load is incomplete.
        var skipped = await ImportAsync(files, new RetailCsvOptions { SkipInvalid = true });
        Assert.NotNull(skipped.Write);
        Assert.False(skipped.Write.IsComplete);
        Assert.Contains(skipped.Write.Rejected, r => r.Reason == RetailReasons.SkippedBeforeWrite);
        Assert.Equal(2, await _host.CountAsync(_tenant, db => db.RetailItems));
    }

    [Theory]
    [InlineData("customer_phone")]
    [InlineData("patient")]
    [InlineData("ФИО")]
    [InlineData("card_number")]
    [InlineData("doctor_name")]
    [InlineData("рецепт")]
    [InlineData("passport")]
    public async Task A_personal_data_column_refuses_the_whole_import(string column)
    {
        var files = Files();
        files[RetailCsvImporter.Documents] = $"source_id,branch_code,sold_at,doc_kind,total,{column}\nd1,A1,2026-11-06T10:15:00,sale,25001.00,x\n";

        var report = await ImportAsync(files, new RetailCsvOptions { SkipInvalid = true });

        Assert.True(report.RefusedPersonalData);
        Assert.Null(report.Write);
        Assert.Contains(report.Errors, e => e.File == RetailCsvImporter.Documents && e.Reason.Contains("personal data", StringComparison.Ordinal));
        Assert.Equal(0, await _host.CountAsync(_tenant, db => db.RetailBranches));
    }

    [Fact]
    public void Ordinary_columns_are_not_taken_for_personal_data()
    {
        foreach (var header in RetailCsvImporter.Columns.Values.SelectMany(c => c).Select(c => c.TrimEnd('*')))
            Assert.False(PersonalData.Looks(header), header);
    }

    [Fact]
    public async Task Unknown_columns_are_warnings_and_the_delimiter_is_a_parameter()
    {
        var files = Files().ToDictionary(f => f.Key, f => f.Value.Replace("\"ул. Навои, 5\"", "ул. Навои 5", StringComparison.Ordinal).Replace(',', ';'));
        files[RetailCsvImporter.Items] = "source_id;name;shelf\ni1;Парацетамол;3\ni2;Ибупрофен;4\n";

        var report = await ImportAsync(files, new RetailCsvOptions { Delimiter = ';' });

        Assert.Empty(report.Errors);
        Assert.Contains(report.Warnings, w => w is { File: RetailCsvImporter.Items, Line: 1 } && w.Reason.Contains("'shelf'", StringComparison.Ordinal));
        Assert.True(report.Write!.IsComplete, string.Join("; ", report.Write.Rejected));
    }

    /// <summary>
    /// A receipt at 02:00 in Tashkent is 21:00 UTC of the previous day. The business day is the sale_date of the file, else the
    /// date in the pharmacy's time zone (branches.csv, else retail_branches, else Asia/Tashkent); never the UTC date.
    /// </summary>
    [Fact]
    public async Task A_receipt_at_two_in_the_night_counts_to_the_business_day_of_the_file_or_of_the_pharmacy()
    {
        var files = Files();
        files[RetailCsvImporter.Branches] = "code,name,timezone\nA1,Аптека 1,\nM1,Аптека в Москве,Europe/Moscow\n";
        files[RetailCsvImporter.Documents] =
            "source_id,branch_code,sold_at,doc_kind,total,sale_date\n" +
            "n1,A1,2026-11-06T02:00:00,sale,10.00,2026-11-06\n" +   // the file names the day
            "n2,A1,2026-11-06T02:00:00,sale,20.00,\n" +             // Tashkent date of the local time
            "n3,A1,2026-11-05T21:00:00Z,sale,30.00,\n" +           // the same moment given in UTC
            "n4,M1,2026-11-06T02:00:00,sale,40.00,\n" +             // Moscow local time
            "n5,A1,2026-11-06T02:00:00,sale,50.00,2026-11-05\n";    // a night shift counted to the day it opened
        files[RetailCsvImporter.Lines] = "source_line_id,document_source_id,item_source_id,quantity,price,amount\n" +
            string.Join("", new[] { ("n1", 10), ("n2", 20), ("n3", 30), ("n4", 40), ("n5", 50) }.Select(x => $"{x.Item1}l,{x.Item1},i1,1,{x.Item2}.00,{x.Item2}.00\n"));

        var report = await ImportAsync(files, new RetailCsvOptions { SalesWindowDays = 3 });

        Assert.Empty(report.Errors);
        Assert.True(report.Write!.IsComplete, string.Join("; ", report.Write.Rejected));
        var docs = await _host.QueryAsync(_tenant, db => db.RetailSaleDocuments.ToDictionaryAsync(d => d.SourceId));
        var nov6 = new DateOnly(2026, 11, 6);
        Assert.Equal(nov6, docs["n1"].SaleDate);
        Assert.Equal(nov6, docs["n2"].SaleDate);
        Assert.Equal(nov6, docs["n3"].SaleDate);
        Assert.Equal(nov6, docs["n4"].SaleDate);
        Assert.Equal(nov6.AddDays(-1), docs["n5"].SaleDate);
        Assert.Equal(new DateTimeOffset(2026, 11, 5, 21, 0, 0, TimeSpan.Zero), docs["n2"].SoldAt);
        Assert.Equal(new DateTimeOffset(2026, 11, 5, 23, 0, 0, TimeSpan.Zero), docs["n4"].SoldAt);

        var daily = await _host.QueryAsync(_tenant, db => db.RetailSalesDailyBranch.Join(db.RetailBranches, d => d.BranchId, b => b.Id, (d, b) => new { b.Code, d.SaleDate, d.RevenueMinor }).ToListAsync());
        Assert.Equal(60_00, daily.Single(d => d.Code == "A1" && d.SaleDate == nov6).RevenueMinor);
        Assert.Equal(50_00, daily.Single(d => d.Code == "A1" && d.SaleDate == nov6.AddDays(-1)).RevenueMinor);
        Assert.Equal(40_00, daily.Single(d => d.Code == "M1" && d.SaleDate == nov6).RevenueMinor);
        Assert.Equal("Europe/Moscow", await _host.QueryAsync(_tenant, db => db.RetailBranches.Where(b => b.Code == "M1").Select(b => b.Timezone).SingleAsync()));

        // A wrong time zone is a row error.
        files[RetailCsvImporter.Branches] = "code,name,timezone\nA1,Аптека 1,Mars/Base\n";
        Assert.Contains((await ImportAsync(files)).Errors, e => e is { File: RetailCsvImporter.Branches, Line: 2 } && e.Reason.Contains("Mars/Base", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Stock_batches_come_with_their_series_and_expiry_date_and_a_wrong_date_is_a_row_error()
    {
        var files = Files();
        files[RetailCsvImporter.Stock] = "branch_code,item_source_id,quantity,series,expiry_date\nA1,i1,8,P-1,2027-03-31\nA1,i1,4.375,P-2,2027-09-30\nA1,i2,3,,\n";
        var report = await ImportAsync(files);
        Assert.Empty(report.Errors);
        Assert.True(Assert.IsType<RetailWriteResult>(report.Write).IsComplete);
        var stock = await _host.QueryAsync(_tenant, db => db.RetailStock.OrderBy(s => s.Series).Select(s => new { s.Series, s.Quantity, s.ExpiryDate }).ToListAsync());
        Assert.Equal([":3:", "P-1:8:2027-03-31", "P-2:4.375:2027-09-30"], stock.Select(s => $"{s.Series}:{s.Quantity:0.###}:{s.ExpiryDate:yyyy-MM-dd}"));

        files[RetailCsvImporter.Stock] = "branch_code,item_source_id,quantity,series,expiry_date\nA1,i1,8,P-1,31.03.2027\n";
        Assert.Contains((await ImportAsync(files)).Errors, e => e is { File: RetailCsvImporter.Stock, Line: 2 } && e.Reason.Contains("expiry_date", StringComparison.Ordinal));
    }
}
