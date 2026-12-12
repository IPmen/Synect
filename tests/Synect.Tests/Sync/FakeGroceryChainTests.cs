using Synect.Infrastructure.Adapters.Fake;

namespace Synect.Tests.Sync;

/// <summary>
/// The money of the demo grocery chain (FakeGroceryChain): every supplier invoice is paid once after its terms on a
/// weekday, except the planted unpaid ones (every fourth of the overdue supplier) and the planted double payment; the
/// takings come in every day; the same seed and day always give the same operations.
/// </summary>
public class FakeGroceryChainTests
{
    private static readonly DateOnly From = new(2026, 6, 1);
    private static readonly DateOnly To = new(2026, 11, 6);

    private static IEnumerable<DateOnly> Days(DateOnly from, DateOnly to)
    {
        for (var d = from; d <= to; d = d.AddDays(1)) yield return d;
    }

    [Fact]
    public void Invoices_are_paid_once_after_their_terms_except_the_planted_unpaid_and_double_payments()
    {
        var invoices = Days(From.AddDays(-30), To).SelectMany(d => FakeGroceryChain.InvoicesOn(77, d)).ToList();
        var ops = Days(From.AddDays(-30), To.AddDays(40)).SelectMany(d => FakeGroceryChain.BankOperations(77, d)).ToList();
        var paid = ops.Where(o => o.Dir == 2 && o.Purpose!.Contains(" № ")).GroupBy(o => o.Purpose!).ToDictionary(g => g.Key, g => g.Count());
        var checkedInvoices = invoices.Where(i => i.Date >= From).ToList();
        Assert.True(checkedInvoices.Count > 300);
        foreach (var i in checkedInvoices)
        {
            var times = paid.Where(p => p.Key.Contains($"№ {i.Number} от {i.Date:dd.MM.yyyy}")).Sum(p => p.Value);
            Assert.Equal(i.Unpaid ? 0 : i.PaidTwice ? 2 : 1, times);
        }
        Assert.Contains(checkedInvoices, i => i.Unpaid && i.Supplier == FakeGroceryChain.OverdueSupplier);
        Assert.Contains(checkedInvoices, i => i.PaidTwice);
        // Payments to suppliers, salaries and taxes only on weekdays; the takings every day.
        Assert.All(ops.Where(o => o.Dir == 2), o => Assert.DoesNotContain(o.Day.DayOfWeek, new[] { DayOfWeek.Saturday, DayOfWeek.Sunday }));
        Assert.All(Days(From, To), d => Assert.Contains(FakeGroceryChain.BankOperations(77, d), o => o.Inn == FakeGroceryChain.ProcessingTin));
    }

    [Fact]
    public void The_owner_takes_the_profit_every_month_so_the_balance_stays_like_a_shop_chains()
    {
        var balance = FakeBankDataSource.StartBalance("000");
        var dividends = 0;
        foreach (var d in Days(FakeBankDataSource.HistoryStart, To))
        {
            if (d >= new DateOnly(2025, 1, 1)) Assert.InRange(balance, 0, 1_500_000_000_00L);
            if (FakeGroceryChain.Dividend(d, balance) is { } dividend)
            {
                Assert.InRange(d.Day, 15, 17);
                dividends++;
                balance -= dividend.Amount;
            }
            balance += FakeGroceryChain.BankOperations(77, d).Sum(o => o.Dir == 1 ? o.Amount : -o.Amount);
        }
        Assert.True(dividends > 30);
    }

    [Fact]
    public void The_chain_earns_more_than_it_spends_and_the_holiday_rush_shows_in_the_takings()
    {
        var ops = Days(From, To).SelectMany(d => FakeGroceryChain.BankOperations(77, d)).ToList();
        var incoming = ops.Where(o => o.Dir == 1).Sum(o => o.Amount);
        var outgoing = ops.Where(o => o.Dir == 2).Sum(o => o.Amount);
        Assert.InRange((double)outgoing / incoming, 0.75, 0.97);
        // The rush before Independence Day (1 September) against an ordinary week day a fortnight earlier.
        Assert.True(FakeGroceryChain.Revenue(77, new DateOnly(2026, 8, 31)) > FakeGroceryChain.Revenue(77, new DateOnly(2026, 8, 17)) * 1.2);
        Assert.Equal(FakeGroceryChain.BankOperations(77, To).Select(o => (o.Amount, o.Purpose)), FakeGroceryChain.BankOperations(77, To).Select(o => (o.Amount, o.Purpose)));
        Assert.All(FakeGroceryChain.Documents(77, From, To), d => Assert.Equal(0, d.Owner));
    }
}
