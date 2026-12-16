using Synect.Infrastructure.Adapters.Fake;

namespace Synect.Tests.Sync;

/// <summary>
/// The stories of the accountant's demo clients (FakeAccountingDemo) hold for any seeding day: believable balances, every
/// invoice paid once except the planted ones, and no planted mistake on top of another.
/// </summary>
public class FakeAccountingDemoTests(ITestOutputHelper output)
{
    private static IEnumerable<DateOnly> Anchors()
    {
        for (var d = new DateOnly(2026, 11, 5); d <= new DateOnly(2027, 2, 28); d = d.AddDays(1)) yield return FakeAccountingDemo.AnchorFor(d);
    }

    private static IEnumerable<FakeBankOperation> Operations(FakeAccountingDemo.Story s, DateOnly to)
    {
        for (var d = s.Start; d <= to; d = d.AddDays(1))
            foreach (var o in s.OperationsOn(d)) yield return o;
    }

    [Fact]
    public void Balances_stay_positive_and_believable_on_every_day()
    {
        var problems = new List<string>();
        foreach (var company in FakeAccountingDemo.Companies)
            foreach (var anchor in Anchors())
            {
                var s = FakeAccountingDemo.Of(company.Seed, anchor);
                long balance = s.StartBalance, min = long.MaxValue, max = 0;
                for (var d = s.Start; d <= anchor.AddDays(30); d = d.AddDays(1))
                {
                    balance += s.OperationsOn(d).Sum(o => o.Dir == 1 ? o.Amount : -o.Amount);
                    min = Math.Min(min, balance);
                    max = Math.Max(max, balance);
                }
                if (anchor.Day == 16) output.WriteLine($"{company.Seed} {anchor}: {min / 100_000_000.0:F1}..{max / 100_000_000.0:F1} mln");
                if (min < 2_000_000_00 || max > 1_500_000_000_00) problems.Add($"{company.Seed} {anchor}: {min / 100_000_000.0:F1}..{max / 100_000_000.0:F1} mln");
            }
        Assert.True(problems.Count == 0, $"{problems.Count}: " + string.Join("\n", problems.Take(60)));
    }

    [Fact]
    public void Every_signed_document_is_paid_once_except_the_planted_ones()
    {
        foreach (var company in FakeAccountingDemo.Companies)
            foreach (var anchor in Anchors().Where(a => a.Day is 5 or 16 or 28))
            {
                var s = FakeAccountingDemo.Of(company.Seed, anchor);
                var paid = Operations(s, anchor.AddDays(60)).Where(o => o.Purpose!.Contains(" № ")).GroupBy(o => o.Purpose!).ToDictionary(g => g.Key, g => g.Count());
                var unpaid = s.UnpaidByDebtor.Concat(s.AwaitingOurSignature).Concat(s.AwaitingPartnerSignature).Concat(s.PaidTogether)
                    .Append(s.UnpaidAct).Append(s.Rejected?.Id).ToHashSet();
                foreach (var d in s.Documents.Where(d => d.Date <= anchor))
                {
                    var times = paid.Where(p => p.Key.Contains($"№ {d.Number} от {d.Date:dd.MM.yyyy}")).Sum(p => p.Value);
                    if (d.Party.Name.Contains("CHORSU") && times == 0) continue; // paid without a number
                    Assert.Equal(unpaid.Contains(d.Id) ? 0 : d.Id == s.PaidTwice ? 2 : 1, times);
                }
            }
    }

    [Fact]
    public void Planted_mistakes_never_overlap_whatever_day_the_demo_is_seeded()
    {
        var problems = new List<string>();
        foreach (var company in FakeAccountingDemo.Companies)
            foreach (var anchor in Anchors())
            {
                FakeAccountingDemo.Story s;
                try { s = FakeAccountingDemo.Of(company.Seed, anchor); }
                catch (Exception e) { problems.Add($"{company.Seed} {anchor}: {e.Message}"); continue; }
                // A document has at most one story; the payments wrong in the books are not those of the planted documents.
                var documents = s.UnpaidByDebtor.Concat(s.AwaitingOurSignature).Concat(s.AwaitingPartnerSignature).Concat(s.PaidTogether).Concat(s.DocumentsMissingIn1C)
                    .Concat(new[] { s.PaidTwice, s.PaidToOtherAccount, s.PaidInPart, s.Overpaid, s.UnpaidAct, s.Rejected?.Id, s.DocumentWithoutVatIn1C, s.DocumentNotPosted }.OfType<string>()).ToList();
                foreach (var g in documents.GroupBy(x => x).Where(g => g.Count() > 1)) problems.Add($"{company.Seed} {anchor}: {g.Key} {s.Get(g.Key).Party.Name} planted twice");
                var payments = s.PaymentsMissingIn1C.Concat(new[] { s.PaymentNotPosted, s.PaymentWithSwappedDigits?.Purpose }.OfType<string>()).ToList();
                if (payments.Distinct().Count() != payments.Count) problems.Add($"{company.Seed} {anchor}: a payment planted twice");
                if (s.PaymentWithSwappedDigits is { } x && x.Bank == x.Books) problems.Add($"{company.Seed} {anchor}: nothing swapped");
                // What the demo shows has happened by the seeding day.
                foreach (var id in new[] { s.PaidTwice, s.PaidToOtherAccount, s.PaidInPart, s.Overpaid }.Concat(s.PaidTogether.TakeLast(1)).OfType<string>())
                {
                    var number = $"№ {s.Get(id).Number}";
                    if (Operations(s, anchor).Count(o => o.Purpose!.Contains(number + " ") || o.Purpose!.Contains(number + ",")) != (id == s.PaidTwice ? 2 : 1))
                        problems.Add($"{company.Seed} {anchor}: {number} not paid yet");
                }
            }
        Assert.True(problems.Count == 0, $"{problems.Count}: " + string.Join("\n", problems.Take(60)));
    }
}
