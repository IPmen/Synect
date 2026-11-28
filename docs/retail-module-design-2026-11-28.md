# Модуль retail (аптеки) и реестр модулей: проектный отчёт (28.11.2026)

Метки: **Факт** — проверено в коде (путь:строка), **Док** — из документации репозитория, **Предп.** — предположение или
оценка. Код в `src/`, миграции, конфигурация и профили не менялись; добавлены только тесты (`tests/Synect.Tests/Safety/`)
и этот документ.

---

## 0. Краткие выводы

1. **Аптека = филиал внутри организации-сети** (вариант 1 из п. 5). Вариант «аптека = организация» упирается в лимиты:
   сетевой вопрос — это обход 100 организаций по 4 параллельно в пределах 5 секунд, 100 строк аудита на вопрос, и SQL по
   сети невозможен из-за RLS. Нужно ваше решение, если аптеки сети — разные юрлица (вопрос В1).
2. **Загрузка кассы — отдельная фоновая служба внутри процесса Worker (вариант Б)**, без правок общей очереди и «внимания».
   Она переиспользует без изменений `Connection`, `sync_runs`, `ISecretStore`, `SyncScheduleCalculator.NightlySlot` и
   блокировку единственного экземпляра. Одна ловушка: общее восстановление прерывает `sync_runs`, если они в состоянии
   Running дольше 10 минут без задания в очереди (Факт, `SyncPlanner.cs:86-90`). Поэтому служба должна завершать прогон
   быстрее 10 минут или вести свой журнал.
3. **Ловушка «внимания» подтверждена:** `AttentionTrigger.AfterLoadAsync` относит к банку любой тип, кроме Edo и 1С
   (Факт, `AttentionTrigger.cs:45`). Вариант Б эту функцию не вызывает. Для варианта А нужна защита: одна строка и тест.
4. **Дефект IngestWriter воспроизводится уже сейчас** через публичный приёмник: у организации может быть несколько
   ingest-ключей на одном подключении 1С (Факт, `IngestKeys.cs:69-71`, `IngestKeys.cs:89-91`). Полная выгрузка по одному
   ключу удаляет остатки и цены, пришедшие по другому, и помечает удалёнными его товары. Тест подтвердил это: удалено
   3 из 3 строк остатков, 1 товар помечен удалённым. Тест пропускается с причиной и запускается по
   `SYNECT_RUN_KNOWN_DEFECTS=1`. Сочетание OData + push 1С в одной организации сейчас невозможно (Факт: `OneCConnectionRule.cs:18-28`,
   индекс `ux_connections_one_active_1c`, отказ отключённому подключению в `IngestService.cs:141-145`).
5. **Каталог 1С для retail не используем:** у его таблиц нет `connection_id`/`branch_id`, они держат состояние «одна база на
   организацию», а полные выгрузки чистят строки по `tenant_id` (п. 4 выводов). Модуль retail получает свои таблицы
   `retail_*`. Из каталога 1С переиспользуем только подход и код нормализации поискового ключа.
6. **Инструментов в MCP сейчас 57** (Факт: 57 атрибутов `McpServerTool(Name` в `src/Synect.Mcp/Tools/*.cs`; список —
   `McpToolTests.cs:18-39`). Из них 53 только читают и 4 пишут. Скорее всего, цифра 56 в брифинге не учитывает один инструмент.
   Снимки ответов всех 57 записаны (п. 11).
7. **Скрывать инструменты модуля в ядре сейчас нечем:** `tools/list` отдаёт все зарегистрированные инструменты всем ключам
   (Факт, `McpServiceCollection.cs:89-104`, `OrganizationParameter.cs:30-41`). Нужен добавочный фильтр списка и вызова,
   примерно 150–250 строк кода в общей части (Предп.).

### Рекомендованный порядок этапов

| № | Этап | Параллельно с пилотом бухгалтеров? |
|---|---|---|
| 0 | Страховочные тесты (сделано), фиксация решений по вопросам ниже | да |
| 1 | Сбор данных пилотной аптеки FOM (чек-лист п. 13), юридическое решение о размещении данных | да (без кода) |
| 2 | Реестр модулей: таблица `organization_modules`, фильтры списка и вызова инструментов, скоупы | да, если снимки 57 инструментов не меняются |
| 3 | Таблицы retail v1 + RLS + агрегаты (миграция только с новыми таблицами) | да |
| 4 | SQL-профиль FOM и загрузчик (вариант Б) на копии БД пилотной аптеки | да (отдельная служба) |
| 5 | Инструменты retail + поиск товаров + правила для модели | да |
| 6 | Профиль и документы организации (СОП), скоупы docs_*, PITR/выносной бэкап | нет, пока бэкап не вынесен с сервера |
| 7 | Исправление дефекта IngestWriter | **нет** — меняет приёмник 1С, только после проверки 1С на реальных данных или по отдельному решению |
| 8 | Масштаб: секционирование продаж, 20+ аптек | после пилота |

---

## Вопросы к вам (без ответа решение принять нельзя)

* **В1.** Аптеки одной сети — одно юрлицо или разные (ИП/ООО на каждую)? От этого зависит, остаётся ли `tenant` = юрлицо с
  одним ИНН (`Tenant.Tin`, Факт `Tenant.cs:13`) или становится «сетью».
* **В2.** Бывает ли так, что сеть — уже клиент бухгалтеров (банк, Didox, 1С) в той же организации? Если да, кассовые
  подключения попадут в `data_freshness` всех 57 инструментов бухгалтеров: этот блок перечисляет все подключения организации
  (Факт, `ToolRunner.cs:233-252`). Ответы бухгалтеров изменятся. Чтобы этого не было, нужна правка общего кода
  (фильтр источников по модулю инструмента).
* **В3.** Как подключаемся к кассовому серверу в пилоте: по IP (порт СУБД наружу), через VPN (WireGuard) или агентом в
  аптеке (push)? Рекомендация — VPN для пилота (п. 4).
* **В4.** Нужна ли себестоимость (`cost_minor`) и маржа в v1, если в FOM она есть? Это влияет на инструменты топа и
  аутсайдеров.
* **В5.** Глубина истории при первой загрузке: 12 месяцев? От этого зависят время первой загрузки и объём (п. 8).
* **В6.** Документы организации: утверждение через MCP (ключ со скоупом `docs_approve` у владельца) или только вне чата
  (администратор, DevTools)? Рекомендация — через MCP, но только при явной команде пользователя (п. 9).
* **В7.** Остатки: достаточно текущего состояния плюс ежемесячного снимка, или нужна ежедневная история остатков? Ежедневная
  история при 100 аптеках — около 0,5 млрд строк в год (п. 8).
* **В8.** Допустимо ли хранить ФИО того, кто утвердил документ (`approved_by` текстом)? Это ПДн сотрудника (п. 9, 10).

---

## 1. Модуль retail v1: таблицы

### Что можно взять из каталога 1С без изменений

* **Факт.** Таблицы каталога (`catalog_items`, `catalog_prices`, `catalog_stock`, `catalog_warehouses`) не подходят как
  хранилище для FOM:
  * у них нет `connection_id` и `branch_id`. Ключ — `(tenant_id, ref)` или `(tenant_id, item_ref, warehouse_ref)`
    (`IngestSchema.cs:314-361`);
  * `catalog_prices` и `catalog_stock` хранят текущее состояние, и полная выгрузка **удаляет** отсутствующие строки по всей
    организации (`IngestWriter.cs:278-294`);
  * запись идёт только через приёмник 1С, а отключённому подключению или подключению не того типа приёмник отказывает
    (`IngestService.cs:141-145`).
