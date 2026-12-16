using System.Globalization;
using System.Text;

namespace Synect.Infrastructure.Adapters.Fake;

/// <summary>
/// The presenter's script of the accountant's demo in Russian: what to ask and the right answer, computed from the stories
/// (not from the tools), so it can be compared with what the model says. Depends on the seeding day and on the day of the show.
/// </summary>
public static class AccountingDemoScript
{
    private static readonly string[] MonthNames = ["январь", "февраль", "март", "апрель", "май", "июнь", "июль", "август", "сентябрь", "октябрь", "ноябрь", "декабрь"];

    private static string M(long minor)
    {
        var s = (Math.Abs(minor) / 100).ToString("#,0", CultureInfo.InvariantCulture).Replace(',', ' ');
        return (minor < 0 ? "−" : "") + s;
    }

    private static string D(DateOnly d) => d.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture);

    private static string Short(FakeAccountingDemo.Party p) => p.Name["OOO ".Length..].Trim('"');

    private static string Doc(FakeAccountingDemo.Document d) => $"{(d.Act ? "акт" : "ЭСФ")} № {d.Number} от {D(d.Date)}, {Short(d.Party)}, {M(d.Total)}";

    /// <param name="anchor">The day the demo was seeded for.</param>
    /// <param name="today">The day of the show (the last day loaded).</param>
    public static string Write(DateOnly anchor, DateOnly today)
    {
        var s = FakeAccountingDemo.Of(FakeAccountingDemo.MainSeed, anchor);
        var month = $"{MonthNames[s.ClosingMonth.Month - 1]}";
        var t = new StringBuilder();
        void L(string line = "") => t.Append(line).Append('\n');
        void Q(string question, params string[] answers)
        {
            L($"**«{question}»**");
            L();
            foreach (var a in answers) L("- " + a);
            L();
        }

        L($"# Показ Synect бухгалтеру: вопросы и верные ответы на {D(today)}");
        L();
        L($"Пять вымышленных компаний, закрываем {month} {s.ClosingMonth.Year}. Суммы в сумах. Ответ модели может быть сформулирован иначе, но цифры должны совпасть.");
        L();
        L("## 1. Все клиенты сразу (для бухгалтерской фирмы)");
        L();
        Q("Что срочного по всем клиентам?",
            "Tez Yuk Trans: банк не обновляется, вход отклонён, пароль истёк. Это самое срочное.",
            "Oltin Qadam Savdo: возможная двойная оплата и оплата на чужой счёт.",
            $"Toza Non Savdo: возможная двойная оплата поставщику, {M(Twice(804).Total)}.",
            "Mustahkam Uy Qurilish: документы ждут подписи, крупный платёж без документа.",
            "Shirin Taom: замечаний нет.");

        L("## 2. Одна компания: Oltin Qadam Savdo (опт, товары для дома)");
        L();
        var flow = s.Flow(s.ClosingMonth, s.ClosingMonthEnd);
        Q($"Сколько денег на счёте Oltin Qadam и сколько пришло и ушло за {month}?",
            $"На счёте {M(s.BalanceOn(today))}.",
            $"За {month}: пришло {M(flow.In)}, ушло {M(flow.Out)}.");
        var twice = s.Get(s.PaidTwice!);
        var twicePaid = s.With(twice.Party.Tin).Where(o => o.Purpose!.Contains($"№ {twice.Number} ", StringComparison.Ordinal)).ToList();
        var other = s.Get(s.PaidToOtherAccount!);
        Q("Нет ли двойных оплат и оплат не на тот счёт?",
            $"Дважды оплачена {Doc(twice)}: {string.Join(" и ", twicePaid.Select(o => D(o.Day)))}.",
            $"Оплата ушла на счёт, которого нет в документе: {Doc(other)}. Счёт в платеже кончается на 7402, в документе на {other.Party.Account[^4..]}.");
        Q($"Кому мы платили в {Prepositional(s.ClosingMonth)} без документов в Didox?",
            "REKLAMA PLYUS, 18 500 000 (реклама, договор № 17).",
            "KONSALT GRUPP SERVIS, 64 000 000 (консультации, договор № 8).",
            "Отдельно: от SIRDARYO ULGURJI пришла предоплата 85 000 000, ЭСФ на неё нет.");
        var debts = s.Documents.Where(d => s.UnpaidByDebtor.Contains(d.Id)).ToList();
        Q("Сколько нам должен Zamon Market?",
            $"{M(debts.Sum(d => d.Total))}. Неоплаченных ЭСФ: {debts.Count}, самая старая № {debts[0].Number} от {D(debts[0].Date)}.");
        var part = s.Get(s.PaidInPart!);
        var over = s.Get(s.Overpaid!);
        var together = s.PaidTogether.Select(s.Get).ToList();
        Q($"Где в {Prepositional(s.ClosingMonth)} сумма оплаты не совпала с документом?",
            $"Оплачена частично: {Doc(part)}. Пришло {M(part.Total / 10 * 6)}, осталось {M(part.Total - part.Total / 10 * 6)}.",
            $"Переплата 1 000 000: {Doc(over)}.");
        Q("Есть ли платежи, которые закрывают сразу несколько счетов?",
            $"{Short(together[0].Party)} одним платежом {M(together.Sum(d => d.Total))} закрыл ЭСФ № {string.Join(", № ", together.Select(d => d.Number))}.");
        Q("Какие документы ждут нашей подписи? А что отклонили?",
            [.. s.AwaitingOurSignature.Select(s.Get).OrderBy(d => d.Date).Select(d => "Ждёт нас: " + Doc(d) + "."),
             .. s.AwaitingPartnerSignature.Select(id => "Ждёт покупателя: " + Doc(s.Get(id)) + "."),
             $"Отклонён: {Doc(s.Rejected!)}. Причина: неверная сумма НДС."]);
        var closing = s.Documents.Where(d => d.Status != 4 && d.Date >= s.ClosingMonth && d.Date <= s.ClosingMonthEnd).ToList();
        Q($"Какой НДС по документам за {month}?",
            $"По исходящим {M(closing.Where(d => d.Party.Customer).Sum(d => d.Vat))}, по входящим {M(closing.Where(d => !d.Party.Customer).Sum(d => d.Vat))}, разница {M(s.VatToPay(s.ClosingMonth))}.",
            "Сюда входят и документы, которые ещё ждут подписи. Synect покажет их отдельно.");

        L("## 3. Сверка с 1С: главное в показе");
        L();
        var swapped = s.PaymentWithSwappedDigits!.Value;
        var unposted = s.WithPurpose(s.PaymentNotPosted!).Single();
        Q($"Сверь банк с 1С за {month} по Oltin Qadam.",
            [.. s.PaymentsMissingIn1C.Select(p => s.WithPurpose(p).Single()).OrderBy(o => o.Day).Select(o => $"Нет в 1С: {D(o.Day)}, {(o.Dir == 1 ? "поступление" : "списание")} {M(o.Amount)}, {o.Name}."),
             $"Разная сумма: {s.WithPurpose(swapped.Purpose).Single().Name}, в банке {M(swapped.Bank)}, в 1С {M(swapped.Books)}. Переставлены цифры.",
             $"Не проведён в 1С: {D(unposted.Day)}, {(unposted.Dir == 1 ? "поступление" : "списание")} {M(unposted.Amount)}, {unposted.Name}."]);
        Q("Почему остаток в 1С не совпадает с банком?",
            $"В 1С {M(s.BalanceOn(today) + s.BalanceDifference)}, в банке {M(s.BalanceOn(today))}, разница {M(s.BalanceDifference)}.",
            "Она вся складывается из пяти ошибок предыдущего ответа. Исправить их, и остатки сойдутся.");
        var noVat = s.Get(s.DocumentWithoutVatIn1C!);
        Q($"Какие ЭСФ за {month} не попали в 1С или попали с ошибкой?",
            [.. s.DocumentsMissingIn1C.Select(id => "Нет в 1С: " + Doc(s.Get(id)) + "."),
             $"В 1С введена без НДС: {Doc(noVat)}. В 1С {M(noVat.Total - noVat.Vat)}.",
             $"Не проведена в 1С: {Doc(s.Get(s.DocumentNotPosted!))}.",
             "Реализация в 1С без ЭСФ: РТ-000218, MILLIY OSHXONA JIHOZ, 19 360 000."]);
        Q("Есть ли в 1С платёжки, которые не ушли в банк?",
            "Одна, № 000912 для GLOBAL UY IMPORT, статус «Подготовлено».");

        L("## 4. Другие клиенты, если спросят");
        L();
        var build = FakeAccountingDemo.Of(803, anchor);
        Q($"Сверь Mustahkam Uy Qurilish с 1С за {month}.",
            [.. build.PaymentsMissingIn1C.Select(p => build.WithPurpose(p).Single()).Select(o => $"Нет в 1С платежа: {D(o.Day)}, {M(o.Amount)}, {o.Name}."),
             .. build.DocumentsMissingIn1C.Select(id => "Нет в 1С документа: " + Doc(build.Get(id)) + ".")]);
        Q($"А у Shirin Taom всё сходится с 1С за {month}?", "Да, расхождений нет.");
        return t.ToString();

        FakeAccountingDemo.Document Twice(int seed)
        {
            var story = FakeAccountingDemo.Of(seed, anchor);
            return story.Get(story.PaidTwice!);
        }
    }

    private static string Prepositional(DateOnly month) =>
        MonthNames[month.Month - 1] is var n && n.EndsWith('т') ? n + "е" : n[..^1] + "е";
}
