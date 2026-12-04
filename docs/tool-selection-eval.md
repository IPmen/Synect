# Проверка выбора инструментов (40 вопросов)

> **Гипотезы.** Вопросы составлены разработчиками как предположения о том, что спрашивают бухгалтеры, и **должны быть
> заменены реальными вопросами бухгалтеров** после демонстраций. Узбекские формулировки — черновик (см.
> [glossary.md](glossary.md)), требуют проверки носителями языка.
>
> Как проверяется: автоматический тест (`ToolSelectionEvalTests`) читает таблицу ниже и проверяет только, что каждый
> ожидаемый инструмент существует, а его описание содержит примеры вопросов на русском и на узбекском (латиница и
> кириллица). **Выбор инструмента моделью проверяется вручную на демонстрации, не в CI**: задайте вопрос в Claude с
> подключённым Synect (ключ аккаунта с несколькими организациями) и сравните вызванный инструмент и параметры с таблицей.
>
> Язык: ru — русский, uz-Latn — узбекская латиница, uz-Cyrl — узбекская кириллица, mix — смешанная формулировка.
> Параметр `organization` указан там, где в вопросе названа организация (ИНН из демо-данных `seed-account`).

| # | Вопрос | Язык | Ожидаемый инструмент | Ключевые параметры |
|---|---|---|---|---|
| 1 | Какие организации у нас подключены? | ru | `organizations_overview` | `kind` = list |
| 2 | Qaysi tashkilotlar ulangan? | uz-Latn | `organizations_overview` | `kind` = list |
| 3 | Что по всем клиентам? У кого проблемы? | ru | `organizations_overview` | — (kind = portfolio по умолчанию) |
| 4 | Barcha mijozlar bo'yicha holat qanday? | uz-Latn | `organizations_overview` | — (kind = portfolio по умолчанию) |
| 5 | Барча мижозлар бўйича ҳолат қандай? | uz-Cyrl | `organizations_overview` | — (kind = portfolio по умолчанию) |
| 6 | Покажи сводку по Ромашке и по 404802602 | ru | `organizations_overview` | `organizations` = «Ромашка, 404802602» |
| 7 | Какие подключения к банкам не работают? | ru | `organizations_overview` | `kind` = connections, `only_needing_attention` = true |
| 8 | Қайси уланишлар ишламаяпти? | uz-Cyrl | `organizations_overview` | `kind` = connections, `only_needing_attention` = true |
| 9 | Где мы ждём доступ от банка (заявление подано)? | ru | `organizations_overview` | `kind` = connections; (смотреть `onboarding_status`) |
| 10 | Что требует внимания по всем клиентам? | ru | `attention` | `kind` = items, `organization` = all |
| 11 | Nimalarga e'tibor berish kerak? (по 404802603) | mix | `attention` | `kind` = items, `organization` = 404802603 |
| 12 | Есть что-то срочное по всем организациям? | ru | `attention` | `kind` = summary, `organization` = all |
| 13 | Муҳим огоҳлантиришлар борми? | uz-Cyrl | `attention` | `kind` = summary, `organization` (переспросить, если не названа) |
| 14 | Отметь это предупреждение как просмотренное | ru | `update_attention_item` | `item_id`, `action` = seen |
| 15 | Сколько денег на счетах у «Demo accounting org 01»? | ru | `bank_balances` | `organization` = название |
| 16 | 404802601 hisob raqamlaridagi qoldiq qancha? | uz-Latn | `bank_balances` | `organization` = 404802601 |
| 17 | Ҳисоб рақамлардаги қолдиқ қанча? | uz-Cyrl | `bank_balances` | `organization` (переспросить) |
| 18 | Сколько пришло и ушло в октябре у 404802605? | ru | `get_cash_flow` | `organization`, `from`, `to` |
| 19 | Oktabrda tushum va chiqim qancha? | uz-Latn | `get_cash_flow` | `from`, `to`, `organization` |
| 20 | Самые крупные платежи за месяц | ru | `bank_operations` | `kind` = largest, `from`, `to`, `organization` |
| 21 | Кеча қандай тўловлар бўлди? | uz-Cyrl | `bank_operations` | `kind` = day, `date`, `organization` |
| 22 | Сколько мы заплатили Ромашке в этом году? | ru | `find_counterparties`, затем `counterparty` | `query` = Ромашка; `kind` = payments, `inn` из ответа |
| 23 | Romashka MChJga qancha to'ladik? | uz-Latn | `find_counterparties`, затем `counterparty` | `query`; `kind` = payments, `inn` |
| 24 | Кто наши крупнейшие клиенты за год? | ru | `top_counterparties` | `from`, `to`, `direction` |
| 25 | Энг катта мижозларимиз кимлар? | uz-Cyrl | `top_counterparties` | `from`, `to` |
| 26 | Какие ЭСФ ждут нашей подписи? | ru | `search_documents` | `kind` = awaiting_our_signature, `organization` |
| 27 | Qaysi hujjatlar imzomizni kutmoqda? | uz-Latn | `search_documents` | `kind` = awaiting_our_signature, `organization` |
| 28 | Рад этилган ҳисоб-фактуралар борми? | uz-Cyrl | `search_documents` | `kind` = rejected, `from`, `to` |
| 29 | Найди счёт-фактуру № 15 | ru | `search_documents` | `number` = 15 |
| 30 | 7-sonli shartnoma bo'yicha hujjatlar | uz-Latn | `search_documents` | `contract_number` = 7 |
| 31 | НДС за октябрь по 404802601 | ru | `document_totals` | `kind` = vat, `organization`, `from`, `to` |
| 32 | Oktabr uchun QQS qancha? | uz-Latn | `document_totals` | `kind` = vat, `from`, `to` |
| 33 | Какие акты и ЭСФ не оплачены? | ru | `document_payment_status` | `kind` = unpaid, `from`, `to` |
| 34 | Тўланмаган ҳисоб-фактуралар | uz-Cyrl | `document_payment_status` | `kind` = unpaid, `from`, `to` |
| 35 | Какие поступления не сопоставлены с документами? | ru | `payment_issues` | `kind` = unmatched, `direction` = incoming |
| 36 | Debitorlik qarzi qancha? | uz-Latn | `counterparty` | `kind` = balance_estimate, `organization` |
| 37 | Сколько нам должна Ромашка (дебиторка)? | ru | `find_counterparties`, затем `counterparty` | `kind` = balance_estimate, `inn` из поиска |
| 38 | Насколько свежие данные у 404802610? | ru | `get_data_freshness` | `organization` = 404802610 |
| 39 | Bank ma'lumotlarini yangila | uz-Latn | `request_data_refresh` | `source` = bank, `organization` |
| 40 | Покажи qoldiq по всем счетам Ромашки | mix | `bank_balances` | `organization` = Ромашка (при нескольких — переспросить) |

