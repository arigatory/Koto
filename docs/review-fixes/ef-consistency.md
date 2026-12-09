# Поток ef-consistency: отчёт

Ветка `fix/rv-ef-consistency` (основа `fix/review-2026-12` = main `2f1f41a`). Решения: `adr/ADR-029-aggregate-consistency-under-load.md`.

## Находки

| Находка | Статус | Чем доказано |
|---|---|---|
| runtime B3 (EF), probe-b B1: оптимистичная блокировка по умолчанию | Исправлено. Конвенция в `KotoDbContext`: `xmin` на Npgsql, shadow `long Version` с инкрементом на остальных провайдерах; изменение части агрегата (дочерняя сущность, owned-значение) проверяет токен корня; опт-аут `HasNoConcurrencyCheck()` | `ConcurrencyTests.Parallel_withdrawals_never_take_the_balance_below_zero` (10 параллельных списаний по 7 со счёта на 10: одно успешно, баланс 3), `…A_lost_update_is_a_concurrency_exception_from_the_unit_of_work`, `…A_change_of_a_child_entity_alone_is_checked_against_the_aggregate`, `…A_change_of_an_owned_value_alone_is_checked_too`, `…An_aggregate_that_opted_out_is_last_writer_wins`, `…On_postgres_the_token_is_the_xmin_system_column…`; `VersionCounterTests` (SQLite: счётчик, конфликт, дочерняя сущность) |
| runtime I5, probe-b I1: конфликт — значение, повтор в новом scope, 23505 — 409 | Исправлено в `TransactionBehavior` (почему там, а не в отдельном behavior: ADR-029 §2.2). `AddTransactionBehavior(maxAttempts: 3)`. После исчерпания попыток `AggregateConflict` → `general.aggregate.conflict`, `AggregateAlreadyExists` → `general.aggregate.already-exists` (оба 409 по текущим правилам `KotoApiOptions`) | `TransactionConflictTests` (11 тестов: новый scope на каждую попытку, исключение в глубине цепочки, 40001/40P01, исчерпание, команда без значения, 23505 → повтор → already-exists, исчезнувший дубль → успех, прочие исключения пробрасываются как есть, вложенная команда не повторяет сама себя, `maxAttempts ≥ 1`); на Postgres: `ConcurrencyTests.A_duplicate_key_is_answered_with_already_exists_not_an_exception` |
| runtime I1: настоящая причина сбоя COMMIT | Исправлено. Явной транзакции больше нет, поэтому нет и отката завершённой транзакции; `TransactionBehavior` пробрасывает исходное исключение, а если откат тоже упал, бросает `AggregateException` с причиной первой | `WolverineHostTests.A_failure_at_COMMIT_reaches_the_caller_with_the_database_error` (deferred-триггер падает на COMMIT: в цепочке `PostgresException` с текстом триггера, строки нет, события нет); `TransactionConflictTests.Any_other_exception_is_rethrown_as_it_is_after_the_rollback` |
| runtime I2: прямой `SaveChangesAsync` не очищает события молча | Исправлено. Бросает `InvalidOperationException` со ссылкой на `IUnitOfWork`; события остаются на агрегате. Исключение: сохранение внутри транзакции Wolverine при настроенном скрейпинге (ADR-029 §2.4). Устаревший комментарий про скрейпинг удалён | `ContextRulesTests.A_direct_SaveChangesAsync_refuses_to_drop_domain_events`, `…A_direct_SaveChanges_refuses_too`, `EventsInsideTransactionTests` (2 теста), `WolverineHostTests.A_wolverine_handler_under_AutoApplyTransactions_saves_the_aggregate_and_publishes_its_event` |
| runtime I3: `GetByIdAsync` возвращает агрегат целиком | Исправлено проверкой модели: часть агрегата без `AutoInclude` или owned останавливает построение модели. README описывает правило | `ContextRulesTests.A_child_collection_that_would_not_be_loaded_stops_the_model`; полная загрузка с `AutoInclude` — в `ConcurrencyTests.A_change_of_a_child_entity…` (лимит строк соблюдён) |
| runtime I4: нет второго DbContext, совместимость с `AutoApplyTransactions()` | Исправлено. `KotoDbContext` больше не регистрируется; `Repository` принимает `RepositoryContext`, регистрируется `RepositoryContext<TContext>` по типу, поэтому Wolverine видит зависимость от `TContext` и оборачивает хендлер в транзакцию | `WolverineHostTests` (хост с `AutoApplyTransactions()` стартует; Wolverine-хендлер с одним `IRepository` сохраняет и публикует), `…KotoDbContext_is_not_registered_as_a_second_DbContext` |
| runtime M1: конвертер id без `Activator` | Исправлено: выражение `raw => new TId(raw)` по конструктору | `ContextRulesTests.The_id_converter_calls_the_constructor_directly` (тело — `NewExpression`), `…Reading_an_id_allocates_only_the_id` (аллокация на чтение не больше прямого конструктора; было 320 Б против 32 Б) |
| runtime M5: транзакция не раньше, чем нужна | Исправлено: `BeginTransactionAsync` не открывает соединение, `CommitAsync` пишет одной короткой транзакцией. Почему это безопасно — ADR-029 §2.3 (атомарность коммита сохранена, чтения защищает токен) | `ContextRulesTests.Beginning_a_unit_of_work_opens_no_connection`, `…A_rollback_forgets_the_changes_the_handler_made` |