* Переиспользуем без изменений:
  * нормализацию поискового ключа: `CounterpartyNameNormalizer.NormalizeText` и `LatinTransliterator`
    (`CatalogEntities.cs:28-32`, `src/Synect.Domain/Text/LatinTransliterator.cs`) — сам код вызываем как есть,
    фармацевтические правила добавляем поверх в модуле;
  * расширения `pg_trgm` и `btree_gin` (`CounterpartyAliases.cs:15-16`);
  * класс `Sql` и `AnalyticsContext.QueryAsync` для запросов (используются в `CatalogQueries.cs`);
  * `TenantEntity`: `Id` UUIDv7 и `TenantId` (`TenantEntity.cs:13-19`).
* Только новое: всё ниже.

### Таблицы (все: `tenant_id uuid not null` первым столбцом ключей и индексов, RLS ENABLE + FORCE, политика `tenant_isolation` как в `RowLevelSecurity.cs:22,32`)

Суммы — `bigint` в минимальных единицах (`*_minor`) плюс `currency char(3)`, как в `CatalogPrice.PriceMinor`
(`CatalogEntities.cs:75-76`). Количества — `numeric(18,6)`, как в `catalog_stock.quantity` (Факт: тест показывает
`12.375000`, `IngestCatalogTests.cs:89`).

| Таблица | Ключ (уникальный) | Основные столбцы | Секционирование |
|---|---|---|---|
| `retail_branches` | `(tenant_id, id)`; уник. `(tenant_id, code)` | `name`, `code`, `address`, `is_active`, `connection_id` (касса этой аптеки), `timezone`, `created_at` | нет |
| `retail_items` | `(tenant_id, id)`; уник. `(tenant_id, connection_id, source_id)` | `branch_id`, `name`, `search_key`, `barcodes text[]`, `manufacturer`, `form_norm`, `dosage_norm`, `pack_qty`, `unit`, `category`, `is_deleted`, `source_version`, `first_seen_at`, `last_seen_at`, `content_hash` | нет |
| `retail_prices` | `(tenant_id, connection_id, item_id, valid_from)` | `branch_id`, `price_minor`, `currency`, `valid_to` (null = текущая) | нет |
| `retail_stock` (текущее состояние) | `(tenant_id, connection_id, item_id)` | `branch_id`, `quantity`, `cost_minor` (если есть), `as_of`, `loaded_at` | нет |
| `retail_sale_documents` (чеки) | `(tenant_id, sale_date, id)`; уник. `(tenant_id, connection_id, source_id, sale_date)` | `branch_id`, `sold_at timestamptz`, `doc_kind` (sale/return/storno), `number`, `total_minor`, `currency`, `is_deleted`, `source_version` | ключ готов (`sale_date`) |
| `retail_sale_lines` | `(tenant_id, sale_date, id)`; уник. `(tenant_id, connection_id, source_line_id, sale_date)` | `branch_id`, `document_id`, `item_id`, `quantity` (возврат < 0), `price_minor`, `amount_minor`, `discount_minor`, `cost_minor` null, `currency`, `is_deleted`, `source_version` | ключ готов (`sale_date`) |
| `retail_sales_daily` | `(tenant_id, branch_id, sale_date, item_id)` | `qty`, `revenue_minor`, `cost_minor`, `returns_qty`, `returns_minor`, `lines`, `currency` | нет |
| `retail_sales_daily_branch` | `(tenant_id, branch_id, sale_date, currency)` | `revenue_minor`, `receipts`, `returns_minor`, `returns_receipts`, `lines` | нет |
| `retail_item_branch_state` | `(tenant_id, branch_id, item_id)` | `last_sale_date`, `qty_30d`, `qty_90d`, `revenue_30d_minor`, `stock_qty`, `days_cover` | нет |
| `retail_load_state` | `(tenant_id, connection_id, data_group)` | `loaded_through_date`, `last_success_at`, `last_attempt_at`, `last_error_code`, `last_version` (водяной знак) | нет |
| `retail_payments` (необязательно, v1 — по решению) | `(tenant_id, sale_date, id)` | `document_id`, `method` (cash/card/other), `amount_minor` | ключ готов |

Зарезервированные имена (не создавать в v1): `retail_employees`, `retail_customers`, `retail_item_batches` (серии),
`retail_item_expiry` (сроки годности), `retail_prescriptions`.

Аптечные надстройки, не входящие в v1: серии, сроки годности, МНН (международное непатентованное название), рецептурность,
маркировка, поставщики и приходы, перемещения между аптеками, инвентаризация.

**Предп.** Если товары в FOM у каждой аптеки свои (своя БД, свои id), `retail_items` — это товар **аптеки**. Чтобы
сопоставить одинаковые товары сети, нужен ключ сопоставления: штрихкод, затем нормализованное «название + форма +
дозировка». Это будущая таблица `retail_item_groups`, в v1 её нет: сравнение аптек по товару идёт по штрихкоду.

---

## 2. Реестр модулей

### Минимальный механизм

* **Новая таблица** `organization_modules (tenant_id, module text, enabled_at, enabled_by, disabled_at)`, RLS FORCE.
  Существующую таблицу `tenants` не трогаем. Массив включённых модулей у организации получается чтением этой таблицы.
* **Интерфейс** `ISynectModule` в Application:
  * `Code` (например, `"retail"`);
  * `ToolTypes` — классы с `[McpServerToolType]`;
  * `ToolScopes` — карта инструмент → скоуп;
  * `Freshness(tenant)` — свои группы свежести;
  * `AttentionRules` — в v1 пусто;
  * `ConfigureServices(IServiceCollection)`.
* **Каталог модулей** `ModuleCatalog`: список `ISynectModule` из DI плюс `ModuleAccess.IsEnabledAsync(tenant, module)`
  с кешем на запрос.
* Ядро не ветвится по отраслям: оно знает только «инструмент X принадлежит модулю M».

### Что придётся тронуть в общем коде (только добавочные правки)

| Место | Правка | Факт |
|---|---|---|
| `McpServiceCollection.cs:89-104` | `.WithTools<…>()` для каждого модуля (или цикл по каталогу) и `filters.AddCallToolFilter(ModuleGate)` + `filters.AddListToolsFilter(ModuleToolList)` | регистрация сейчас статическая |
| `ToolCallFilter.cs:28-34` | скоупы новых инструментов (или опрос каталога в `RequiredScope`) | словарь статический |
| `ApiKey.cs:20-26` | константы `docs_write`, `docs_approve` и добавление в `KnownScopes` | |
| `AnswerFormat.cs` (`AnswerFormats.ByTool`) | формы ответов новых инструментов; тест `AnswerFormatTests.cs:13` требует запись для каждого инструмента | |
| `ToolExamples.cs` | узбекские примеры вопросов | |
| `SynectDbContext` + конфигурации + 1 миграция | `DbSet` и таблицы retail и `organization_modules` | |
| `Synect.Worker/Program.cs` | регистрация фоновой службы retail (вариант Б) | |

Объём (**Предп.**):
* ядро реестра — 150–250 строк: интерфейс, каталог, проверка доступа, два фильтра;
* правки существующих файлов — 20–40 строк;
* модуль retail — 2–3 тыс. строк: таблицы, загрузчик, агрегаты, около 10 инструментов.

### Как показывать инструменты только организациям с модулем

* **Вызов.** Внутренний фильтр вызова регистрируется **после** `ToolCallFilter`: когда он срабатывает, организация уже
  выбрана и записана в `McpCaller.Organization` (Факт, `ToolCallFilter.cs:75-80`). Если модуль не включён, фильтр отвечает
  ошибкой `module_not_enabled`. Аудит пишет внешний фильтр как обычно (`ToolCallFilter.cs:103-107`).
* **Список.** Фильтр `tools/list` убирает инструменты модуля, если модуль не включён ни у одной организации ключа.
  * **Факт:** список организаций ключа получается до контекста tenant через функции SECURITY DEFINER
    (`AccountsStage65.AppFunctions`, `PostgresFixture.cs`). Для модулей нужна такая же функция
    `synect_key_modules(key_hash)` — новая, существующие не меняются.
  * **Предп.:** у ключа учётной записи со смешанными организациями инструменты модуля видны, а вызов для организации без
    модуля получает отказ.