## Вопросы владельца аптеки (модуль retail)

> Отдельная таблица: строки исходной таблицы выше не менялись. Номера `R…` не читаются тестом из 40 вопросов; их проверяет
> `RetailToolSelectionEvalTests` ключом организации с модулем `retail`. Тест проверяет то же, что и для 40 вопросов:
> инструмент существует, а в его описании есть примеры на русском и на узбекском (латиница и кириллица). Вопросы — гипотезы,
> как и выше; выбор инструмента моделью проверяется вручную.

| # | Вопрос | Язык | Ожидаемый инструмент | Ключевые параметры |
|---|---|---|---|---|
| R1 | Есть у нас амоксициллин? | ru | `retail_find_items` | `query` = амоксициллин |
| R2 | Paratsetamol bormi? | uz-Latn | `retail_find_items` | `query` = paratsetamol |
| R3 | Сколько стоит парацетамол в наших аптеках? | ru | `retail_prices` | `item` = парацетамол |
| R4 | Какая выручка за ноябрь? | ru | `retail_sales_summary` | `from`, `to` = ноябрь, `group_by` = month |
| R5 | Ўтган йилга нисбатан савдо қанча ўсди? | uz-Cyrl | `retail_sales_summary` | `compare_to` = last_year |
| R6 | Топ-10 товаров за месяц | ru | `retail_top_items` | `metric` = revenue, `limit` = 10 |
| R7 | Что хуже всего продаётся из того, что лежит на складе? | ru | `retail_top_items` | `direction` = bottom |
| R8 | Сколько продали ибупрофена по неделям? | ru | `retail_item_sales` | `item` = ибупрофен, `granularity` = week |
| R9 | Qaysi dorixona ko'proq sotdi? | uz-Latn | `retail_compare_branches` | `metric` = revenue |
| R10 | Что чаще всего возвращают? | ru | `retail_returns` | `group_by` = item |
| R11 | Сколько парацетамола на складе в Чиланзаре? | ru | `retail_stock` | `item` = парацетамол, `branch` = Чиланзар |
| R12 | Какие товары не продаются три месяца? | ru | `retail_stale_stock` | `days_without_sales` = 90 |
| R13 | Қайси дорилар тез орада тугайди? | uz-Cyrl | `retail_stock_cover` | `below_days` = 7 |
| R14 | Покажи остатки и что скоро закончится (mix: qoldiq) | mix | `retail_stock`, `retail_stock_cover` | — |
| R15 | Qaysi dorilarning muddati tugayapti? | uz-Latn | `retail_expiring_stock` | `within_days` = 90 |
