Снимок на 28.11.2026 до C1.1: пункты про AddSynectModule, свежесть и AttentionTrigger закрыты в C1.1.
# Аудит Synect перед проектированием Education Analytics (28.11.2026)

Задача только на чтение: код, миграции, конфигурация и данные не менялись; добавлен только этот файл.

**Важно о срезе.** Аудит сделан по рабочей копии ветки `main` (последний коммит `3b162c9`). В ней лежит **незакоммиченная
работа над реестром модулей и модулем retail** (аптеки): `src/Synect.*/Modules/`, `src/Synect.Domain/Retail/`,
`src/Synect.Application/Retail/`, миграции `20261127191919_OrganizationModules` и `20261128180241_RetailTablesV1`, правки
`Connection.cs`, `SynectDbContext.cs`, `ToolCallFilter.cs`, `McpServiceCollection.cs` и др. Во время аудита в
`src/Synect.Application/Retail/` появлялись новые файлы (`RetailWriter.cs`, `RetailConnectionService.cs`), то есть
работа идёт параллельно. Всё, что ниже помечено **[WIP]**, есть только в рабочей копии и ещё не в истории git.
Проектный отчёт по этой работе: `docs/retail-module-design-2026-11-28.md` (тоже не закоммичен).

---

## 1. СУБД и стек

| Что | Факт | Где |
|---|---|---|
| СУБД | **PostgreSQL**. MS SQL не используется нигде. Версия на машине разработчика и в замерах — PostgreSQL 18 | `README.md` (разделы «Bank statement files», «Accounts»), `deploy/postgresql/synect.conf`, `db/create-roles.sql` |
| Платформа | .NET 10 (`net10.0`, SDK 10.0.100), C# latest, nullable, `InvariantGlobalization=true` | `global.json`, `Directory.Build.props` |
| Доступ к данным | **EF Core 10.0.14 + Npgsql 10.0.1**, `EFCore.NamingConventions` (`UseSnakeCaseNamingConvention`). Dapper не используется. Массовые записи — сырой SQL через `ExecuteSqlAsync` (`INSERT ... SELECT FROM unnest(...) ON CONFLICT`) | `Directory.Packages.props`, `src/Synect.Infrastructure/DependencyInjection.cs:166-167`, `src/Synect.Application/Sync/RawObjectStore.cs`, `Sync/BankLoadWriter.cs` |
| Миграции | EF Core Migrations (`dotnet-ef` 10.0.14 в `dotnet-tools.json`), папка `src/Synect.Infrastructure/Persistence/Migrations/`, таблица истории `__ef_migrations_history`. Сейчас 17 закоммиченных + 2 [WIP]. RLS, функции `SECURITY DEFINER`, триггеры — через `migrationBuilder.Sql(...)` | `Persistence/Migrations/*.cs`, `DependencyInjection.cs:166` |
| Применение миграций | Api и Worker **никогда** не применяют миграции при старте. Применяет `dotnet run --project src/Synect.DevTools -- migrate [--status]` от роли-владельца (`ConnectionStrings:SynectOwner`, `lock_timeout` 5 с) или `dotnet ef database update`. `/ready` проверяет совместимость схемы со сборкой | `src/Synect.DevTools/MigrateCommand.cs`, `Persistence/SchemaMigrator.cs`, `Persistence/SchemaCompatibility.cs`, `src/Synect.Api/Hosting/Readiness.cs` |
| Ревью схемы | `db/schema.sql` — та же схема идемпотентным SQL-скриптом (генерируется, для ревью) | `db/schema.sql`, `README.md` «Local database» |
| Роли БД | `synect_owner` (владелец схемы, миграции) и `synect_app` (приложение, не суперпользователь) | `db/create-roles.sql`, `tests/Synect.Tests/Deployment/NonSuperuserMigrationTests.cs` [WIP] |
| Docker | Не используется: локальный PostgreSQL, деплой — self-contained linux-x64 + systemd + Caddy | `README.md` «Local database (no Docker)», `deploy/` |
| Фронтенд | **Не найдено.** Нет `package.json`, `*.vue` и других веб-клиентов. Интерфейс пользователя — MCP-клиент (Claude), администрирование — CLI `Synect.DevTools` | поиск по репозиторию |

## 2. Структура решения

Решение: `Synect.slnx`. Зависимости (`ProjectReference`):

```
Synect.Domain            (без зависимостей)
Synect.Application    -> Domain                        (+ EF Core abstractions)
Synect.Infrastructure -> Application                   (+ Npgsql, DataProtection)
Synect.Mcp            -> Application                   (+ ModelContextProtocol.AspNetCore 2.4.0); НЕ ссылается на Infrastructure (проверяется тестом)
Synect.Api            -> Infrastructure, Mcp           (хост: /mcp, /ingest/1c/v1/batches, /health, /ready, /version)
Synect.Worker         -> Infrastructure                (хост очереди синхронизации)
Synect.DevTools       -> Infrastructure                (+ ModelContextProtocol) — только для разработки/администрирования
Synect.Tests          -> Infrastructure, Api, Mcp      (xUnit v3, SQLite, локальный PostgreSQL)
```

| Слой | Где |
|---|---|
| Доменные модели | `src/Synect.Domain/` по папкам: `Tenants`, `Accounts`, `Sync` (Connection, SyncRun, SyncJob, ConnectionSecret), `Raw`, `Banking`, `Edo`, `Counterparties`, `Accounting` (1С), `Catalog` (1С-каталог), `Reconciliation`, `Attention`, `Access`, `Analytics`, `Modules` [WIP], `Retail` [WIP] |
| Доступ к данным | `src/Synect.Infrastructure/Persistence/` (`SynectDbContext`, `Configurations/*`, `Migrations/`, `TenantSessionInterceptor`); контракт `src/Synect.Application/Abstractions/ISynectDbContext.cs` |
| Бизнес-логика, синхронизация, аналитика | `src/Synect.Application/` (`Sync`, `Queue`, `Adapters`, `Analytics`, `Reconciliation`, `Attention`, `Ingest`, `OData`, `Statements`, `Accounts`, `Freshness`, `Modules` [WIP], `Retail` [WIP]) |
| Адаптеры источников | `src/Synect.Infrastructure/Adapters/` (`KapitalBank`, `Didox`, `OData`, `Fake`) |
| REST | `src/Synect.Api/Program.cs`, `Api/Ingest/IngestEndpoint.cs`, `Api/Hosting/Readiness.cs` |
| MCP | `src/Synect.Mcp/` (`Tools/*`, `Hosting/*`, `Responses/*`, `Modules/` [WIP]) |
| Фоновые задачи | `src/Synect.Worker/SyncWorker.cs` → `Synect.Application/Queue/SyncDispatcher.cs`, `SyncPlanner.cs` |