* **Защита существующего:** снимки 57 инструментов и тест `McpToolTests.cs:123` (точный список для ключа A) должны остаться
  зелёными — у тенанта A модуля нет.

---

## 3. Подключение кассы: варианты А и Б

### Вариант А — добавочные правки общей очереди и worker

| Место | Что добавить | Риск |
|---|---|---|
| `Connection.cs:5-21` | `AdapterKind.Retail = 5` | `TransportOf` по умолчанию «pull» (`Connection.cs:225`) — подходит |
| `ConnectionKinds.Of`/`DisplayName` (`Connection.cs:197-222`) | ветка retail; без неё получится `"retail"` в нижнем регистре | низкий |
| `SyncPlanner.cs:20-21` | `\|\| c.AdapterKind == AdapterKind.Retail` в Where | меняет запрос планировщика всех тенантов |
| `SyncDispatcher.cs:83` | провайдер для retail (без адаптера в реестре задание сразу падает с «No adapter for source») | общий цикл запуска |
| `ConnectionSyncService.cs:115-121` | ветка `AdapterKind.Retail => retailSync…` | низкий |
| `SyncScheduleCalculator.cs:382-390` | ничего: ночной слот по умолчанию | — |
| `AttentionTrigger.cs:39-47` | **обязательно**: `kind == Retail` → только `[Connection]` | см. ниже |
| `SyncRequestService.cs:115-120` | ветка проверки подключения | низкий |
| `SourceTools.cs:46-50` | ничего: `request_data_refresh` с `source=all` берёт только bank/edo | — |

Что даёт вариант А бесплатно:
* повторы с отложенным стартом (`NotBefore`);
* лимиты: глобальный (`MaxConcurrent`, по умолчанию 4) и на провайдера (`DefaultMaxConcurrentPerSource`, по умолчанию 2),
  Факт `QueueOptions.cs:6-17`;
* heartbeat, тайм-аут 1 ч и возврат в очередь при остановке (`SyncDispatcher.cs:192-235`);
* размыкатель цепи (`Connection.RecordSyncFailure`, `Connection.cs:138-153`).

Риски для существующих потоков:
* общий лимит 4 одновременно: 100 загрузок касс в окне 01:00–05:00 (`QueueOptions.cs:52-56`) делят слоты с банками и
  Didox;
* правки планировщика и диспетчера касаются всех тенантов;
* ошибка в ветке retail в `TickAsync` перехватывается на уровне тенанта (`SyncDispatcher.cs:63-67`), но код общий.

### Вариант Б — отдельная фоновая служба (рекомендуется)

Устройство службы:
* `RetailLoadService : BackgroundService`, регистрируется в процессе Worker (одна строка в `Synect.Worker/Program.cs`).
  Блокировку единственного экземпляра (`WorkerInstanceLock.cs:38`, advisory lock) служба получает бесплатно;
* своё расписание — по `SyncScheduleCalculator.NightlySlot` (публичный метод, без изменений) или по отдельному окну из
  своих настроек `Retail:Schedule`;
* своя параллельность (например, 8) и свой пул соединений.

Общий код, который затрагивается:
* только `Program.cs` воркера (+1 строка) и регистрация DI;
* очередь (`sync_jobs`), `SyncPlanner`, `SyncDispatcher`, `AttentionTrigger` не меняются.

Что придётся дублировать (**Предп.**, около 300–500 строк):
* цикл расписания;
* ограничение параллельности;
* тайм-аут на загрузку;
* повтор с отсрочкой;
* защита от повторного запуска одной загрузки;
* восстановление после рестарта.

Можно переиспользовать без изменений:
* `Connection.MarkSyncSucceeded`/`RecordSyncFailure`;
* `SyncRun.Start`/`Finish` (`SyncRun.cs:37`);
* `ISecretStore`;
* `TenantScopeRunner.InTenantAsync`.

**Важная ловушка (Факт).** `SyncRecovery.RecoverStaleAsync` на каждом тике помечает прерванными все `sync_runs` в
состоянии Running без живого задания в очереди, если прогон начат раньше `HeartbeatTimeout` (10 мин,
`QueueOptions.cs:29`) назад (`SyncPlanner.cs:82-90`). `RecoverAfterRestartAsync` при старте worker прерывает все Running
(`SyncPlanner.cs:56-65`). Отсюда два способа:
* (а) писать `sync_run` одним коротким шагом в конце загрузки (Start и Finish в пределах минут, длинная работа — до
  записи);
* (б) вести свой журнал `retail_load_runs` и обновлять `Connection.LastSuccessfulSyncAt`.

Рекомендация — (а). Тогда `get_data_freshness`, `SourceFreshnessQuery` и правила подключений «внимания» (`stale`,
`incomplete`) работают сами (Факт, `SourceFreshnessQuery.cs:61-81`, `AttentionRules.cs:179-196`, `AttentionRules.cs:265-270`).

Риск для существующих потоков:
* минимальный: служба делит с очередью только пул БД и CPU процесса;
* служба обязана задать `Maximum Pool Size` (см. п. 5).

### Как не допустить попадания нового типа в банковскую категорию «внимания»

* **Факт.** `AttentionTrigger.cs:43-46`: для `Accounting1C` — только Connection; для `Edo` — Documents; **всё остальное —
  Bank** (плюс Reconciliation). Новый `AdapterKind.Retail`, переданный в `AfterLoadAsync`, запустит банковские правила и
  сверку.
* Вариант Б: служба не вызывает `AfterLoadAsync`; плановые правила по-прежнему идут через
  `SyncDispatcher.cs:52 → PeriodicAsync`. Правила подключений сами учтут кассу:
  * `StaleAsync` — все активные подключения, кроме расширения 1С (`AttentionRules.cs:187`);
  * `IncompleteAsync` — все подключения, кроме Bank/File/1С, по `sync_runs.is_complete` (`AttentionRules.cs:265-270`).
* Вариант А: правка `AfterLoadAsync`: явный `switch` с веткой по умолчанию «только Connection». Тест (нужен новый код):
  «для каждого значения `AdapterKind`, кроме Bank и File, категория Bank не запускается».

### Существующие тесты, защищающие эти места

* `tests/Synect.Tests/Queue/QueueTests.cs` — тайм-аут (55), heartbeat (237, 261), планировщик (286);
* `Queue/ScheduleTests.cs` (50), `Queue/GracefulShutdownTests.cs`, `Deployment/WorkerInstanceLockTests.cs`;
* `Sync/ConnectionStateTests.cs` (размыкатель), `Attention/AttentionTests.cs` (идемпотентность 142, изоляция 297);
* `Freshness/SourceFreshnessTests.cs`, `OData/ODataAutoModeTests.cs`, `Mcp/McpToolTests.cs`;
* новые: `Safety/ToolSnapshotTests.cs`, `Safety/RlsCoverageTests.cs`.

---

## 4. SQL-профиль кассы (по образцу `clobus-bp-uz.json`)

Образец: **Факт** — JSON с комментариями, `key_property`, `version_property`, `deletion_property`, сущности с
`resource`/`filter`/`fields{source, transform, verify}` (`clobus-bp-uz.json:1-60`, модель — `ODataProfile.cs:15-142`).
Профили лежат в репозитории (`src/Synect.Application/OData/Profiles/`), клиент их не присылает. Для SQL сохраняем то же
правило.

Предлагаемый `src/Synect.Application/Retail/Profiles/fom-pharmacy-v1.json` (имена таблиц FOM — **Предп.**, пока нет
точного описания):