Тест «N параллельных команд сохраняют инвариант» сервис теперь пишет одной строкой:
`Koto.Testing.Integration.Concurrently.SendAsync(services, n, i => command)` (`ConcurrentlyTests`).

Прогоны: `dotnet build Koto.slnx` — 0 ошибок, 0 предупреждений; тесты всего решения зелёные (EFCore 40, Application 118,
Testing.Integration 9, Testing 90, Validation 32 и остальные пакеты). Samples не менялись.

## Контракт с потоком outbox-es (Marten)

Согласован в переписке: Marten-UoW и `MartenEventSourcedRepository` бросают `System.Data.DBConcurrencyException`
(внутри — исключение Marten). `TransactionBehavior` ищет его по всей цепочке `InnerException` и повторяет команду.
После исчерпания попыток ответ — `general.aggregate.conflict`. EF-UoW оборачивает `DbUpdateConcurrencyException` в тот
же тип. Собственного типа исключения у Koto нет.

Что ждать при слиянии `EfCoreUnitOfWork.cs`: у outbox-es там очередь интеграционных событий и фильтр `[NotPublished]`.
У меня — нет явной транзакции, перехват конфликта и вызов `_context.DomainEventsTaken()`, который должен стоять прямо
перед `outbox.SaveChangesAndFlushMessagesAsync(ct)`, после обоих циклов публикации. `RollbackAsync` очищает и change
tracker (мой код), и очередь интеграционных событий (их код). outbox-es убирает скрейпинг из `UseKotoDurableOutbox`;
моё правило §2.4 при этом корректно: хендлер Wolverine без `CommitAsync` и без скрейпинга получит исключение, а не потерю событий.

## Ломающие изменения

**1. New `Version` column on non-PostgreSQL providers.** Every aggregate root gets an optimistic concurrency token.
On PostgreSQL it is `xmin` (no migration). On other providers add a migration: `dotnet ef migrations add AggregateVersion`
creates a `Version bigint NOT NULL DEFAULT 0` column per aggregate table. To keep the old last-writer-wins behaviour for one aggregate:

```csharp
// after
modelBuilder.Entity<AuditEntry>().HasNoConcurrencyCheck();
```

An aggregate class with its own `Version` property that is not a concurrency token stops the model. Make it the token
(`.Property(x => x.Version).IsConcurrencyToken()`), rename it, or opt out.

**2. A part of an aggregate must load with the root.**

```csharp
// before: compiled, and GetByIdAsync returned the order with no lines
b.HasMany(o => o.Lines).WithOne();

// after: without AutoInclude (or OwnsMany) the model throws on first use
b.HasMany(o => o.Lines).WithOne();
b.Navigation(o => o.Lines).AutoInclude();
```

**3. A direct save with pending domain events throws.**

```csharp
// before: saved, and the OrderPlaced event silently disappeared
order.Place(...);
await db.SaveChangesAsync(ct);

// after: commit through the unit of work (the command pipeline does it)
await unitOfWork.CommitAsync(ct);
```

**4. `Repository<TAgg, TId>` takes a `RepositoryContext`; `KotoDbContext` is no longer a registered service.**

```csharp
// before
public class OrderRepository(AppDbContext db) : Repository<Order, OrderId>(db);
var repo = new Repository<Order, OrderId>(db);
sp.GetRequiredService<KotoDbContext>();

// after
public class OrderRepository(RepositoryContext context) : Repository<Order, OrderId>(context);
var repo = new Repository<Order, OrderId>(new RepositoryContext<AppDbContext>(db));
sp.GetRequiredService<AppDbContext>();          // resolve the concrete context
```