## 3. Мультитенантность

| Вопрос | Факт | Где |
|---|---|---|
| Tenant | `Tenant` (`tenants`: `id`, `name`, `tin` 9/14 цифр, `created_at`). Tenant = **организация** (юрлицо). Таблица без RLS: worker перечисляет тенантов | `src/Synect.Domain/Tenants/Tenant.cs`, миграция `RowLevelSecurity` (комментарий) |
| Organization | Отдельной сущности нет: организация = `Tenant` | там же |
| Account (бухгалтерская фирма) | `Account` (`accounts`), связь `AccountTenant` (`account_tenants`: тенант принадлежит не более чем одному аккаунту, `display_name`, `disabled_at`), `ApiKeyTenant` (`api_key_tenants`: сужение ключа до части организаций) | `src/Synect.Domain/Accounts/Account.cs`, миграция `AccountsStage65` |
| User | **Не найдено.** Сущности пользователя нет; субъект доступа — API-ключ (`api_keys`, scopes `read`, `sync_request`, `review`) | `src/Synect.Domain/Access/ApiKey.cs:20-26` |
| Разделение данных | Колонка `tenant_id uuid` в каждой таблице, PK `(tenant_id, id)` (`TenantEntity`), `tenant_id` первым в индексах. Двойная защита: (1) глобальные фильтры EF `HasQueryFilter(e => e.TenantId == CurrentTenantId)`; (2) PostgreSQL **RLS ENABLE + FORCE**, политика `tenant_isolation`: `tenant_id = NULLIF(current_setting('app.tenant_id', true), '')::uuid` | `src/Synect.Domain/Common/TenantEntity.cs`, `Persistence/SynectDbContext.cs`, `Migrations/20261107185537_RowLevelSecurity.cs:22-32` |
| Как ставится tenant | `TenantSessionInterceptor` в начале каждой транзакции делает `set_config('app.tenant_id', @id, true)` (= `SET LOCAL`). Поэтому всё чтение/запись — внутри транзакции (`InTransactionAsync`). Контекст — scoped `TenantContext.Set()`, сменить в пределах scope нельзя | `Persistence/TenantSessionInterceptor.cs`, `Application/Abstractions/ITenantContext.cs`, `Abstractions/DbContextExtensions.cs` |
| Отдельные схемы | Не используются: все таблицы в `public` | `Persistence/Configurations/*` (нет `HasDefaultSchema`) |
| «Один бухгалтер, много организаций» | Один ключ аккаунта → список организаций через `SECURITY DEFINER` функции `synect_resolve_api_key`, `synect_api_key_organizations`. Аргумент `organization` (ИНН, id или имя) выбирает одну; несколько организаций никогда не делят контекст: `OrganizationFanOut` открывает отдельный DI-scope/DbContext/транзакцию на каждую (≤ 4 параллельно) | `src/Synect.Mcp/Hosting/OrganizationScopeResolver.cs`, `OrganizationParameter.cs`, `src/Synect.Application/Accounts/OrganizationFanOut.cs`, `Infrastructure/Access/PostgresApiKeyResolver.cs` |
| Проверка покрытия RLS | Тест, что у каждой таблицы с `tenant_id` включён и форсирован RLS | `tests/Synect.Tests/Safety/RlsCoverageTests.cs` [WIP], `tests/Synect.Tests/Isolation/TenantIsolationTests.cs` |

## 4. Подключения к источникам