```jsonc
{
  "name": "fom-pharmacy-v1",
  "dialect": "mssql",                 // уточнить: СУБД FOM (п. 13)
  "min_server_version": "12.0",
  "entities": [
    {
      "entity": "items",
      "sql": "SELECT g.Id, g.Name, g.Barcode, g.Producer, g.RowVer FROM dbo.Goods g WHERE g.RowVer > @since ORDER BY g.RowVer, g.Id OFFSET 0 ROWS FETCH NEXT @limit ROWS ONLY",
      "key": ["Id"],
      "version": { "column": "RowVer", "kind": "rowversion" },   // или updated_at; без него — полная выгрузка + хеш
      "page": { "mode": "keyset", "by": ["RowVer", "Id"], "limit": 5000 },
      "fields": {
        "source_id": { "source": "Id", "transform": "string", "verify": true },
        "name": { "source": "Name", "transform": "string", "verify": true },
        "barcodes": { "source": "Barcode", "transform": "barcode_list", "verify": true },
        "manufacturer": { "source": "Producer", "transform": "string", "verify": true }
      }
    },
    { "entity": "stock",         "mode": "snapshot", "sql": "SELECT ... FROM dbo.Rests ...", "key": ["GoodId"] },
    { "entity": "sale_documents", "sql": "SELECT ... WHERE CheckDate >= @date_from AND CheckDate < @date_to ...", "key": ["CheckId"],
      "version": { "column": "RowVer", "kind": "rowversion" }, "doc_kind": { "source": "CheckType", "map": { "1": "sale", "2": "return", "3": "storno" } } },
    { "entity": "sale_lines",    "sql": "SELECT ... ", "key": ["LineId"], "parent": "sale_documents" }
  ],
  "forbidden_columns": ["*fio*", "*name_cashier*", "*phone*", "*card*", "*passport*", "*patient*", "*doctor*", "*recipe*"]
}
```

Безопасность (всё — новый код модуля):
* при загрузке профиля — разбор: ровно **один** оператор, начинается с `SELECT` или `WITH`, без `;`, комментариев, `INTO`,
  `EXEC`, `xp_`, DDL и DML;
* выбор только явных столбцов (без `*`), каждый столбец есть в `fields`;
* сверка столбцов с `forbidden_columns`: отказ при совпадении;
* выполнение в транзакции только на чтение (PostgreSQL: `SET TRANSACTION READ ONLY`; MSSQL: изоляция `SNAPSHOT` или
  `READ COMMITTED` и **учётная запись только с `db_datareader`** — в MSSQL это единственная надёжная гарантия);
* `CommandTimeout` 30–60 с на страницу, общий тайм-аут загрузки, лимит строк на прогон;
* постраничная выборка по ключу (keyset), без OFFSET на больших таблицах;
* параметры — только привязанные (`@since`, `@limit`, `@date_from`), никакой подстановки строк.

Признак изменения строки:
* лучше всего `rowversion`/`timestamp` (MSSQL) или `updated_at`;
* без признака — продажи грузим окном «последние N дней», с хешем содержимого и удалением отсутствующих **внутри окна и
  этого `connection_id`**. Ошибку IngestWriter (чистка по всей организации) не повторяем;
* остатки — снимок целиком (их немного: 5–15 тыс. на аптеку, **Предп.**).

Хранение доступа:
* **Факт:** `connection_secrets` шифруются Data Protection с привязкой к tenant, подключению и виду секрета
  (`DataProtectionSecretStore.cs:11-16`). Ключи лежат вне БД и копируются в бэкап (Док, `docs/deployment.md:130-133`);
* модуль переиспользует `ISecretStore` без изменений: вид секрета `sql_login`, в `Connection.Settings` — хост, порт и имя
  БД без пароля;
* `ConnectionCredentialsService` обслуживает только Bank/Edo (Факт, `ConnectionCredentialsService.cs:188`), поэтому у
  модуля будет свой тонкий сервис учётных данных.

Риски подключения по IP (**Предп.**):
* порт СУБД открыт в интернет — подбор пароля и уязвимости СУБД;
* динамический IP у провайдера аптеки;
* NAT;
* трафик без TLS, если на сервере не настроено шифрование;
* нагрузка на кассовый сервер днём;
* ночью ПК может быть выключен.

Сравнение:

| | IP напрямую | VPN (WireGuard) | Агент в аптеке (push) |
|---|---|---|---|
| Входящие порты в аптеке | да | нет (туннель) | нет |
| Шифрование | только если настроен TLS СУБД | да | да (HTTPS) |
| Работа за NAT/динамическим IP | плохо | да | да |
| ПК выключен ночью | загрузка не состоится | то же | агент отправит утром |
| Что ставить в аптеке | правило firewall | WireGuard на ПК/роутере | службу Windows + обновления на 100 ПК |
| Код Synect | загрузчик SQL | тот же загрузчик | новый приёмник `/ingest/retail/v1` (контракт 1С не трогаем) |
| Рекомендация | нет | **пилот и до ~20 аптек** | при 20+ аптеках или если VPN невозможен |

---

## 5. Сеть и аптеки

### Сравнение вариантов

| | (1) организация = юрлицо/сеть, аптека = филиал | (2) аптека = организация |
|---|---|---|
| Сетевой вопрос владельца | один SQL в одном tenant, агрегаты по `branch_id` | обход организаций: `OrganizationFanOut`, по 4 параллельно (Факт, `OrganizationFanOut.cs:11,28-31`) |
| Лимит 4 одновременных вызова на организацию (`McpOptions.cs:41`) | 4 на всю сеть: для одного владельца достаточно | 4 на каждую аптеку; на сетевой вопрос не действует (вызов без одной организации, `ToolCallGate.cs:68-80`) |
| Лимит 8 на учётную запись (`McpOptions.cs:44`) | не нужен (ключ одной организации) | ключ учётной записи; 8 одновременных вызовов на всю сеть |
| 60 в минуту на ключ (`McpOptions.cs:38`) | хватает | хватает; узкое место — время одного вызова |
| Тайм-аут 5 с (`McpOptions.cs:16`) | агрегаты укладываются | 100 организаций / 4 = 25 волн по 50–150 мс → 1,3–3,8 с только на запросы (**Предп.**): на грани |
| Аудит | одна строка `tool_audit_log` | строка на **каждую** организацию плюс строка `account_tool_audit_log` (Факт, `ToolCallFilter.cs:119-136`): 100 строк на вопрос |
| Диспетчер очереди | +0 тенантов | +100 тенантов: каждый тик (10 с) для каждого — восстановление, планирование, плановое «внимание» (Факт, `SyncDispatcher.cs:43-61`) |
| Изоляция аптек | внутри одной организации (если аптеки — разные юрлица, это вопрос В1) | RLS |

**Рекомендация — вариант (1)** при условии ответа на В1.

### Выдержат ли очередь и worker ночную загрузку 100 подключений

Исходные (**Предп.**): чеки за сутки — около 1 000 строк на аптеку; инкремент товаров маленький; остатки — 5–15 тыс. строк.
Одна загрузка при хорошем канале — 10–60 с, при плохом — минуты.

* **Вариант А:**
  * окно 4 ч (`QueueOptions.cs:52-56`), провайдер retail — по умолчанию 2 одновременно, общий лимит 4 (`QueueOptions.cs:6-17`);
  * 100 загрузок / 2 = 50 последовательных слотов → в среднем ≤ 4,8 мин на загрузку. При минуте на загрузку
    укладываемся;
  * слоты делятся с банками и Didox; лимиты меняются только конфигурацией.
* **Вариант Б:** своя параллельность 6–10 на удалённые соединения. Узкое место — каналы аптек, а не Synect.
* **Запись по организации.** Вариант (1): 100 загрузок в одном tenant — без блокировок, если ключи записи включают
  `connection_id`/`branch_id`, а агрегаты пересчитываются по (branch, date). Вариант (2): изоляция полная.
* **Недоступность кассового ПК ночью:**
  * повтор каждые 30–60 мин до 08:00;
  * затем дневная попытка в «тихое» время по вашему решению;
  * `retail_load_state.loaded_through_date` честно показывает отставание (п. 7);
  * размыкатель — `RecordSyncFailure`, порог из настроек.