**5. A conflict is a result.** `SendAsync` no longer throws `DbUpdateConcurrencyException` / `DbUpdateException (23505)`.
It repeats the command, then returns `general.aggregate.conflict` / `general.aggregate.already-exists` (409). Code that caught
those exceptions around `SendAsync` should check the result instead.

```csharp
// before
try { await dispatcher.SendAsync(cmd, ct); } catch (DbUpdateConcurrencyException) { /* retry by hand */ }

// after
var result = await dispatcher.SendAsync(cmd, ct);     // already repeated; failure = general.aggregate.conflict
// number of attempts: o.AddTransactionBehavior(maxAttempts: 5)
```

**6. `TransactionBehavior` constructor:** `TransactionBehavior(IUnitOfWork)` → `TransactionBehavior(IUnitOfWork, IServiceScopeFactory, TransactionBehaviorOptions? = null)`.
Only matters when it is constructed by hand (tests).

**7. No database transaction while the handler runs.** `EfCoreUnitOfWork.BeginTransactionAsync` no longer opens a
transaction; raw SQL a handler executes itself (`ExecuteUpdateAsync`, `ExecuteSqlAsync`) is no longer rolled back with the
command. Open a transaction explicitly around such code if it must be atomic with the commit.
`EfCoreUnitOfWork.RollbackAsync` now clears the change tracker.

## Что поменять в скилле

- **Конкуренция теперь проверяется механизмом.** Правило «агрегат защищён от параллельных изменений» соблюдается
  токеном по умолчанию (`KotoDbContext`) и повтором в `TransactionBehavior`. В скилле одна строка: «ничего не настраивать;
  `HasNoConcurrencyCheck()` — только для агрегатов, где последний писатель выигрывает намеренно».
- **Новый раздел «Инварианты под нагрузкой»**: тест `Concurrently.SendAsync(services, n, …)` + проверка инварианта
  (пример — списания со счёта). Конфликт приходит результатом `general.aggregate.conflict` (409), ловить исключения не нужно.
- **Рецепт EF**: части агрегата — `OwnsMany`/`OwnsOne` или `.Navigation(...).AutoInclude()` (иначе модель не строится);
  ссылки на другие агрегаты — по id, без навигаций.
- **Запрет**: `dbContext.SaveChangesAsync()` в хендлере. Механизм: исключение при доменных событиях; правило скилла:
  всегда `IUnitOfWork.CommitAsync()` (или ничего, если работает `TransactionBehavior`).
- **Репозиторий-наследник**: `class OrderRepository(RepositoryContext context) : Repository<Order, OrderId>(context)`.
- **Сырой SQL в хендлере** не входит в транзакцию команды: в скилле — «записи только через агрегат».
- В чеклист миграции 0.5 — пункты из «Ломающих изменений» (миграция `Version` для не-Postgres провайдеров).

## Чужие файлы

- `src/Koto.Application/ServiceCollectionExtensions.cs` (`KotoApplicationOptions`): `AddTransactionBehavior(int maxAttempts = 3)`
  вместо `AddTransactionBehavior()` и регистрация `TransactionBehaviorOptions`. Задание это разрешает.
- `src/Koto.Application/README.md`: абзац про конфликт как значение в разделе про `TransactionBehavior`.
- `src/Koto.Infrastructure.EFCore/EfCoreUnitOfWork.cs`: код публикации событий не менял по смыслу. Убрана ветка «явная
  транзакция + отдельный `FlushOutgoingMessagesAsync`» (это код транзакции), добавлен `_context.DomainEventsTaken()` перед
  `SaveChangesAndFlushMessagesAsync`.
- Новые файлы в чужих пакетах: `src/Koto.Application/Pipeline/ConflictErrors.cs` (в моей папке Pipeline). Каталог
  `Errors.General` в `Koto.Domain` не трогал: ошибки конфликта — исход приложения, а не домена.
- `tests/Koto.Application.Tests/NonTransactionalCommandTests.cs`: новый аргумент конструктора `TransactionBehavior`.
- В тестовый проект EFCore добавлены `Microsoft.EntityFrameworkCore.Sqlite` (провайдер без `xmin`), `SQLitePCLRaw.lib.e_sqlite3 2.1.14`
  (версия, которую тянет Sqlite, даёт NU1903) и ссылка на `Koto.Testing.Integration`.