| Вопрос | Факт | Где |
|---|---|---|
| Сущность | `Connection` (`connections`): `name`, `source_code` (ключ реестра адаптеров), `adapter_kind` (`Bank`=1, `Edo`=2, `Accounting1C`=3, `File`=4, `Retail`=5 [WIP]), `status` (`Active`/`NeedsAttention`/`Disabled`) + причина и время, `last_successful_sync_at`, `consecutive_failures` (circuit breaker), `settings` jsonb (несекретные настройки), `credentials_ref`, `onboarding_status/note` | `src/Synect.Domain/Sync/Connection.cs` |
| Производные свойства | `Kind`, `Transport` (`push`/`pull`), `IsSyncable` — вычисляются в `ConnectionKinds.Of/TransportOf` по `AdapterKind` и `SourceCode` | `Connection.cs`, класс `ConnectionKinds` |
| Хранение секретов | Отдельная таблица `connection_secrets` (`ConnectionSecret`: `kind`, `encrypted_value`, `version`, `rotated_at`). В `connections` хранится только ссылка `connection_secrets:{id}` | `src/Synect.Domain/Sync/ConnectionSecret.cs` |
| Шифрование | **Да.** ASP.NET Core Data Protection; цепочка purpose = `Synect.ConnectionSecrets.v1` + tenant + connection + kind (шифртекст нельзя перенести в другую строку/тенант). Ключи вне репозитория (`Secrets:KeysPath`, по умолчанию `%APPDATA%/Synect/DataProtection-Keys`, на Windows ещё DPAPI). В памяти секрет — `SecretValue` с `ToString() = "***"` | `src/Synect.Infrastructure/Secrets/DataProtectionSecretStore.cs`, `Infrastructure/DependencyInjection.cs:96-116`, `Application/Secrets/SecretContracts.cs` |
| Интерфейс коннектора | `ISourceAdapter` (`SourceCode`, `ProviderName`, `Kind`) → **`IBankAdapter`** (`Capabilities`, `TestConnectionAsync`, `GetAccountsAsync`, `GetDayAsync`) и **`IEdoAdapter`** (`Capabilities`, `TestConnectionAsync`, `ListDocumentsAsync(owner, updatedSince, page)`, `GetDocumentAsync`). Контекст вызова `AdapterContext` (без секретов, `ICredentialProvider` по запросу). Исключения: `AdapterAuthenticationException` (не повторяется, сразу NeedsAttention), `AdapterTransientException`, `AdapterRateLimitException` | `src/Synect.Application/Adapters/AdapterContracts.cs`, `IBankAdapter.cs`, `IEdoAdapter.cs` |
| Регистрация / фабрика | `AdapterRegistry` собирает все `IBankAdapter`/`IEdoAdapter` из DI в словари по `SourceCode` (без учёта регистра; дубли — ошибка конфигурации). Регистрация — `services.AddSingleton<IBankAdapter, KapitalBankAdapter>()` и т.п. **Универсального интерфейса для иных видов источников нет**: реестр знает только банк и ЭДО | `Application/Adapters/AdapterRegistry.cs`, `Infrastructure/DependencyInjection.cs:142-155` |
| Пример: Didox | `DidoxEdoAdapter` (`SourceCode = "didox"`), маппер `DidoxMapper`, кэш токена `DidoxTokenCache`; HTTP-клиент `DidoxHttp.CreateDefault()`; загрузку ведёт `EdoSyncService` | `src/Synect.Infrastructure/Adapters/Didox/*.cs`, `Application/Sync/EdoSyncService.cs` |
| Пример: банк | `KapitalBankAdapter` (`"kapitalbank"`), `KapitalBankMapper`, `KapitalSessionManager`; загрузку ведёт `BankSyncService` → общий писатель `BankLoadWriter` | `src/Synect.Infrastructure/Adapters/KapitalBank/*.cs`, `Application/Sync/BankSyncService.cs`, `Sync/BankLoadWriter.cs` |
| Push-источники | 1С-расширение: собственный приёмник `POST /ingest/1c/v1/batches` с ключами `ingest_keys` (`ik_synect_...`), не через `AdapterRegistry`. 1С:Fresh — OData pull (`ODataSyncService`). Файлы выписок — `BankStatementImportService` | `src/Synect.Api/Ingest/IngestEndpoint.cs`, `Application/Ingest/*`, `Application/OData/*`, `Application/Statements/*` |
| Только чтение у клиента | Адаптеры только читают; README: «Synect never writes to 1C»; OData-клиент read-only | `README.md` (1C catalog), `Infrastructure/DependencyInjection.cs` (комментарий к OData) |

## 5. Синхронизация

| Вопрос | Факт | Где |
|---|---|---|
| Планировщик | Своя очередь на PostgreSQL (`sync_jobs`), не Quartz/Hangfire. `SyncWorker` (BackgroundService) → `SyncDispatcher` каждые `Sync:Queue:PollInterval`: обход тенантов, восстановление зависших, планирование, запуск | `src/Synect.Worker/SyncWorker.cs`, `Application/Queue/SyncDispatcher.cs`, `SyncPlanner.cs`, `SyncJobQueue.cs` |
| Что планируется | Только `Active` подключения `Bank`, `Edo` и 1С:Fresh OData (жёстко в запросе). `File`, 1С-расширение, `Retail` [WIP] не планируются (push) | `Application/Queue/SyncPlanner.cs:20-21` |
| Расписание | Ночное окно `Sync:Schedule:NightlyWindowStart..End` по локальному времени `UtcOffset = +5`, детерминированный сдвиг от SHA-256 id подключения; ЭДО ещё днём каждые `EdoDaytimeRefreshHours`, OData — `OData:DaytimeRefreshHours` | `Application/Queue/SyncScheduleCalculator.cs`, `QueueOptions.cs:47-51` |
| Единственный worker | PostgreSQL advisory lock | `Infrastructure/Persistence/WorkerInstanceLock.cs` |
| Неперекрытие загрузок | Частичный уникальный индекс: один `Queued/Running` job на подключение | `SyncJob.cs` (комментарий), `db/schema.sql` |
| Приоритеты и лимиты | Manual → Scheduled/Reactivation → Initial; `MaxConcurrent`, `MaxConcurrentPerSource`, `JobTimeout`; heartbeat `heartbeat_at` | `Domain/Sync/SyncJob.cs`, `Application/Queue/QueueOptions.cs` |
| Повторы | `AdapterCallPolicy`: `Sync:Retry` (4 попытки, 1 → 30 с экспонента), token bucket на подключение и на провайдера (`Adapters:{Provider}:RateLimit`), `Retry-After` для 429; аутентификационные ошибки не повторяются | `Application/Resilience/AdapterCallPolicy.cs` |
| Ошибки | `SyncRunFinalizer.FailAsync`: run → Failed, `Connection.RecordSyncFailure` (после `Sync:CircuitBreaker:FailureThreshold` подряд или сразу при auth — `NeedsAttention`, больше не планируется); `ReactivateAsync` | `Domain/Sync/Connection.cs`, `Application/Sync/*` |
| Журнал запусков | **Да**: `sync_runs` (`SyncRun`: started/finished, `result` Running/Succeeded/Failed, `is_complete`, `record_count`, `error`, `range_from/to`) + `sync_jobs` | `Domain/Sync/SyncRun.cs`, `SyncJob.cs` |
| Курсор | Отдельной таблицы курсоров нет. ЭДО: `updatedSince = connection.LastSuccessfulSyncAt − UpdatedSinceOverlap (1 день)`. Банк: перечитывание с самого раннего дня `is_day_closed = false`, иначе вчера и сегодня. OData: `ODataFullSyncState` в настройках/состоянии подключения. Retail [WIP]: своя таблица `retail_load_state` (watermark по группе данных) | `Application/Sync/EdoSyncService.cs:73-75`, `README.md` «Sync queue», `Application/OData/ODataFullSyncState.cs`, `Domain/Retail/RetailEntities.cs` (`RetailLoadState`) |
| Время последнего успеха | `connections.last_successful_sync_at` (`MarkSyncSucceeded`) | `Connection.cs` |
| Свежесть данных | `ISourceFreshnessQuery` → `SourceFreshness` на каждое подключение: последний успех, полнота, состояние, последний run; для 1С ещё `StaleAfter` и группы данных (`ingest_freshness`). MCP считает данные устаревшими после `Mcp:StaleAfter` (36 ч). В каждом ответе MCP — блок `data_freshness` | `Application/Freshness/SourceFreshnessQuery.cs`, `Mcp/McpOptions.cs:25`, `Mcp/Responses/ToolRunner.cs` |
| Ловушка для новых модулей | Восстановление в `SyncPlanner` прерывает `sync_runs` в состоянии Running без живого job старше таймаута → push-загрузчик модуля, пишущий `sync_runs` долго, получит Abandon | `Application/Queue/SyncPlanner.cs:86-90` |