* **max_connections = 60** (Факт, `deploy/postgresql/synect.conf:4`):
  * в `appsettings*.json` и `deploy/env/*.example` не задан `Maximum Pool Size` (Факт: поиск ничего не нашёл);
    у Npgsql по умолчанию до 100 соединений на строку подключения в процессе (**Предп.**, поведение библиотеки);
  * уже сейчас API и Worker теоретически могут вместе превысить 60;
  * службе retail нужен свой пул ≤ 10 и параллельность не больше пула;
  * для API и Worker стоит задать лимит пула конфигурацией (это вне рамок задачи — вопрос эксплуатации).

---

## 6. Инструменты модуля retail

Общие параметры:
* `organization` — добавляется ядром автоматически (Факт, `OrganizationParameter.cs:30-41`);
* `branch` — код или название аптеки, `"all"` по умолчанию;
* `from`, `to` (ISO-даты);
* `limit`, `cursor` — как в существующих инструментах.

| Инструмент | Параметры | Источник |
|---|---|---|
| `retail_sales_summary` | `from`, `to`, `branch`, `group_by` = day/week/month/branch, `compare_to` = previous_period/last_year | `retail_sales_daily_branch` |
| `retail_top_items` | `from`, `to`, `branch`, `metric` = revenue/quantity/margin, `direction` = top/bottom, `category`, `limit`; для bottom — только товары с остатком > 0 | `retail_sales_daily` + `retail_stock` |
| `retail_item_sales` | `item` (поиск или id), `from`, `to`, `branch`, `granularity` | `retail_sales_daily` |
| `retail_compare_branches` | `from`, `to`, `metric`, `branches` | `retail_sales_daily_branch` |
| `retail_stock` | `item`, `branch`, `only_positive`, `value_at` = price/cost | `retail_stock` + `retail_prices` |
| `retail_stale_stock` | `branch`, `days_without_sales` (60/90/180), `min_value_minor` | `retail_item_branch_state` |
| `retail_stock_cover` | `branch`, `item`, `window_days` (30), `below_days`, `above_days` | `retail_item_branch_state` |
| `retail_returns` | `from`, `to`, `branch`, `group_by` = item/branch/day | `retail_sales_daily` |
| `retail_prices` | `item`, `branch`; разброс по аптекам, дата последнего изменения | `retail_prices` |
| `retail_find_items` | `query` (рус/узб/латиница/штрихкод), `branch`, `limit` | `retail_items` |

* Собрать из существующих без изменения: показ подключений касс в `get_data_freshness`, `get_connections_overview` и
  `list_organizations` уже работает (они читают все подключения). Аналитики продаж в Synect нет: `get_1c_stock`/`get_1c_prices`
  читают каталог 1С, «there are no sales or turnover there» (Факт, `McpServiceCollection.cs:81`).
* Переиспользуем внутренние части: `ToolRunner` (конверт ответа, `data_freshness`, заметки), `Presenter`, `AnswerFormats`,
  `OrganizationScopeResolver`, `Sql`/`AnalyticsContext`.

### Поиск товаров

* **Сейчас (Факт):** каталог 1С ищет `strpos(i.search_name, key) > 0` (`CatalogQueries.cs:215-223`). Индекс
  `gin (tenant_id, search_name gin_trgm_ops)` есть (`CatalogIngest.cs:380`), но `strpos` его **не использует**: индекс
  `gin_trgm_ops` работает с `LIKE`/`ILIKE`/`%`/`word_similarity`, а не со `strpos` (**Предп.** по документации pg_trgm). Значит,
  внутри tenant идёт перебор строк. На 15 тыс. товаров это терпимо, на 1,5 млн в сети — нет.
* **Нужно:**
  1. `search_key` = `NormalizeText(name)` (транслитерация в латиницу, нижний регистр);
  2. фармацевтическая нормализация в модуле:
     * дозировки: `мг/mg/mq → mg`, `мкг/mcg/µg → mcg`, `мл/ml → ml`, `г/g → g`, `МЕ/IU/XB → iu`;
     * формы: `таб/табл/таблетки/tab/tabletka → tab`, `капс/caps/kapsula → caps`, `р-р/раствор/eritma/solution → sol`,
       `амп/ampula → amp`, `сироп/sirop/syrup → syr`, `мазь/malham/ointment → ung`;
     * фасовка: `№10/N10/x10/10 шт → n10`;
     * узбекская латиница и кириллица: `o‘/oʻ/o'/ў → o`, `g‘/ғ → g`, `q/қ`, `h/ҳ`, все варианты апострофа;
  3. отдельные поля `form_norm`, `dosage_norm`, `pack_qty` для точных фильтров;
  4. запрос: точный штрихкод → `search_key ILIKE '%' || :q || '%'` (использует индекс trgm) → сортировка
     `word_similarity(:q, search_key) DESC`; при пустом результате — `search_key % :q` (нечёткий поиск).
* **Предп.:** аптеки чаще всего ищут по торговому названию и дозировке («парацетамол 500»). Нормализация дозировки важнее
  нечёткого поиска.

### Скрытие у организаций без модуля

Фильтры списка и вызова из п. 2. Тест (нужен новый код): «ключ организации без retail не видит `retail_*` в `tools/list`
и получает `module_not_enabled` при вызове».

---

## 7. Пустые данные: четыре состояния

Образец (**Факт**):
* `ToolRunner.cs:287-312` различает:
  * «нет подключённых источников»;
  * «подключение не Active»;
  * «никогда не загружалось успешно»;
  * «загружено давно» (порог `Mcp:StaleAfter` 36 ч, `McpOptions.cs:25`);
  * «последняя загрузка неполная»;
* для 1С — свежесть по группам данных: fresh / stale / never_received (`IngestFreshnessGroups.cs:9-29`).

Для retail свежесть считается по **аптеке и группе данных** (items, stock, sales) из `retail_load_state`. Блок
`retail_freshness` в каждом ответе модуля:
`[{branch, group, state, loaded_through, last_success_at, last_attempt_at}]`.

| Состояние | Условие | Заметка (notes) |
|---|---|---|
| `not_connected` | модуль включён, у аптеки нет подключения кассы | «Касса аптеки «Чиланзар-3» не подключена: по ней данных нет.» |
| `never_loaded` | подключение есть, успешной загрузки нет | «Данные аптеки … ещё не загружались.» |
| `load_failed` | последняя попытка неуспешна (и после неё нет успеха) | «Последняя загрузка аптеки … не удалась 27.11 в 02:10; данные на 25.11.» |
| `stale` | успешная загрузка старше 36 ч | «Данные аптеки … загружены 25.11, больше 36 ч назад.» |
| `period_not_covered` | `to` > `loaded_through` | «Продажи за 28.11 ещё не загружены (загрузка раз в сутки ночью); показано по 27.11.» |
| `no_data_in_period` | период покрыт загрузкой, строк 0 | «За период продаж по аптеке … не было.» (это **факт**, а не пробел в данных) |

Сеть: если часть аптек не загружена, ответ всё равно даётся, но с заметкой «итог без аптек: …» и списком аптек. Сумма никогда
не выдаётся за «всю сеть», если не хватает хоть одной аптеки.

Дополнения к `docs/model-instructions.md` (новый раздел «Аптеки», включать при модуле retail):
1. Перед цифрой по сети прочитай `retail_freshness`. Если у части аптек данных нет, назови итог «по N из M аптек» и
   перечисли недостающие.
2. «Продаж не было» говори только при состоянии `no_data_in_period`. При `period_not_covered`, `never_loaded`,
   `load_failed` и `not_connected` говори, что данных нет, и почему.
3. Данные кассы загружаются раз в сутки: сегодняшних продаж нет — это не ошибка.
4. Остатки — на момент `as_of`, а не «сейчас».
5. Не называй товар «неликвидом» или «залежавшимся» без слов «по данным кассы за N дней».
6. Себестоимость и маржу показывай, только если ответ их вернул.
7. Не утверждай документы организации сам (п. 9).

