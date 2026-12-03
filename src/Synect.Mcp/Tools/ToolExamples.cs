namespace Synect.Mcp.Tools;

/// <summary>
/// Uzbek example questions (Latin and Cyrillic script) per tool, appended to the tool descriptions in tools/list by
/// <see cref="Hosting.OrganizationParameter"/>. The words follow docs/glossary.md (hisob-faktura / ҳисоб-фактура,
/// dalolatnoma / далолатнома, ko'chirma / кўчирма, qoldiq / қолдиқ, tushum / тушум, imzo / имзо ...). DRAFT: written as
/// hypotheses; to be checked by native speakers and replaced by real questions of accountants.
/// </summary>
public static class ToolExamples
{
    public static readonly IReadOnlyDictionary<string, string> Uzbek = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        // Retail module (pharmacy owner's questions; draft like the rest)
        ["retail_find_items"] = "«Paratsetamol bormi?», «Ўткир таблетка борми?», «Shtrix-kod 4780000000011 qaysi dori?»",
        ["retail_prices"] = "«Dorixonalarda paratsetamol narxi qancha?», «Парацетамол нархи қайси дорихонада қиммат?»",
        ["retail_sales_summary"] = "«Noyabr oyidagi savdo qancha?», «Ўтган йилга нисбатан савдо қанча ўсди?»",
        ["retail_top_items"] = "«Eng ko'p sotilgan dorilar qaysilar?», «Қайси дорилар энг кам сотиляпти?»",
        ["retail_item_sales"] = "«Paratsetamol qancha sotildi?», «Ибупрофен ҳафталар бўйича қанча сотилди?»",
        ["retail_compare_branches"] = "«Qaysi dorixona ko'proq sotdi?», «Қайси дорихона кўпроқ сотди?»",
        ["retail_returns"] = "«Qaytarilgan dorilar qaysilar?», «Қайси дорихонада қайтаришлар кўп?»",
        ["retail_stock"] = "«Omborda qancha dori bor?», «Чилонзордаги дорихона қолдиқлари»",
        ["retail_stale_stock"] = "«Uzoq sotilmagan dorilar qaysilar?», «Қайси дорилар уч ойдан бери сотилмаяпти?»",
        ["retail_stock_cover"] = "«Qaysi dorilar tez orada tugaydi?», «Қайси дорилар тез орада тугайди?»",
        ["retail_expiring_stock"] = "«Qaysi dorilarning muddati tugayapti?», «Қайси дориларнинг яроқлилик муддати тугаяпти?»",
        // Sources and portfolio
        ["get_data_freshness"] = "«Ma'lumotlar qachon yangilangan?», «Bank ko'chirmasi oxirgi marta qachon yuklandi?», «Маълумотлар қачон янгиланган?»",
        ["request_data_refresh"] = "«Bank ma'lumotlarini yangila», «Didoxdan yangi hujjatlarni yukla», «Банк маълумотларини қайта юкла»",
        // Money
        ["get_account_balances"] = "«Hisob raqamlardagi qoldiq qancha?», «Bugungi qoldiq», «Ҳисоб рақамлардаги қолдиқ қанча?»",
        ["get_balance_history"] = "«Oktabr oyida qoldiq qanday o'zgardi?», «Октябрь ойида қолдиқ қандай ўзгарди?»",
        ["get_balance_stats"] = "«O'rtacha qoldiq qancha bo'lgan?», «Энг кам қолдиқ қачон бўлган?»",
        ["get_cash_flow"] = "«Oktabrda tushum va chiqim qancha?», «Pul oqimi oylar bo'yicha», «Октябрда тушум ва чиқим қанча?»",
        ["get_largest_transactions"] = "«Eng katta to'lovlar qaysilar?», «Энг катта тўловлар қайсилар?»",
        ["get_transactions_for_day"] = "«Kecha qanday to'lovlar bo'ldi?», «5-noyabrdagi operatsiyalar», «Кеча қандай тўловлар бўлди?»",
        ["find_idle_accounts"] = "«Qaysi hisob raqamlarda harakat yo'q?», «Қайси ҳисоб рақамларда ҳаракат йўқ?»",
        ["check_balance_integrity"] = "«Ko'chirmada qoldiqlar to'g'ri keladimi?», «Кўчирмада қолдиқлар тўғри келадими?»",
        // Counterparties
        ["get_counterparty_payments"] = "«Romashka MChJga qancha to'ladik?», «Ромашка МЧЖга қанча тўладик?»",
        ["get_top_counterparties"] = "«Eng katta mijozlarimiz kimlar?», «Eng ko'p to'lov qilgan kontragentlar», «Энг кўп тўлов қилган контрагентлар»",
        ["get_counterparty_summary"] = "«Qurilish servis bilan hisob-kitob qanday?», «Қурилиш сервис билан ҳисоб-китоб қандай?»",
        ["compare_counterparty_periods"] = "«Bu chorakda mijozlar bo'yicha o'tgan chorak bilan solishtir», «Бу чоракни ўтган чорак билан солиштир»",
        ["get_counterparty_changes"] = "«Qaysi yangi kontragentlar paydo bo'ldi?», «Қайси контрагентлар йўқолди?»",
        ["get_payments_without_documents"] = "«Hujjatsiz to'lovlar bormi?», «Ҳужжатсиз тўловлар борми?»",
        ["get_counterparty_concentration"] = "«Tushumning qancha qismi bitta mijozdan?», «Тушумнинг қанча қисми битта мижоздан?»",
        ["find_counterparties"] = "«Romashka MChJ INN qanday?», «Ромашка МЧЖ ИНН қандай?»",
        // Documents
        ["get_documents_awaiting_our_signature"] = "«Qaysi hujjatlar imzomizni kutmoqda?», «Imzolanmagan hisob-fakturalar», «Қайси ҳужжатлар имзомизни кутмоқда?»",
        ["get_documents_awaiting_partner_signature"] = "«Kontragent qaysi hujjatlarni imzolamadi?», «Контрагент қайси ҳужжатларни имзоламади?»",
        ["get_document_counts"] = "«Oktabrda nechta hisob-faktura bor?», «Октябрда нечта ҳисоб-фактура бор?»",
        ["get_rejected_documents"] = "«Rad etilgan hujjatlar bormi?», «Рад этилган ҳисоб-фактуралар», «Рад этилган ҳужжатлар борми?»",
        ["search_documents"] = "«15-sonli hisob-fakturani top», «7-sonli shartnoma bo'yicha hujjatlar», «15-сонли ҳисоб-фактурани топ»",
        ["get_largest_documents"] = "«Eng katta hisob-fakturalar qaysilar?», «Энг катта ҳисоб-фактуралар қайсилар?»",
        ["get_vat_summary"] = "«Oktabr uchun QQS qancha?», «Октябрь учун ҚҚС қанча?»",
        // Reconciliation
        ["get_paid_documents"] = "«Qaysi hisob-fakturalar to'langan?», «Қайси ҳисоб-фактуралар тўланган?»",
        ["get_unpaid_documents"] = "«To'lanmagan hisob-fakturalar», «Qaysi dalolatnomalar to'lanmagan?», «Тўланмаган ҳисоб-фактуралар»",
        ["get_partially_paid_documents"] = "«Qisman to'langan hisob-fakturalar», «Қисман тўланган ҳисоб-фактуралар»",
        ["get_unmatched_payments"] = "«Hujjat bilan bog'lanmagan tushumlar», «Қайси тушумлар ҳужжатга боғланмаган?»",
        ["get_signed_unpaid_acts"] = "«Imzolangan, lekin to'lanmagan dalolatnomalar», «Имзоланган, лекин тўланмаган далолатномалар»",
        ["get_multi_document_payments"] = "«Bir nechta hisob-faktura uchun bitta to'lov», «Бир нечта ҳисоб-фактура учун битта тўлов»",
        ["get_amount_differences"] = "«Summasi hisob-fakturadan farq qiladigan to'lovlar», «Суммаси фарқ қиладиган тўловлар»",
        ["get_payments_without_reference"] = "«To'lov maqsadida hujjat raqami yo'q to'lovlar», «Тўлов мақсадида ҳужжат рақами йўқ тўловлар»",
        ["get_payment_delay_stats"] = "«Mijozlar o'rtacha necha kunda to'laydi?», «Мижозлар ўртача неча кунда тўлайди?»",
        ["get_account_mismatches"] = "«Boshqa hisob raqamga qilingan to'lovlar», «Бошқа ҳисоб рақамга қилинган тўловлар»",
        ["get_possible_duplicate_payments"] = "«Ikki marta to'langan bo'lishi mumkin bo'lgan to'lovlar», «Икки марта тўланган тўловлар борми?»",
        ["get_counterparty_balance_estimate"] = "«Debitorlik va kreditorlik qarzi qancha?», «Romashka MChJ bizga qancha qarz?», «Дебиторлик қарзи қанча?»",
        ["get_match_details"] = "«Bu moslik nima asosida?», «Бу мослик қайси сабабларга асосланган?»",
        ["confirm_match"] = "«Bu moslikni tasdiqla», «Бу мосликни тасдиқла»",
        ["reject_match"] = "«Bu moslik noto'g'ri, rad et», «Бу мослик нотўғри, рад эт»",
        // 1C
        ["get_1c_documents"] = "«1C da qaysi hujjatlar o'tkazilmagan?», «1С да қайси ҳужжатлар ўтказилмаган?»",
        ["get_1c_payment_orders"] = "«1C dagi to'lov topshiriqnomalari», «1С даги тўлов топшириқномалари»",
        ["get_1c_settlement_balances"] = "«1C bo'yicha debitorlik va kreditorlik qarzi qancha?», «1С бўйича дебиторлик қарзи қанча?»",
        ["get_1c_bank_account_balances"] = "«1C da hisob raqamdagi qoldiq qancha?», «1С да ҳисоб рақамдаги қолдиқ қанча?»",
        ["compare_bank_with_1c"] = "«Bank ko'chirmasidagi qaysi to'lovlar 1C ga kiritilmagan?», «Кўчирмадаги қайси тўловлар 1С га киритилмаган?»",
        ["compare_didox_with_1c"] = "«Didoxdagi qaysi hisob-fakturalar 1C ga kiritilmagan?», «Қайси ҳисоб-фактуралар 1С га киритилмаган?»",
        ["compare_bank_balances_with_1c"] = "«1C dagi qoldiq bank bilan to'g'ri keladimi?», «1С даги қолдиқ банк билан тўғри келадими?»",
        ["compare_counterparty_with_1c"] = "«Kontragent bilan o'zaro hisob-kitoblar 1C bilan to'g'ri keladimi?», «Контрагент билан ҳисоб-китоблар 1С билан тўғри келадими?»",
        // Attention
        ["get_attention_items"] = "«Nimalarga e'tibor berish kerak?», «Muhim ogohlantirishlar ro'yxati», «Нималарга эътибор бериш керак?», «Қандай огоҳлантиришлар бор?»",
        ["get_attention_summary"] = "«Muhim ogohlantirishlar bormi?», «Муҳим огоҳлантиришлар борми?»",
        ["update_attention_item"] = "«Ko'rib chiqildi deb belgila», «Бир ҳафтадан кейин эслат»",
        // Portfolio
        ["list_organizations"] = "«Qaysi tashkilotlar ulangan?», «Қайси ташкилотлар уланган?»",
        ["get_portfolio_overview"] = "«Barcha mijozlar bo'yicha holat qanday?», «Барча мижозлар бўйича ҳолат қандай?»",
        ["get_connections_overview"] = "«Qaysi ulanishlar ishlamayapti?», «Қайси уланишлар ишламаяпти?»",
    };

    /// <summary>The sentence appended to a tool description, or empty when the tool has no examples yet.</summary>
    public static string For(string tool) =>
        Uzbek.TryGetValue(tool, out var examples) ? " Uzbek examples (Latin and Cyrillic; draft wording to be checked): " + examples + "." : "";
}
