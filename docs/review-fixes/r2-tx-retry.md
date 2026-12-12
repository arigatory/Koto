# Раунд 2, поток tx-retry: транзакция на время хендлера и повтор в том же scope

Ветка `fix/rv2-tx-retry`. ADR: `adr/ADR-035-command-transaction-and-repeat-in-scope.md` (ревизует ADR-029 §2.2 п.3 и §2.3,
в шапке ADR-029 стоит пометка).

## Находки

| # | Статус | Что сделано | Тесты |
|---|---|---|---|
| Решение 1 владельца | **исправлено** | EF: `EfCoreUnitOfWork.BeginTransactionAsync` открывает транзакцию БД, коммит идёт в ней. Marten: `IDocumentSession.BeginTransactionAsync`, откат через участника транзакции, который отклоняет коммит. Свежий outbox Wolverine на каждый коммит (`new DbContextOutbox(runtime, [])` / `new MartenOutbox(runtime, session)`), слушатель Marten снимается после коммита. `TransactionBehavior` повторяет `next()` в том же scope; `IServiceScopeFactory`, `AsyncLocal` и повторная отправка через диспетчер удалены. Вложенная команда присоединяется (в том числе к транзакции Wolverine-хендлера), повторяет только внешняя | `TransactionConflictTests` (порядок `begin#1 … rollback#1 begin#1 … commit#1`), `WolverineHostTests.A_command_dispatched_inside_a_wolverine_transaction_joins_it_and_its_event_leaves_once` |
| N1 (блокер) | **исправлено** (EF и Marten) | Откат забывает конверты: их держал scoped `MessageContext`, теперь он новый на каждый коммит; транзакция с записанными конвертами откатывается | EF `CommandRepeatTests.A_command_that_lost_the_race_and_then_failed_announces_nothing_even_when_the_scope_commits_again`, `Events_of_a_lost_attempt_do_not_leak_into_the_next_commit_of_the_scope`, `Parallel_commands_respect_the_invariant_and_announce_only_what_happened`; Marten `CommandRepeatTests.A_command_that_lost_the_race_and_then_failed_announces_nothing_even_when_the_scope_commits_again`, `A_command_repeated_after_a_lost_race_announces_once`. До исправления красные |
| N4 | **исправлено** | Сырой SQL в транзакции команды: откатывается с отказом и не дублируется повтором | EF `Raw_sql_of_a_failed_command_is_rolled_back_with_it`, `Raw_sql_of_a_repeated_command_runs_once`; Marten `Raw_sql_of_a_failed_command_is_rolled_back_with_it`, `Raw_sql_of_a_failed_command_is_not_committed_by_the_next_command_of_the_scope` (до исправления красный: незакрытая транзакция сессии Marten коммитилась следующей командой), `Raw_sql_of_a_repeated_command_runs_once`, `A_command_that_stores_nothing_but_its_own_sql_commits_that_sql` |
| N5 | **исправлено** | `KotoDbContext` внутри транзакции запоминает агрегаты с неотданными событиями; перехватчик `DomainEventsCommitGuard` (добавляется в `OnConfiguring`) на COMMIT бросает `InvalidOperationException` с именами событий, если их никто не забрал. Коммит Wolverine сначала вызывает скрейпер, поэтому путь `AutoApplyTransactions` проходит | `SaveChanges_inside_an_explicit_transaction_refuses_to_commit_events_nobody_published` (строка не сохранена), `SaveChanges_inside_an_explicit_transaction_without_events_commits`; путь скрейпера — `WolverineHostTests.A_wolverine_handler_under_AutoApplyTransactions_saves_the_aggregate_and_publishes_its_event` |
| N6 | **исправлено** | Повтор в том же scope | `TransactionConflictTests.The_repeat_sees_the_state_the_request_put_into_its_scope`, EF `The_repeat_sees_the_scoped_state_of_the_request` |
| N8 + reprobe-b N5 | **исправлено** | Один `koto.requests`; событие спана `koto.conflict`, тег `koto.attempts`, счётчик `koto.conflicts` (`retried` / `gave-up`); промежуточный конфликт — `Debug` без исключения (EventId 1101). Итоговый отказ — как раньше | `RetryTelemetryTests` (3 теста), `TransactionConflictTests.A_lost_race_that_is_repeated_is_logged_at_debug_without_a_stack_trace_not_as_an_error` |
| Совместимость со скрейпером и ExactlyOnce | **сохранено** | — | `Koto.Messaging.Wolverine.Postgres.Tests` 36/36 (в том числе `ExactlyOnceDeliveryTests`), `WolverineHostTests` 5/5 |
| Найдено попутно | **исправлено** | Второй коммит единицы работы в одном scope не отправлял события сразу: `MessageContext` отправляет конверты один раз (`MultiFlushMode.OnlyOnce`), события ждали агента durability | EF `A_unit_of_work_commits_twice_in_one_scope_and_both_commits_send_their_events` (до исправления красный) |

Прогоны: `dotnet build Koto.slnx` без предупреждений; зелёные Application 146, EFCore 47, Marten 18, Wolverine.Postgres 36,
Wolverine 36, Testing 137, Testing.Integration 9, Validation 43, Api.AspNetCore 59, Api.FastEndpoints 36, Observability 16,
Scheduling 16, Shop.Tests 36; `python3 scripts/sync-snippets.py --check` проходит.