## 6. Сырые данные

| Вопрос | Факт | Где |
|---|---|---|
| Хранилище | `raw_objects` (`RawObject`) | `src/Synect.Domain/Raw/RawObject.cs` |
| Структура | `id`, `tenant_id`, `connection_id`, `source_code` (64), `object_type` (128, напр. `kapitalbank.transaction`, `didox.document`, `1c.<entity>`), `external_id` (256), `payload jsonb`, `hash char(64)`, `first_seen_at`, `last_seen_at`, `updated_at` (все `timestamptz`). FK на `connections` и `tenants` | `db/schema.sql:116-131` |
| «Только последняя версия» | **Да.** Уникальный индекс `(tenant_id, connection_id, object_type, external_id)`; новый payload перезаписывает строку только при другом хэше (`RawObject.Apply`), иначе обновляется лишь `last_seen_at`. Bulk-вариант: `INSERT ... ON CONFLICT DO UPDATE` с `CASE WHEN hash = excluded.hash` | `db/schema.sql:325`, `RawObject.cs`, `Application/Sync/RawObjectStore.cs` |
| Хэш | SHA-256 (hex, нижний регистр) канонического JSON: ключи объектов отсортированы, без пробелов | `Application/Common/JsonHasher.cs` |
| Отказы | Нечитаемые записи хранятся отдельным типом `*.rejected` (`kapitalbank.transaction.rejected`, `1c.<entity>.rejected`) и удаляются, когда источник присылает читаемую версию | `Application/Adapters/IBankAdapter.cs` (`RejectedObjectType`), `Sync/BankLoadWriter.cs:82-96`, `README.md` 1C |
| Связь raw ↔ нормализованные | Без FK. Нормализованная строка хранит `source_hash` (= хэш raw) и тот же ключ источника (`external_id`/`operation_id`/`ref`); по совпадению хэша неизменённые строки не переписываются | `Domain/Banking/BankTransaction.cs:93`, `Domain/Edo/EdoDocument.cs:56`, `EdoSyncService.cs` (`doc.SourceHash == hash`) |
| Retail [WIP] | `RetailWriter` пишет `sync_runs`, но в `raw_objects` не пишет (по `grep`); у `retail_items` свой `content_hash` | `Application/Retail/RetailWriter.cs`, `Domain/Retail/RetailEntities.cs` |

## 7. Нормализация и дедупликация

| Вопрос | Факт | Где |
|---|---|---|
| Общие таблицы | Банк (API и файлы) → `bank_accounts`, `bank_transactions`, `bank_daily_balances` через **один** писатель `BankLoadWriter`; Didox → `edo_documents` + `edo_document_status_logs` (append-only триггер); 1С → `accounting_*`, `catalog_*` через `IngestWriter` (SQL генерируется из таблицы описаний полей `IngestSchema`); контрагенты всех источников → `counterparties`, `counterparty_aliases` (`CounterpartyStore`, `CounterpartyNameNormalizer`) | `Application/Sync/BankLoadWriter.cs`, `EdoSyncService.cs`, `Ingest/IngestWriter.cs`, `Ingest/IngestSchema.cs`, `Sync/CounterpartyStore.cs`, `Domain/Counterparties/*` |
| Адаптер → общая модель | Адаптер возвращает общие record'ы (`BankTransactionInfo`, `EdoDocumentInfo`) + `RawRecord`; маппинг полей источника — в маппере адаптера | `Application/Adapters/IBankAdapter.cs`, `IEdoAdapter.cs`, `Infrastructure/Adapters/*/…Mapper.cs` |
| Защита от дублей | Уникальные индексы по ключу источника: `bank_transactions (tenant_id, bank_account_id, operation_id)`, `raw_objects (tenant_id, connection_id, object_type, external_id)`, `edo_documents` по `(connection_id, external_id)`, 1С — `(tenant_id, ref)`, `statement_imports.file_sha256` (файл один раз); происхождение id банка — `bank_transactions.id_source` (`Bank`, `Synthetic`, `File`, `FileHash`) | `db/schema.sql:248`, `:325`, `README.md` «Bank statement files», `Persistence/Configurations/EntityConfigurations.cs` |
| Удаления в источнике | Банк и Didox: **механизма удаления не найдено** (операции и документы не удаляются и не помечаются; удаляются только устаревшие `*.rejected` raw). 1С: мягкие отметки `is_deleted`/`posted`, строки не удаляются; полная выгрузка (`full_sync_id` + `is_last_batch`) помечает удалёнными отсутствующие записи; `ingest_removed_rows` для текущих состояний каталога. Retail [WIP]: `is_deleted` в `retail_items`/`retail_sale_*`; снимок остатков заменяет остатки аптеки (защита `MaxStockDeleteShare`), продажи заменяются по окну дат | `README.md` «1C data», `Application/Ingest/IngestWriter.cs`, `Application/Retail/RetailModel.cs` (`RetailOptions`, `RetailPackage`) |
| Известный дефект | Полная выгрузка 1С по одному ingest-ключу помечает удалёнными записи, пришедшие по другому ключу той же организации (нет `connection_id` в таблицах 1С) | `docs/retail-module-design-2026-11-28.md` п. 0.4, `tests/Synect.Tests/Safety/IngestCrossSourceDefectTests.cs` [WIP] |

## 8. Модули по отраслям