---

## 8. Агрегаты, объём, секционирование

Лимит вызова — 5 с (Факт, `McpOptions.cs:16`). Агрегаты:
* `retail_sales_daily_branch` — для сводок и сравнения аптек;
* `retail_sales_daily` — для топа, товара и возвратов;
* `retail_item_branch_state` — для залежавшихся товаров и покрытия запаса.

Месячный агрегат по товару нужен, если запросы за год по товару окажутся медленными (решаем после замеров).

Пересчёт по затронутым ключам:
* загрузчик собирает множество `(branch_id, sale_date)` по вставленным, изменённым и удалённым строкам чеков;
* в той же транзакции: `DELETE` агрегатов по этим ключам + `INSERT … SELECT … GROUP BY` из `retail_sale_lines`;
* образец подхода — `CounterpartyMonthlyRefresher` (Факт, `src/Synect.Application/Analytics/Totals/CounterpartyMonthlyRefresher.cs`);
* `retail_item_branch_state` — после загрузки аптеки, по всем позициям этой аптеки с остатком > 0 или продажей за 90 дней.
  Это около 15 тыс. строк (**Предп.**) — дёшево. Окна 30/90 дней сдвигаются каждый день, поэтому пересчитываем всю
  аптеку, а не только затронутые ключи.

Оценка объёма для 100 аптек (**Предп.**):

| Данные | Строк в год | С индексами |
|---|---|---|
| `retail_sale_lines` (1 000/день × 100) | ~36,5 млн | ~12–16 ГБ |
| `retail_sale_documents` (~300 чеков/день × 100) | ~11 млн | ~2–3 ГБ |
| `retail_sales_daily` (~600 товаров/день × 100) | ~22 млн | ~3–4 ГБ |
| `retail_sales_daily_branch` | ~36,5 тыс. | мало |
| `retail_items` (до 15 тыс. × 100) | ~1,5 млн (не растёт) | ~0,5–0,8 ГБ |
| `retail_stock` (текущее) | ~1,5 млн (не растёт) | ~0,3 ГБ |
| Ежедневная история остатков (вопрос В7) | ~550 млн | ~60+ ГБ — **не рекомендуется** |

Итог без истории остатков: около 20–25 ГБ за первый год.

Требования к серверу (**Предп.**):
* 8–16 ГБ ОЗУ (сейчас `shared_buffers = 768MB`, Факт `synect.conf:5`, — сервер, судя по всему, 3–4 ГБ);
* SSD 200+ ГБ с запасом под 14 дней дампов;
* `pg_dump` 25 ГБ займёт десятки минут — окно бэкапа 03:30 Ташкента (Док, `docs/deployment.md:132`) пересекается с ночной
  загрузкой касс 01:00–05:00.

Секционирование:
* **Рекомендация.** В v1 без секций, но ключи готовы: первичный ключ `(tenant_id, sale_date, id)`, все уникальные
  индексы содержат `sale_date`, все индексы начинаются с `tenant_id`. Переход на месячные секции — до 20-й аптеки или
  при ~30 млн строк.
* **SQLite.** Логические тесты строят схему из модели EF (`EnsureCreatedAsync`, Факт, `TestHost.cs:116-117`). Секции
  создаются только сырым SQL в миграции PostgreSQL, поэтому SQLite получит обычную таблицу: логику это не ломает. Нужно
  только, чтобы ключ модели EF совпадал с ключом секционированной таблицы.
* **RLS на секционированных таблицах:** политика на родителе применяется при запросах через родителя (**Предп.**, поведение
  PostgreSQL). Тест `RlsCoverageTests` проверит родителя. Секции тоже имеют `tenant_id` и попадут в проверку, поэтому
  правило «FORCE на каждой секции» придётся либо выполнять, либо явно исключить секции из теста.
* Перевод обычной таблицы в секционированную — это перезапись данных (новая таблица и перенос). При 30 млн строк это окно
  обслуживания в минуты или десятки минут.

---

## 9. Профиль и документы организации (СОП)

Только новые таблицы, RLS FORCE:
* `org_profile_facts` — `(tenant_id, branch_id null, fact_key)` уникально; `value jsonb`, `value_hash`, `version`,
  `updated_at`, `updated_by_api_key_id`. История — в `org_profile_fact_history` (append-only).
* `org_documents` — `(tenant_id, id)`; `doc_type` (sop/policy/instruction), `title`, `branch_id null`, `created_at`.
* `org_document_versions` — `(tenant_id, document_id, version)`; поля:
  * `status`: draft → in_review → approved → archived;
  * `body text`, `body_hash`;
  * `depends_on text[]` (ключи фактов) и `depends_hash` — SHA-256 значений этих фактов на момент создания версии;
  * `created_by_api_key_id`, `approved_by text`, `approved_at`, `approved_by_api_key_id`.
* Признак «устарел» вычисляется **при чтении**: хеш текущих значений `depends_on` ≠ `depends_hash` → `outdated = true`, а в
  ответе — какие факты изменились. Хранить его не нужно. Хеширование — по образцу `JsonHasher`
  (Факт, `src/Synect.Application/Common/JsonHasher.cs`).

Скоупы:
* `docs_write` — профиль, черновики и новые версии;
* `docs_approve` — утверждение;
* добавить в `ApiKey.KnownScopes` (Факт, `ApiKey.cs:26`) и в `ToolCallFilter.RequiredScopes` (`ToolCallFilter.cs:28-34`).

`tool_audit_log.details` (Факт: заполняется из `McpCaller.AuditDetails`, `ToolCallFilter.cs:123,185-186`):
`{document_id, version, action, status_from, status_to, body_hash, depends_hash, changed_fact_keys, approved_by_present}`.
Текста документа там нет.

**Важно (Факт):** аргументы инструмента пишутся в `tool_audit_log.parameters` целиком, строки обрезаются до 200 символов,
скрываются только имена со словами key/token/secret/password/authorization/credential (`ToolCallFilter.cs:54`,
`ToolCallFilter.cs:190-208`). Аргумент `body` попадёт в аудит первыми 200 символами. Нужна добавочная правка списка
`SecretNames` (например, `body`, `document_text`) или параметр с именем, которое уже скрывается. Это правка общего кода.

Утверждение и модель:
* инструмент `approve_document_version(document_id, version, approved_by)` требует `docs_approve`;
* описание инструмента и `model-instructions.md`: «Никогда не вызывай approve_document_version по своей инициативе и не
  предлагай утвердить. Вызывай только если пользователь в последнем сообщении прямо сказал утвердить эту версию, и
  передай в approved_by имя, которое назвал пользователь»;
* рекомендация к В6: скоуп `docs_approve` выдаётся отдельным ключом, а не ключом с `read`.

Бэкап:
* **Факт/Док:** ежедневный `pg_dump` хранится 14 дней в `/var/backups/synect` на **том же сервере** (`synect-backup:2-4`,
  `docs/deployment.md:16,130-133`). Проверка восстановления запускается вручную (`synect-restore-test:1-7`);
* документы и профиль нельзя загрузить заново, поэтому нужно:
  1. копировать бэкап за пределы сервера;
  2. архивировать WAL / PITR или делать отдельный дамп таблиц `org_*` раз в час;
  3. запускать `synect-restore-test` по таймеру со сравнением числа строк `org_*`;
  4. ставить этап 6 только после этого.

---

## 10. ПДн

* Клиентов не храним. Сотрудников в v1 нет (имена таблиц зарезервированы).
* Белый список на уровне профиля:
  * SQL выбирает только перечисленные столбцы (п. 4), `forbidden_columns` блокирует ФИО кассира, телефон, карту
    лояльности, паспорт, пациента, врача, рецепт;
  * сырой слой retail хранит **только преобразованные поля** из белого списка, а не исходную строку. В отличие от банка, где
    `raw_objects.payload` — ответ источника целиком (Факт, `IngestWriter.cs:218-235`, `RawObjectStore.cs`);
  * если сырой слой для отладки нужен, retail пишет в `raw_objects` тот же белый список, `object_type = 'retail.*'`.