Чего поток не делал: N2 (отметка консьюмера под `AutoApplyTransactions`) и N3 (`ICqrsDispatcher` в Wolverine-хендлере) —
другие потоки. В тесте присоединения к транзакции Wolverine стоит `opts.CodeGeneration.AlwaysUseServiceLocationFor<ICqrsDispatcher>()`.

## Ломающие изменения

**`TransactionBehavior` constructor and repeat scope.** The repeat after a lost race runs in the request's own scope after a
full rollback; the behavior no longer takes `IServiceScopeFactory`.

```csharp
// before (0.5.0-preview.10)
var behavior = new TransactionBehavior<PlaceOrder, AppResult<Guid>>(unitOfWork, scopeFactory, options);
// after
var behavior = new TransactionBehavior<PlaceOrder, AppResult<Guid>>(unitOfWork, options, logger); // logger optional
```

Code that relied on a fresh scope per attempt (for example a scoped cache it expected to be empty on the repeat) now sees the
same scoped services; tracked changes, Marten pending operations and queued events are still forgotten by the rollback.

**The unit of work holds a database transaction while the handler runs.** Raw SQL in a handler is part of the command again:

```csharp
// before: run raw SQL in your own transaction, or accept that it survives a failed command
await using var tx = await db.Database.BeginTransactionAsync(ct);
await db.Database.ExecuteSqlAsync($"UPDATE stock SET reserved = reserved + {n}", ct);
await tx.CommitAsync(ct);

// after: just run it — it commits, rolls back and is not repeated with the command
await db.Database.ExecuteSqlAsync($"UPDATE stock SET reserved = reserved + {n}", ct);
```

A handler that waits on a slow dependency now keeps a pooled connection for that time: call the dependency before/after the
command, or mark the command `INonTransactionalCommand`.

**`SaveChanges` inside an explicit transaction with domain events now throws at commit** (it used to lose the events silently):

```csharp
// before: saved the row, the OrderPlaced event never left the service
await using var tx = await db.Database.BeginTransactionAsync(ct);
db.Orders.Add(order);                 // raised OrderPlaced
await db.SaveChangesAsync(ct);
await tx.CommitAsync(ct);             // now: InvalidOperationException "... (OrderPlaced) nobody published ..."

// after: commit through the unit of work (the command pipeline does it for you)
repository.Add(order);
await unitOfWork.CommitAsync(ct);
```

**A command dispatched inside a Wolverine handler under `AutoApplyTransactions()` joins Wolverine's transaction**
(`IUnitOfWork.HasActiveTransaction` is `true`): Wolverine commits it, a conflict surfaces as Wolverine's exception (its retry
policies), and a failed `AppResult` is not rolled back by Koto — the Wolverine handler decides (throw to roll back).

**Telemetry.** A repeated command counts once in `koto.requests` (it counted once per attempt). New: counter `koto.conflicts`,
span event `koto.conflict`, span tag `koto.attempts`. Intermediate conflicts are no longer logged by `LoggingBehavior` as `Error`.

## Что поменять в скилле

- Убрать правило «сырой SQL в хендлере не входит в транзакцию команды / откройте транзакцию сами»: теперь сырой SQL —
  часть команды, откатывается и не повторяется. Явную `BeginTransaction` + `SaveChanges` с доменными событиями механизм
  ловит сам (исключение на `CommitAsync`).
- Убрать предупреждение «повтор не видит scoped-состояние / идёт в новом scope»: повтор идёт в том же scope после отката.
  Правило «хендлер может выполниться несколько раз, внешние вызовы идемпотентны» остаётся.
- Новое правило: транзакция БД держится всё время хендлера — медленные внешние вызовы до/после команды или
  `INonTransactionalCommand`.
- Наблюдаемость: «горячий» агрегат виден по `koto.conflicts{koto.conflict.outcome=retried}` и событиям `koto.conflict`
  на спане, не только по 409. Промежуточные конфликты в логе на `Debug`.
- Команда из Wolverine-хендлера под `AutoApplyTransactions()` присоединяется к его транзакции (коммитит Wolverine).
- Если в скилле есть сигнатура конструктора `TransactionBehavior` — `(IUnitOfWork, TransactionBehaviorOptions?, ILogger<…>?)`.

## Чужие файлы

- `src/Koto.Application/Observability/KotoDiagnostics.cs` — только XML-комментарий: перечень метрик дополнен
  `koto.conflicts`, событием `koto.conflict` и тегом `koto.attempts`.
- `adr/ADR-029-aggregate-consistency-under-load.md` — строка «Ревизован: ADR-035» в шапке.
- Тесты в чужих пакетах не менялись; в `tests/Koto.Infrastructure.EFCore.Tests/Consistency/WolverineHostTests.cs` (свой пакет)
  добавлен Wolverine-хендлер, который отправляет команду, и `AlwaysUseServiceLocationFor<ICqrsDispatcher>()` в его хосте.
- `tests/Koto.Infrastructure.EFCore.Tests/Consistency/ContextRulesTests.cs` (свой пакет): удалён тест M5
  `Beginning_a_unit_of_work_opens_no_connection` — решение владельца отменяет это обещание; тест отката больше не
  вызывает `BeginTransactionAsync` на недоступной базе.
- `src/Koto.Application/CQRS/CqrsDispatcher.cs` и `LoggingBehavior.cs` не понадобились: повтор больше не проходит через
  диспетчер и `LoggingBehavior`, телеметрия повтора — в новом `src/Koto.Application/Pipeline/RetryTelemetry.cs`.