| Вопрос | Факт | Где |
|---|---|---|
| Механизм включения модулей | **Есть, но только [WIP]** (в истории git его нет). Таблица `organization_modules` (`OrganizationModule`: `module` код `a-z0-9_`, `enabled_at`, `enabled_by`, `disabled_at`; история — новая строка на каждое включение; частичный уникальный индекс `ux_organization_modules_enabled (tenant_id, module) WHERE disabled_at IS NULL`; RLS) | `src/Synect.Domain/Modules/OrganizationModule.cs`, `Infrastructure/Persistence/Configurations/ModuleConfigurations.cs`, миграция `20261127191919_OrganizationModules.cs` |
| Контракт модуля | `ISynectModule`: `Code`, `ToolTypes` (классы MCP-инструментов), `ToolScopes`, `ConfigureServices`, `AdapterKinds`. Ядро не ветвится по отраслям | `src/Synect.Application/Modules/Modules.cs` |
| Проверка | `ModuleAccess.IsEnabledAsync` (в контексте тенанта, кэш на scope); `ModuleGate.RefusalAsync` в `ToolCallFilter` → ошибка `module_not_enabled`; `ModuleGate.ListFilter` скрывает в `tools/list` инструменты модулей, не включённых ни у одной организации ключа (через `SECURITY DEFINER synect_key_modules`, `PostgresKeyModuleResolver`); `ModuleCatalog` проверяет уникальность кодов, имён инструментов и видов подключений | `Application/Modules/Modules.cs`, `src/Synect.Mcp/Modules/ModuleSupport.cs`, `Mcp/Hosting/ToolCallFilter.cs` (diff), `Infrastructure/Access/PostgresKeyModuleResolver.cs` |
| Управление | DevTools `enable-module`, `disable-module`, `list-modules` | `src/Synect.DevTools/ModuleCommands.cs`, `Program.cs:260-264` |
| Регистрация в хосте | `services.AddSynectModule(module)`. **Вызова в `Synect.Api/Program.cs` не найдено** — пока только в тестах; `RetailModule` не подключён к Api | `Mcp/Modules/ModuleSupport.cs:80`, `tests/Synect.Tests/Modules/ModuleTests.cs` |
| Таблицы отраслей | [WIP] retail (аптеки/магазины): `retail_branches`, `retail_items`, `retail_prices`, `retail_stock`, `retail_sale_documents`, `retail_sale_lines`, `retail_sales_daily`, `retail_sales_daily_branch`, `retail_item_branch_state`, `retail_load_state`. Организация: **схема `public`, префикс `retail_`**, тот же `SynectDbContext`, отдельный проект **не** создан (код в `Synect.Domain/Retail`, `Synect.Application/Retail`). Вид подключения `AdapterKind.Retail = 5`, источники `csv_import`, `demo_pharmacy`, `demo_grocery`, `fom` (зарезервирован) | `src/Synect.Domain/Retail/*`, `Infrastructure/Persistence/Configurations/RetailConfigurations.cs`, миграция `20261128180241_RetailTablesV1.cs` |
| Каталог 1С | Таблицы `catalog_*` (товары, цены, склады, остатки для бота Mailo) — часть ядра 1С, не отраслевой модуль | `src/Synect.Domain/Catalog/CatalogEntities.cs` |
| Образование | **Не найдено** ни таблиц, ни кода, ни упоминаний учебных центров/CRM | поиск по репозиторию |

## 9. Деньги и даты

| Вопрос | Факт | Где |
|---|---|---|
| Денежные колонки | `bigint` в **минорных единицах** (тийин = 1/100 сума): `bank_transactions.amount`, суммы `edo_documents`, 1С `amount*`, retail `*_minor` | `db/schema.sql:187`, `README.md` «1C data» («Amounts are bigint minor units»), `Domain/Retail/RetailEntities.cs` |
| Количества | `numeric(28,6)` (каталог 1С), `numeric(18,6)` (retail) | `README.md` 1C catalog, `RetailEntities.cs` (комментарий) |
| Валюта | Отдельная колонка с буквенным кодом ISO 4217 (`varchar(3)`/`char(3)`); числовые коды нормализуются при загрузке (860/000 → UZS, 840 USD, 978 EUR, 643 RUB); исходное значение остаётся в raw | `src/Synect.Domain/Common/IsoCurrency.cs`, `README.md` «Currency codes» |
| Правило сумм | Суммы разных валют **никогда не складываются**, результаты группируются по валюте, курсов нет | `README.md` «Analytics» |
| Округление | 1С-приёмник: суммы ×100, **дробные тийины отклоняются** (`fractional_minor_units`). Файлы выписок: строгая конвертация в тийины. Retail [WIP]: `RetailMoney.ToMinor` — до ближайшего тийина, половина от нуля (`MidpointRounding.AwayFromZero`) | `Application/Ingest/IngestValues.cs`, `Application/Statements/StatementAmounts.cs`, `Application/Retail/RetailModel.cs` (`RetailMoney`) |
| Неподтверждённое | Единица сумм Kapital Bank не подтверждена (`Adapters:KapitalBank:AmountUnit`), выводится в `notes` | `README.md`, `Mcp/McpOptions.cs:77` |
| Время | `DateTimeOffset` → `timestamp with time zone`, пишется в UTC (`time.GetUtcNow()`, `ToUniversalTime()`). `timestamp without time zone` в схеме не найдено. Учётные даты — `date` (`DateOnly`) | `db/schema.sql`, `RawObjectStore.cs` |
| Часовой пояс | Бизнес-день и периоды — локальные даты **UTC+5** фиксированным смещением (`Sync:Schedule:UtcOffset`, `RetailOptions.DayOffset`), не IANA-зона; у `retail_branches.timezone` [WIP] — IANA-строка | `Application/Queue/QueueOptions.cs:51`, `README.md` «Analytics» |

## 10. Выдача данных (REST и MCP)