* Признак рецептурности (`is_prescription bool`) допустим, номер рецепта — нет.
* Тест (нужен новый код): каждый ключ JSON в `raw_objects` с `object_type LIKE 'retail.%'` входит в белый список профиля;
  профиль с запрещённым столбцом не загружается.

---

## 11. Страховочные тесты (добавлены, код не менялся)

| Файл | Что проверяет | Результат |
|---|---|---|
| `tests/Synect.Tests/Safety/ToolSnapshotTests.cs` | снимки ответов **всех 57** инструментов (`Snapshots/tools/*.json`, 57 файлов) на детерминированных данных `McpFixture` (тенант A, ключ только `read`); у 4 пишущих инструментов снимается отказ по скоупу, они ничего не меняют; отдельный тест: список `tools/list` = 57 = набор снимков | зелёный, стабилен в 4 повторах подряд |
| `tests/Synect.Tests/Safety/RlsCoverageTests.cs` | у **каждой** таблицы с `tenant_id` (найдена по каталогу, без ручного списка) ENABLE + FORCE и политика по `app.tenant_id`; все такие политики — `FOR ALL` | зелёный |
| `tests/Synect.Tests/Safety/IngestCrossSourceDefectTests.cs` | (1) предпосылка: два ingest-ключа одной организации → одно подключение, у `catalog_stock` нет столбца источника — зелёный; (2) полная выгрузка остатков ключа A не должна удалять остатки ключа B; (3) то же для товаров | (2) и (3) пропускаются с причиной; при `SYNECT_RUN_KNOWN_DEFECTS=1` падают: удалено 3 из 3, помечен удалённым 1 из 1 |

Список 57 инструментов (Факт, `McpToolTests.cs:18-39`):

* get_data_freshness, request_data_refresh;
* get_account_balances, get_balance_history, get_balance_stats, get_cash_flow, get_largest_transactions,
  get_transactions_for_day, find_idle_accounts, check_balance_integrity;
* find_counterparties, get_counterparty_payments, get_top_counterparties, get_counterparty_summary,
  compare_counterparty_periods, get_counterparty_changes, get_payments_without_documents, get_counterparty_concentration;
* get_documents_awaiting_our_signature, get_documents_awaiting_partner_signature, get_document_counts,
  get_rejected_documents, search_documents, get_largest_documents, get_vat_summary;
* get_paid_documents, get_unpaid_documents, get_partially_paid_documents, get_unmatched_payments, get_signed_unpaid_acts,
  get_multi_document_payments, get_amount_differences, get_payments_without_reference, get_payment_delay_stats,
  get_account_mismatches, get_possible_duplicate_payments, get_counterparty_balance_estimate, get_match_details,
  confirm_match, reject_match;
* get_attention_items, get_attention_summary, update_attention_item;
* list_organizations, get_portfolio_overview, get_connections_overview;
* get_1c_documents, get_1c_payment_orders, get_1c_settlement_balances, get_1c_bank_account_balances,
  compare_bank_with_1c, compare_didox_with_1c, compare_bank_balances_with_1c, compare_counterparty_with_1c;
* get_1c_stock, get_1c_stock_summary, get_1c_prices.

Пишущие (4): request_data_refresh, confirm_match, reject_match, update_attention_item.

Побочная находка снимков (Факт):
* в 6 инструментах строки с равным ключом сортировки (два платежа одного дня, строки разных счетов за один день) идут в
  порядке сгенерированного id (UUIDv7). Порядок стабилен в одной базе, но различается между базами: compare_bank_with_1c,
  get_unmatched_payments, check_balance_integrity, get_balance_history, get_counterparty_payments, get_transactions_for_day;
* в снимках эти массивы сравниваются как множества;
* для `get_balance_history` граница страницы (лимит 50 при 93 строках) зависела от этого порядка, поэтому снимок берётся
  с `limit = 200`;
* исправлять не требуется — это лишь причина нестабильности.

Может ли дефект проявиться уже сейчас:
* **да** — две базы 1С (или две копии расширения) одной организации, каждая со своим ingest-ключом. Ключи попадают на одно
  подключение (Факт, `IngestKeys.cs:67-71,89-91`). Полная выгрузка одной базы:
  * удаляет из `catalog_prices`/`catalog_stock` и пишет в `ingest_removed_rows` строки другой базы
    (`IngestWriter.cs:278-294`);
  * помечает удалёнными строки остальных таблиц (`IngestWriter.cs:253-270`);
* OData + push одновременно — **нет**: запрещено правилом и индексом (`OneCConnectionRule.cs:15-29`,
  `OneCFreshOData.cs:39`), отключённому подключению приёмник отказывает (`IngestService.cs:141-145`);
* при **смене** источника (отключили расширение, включили OData) первая полная выгрузка OData удалит или пометит удалёнными
  строки расширения, которых нет в выгрузке. Возможно, это желаемое поведение, но его стоит явно описать.

Тесты, которым нужен новый код (только перечень):
1. каждый тип подключения (`AdapterKind`) имеет обработчик: в `ConnectionSyncService`/`SyncRequestService` или явно помечен
   как push;
2. новый тип не запускает категорию Bank в `AttentionTrigger.AfterLoadAsync`;
3. сырой слой retail содержит только ключи белого списка (без ПДн); профиль с запрещённым столбцом отклоняется;
4. SQL-профиль: отказ на второй оператор, `;`, DML/DDL, `*`, незаявленный столбец;
5. инструменты модуля не видны и не вызываются у организации без модуля;
6. полная выгрузка retail чистит строки только своего `connection_id` и окна;
7. `approve_document_version` без `docs_approve` — отказ; `details` аудита не содержит текста документа;
8. признак «устарел» меняется при изменении зависимого факта и не меняется при изменении постороннего.

---

## 12. Дублирование между будущими модулями

* **Где возникнет:**
  * загрузчики: расписание, пагинация, водяной знак версии, повторы, журнал прогона;
  * агрегаты: пересчёт по затронутым ключам, окна 30/90 дней;
  * инструменты: разбор периода и филиала, блок свежести по филиалу и группе, состояния п. 7, сравнение периодов;
  * поиск: нормализация названий.
* **Порог выноса:** правило трёх — выносим в общее, когда третий модуль (services или education) повторяет код, или раньше,
  если в одной копии исправили ошибку, а в другой нет.
* **Исключение — с первого дня общее:** то, от чего зависит безопасность:
  * валидатор SQL-профиля;
  * фильтр ПДн и белый список сырого слоя;
  * фильтр модулей (список и вызов);
  * RLS-проверка (`RlsCoverageTests` уже общий).
* Схемы таблиц не обобщаем (решение владельца). Общее — только код процессов.

---

## 13. Чек-лист пилотной аптеки FOM

1. **СУБД и версия:** MSSQL / Firebird / PostgreSQL / другое; точная версия; кодировка (cp1251/UTF-8); коллация.
2. **Схема:**
   * таблицы и представления товаров, остатков, чеков, строк чеков, цен, возвратов и сторно;
   * DDL или выгрузка `INFORMATION_SCHEMA`;
   * есть ли готовые представления для отчётов.
3. **Стабильные идентификаторы:** id товара (не меняется ли при переоценке), id чека, id строки; уникальны ли они в пределах
   аптеки; что происходит с id при переустановке или восстановлении БД.
4. **Признак изменения:** `rowversion`/`timestamp`/`updated_at`; меняются ли закрытые чеки задним числом.
5. **Возвраты и сторно:** отдельный документ или отрицательная строка; ссылка на исходный чек; отмена чека до закрытия смены.
6. **Деньги:** валюта, единица (сум/тийин), скидки на строку и на чек, НДС, округление; есть ли себестоимость.
7. **Остатки:** где лежат (таблица или расчёт из движений); единицы (упаковка или штука при дробной продаже); время
   актуальности.
