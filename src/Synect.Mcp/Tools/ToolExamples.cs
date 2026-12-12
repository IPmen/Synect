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
        // Retail module (store owner's questions; draft like the rest)
        ["retail_find_items"] = "«Paratsetamol bormi?», «Ўткир таблетка борми?», «Shtrix-kod 4780000000011 qaysi dori?»",
        ["retail_prices"] = "«Dorixonalarda paratsetamol narxi qancha?», «Парацетамол нархи қайси дорихонада қиммат?»",
        ["retail_sales_summary"] = "«Noyabr oyidagi savdo qancha?», «Ўтган йилга нисбатан савдо қанча ўсди?»",
        ["retail_top_items"] = "«Eng ko'p sotilgan dorilar qaysilar?», «Eng ko'p sotilgan mahsulotlar qaysilar?», «Қайси дорилар энг кам сотиляпти?»",
        ["retail_item_sales"] = "«Paratsetamol qancha sotildi?», «Ибупрофен ҳафталар бўйича қанча сотилди?»",
        ["retail_compare_branches"] = "«Qaysi dorixona ko'proq sotdi?», «Qaysi do'kon ko'proq sotdi?», «Қайси дорихона кўпроқ сотди?»",
        ["retail_basket"] = "«Non bilan birga nima olishadi?», «Нон билан бирга нима олишади?»",
        ["retail_holiday_sales"] = "«Navro'z oldidan savdo qanday?», «Ҳайит олдидан нима кўп сотилади?»",
        ["retail_returns"] = "«Qaytarilgan dorilar qaysilar?», «Қайси дорихонада қайтаришлар кўп?»",
        ["retail_stock"] = "«Omborda qancha dori bor?», «Do'konda qancha sut qoldi?», «Чилонзордаги дорихона қолдиқлари»",
        ["retail_stale_stock"] = "«Uzoq sotilmagan dorilar qaysilar?», «Қайси дорилар уч ойдан бери сотилмаяпти?»",
        ["retail_stock_cover"] = "«Qaysi dorilar tez orada tugaydi?», «Qaysi mahsulotlar dam olish kunlarigacha tugaydi?», «Қайси дорилар тез орада тугайди?»",
        ["retail_purchase_prices"] = "«Xarid narxlari qanday o'zgardi?», «Qaysi yetkazib beruvchida arzonroq?», «Ҳаридан арзон сотаётган товарлар борми?»",
        ["retail_expiring_stock"] = "«Qaysi dorilarning muddati tugayapti?», «Qaysi sut mahsulotlarining muddati shu hafta tugaydi?», «Қайси дориларнинг яроқлилик муддати тугаяпти?»",
        // Sources and portfolio
        ["get_data_freshness"] = "«Ma'lumotlar qachon yangilangan?», «Bank ko'chirmasi oxirgi marta qachon yuklandi?», «Маълумотлар қачон янгиланган?»",
        ["request_data_refresh"] = "«Bank ma'lumotlarini yangila», «Didoxdan yangi hujjatlarni yukla», «Банк маълумотларини қайта юкла»",
        // Money
        ["bank_balances"] = "«Hisob raqamlardagi qoldiq qancha?», «Bugungi qoldiq», «Ҳисоб рақамлардаги қолдиқ қанча?» (current); " +
            "«Oktabr oyida qoldiq qanday o'zgardi?», «Октябрь ойида қолдиқ қандай ўзгарди?» (history); «O'rtacha qoldiq qancha bo'lgan?», " +
            "«Энг кам қолдиқ қачон бўлган?» (stats); «Qaysi hisob raqamlarda harakat yo'q?», «Қайси ҳисоб рақамларда ҳаракат йўқ?» (idle)",
        ["get_cash_flow"] = "«Oktabrda tushum va chiqim qancha?», «Pul oqimi oylar bo'yicha», «Октябрда тушум ва чиқим қанча?»",
        ["bank_operations"] = "«Eng katta to'lovlar qaysilar?», «Энг катта тўловлар қайсилар?» (largest); «Kecha qanday to'lovlar bo'ldi?», " +
            "«5-noyabrdagi operatsiyalar», «Кеча қандай тўловлар бўлди?» (day)",
        ["check_balance_integrity"] = "«Ko'chirmada qoldiqlar to'g'ri keladimi?», «Кўчирмада қолдиқлар тўғри келадими?»",
        // Counterparties
        ["counterparty"] = "«Romashka MChJga qancha to'ladik?», «Ромашка МЧЖга қанча тўладик?» (payments); «Qurilish servis bilan hisob-kitob qanday?», " +
            "«Қурилиш сервис билан ҳисоб-китоб қандай?» (summary); «Debitorlik va kreditorlik qarzi qancha?», «Romashka MChJ bizga qancha qarz?», " +
            "«Дебиторлик қарзи қанча?» (balance_estimate)",
        ["top_counterparties"] = "«Eng katta mijozlarimiz kimlar?», «Eng ko'p to'lov qilgan kontragentlar», «Энг кўп тўлов қилган контрагентлар» (top); " +
            "«Tushumning qancha qismi bitta mijozdan?», «Тушумнинг қанча қисми битта мижоздан?» (concentration)",
        ["counterparty_changes"] = "«Qaysi yangi kontragentlar paydo bo'ldi?» (new); «Қайси контрагентлар йўқолди?» (lost); " +
            "«Bu chorakda mijozlar bo'yicha o'tgan chorak bilan solishtir», «Бу чоракни ўтган чорак билан солиштир» (compare_periods)",
        ["find_counterparties"] = "«Romashka MChJ INN qanday?», «Ромашка МЧЖ ИНН қандай?»",
        // Documents
        ["search_documents"] = "«15-sonli hisob-fakturani top», «15-сонли ҳисоб-фактурани топ» (search); «Qaysi hujjatlar imzomizni kutmoqda?», " +
            "«Қайси ҳужжатлар имзомизни кутмоқда?» (awaiting_our_signature); «Kontragent qaysi hujjatlarni imzolamadi?» (awaiting_partner_signature); " +
            "«Rad etilgan hujjatlar bormi?», «Рад этилган ҳужжатлар борми?» (rejected); «Eng katta hisob-fakturalar qaysilar?» (largest)",
        ["document_totals"] = "«Oktabr uchun QQS qancha?», «Октябрь учун ҚҚС қанча?» (vat); «Oktabrda nechta hisob-faktura bor?», «Октябрда нечта ҳисоб-фактура бор?» (counts)",
        // Reconciliation
        ["document_payment_status"] = "«Qaysi hisob-fakturalar to'langan?» (paid); «To'lanmagan hisob-fakturalar», «Тўланмаган ҳисоб-фактуралар» (unpaid); " +
            "«Qisman to'langan hisob-fakturalar» (partial); «Imzolangan, lekin to'lanmagan dalolatnomalar» (signed_unpaid_acts)",
        ["payment_issues"] = "«Hujjat bilan bog'lanmagan tushumlar», «Қайси тушумлар ҳужжатга боғланмаган?» (unmatched); " +
            "«To'lov maqsadida hujjat raqami yo'q to'lovlar» (without_reference); «Hujjatsiz to'lovlar bormi?» (without_documents); " +
            "«Икки марта тўланган тўловлар борми?» (duplicates); «Boshqa hisob raqamga qilingan to'lovlar» (account_mismatches)",
        ["matches"] = "«Bir nechta hisob-faktura uchun bitta to'lov» (multi_document); «Суммаси фарқ қиладиган тўловлар» (amount_differences); " +
            "«Bu moslik nima asosida?», «Бу мослик қайси сабабларга асосланган?» (details)",
        ["get_payment_delay_stats"] = "«Mijozlar o'rtacha necha kunda to'laydi?», «Мижозлар ўртача неча кунда тўлайди?»",
        ["decide_match"] = "«Bu moslikni tasdiqla», «Бу мосликни тасдиқла» (confirm); «Bu moslik noto'g'ri, rad et», «Бу мослик нотўғри, рад эт» (reject)",
        // 1C
        ["compare_with_1c"] = "«Bank ko'chirmasidagi qaysi to'lovlar 1C ga kiritilmagan?», «Кўчирмадаги қайси тўловлар 1С га киритилмаган?» (bank)" + "; " +

            "«Didoxdagi qaysi hisob-fakturalar 1C ga kiritilmagan?», «Қайси ҳисоб-фактуралар 1С га киритилмаган?» (didox)" + "; " +

            "«1C dagi qoldiq bank bilan to'g'ri keladimi?», «1С даги қолдиқ банк билан тўғри келадими?» (bank_balances)" + "; " +

            "«Kontragent bilan o'zaro hisob-kitoblar 1C bilan to'g'ri keladimi?», «Контрагент билан ҳисоб-китоблар 1С билан тўғри келадими?» (counterparty)",

        ["get_1c_balances"] = "«1C bo'yicha debitorlik va kreditorlik qarzi qancha?», «1С бўйича дебиторлик қарзи қанча?» (settlements)" + "; " +

            "«1C da hisob raqamdagi qoldiq qancha?», «1С да ҳисоб рақамдаги қолдиқ қанча?» (bank_accounts)",

        ["get_1c_documents"] = "«1C da qaysi hujjatlar o'tkazilmagan?», «1С да қайси ҳужжатлар ўтказилмаган?» (documents)" + "; " +

            "«1C dagi to'lov topshiriqnomalari», «1С даги тўлов топшириқномалари» (payment_orders)",

        // Attention
        ["attention"] = "«Muhim ogohlantirishlar bormi?», «Муҳим огоҳлантиришлар борми?» (summary); " +

            "«Nimalarga e'tibor berish kerak?», «Muhim ogohlantirishlar ro'yxati», «Нималарга эътибор бериш керак?», «Қандай огоҳлантиришлар бор?» (items)",

        ["update_attention_item"] = "«Ko'rib chiqildi deb belgila», «Бир ҳафтадан кейин эслат»",
        // Portfolio
        ["organizations_overview"] = "«Barcha mijozlar bo'yicha holat qanday?», «Барча мижозлар бўйича ҳолат қандай?» (portfolio); " +
            "«Qaysi tashkilotlar ulangan?», «Қайси ташкилотлар уланган?» (list); «Qaysi ulanishlar ishlamayapti?», «Қайси уланишлар ишламаяпти?» (connections)",
    };

    /// <summary>The sentence appended to a tool description, or empty when the tool has no examples yet.</summary>
    public static string For(string tool) =>
        Uzbek.TryGetValue(tool, out var examples) ? " Uzbek examples (Latin and Cyrillic; draft wording to be checked): " + examples + "." : "";
}