| Вопрос | Факт | Где |
|---|---|---|
| REST | **REST-API для чтения данных не найдено.** HTTP-маршруты: `GET /health`, `GET /ready`, `GET /version`, `POST /ingest/1c/v1/batches` (приём 1С), `/mcp`. Вся выдача данных — через MCP | `src/Synect.Api/Program.cs`, `Api/Hosting/Readiness.cs`, `Api/Ingest/IngestEndpoint.cs` |
| MCP-сервер | Официальный C# SDK `ModelContextProtocol.AspNetCore` 2.4.0, Streamable HTTP, stateless, `/mcp`. 57 инструментов (по отчёту retail; 53 читают, 4 пишут только в данные Synect) | `Mcp/Hosting/McpServiceCollection.cs`, `docs/retail-module-design-2026-11-28.md` п. 0.6 |
| Где определяются | Классы `[McpServerToolType]` в `src/Synect.Mcp/Tools/*.cs`, методы `[McpServerTool(Name=..., ReadOnly=..., ...)]` + `[Description]`; тело через `ToolRunner.RunAsync(name, group, ...)` → `ToolOutput` | `Mcp/Tools/SourceTools.cs` (пример), `Mcp/Responses/ToolRunner.cs` |
| Как добавить инструмент | Метод в классе инструментов (или новый класс, зарегистрированный `WithTools<T>` в `AddSynectMcp`; для модуля — в `ISynectModule.ToolTypes`), метод аналитики в `Application`, формат в `AnswerFormats.ByTool`, примеры RU/UZ в `ToolExamples.cs`, снимок в `tests/.../Safety/Snapshots` | `Mcp/Hosting/McpServiceCollection.cs`, `Mcp/Responses/AnswerFormat.cs`, `Mcp/Tools/ToolExamples.cs`, `tests/Synect.Tests/Safety/ToolSnapshotTests.cs` [WIP] |
| Права | Bearer-ключ `sk_synect_...` (хранится SHA-256), схема `SynectApiKey`; scope по инструменту `ToolCallFilter.RequiredScopes` (по умолчанию `read`), для модулей — `ModuleCatalog.ScopeOf` [WIP]; организация — `OrganizationScopeResolver`; затем модуль — `ModuleGate` [WIP] | `Mcp/Hosting/ApiKeyAuthentication.cs`, `ToolCallFilter.cs:27-36, 59`, `Infrastructure/Access/PostgresApiKeyResolver.cs` |
| Как инструмент узнаёт о модулях | Сам инструмент не проверяет: проверка централизована в `ToolCallFilter` → `ModuleGate` [WIP] | `Mcp/Modules/ModuleSupport.cs` |
| Ограничения размера | Списки: keyset-курсор, `Mcp:DefaultLimit` 50 / `MaxLimit` 200 (аналитика: 100 по умолчанию, ≤ 1000); `ListSummary.MaxRows` 2000 для сводок; период ≤ `MaxPeriodDays` 1827; текст третьих лиц ≤ 300 символов (`{"untrusted_text": ...}`); таймаут вызова 5 с (+ `statement_timeout`); лимиты: 60 вызовов/мин на ключ, 4 одновременно на тенант, 8 на аккаунт, HTTP 300/мин на ключ и IP | `Mcp/McpOptions.cs:7-62`, `Application/Analytics/AnalyticsOptions.cs:16`, `Mcp/Responses/ListSummary.cs:13` |
| Примечания | Ответ: `tool`, `status`, `data`, `returned_rows`, `truncated`, `next_cursor`, `data_freshness`, `notes` (из `Mcp:Notes:*`), `presentation`, `attention`, `organization`. Описание каждого инструмента несёт общие правила для модели (`ToolText.Common`) | `README.md` «Answers», `Mcp/McpOptions.cs:66-115`, `Mcp/Tools/ToolHelpers.cs` |
| Журнал | Каждый вызов (и отказ) → `tool_audit_log` (RLS) и при необходимости `account_tool_audit_log` | `Application/Access/ToolAuditWriter.cs` |

## 11. Соглашения

| Тема | Факт | Где |
|---|---|---|
| Таблицы и колонки | `snake_case` (автоматически `UseSnakeCaseNamingConvention`), таблицы во множественном числе (`bank_transactions`, `edo_documents`), префикс по области (`accounting_*`, `catalog_*`, `ingest_*`, `reconciliation_*`, `attention_*`, `retail_*`). Имена индексов `ix_<table>_<cols>` (EF) или явные `ux_...` для уникальных/частичных | `db/schema.sql`, `Configurations/*` |
| Ключи | PK `(tenant_id, id)`, `id` — UUID v7 (`Guid.CreateVersion7()`); FK композитные `(tenant_id, …)`; `tenant_id` первым в каждом индексе | `Domain/Common/TenantEntity.cs`, `README.md` (повторяется по этапам) |
| Аудитные поля | Единой базы нет. По таблицам: `created_at`/`updated_at` (банк, ЭДО), `first_seen_at`/`last_seen_at`/`updated_at` (raw, 1С), `enabled_at`/`disabled_at` (модули), `status_changed_at` (подключения). Авторства изменения строк нет (кроме `decided_by_key` в сверке/внимании) | `db/schema.sql`, домен |
| Мягкое удаление | Только для данных 1С (`is_deleted`) и retail [WIP]; `disabled_at` для организаций/модулей; `revoked_at` для ключей. Глобального soft-delete фильтра нет | `README.md` 1C, `RetailEntities.cs` |
| Append-only | `edo_document_status_logs` (триггер), `attention_item_events`, `reconciliation_match_decisions` | миграция `RowLevelSecurity`, `README.md` |
| RLS для новых таблиц | `ENABLE` + `FORCE` + политика `tenant_isolation` в миграции; тест покрытия | `RowLevelSecurity.cs`, `tests/.../Safety/RlsCoverageTests.cs` [WIP] |
| Стиль кода | Primary constructors, `sealed` классы, record'ы для контрактов, XML-комментарии на английском, опции `IOptions<…Options>` с разделом конфигурации, `TimeProvider` для времени, слои проверяются тестами (Mcp не видит Infrastructure; Analytics/Reconciliation не видят адаптеры) | повсеместно, `README.md` |
| Тесты | Один проект `tests/Synect.Tests` (xUnit v3, Microsoft.Testing.Platform), папки по областям (`Sync`, `Ingest`, `Mcp`, `Isolation`, `Modules`, `Retail`, `Safety`, …). Логика — на **SQLite во временном файле**; PostgreSQL-тесты — на отдельной временной БД `synect_test_<suffix>` из `ConnectionStrings:SynectTestAdmin` (user-secrets) или `SYNECT_TEST_PG`, иначе пропускаются. Моки: собственные fake-адаптеры (`FakeBankAdapter`, `FakeEdoAdapter`, `OneCSampleClient`), фиксированные часы; mock-библиотек нет. HTTP — `Microsoft.AspNetCore.Mvc.Testing`. Снимки ответов инструментов — `Safety/Snapshots` [WIP] | `tests/Synect.Tests/Synect.Tests.csproj`, `Postgres/PostgresFixture.cs:18-38`, `README.md` «Tests» |