8. **Штрихкоды:** несколько на товар; внутренние коды.
9. **Топология:** одна БД на аптеку или центральная БД сети; где стоит сервер (кассовый ПК или отдельный сервер); копия БД
   (как и когда делается) — уточнить, что значит «копия БД кассового сервера».
10. **Доступ:**
    * можно ли создать учётную запись только на чтение (`db_datareader`) или представления;
    * порт и IP;
    * статический ли IP;
    * есть ли VPN или роутер, на который можно поставить WireGuard.
11. **Работает ли ПК ночью:** часы работы аптеки, выключают ли ПК, окно для загрузки.
12. **ПДн в БД:** поля кассира, покупателя, карты лояльности, рецепта — чтобы занести их в `forbidden_columns`.
13. **Объём:** число товаров, чеков и строк в день, глубина истории.
14. **Юридическое:** согласие владельца на перенос данных и место размещения (вопрос открыт).

---

## 14. Порядок этапов и параллельность с пилотом бухгалтеров

Можно параллельно с пилотом бухгалтеров (не трогают таблицы 1С, приёмник, банк, Didox, сверку и «внимание»):
* этапы 0–5 (п. 0). Условие — снимки 57 инструментов и `RlsCoverageTests` зелёные на каждом шаге;
* миграции только создают новые таблицы;
* правки общих файлов — только добавочные: регистрация инструментов, скоупы, формы ответов.

Нельзя параллельно:
* исправление дефекта IngestWriter — меняет приёмник 1С. Нужен столбец источника или ключа в 16 таблицах или правило
  «полная выгрузка по ключу». Делать после проверки 1С на реальных данных или по отдельному решению;
* вариант А загрузки — правит общую очередь, планировщик и `AttentionTrigger`;
* документы организации (этап 6) — только после выноса бэкапа за пределы сервера и PITR;
* правка `ToolRunner` для фильтра источников по модулю (если ответ на В2 «да») — меняет ответы всех 57 инструментов; снимки
  это покажут.

---

## 15. Уточнение к п. 3: `AdapterKind` подключения кассы в варианте Б (28.11.2026)

Подключение кассы — строка в `connections`, у которой обязательно есть `adapter_kind`.

**Значение.** Новое значение `AdapterKind.Retail = 5`.
* Факт: столбец хранит **имя** значения строкой: `HasConversion<string>().HasMaxLength(32)` (`EntityConfigurations.cs:93`),
  `character varying(32)` (`InitialCreate.cs:36`). В БД появится `'Retail'`.
* Факт: ограничений CHECK на `adapter_kind` нет. Единственное условие в БД — частичный индекс
  `ux_connections_one_active_1c` с фильтром `adapter_kind = 'Accounting1C'` (`OneCFreshOData.cs:39-43`), на кассу он не действует.
  Миграция не нужна.
* Использовать `Bank` или `Edo` нельзя: подключение попадёт в банковые и эдо-ветки (планировщик, `AttentionTrigger`, проверку
  доступа).
* Название `Retail`, а не `Pos`, выбрано потому, что тип описывает модуль, а не конкретную кассу. Конкретное ПО задаётся
  в `source_code`: `fom`.

**Какие общие места придётся тронуть (все правки добавочные):**

| Место | Обязательно? | Что будет без правки (Факт) |
|---|---|---|
| `Connection.cs:5-21`, enum `AdapterKind` | да | иначе значения нет |
| `ConnectionKinds.Of` (`Connection.cs:197-204`) | нет | ветка по умолчанию `adapterKind.ToString().ToLowerInvariant()` → `"retail"` |
| `ConnectionKinds.DisplayName` (`Connection.cs:210-222`) | желательно | по умолчанию отдаётся сам `source_code` (`"fom"`): пользователь и модель увидят «fom» |
| `ConnectionKinds.TransportOf` (`Connection.cs:225`) | нет, но см. ниже | всё, кроме расширения 1С и файлов, считается `pull`, поэтому `IsSyncable = true` (`Connection.cs:61`) |
| Создание подключения в DevTools | да, своя команда | `create-connection` принимает только коды адаптеров из реестра (`list-sources`) или `--kind onec_*` (`Program.cs:221-228`); `ConnectionCredentialsService` отказывает всему, кроме Bank/Edo (`ConnectionCredentialsService.cs:188`) |
| `get_connections_overview` (`PortfolioQueries.cs:124-131`) | нет | покажет подключение с `connection_kind = "retail"`, `transport = "pull"`, свежестью по `last_successful_sync_at` |
| `AttentionRules.ConnectionEntry` (`AttentionRules.cs:162-165`) | нет | `kind = "retail"` |
| Проверки `adapter_kind` в БД | нет | их нет (см. выше) |

**Что произойдёт с таким подключением, если планировщик его не планирует:**

* `SyncPlanner` — **ничего**. Фильтр перечисляет типы явно: Bank, Edo, 1С по OData (`SyncPlanner.cs:20-21`). Заданий для
  кассы не появится.
* `SyncDispatcher` — тоже ничего, пока задание не появилось. Появиться оно может двумя путями (Факт):
  1. `request_data_refresh` с `connection_id` кассы. Фильтр по `source` пропускает только Bank/Edo, но **при явном
     `connection_id` фильтр по типу не применяется** (`SourceTools.cs:46-51`). `RequestSyncAsync` проверяет только
     `IsSyncable` (`SyncRequestService.cs:34`), а он `true`. Задание ставится в очередь, диспетчер не находит адаптер с
     таким `source_code` и сразу завершает задание как Failed: «No adapter for source» (`SyncDispatcher.cs:83-88`).
     Данные и счётчики сбоев подключения не меняются, но в `sync_jobs` остаётся неудачное задание, а модель получает в
     ответе `queued`.
  2. Реактивация подключения из NeedsAttention (`SyncRequestService.ReactivateAsync`) не дойдёт до очереди: проверка
     отвечает «Adapter kind Retail is not supported yet» (`SyncRequestService.cs:115-120`), и подключение остаётся в
     NeedsAttention.

  Чтобы закрыть путь 1, есть два варианта: (а) `TransportOf` возвращает для Retail отдельное значение (например,
  `"module"`), и `IsSyncable` становится `false` — правка `Connection.cs:225`; (б) служба retail сама обрабатывает такие
  задания. Рекомендация — (а): одна строка, и дальше очередь кассу не видит.
* «Внимание» (всё — категория Connection, банковые правила не затрагиваются, потому что служба не вызывает
  `AfterLoadAsync`):
  * `connection.needs_attention` (Critical) — если служба переведёт подключение в NeedsAttention (`AttentionRules.cs:174-178`);
  * `connection.stale_data` (High) — для **любого** активного подключения, кроме расширения 1С, если
    `LastSuccessfulSyncAt` (или `CreatedAt`) старше 36 ч (`AttentionRules.cs:179-196`, порог `AttentionOptions.cs:13`).
    Если служба не вызывает `Connection.MarkSyncSucceeded`, через 36 ч после создания появится высокий пункт «данные
    устарели»;
  * `connection.incomplete_load` (High) — для типов, кроме Bank/File/1С, по последнему успешному `sync_run` с
    `is_complete = false` (`AttentionRules.cs:265-270`). Без `sync_runs` пункт не появится.
* Свежесть: `SourceFreshnessQuery` включает кассу в `data_freshness` всех инструментов этой организации
  (`SourceFreshnessQuery.cs:61-81`). Пока успешной загрузки нет, к каждому ответу добавляется заметка «… has never been
  loaded successfully» (`ToolRunner.cs:302-303`). Если организация — ещё и клиент бухгалтеров, это изменит их ответы
  (вопрос В2).
* Плановая проверка учётных данных воркера (`SyncWorker.cs:160`) и `ConnectionCredentialsService` касаются только Bank/Edo —
  кассу они не трогают.