## 12. Демо-данные

| Вопрос | Факт | Где |
|---|---|---|
| Механизм | DevTools `seed-demo` (N организаций, по умолчанию 3: банк + Didox через настоящие сервисы синхронизации на fake-адаптерах), `seed-load` (нагрузочные 200 000 операций / 30 000 документов), `seed-account` (аккаунт с N организациями), golden sets `reconcile-eval`, `attention-eval`, `send-1c-sample` (фейковое 1С-расширение), синтетические выписки `SyntheticStatementGenerator` | `src/Synect.DevTools/Seeder.cs`, `Program.cs:137-185`, `Infrastructure/Adapters/Fake/*` |
| Генераторы | Детерминированные по `Seed` (`FakeBankDataSource`, `FakeEdoDataSource`, `FakeNames`, `FakeScenarioSettings`) | `Infrastructure/Adapters/Fake/*` |
| Отличие демо от реальных | По **`source_code` подключения**: `fake_kapitalbank`, `fake_didox` (у реальных `kapitalbank`, `didox`); `ConnectionKinds.DisplayName` срезает префикс `fake_` для пользователя. Имена демо-организаций «Demo client N». Флага `is_demo` у тенанта/организации **не найдено**. Retail [WIP]: источники `demo_pharmacy`, `demo_grocery` (генератора пока нет) | `Adapters/Fake/FakeBankAdapter.cs:14`, `FakeEdoAdapter.cs:14`, `Domain/Sync/Connection.cs` (`DisplayName`), `Domain/Retail/RetailSources.cs` |
| Fake-адаптеры в проде | Регистрируются **всегда**, в том числе в Production (не за флагом окружения) | `Infrastructure/DependencyInjection.cs:146-152` |

---

## Что можно переиспользовать для модуля учебных центров

- **Мультитенантность целиком:** `TenantEntity`/`ITenantOwned`, `TenantContext`, `TenantSessionInterceptor`, политика RLS
  `tenant_isolation` (шаблон в `RowLevelSecurity.cs`), `RlsCoverageTests` [WIP], `OrganizationScopeResolver`,
  `OrganizationFanOut`, аккаунты и ключи (`accounts`, `account_tenants`, `api_key_tenants`).
- **Реестр модулей [WIP]:** `ISynectModule`, `ModuleCatalog`, `ModuleGate`, `ModuleAccess`, `OrganizationModuleService`,
  таблица `organization_modules`, `synect_key_modules`, команды `enable-module`/`list-modules`. Модуль `edu` = ещё одна
  реализация `ISynectModule` со своими `ToolTypes`, `ToolScopes`, `AdapterKinds`.
- **Подключения и секреты:** `Connection` (статусы, circuit breaker, `settings` jsonb, onboarding), `connection_secrets` +
  `DataProtectionSecretStore`/`ISecretStore`/`ICredentialProvider`, `AdapterContext`, иерархия `AdapterException`.
- **Устойчивость вызовов:** `AdapterCallPolicy` (повторы, token bucket на подключение и провайдера, 429/Retry-After) —
  пригодно для HTTP API CRM.
- **Расписание:** `SyncScheduleCalculator.NightlySlot` (ночное окно с детерминированным сдвигом), `WorkerInstanceLock`.
- **Журнал и свежесть:** `sync_runs` (`SyncRun.Start/Succeed/Fail`, `is_complete`), `Connection.MarkSyncSucceeded`,
  шаблон `retail_load_state` [WIP] для watermark по группам данных.
- **Raw-слой:** `raw_objects` + `RawObjectStore.UpsertAsync/UpsertBulkAsync` + `JsonHasher` (последняя версия, хэш
  канонического JSON) — подходит без изменений, если `object_type` = `<crm>.<entity>` (например `thecrm.student`).
- **Деньги и текст:** правило bigint-минорных единиц + `char(3)` валюты, `IsoCurrency`, `RetailMoney` [WIP] как образец
  «одного места конвертации»; `CounterpartyNameNormalizer`/`LatinTransliterator` (рус./узб. кириллица и латиница) для
  поиска по ФИО/названиям групп; `TextSafety` (`untrusted_text`, маскирование).
- **MCP-инфраструктура:** `ToolRunner`, `ToolOutput`, `Presenter`, `AnswerFormats`, `ListSummary`, keyset-курсоры,
  `ToolExamples` (RU/UZ), `tool_audit_log`, лимиты `McpOptions`, снимки `ToolSnapshotTests` [WIP].
- **Демо:** подход fake-адаптеров с детерминированным `Seed` и golden set с известными ответами (`ReconciliationGoldenSet`,
  `AttentionGoldenSet`); маркировка демо через `source_code` (`demo_*`), как в `RetailSources`.
- **Тесты:** `PostgresFixture` (временная БД), SQLite-путь для логики, `NonSuperuserMigrationTests` [WIP].

## Чего не хватает

- Модуля `edu`: таблиц (`edu_*`: филиалы/центры, курсы, группы, преподаватели, ученики, зачисления, посещаемость,
  платежи/начисления, лиды, агрегаты), миграции с RLS, домена, писателя, инструментов MCP, примечаний и правил для модели.
- **Общего интерфейса коннектора для не-банковских/не-ЭДО источников:** `AdapterRegistry` знает только `IBankAdapter` и
  `IEdoAdapter`; `ConnectionSyncService` и `SyncPlanner` жёстко перечисляют `Bank`/`Edo`/OData. Для pull из CRM нужно либо
  своё семейство адаптеров модуля (`IEduCrmAdapter`) и своя служба загрузки (как вариант Б у retail), либо добавочные правки
  очереди.
- Адаптеров/мапперов TheCRM, Edumon, EduCRM, OneRoom и др. (в коде ничего про них нет) и канонической модели пакета
  (аналог `RetailPackage`).
- Механизма удалений для pull-источников с «текущим состоянием» (у банка/Didox его нет; у 1С — свой через full export;
  у retail — замена снимка/окна).
- Модель ПДн учеников (ФИО, телефоны, данные родителей, несовершеннолетние): в текущей схеме ПДн физлиц почти нет;
  нужно решение что хранить, маскировать и выдавать в MCP.
- Демо-генератора учебного центра и golden set.
- Регистрации модулей в `Synect.Api/Program.cs` (`AddSynectModule` в хосте не вызывается) и, вероятно, в Worker.
- Фильтра источников по модулю в `data_freshness`/`get_connections_overview` (см. риски).
- REST-выдачи данных (если она нужна — сейчас её нет).

## Несоответствия и риски

1. **REST для выдачи данных отсутствует.** Контекст задачи говорит «отдаёт их через REST и MCP», но в коде данные
   выдаются только через MCP; REST — лишь здоровье/готовность/версия и приём 1С (`Synect.Api/Program.cs`).
2. **Реестр модулей и retail не закоммичены и меняются прямо сейчас.** Проектирование edu поверх [WIP] рискованно, пока
   контракт `ISynectModule` не зафиксирован в истории.
3. **Решение «новые отрасли не влияют на существующий код» уже частично нарушено в [WIP]:** retail правит общие файлы —
   `Domain/Sync/Connection.cs` (новый `AdapterKind.Retail`, ссылки ядра на `Synect.Domain.Retail.RetailSources` в
   `DisplayName`, `TransportOf`), `SynectDbContext` (DbSet'ы и фильтры retail в общем контексте), `ToolCallFilter`,
   `McpServiceCollection`, `db/schema.sql`. Для edu аналогичный путь даст `AdapterKind.Edu` и ещё одну ветку в ядре.
4. **«Своя схема таблиц» = префикс в `public`, не отдельная PostgreSQL-схема.** Retail так и сделан (`retail_*` в `public`,
   общий `SynectDbContext`, общая цепочка миграций). Если владелец понимает «свою схему» буквально (`CREATE SCHEMA edu`),
   это расхождение.
5. **Свежесть показывает все подключения организации.** `SourceFreshnessQuery` выбирает все `connections` без фильтра по
   модулю → подключение CRM появится в `data_freshness` всех 57 инструментов бухгалтеров (`SourceFreshnessQuery.cs:61`,
   `ToolRunner`), если edu-организация ещё и клиент бухгалтера.
6. **Ловушка «внимания»:** `AttentionTrigger.AfterLoadAsync` относит к банковской категории всё, что не Edo и не 1С
   (`Application/Attention/AttentionTrigger.cs:41-45`). Новый вид подключения, вызвавший этот метод, запустит банковские
   правила.
7. **Ловушка восстановления очереди:** Running `sync_runs` без живого job старше таймаута помечаются Abandoned
   (`SyncPlanner.cs:86-90`) — отдельная служба загрузки CRM должна это учитывать.
8. **Часовой пояс — фиксированный UTC+5**, не IANA; для Узбекистана сейчас верно, но расписание занятий/посещаемость с
   локальным временем требуют явного правила.
9. **Нет флага демо у организации** и fake-адаптеры зарегистрированы в Production (`Infrastructure/DependencyInjection.cs:146-152`):
   демо отличается только `source_code`.
10. **Модель «tenant = юрлицо с одним ИНН»** (`Tenant.Tin`). Сеть учебных центров из нескольких юрлиц или центр-ИП без ИНН
    юрлица (14-значный ПИНФЛ допускается) — тот же вопрос, что В1 у retail.
11. **«Только последняя версия raw» соблюдено**, но retail [WIP] в `raw_objects` не пишет — у модулей нет единого правила,
    обязаны ли они вести raw-слой.
12. **Каталог/1С без `connection_id`:** известный дефект полной выгрузки при нескольких источниках одной организации
    (`docs/retail-module-design-2026-11-28.md` п. 0.4). Для edu с несколькими CRM у одной организации ключи всех таблиц
    должны включать `connection_id` с самого начала.

Расхождений по СУБД нет: везде PostgreSQL, Docker не используется, проекты называются `Synect.*`, источники только
читаются.

## Вопросы к владельцу проекта

1. Нужен ли REST для выдачи данных модуля edu, или достаточно MCP (как у текущего ядра)?
2. «Своя схема таблиц на отрасль»: префикс `edu_*` в `public` (как retail) или отдельная PostgreSQL-схема `edu`?
3. Принимаем ли контракт модулей из незакоммиченной работы retail (`ISynectModule`, `organization_modules`, `ModuleGate`)
   как базу для edu? Когда он будет закоммичен?
4. Допустимы ли добавочные правки ядра для нового вида подключения (`AdapterKind.Edu` в `Connection.cs`, фильтр
   `data_freshness` по модулю), или модуль должен обходиться вообще без правок общих файлов?
5. Учебный центр = одна организация (tenant) с филиалами, или каждый филиал/юрлицо — отдельная организация? Бывают ли сети
   из нескольких юрлиц?
6. Может ли одна организация одновременно использовать несколько CRM (например, переход с одной на другую) и нужно ли их
   данные объединять?
7. Как подключаемся к каждой CRM: публичный API с ключом клиента, выгрузка файлов, доступ к БД? Какие из перечисленных CRM
   вообще дают API на чтение?
8. Какие ПДн учеников и родителей допустимо хранить (ФИО, телефоны, дата рождения) и что можно показывать модели в MCP?
   Нужно ли маскирование/псевдонимизация?
9. Глубина истории при первой загрузке и частота: достаточно раз в сутки ночью, или нужны дневные обновления
   (посещаемость, оплаты)?
10. Кто пользователь edu-инструментов: владелец центра со своим ключом, бухгалтер через ключ аккаунта, или оба?
11. Нужна ли связь edu-оплат с банком/Didox/1С той же организации (сверка), или модуль полностью изолирован?
12. Нужен ли отдельный признак демо-организации (сейчас демо отличается только `source_code`)?
