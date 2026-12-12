# Раунд 4, поток marten-tx: блокер Marten, событие без маршрута, сохранение мимо единицы работы, незарегистрированный документ

Ветка `fix/rv4-marten-tx` от `fix/review-2026-12` (`f4ab684`). Бриф: `fix4-briefs/marten-tx.md`, решения владельца:
`fix4-briefs/owner-decisions-3.md` (пункт 4). Источник находок — `review4/reports/review4-runtime.md` (1, 6, 7) и пробы
`review4/probes/review4-runtime/new4/M4`. Всё test-first на Postgres (Testcontainers): каждый новый тест сначала падал.

Коммиты:

| Коммит | Что |
|---|---|
| `4e9333d` | Блокер 1: неудавшийся коммит откатывает транзакцию и забывает попытку (Marten, EF Core, хранилище в памяти) |
| `5ec55a4` | Решение 4, вторая линия: `PublishAsync` → `SendAsync`, событие без маршрута откатывает команду |
| `b9218d7` | review4-runtime 6: `Append` + `session.SaveChangesAsync()` мимо единицы работы бросает исключение |
| `637d030` | review4-runtime 7: тип документа, который нигде не зарегистрирован, отклоняется при коммите |

## 1. Блокер: отказ в раздаче доменных событий оставлял транзакцию Marten открытой

**Причина.** `MartenUnitOfWork.CommitAsync` в `finally` ставил `_active = false` при любом исходе, а `RollbackAsync`
при `!_active` ничего не откатывал. Сбой до `SaveChangesAsync` (отказ обработчика, исключение, предел кругов, а теперь
и событие без маршрута) оставлял транзакцию сессии открытой. Следующая команда того же scope её коммитила.

**Исправление.** Сбой до сохранения теперь откатывает транзакцию в самом `CommitAsync`. Сбой внутри `SaveChangesAsync`
по-прежнему откатывает сам Marten. Затем `CommitAsync` забывает попытку так же, как `RollbackAsync`: сбрасывает отложенные
операции сессии, очередь интеграционных событий и трекер. Слушатель outbox снимается до отката. Повторный
`RollbackAsync` от `TransactionBehavior` безвреден.

**Тот же класс сбоев на EF и в памяти** (бриф просил проверить):

| Хранилище | Команда через `TransactionBehavior`, затем следующая в том же scope | Прямой `CommitAsync` без `TransactionBehavior`, затем ещё один коммит в scope |
|---|---|---|
| Marten | **был блокер**: сырой SQL отказанной команды коммитился | **дыра**: трекер сохранял агрегат, следующий коммит писал отказанный поток |
| EF Core | чисто (транзакция заканчивалась в `catch`) | чисто для отказа обработчика. Но после сбоя внутри `SaveChanges` трекер изменений сохранял `Added`/`Modified`, и следующий коммит их писал |
| В памяти (`Koto.Testing`) | чисто (`RollbackAsync` чистит) | **дыра, подтверждена тестом**: отказанный агрегат попадал в хранилище со следующим коммитом |

Все три теперь соблюдают одно правило: **неудавшийся `CommitAsync` — это откат**. Транзакция закончена, в памяти ничего
от попытки не осталось, и не важно, вызовет ли кто-то потом `RollbackAsync`. На EF `DBConcurrencyException` собирается
до очистки трекера, поэтому сообщение со списком агрегатов не изменилось.

Тесты:
- `tests/Koto.EventSourcing.Marten.Tests/FailedCommitTests.cs`: `refuse`/`throw`/`cycle` × «следующая команда scope
  не коммитит сырой SQL отказанной» и «соединение не висит `idle in transaction`, пока scope жив». Сюда же прямой коммит
  без `TransactionBehavior` (транзакция открыта вызывающим) и ответ отказа с кодом обработчика. Это проба
  `new4/M4 A_refused_command_then_the_next_command_of_the_scope` в виде регрессионного теста: до исправления 7 из 8
  падали (`found 1L`).
- `tests/Koto.Infrastructure.EFCore.Tests/Consistency/FailedCommitTests.cs`: те же три режима на EF плюс прямой коммит.
  Проверено, что после сбоя трекер изменений пуст.
- `tests/Koto.Testing.Tests/InMemoryFailedCommitTests.cs`: `refuse`/`throw` через `TransactionBehavior` и прямой коммит
  (до исправления падал).

## 2. Решение 4, вторая линия: событие без маршрута

`EfCoreUnitOfWork` и `MartenUnitOfWork` передают интеграционные события в outbox через `SendAsync`
(`IntegrationEventRoutes.SendAsync`, внутренний helper в каждом из двух пакетов). Wolverine бросает
`IndeterminateRoutesException`, единица работы оборачивает его в `InvalidOperationException`:

> Koto: the integration event ReceiptIssuedV1 has no route — no Kafka topic and no consumer of this service receives it —
> so it would be lost; the command is rolled back. Publish its contract assembly to Kafka
> (opts.PublishIntegrationEvents(typeof(ReceiptIssuedV1).Assembly)) or consume it in this service (a consumer of
> ReceiptIssuedV1 in an assembly given to UseKotoInProcessMessaging or UseKotoKafka).

Исключение возникает до сохранения, поэтому по пункту 1 откатывается всё. Для теста сделана фикстура
`tests/Fixtures/ForgottenContracts` — сборка контрактов, которую никто не просматривает. Стартовая проверка потока
messaging её не увидит, и тест не сломается после слияния. Тесты: `WolverineHostTests.An_integration_event_without_a_route_…`
(EF) и `MartenWithWolverineTests.An_integration_event_without_a_route_…` (Marten). Оба проверяют сообщение, внутреннее
`IndeterminateRoutesException` и то, что агрегат не записан. До замены оба падали: «no exception was thrown».

## 3. review4-runtime 6: `Append` + `session.SaveChangesAsync()` мимо единицы работы

При первом `Append` трекер вешает на сессию слушателя (`MartenAggregateTracker.SaveGuard`) и ставит в очередь
`SELECT 1`: Marten пропускает сохранение без работы вместе со слушателями. Если события застейдженных агрегатов не
записаны единицей работы, `BeforeSaveChangesAsync` бросает исключение, как `KotoDbContext.PrepareSave` на EF:

> Koto: Account staged with IEventSourcedRepository.Append hold events (AccountOpened, CoinsMoved) that only the unit of
> work writes, and IDocumentSession.SaveChangesAsync would lose them. Commit through IUnitOfWork.CommitAsync() …

Слушатель живёт всё время scope: `MartenUnitOfWork` снимает после коммита только слушателей outbox. После отката сохранять
нечего, и тест `Rollback_discards_staged_events_and_documents` проходит, как раньше. Тест:
`MartenUnitOfWorkTests.Saving_the_session_past_the_unit_of_work_with_a_staged_aggregate_throws`. После исключения
единица работы всё ещё коммитит застейдженное.

## 4. review4-runtime 7: незарегистрированный тип документа

Публичный `IReadOnlyStoreOptions.AllKnownDocumentTypes()` ленивый: в нём появляется любой тип после первого `Store`.
Поэтому `AddKotoMarten`/`AddKotoMartenWithoutOutbox` оборачивают регистрацию `IDocumentStore`
(`RegisteredDocuments.RememberWhenBuilt`) и запоминают известные типы сразу после построения хранилища, пока ни одна
сессия ничего не добавила. Запоминаются зарегистрированные `opts.Schema.For<T>()` и проекциями, то есть те, что видят
сверка схемы и `ApplyAllDatabaseChangesOnStartup()`. `MartenUnitOfWork.CommitAsync` до сохранения проверяет вставки,
обновления и удаления сессии. Тип, которого нет в снимке и который не наследует известный, даёт исключение с готовой
строкой: `AddKotoMarten(connectionString, opts => { opts.Schema.For<UnregisteredNote>(); })`. Откат — по пункту 1. Если
`IDocumentStore` подменён и снимка нет, проверка молчит: ложных отказов не бывает.

Тесты: `MartenUnitOfWorkTests.A_commit_with_a_document_type_that_was_not_registered_throws_and_writes_nothing` (без хоста)
и `SchemaOnStartupTests.Outside_development_a_document_type_that_was_not_registered_is_named_at_its_first_commit`
(Production + `ApplyAll`: раньше было `42P01 relation "public.mt_doc_notedoc" does not exist`). Обещание README «на
старте» для документов невыполнимо: тип известен только в момент `Store<T>`. README теперь говорит правду: «register every
document type», отказ на первом коммите в любом окружении.

## Ломающие изменения (до/после, англ.)

**A failed `CommitAsync` is a rollback** (Marten, EF Core, `InMemoryUnitOfWork`). Code that caught a failed direct
commit and committed again in the same scope used to write part of the first attempt; now it writes only what was staged
after the failure.

```csharp
// before: the refused aggregate stayed staged and the second commit wrote it
try { await unitOfWork.CommitAsync(ct); } catch (DomainEventRefusedException) { }
await unitOfWork.CommitAsync(ct);   // wrote the refused attempt (Marten, in-memory)

// after: the failed commit forgot the attempt; stage again what should be written
try { await unitOfWork.CommitAsync(ct); } catch (DomainEventRefusedException) { }
orders.Append(order);               // re-stage explicitly, or better: send a new command
await unitOfWork.CommitAsync(ct);
```

**An integration event without a route throws** instead of being dropped.

```csharp
// before: no Kafka topic, no consumer — the command succeeded, the event vanished
await publisher.PublishAsync(new ReceiptIssuedV1 { … }, ct);

// after: the commit throws InvalidOperationException ("ReceiptIssuedV1 has no route …") and rolls back.
// Route it: opts.PublishIntegrationEvents(typeof(ReceiptIssuedV1).Assembly), or consume it in the service.
```

**Marten: `session.SaveChangesAsync()` over an aggregate staged with `Append` throws.**

```csharp
// before: wrote nothing, threw nothing
accounts.Append(account);
await session.SaveChangesAsync(ct);

// after: commit through the unit of work (TransactionBehavior does it for a command)
accounts.Append(account);
await unitOfWork.CommitAsync(ct);
```

**Marten: every stored document type must be registered**, in every environment (Development included).

```csharp
// before: worked in Development, 42P01 at the first request in production
services.AddKotoMarten(connectionString);
session.Store(new Receipt(…));

// after
services.AddKotoMarten(connectionString, opts => opts.Schema.For<Receipt>());
```

## Что поменять в скилле (интегратору)

`skills/koto/references/dotnet-service.md`, абзац про единицу работы (строка ~150), добавить в конец:

> A commit that fails — a domain event handler refuses or throws, a conflict, an integration event nothing receives —
> rolls back and forgets the attempt; the next command of the scope starts clean. An integration event needs a route
> (`PublishIntegrationEvents` or a consumer of the service), or the commit throws.

Там, где описан Marten (или в SKILL.md рядом с `IEventSourcedRepository`):

> Marten: register every document type the service stores (`AddKotoMarten(cs, opts => opts.Schema.For<Receipt>())`); a
> commit that writes an unregistered type throws. `Append` stages, the unit of work writes: never
> `session.SaveChangesAsync()` (it throws over a staged aggregate).

В чеклист миграции preview.9 → preview.10: пункты «Ломающие изменения» выше. `koto-version` не меняется.

## Развилки для владельца

1. **Строгость для незарегистрированных документов (п. 4).** Сделано: отказ **в любом окружении**, включая
   Development. Только так ошибку видно в тестах, а не в проде, по образцу «тип без `Topic` останавливает старт». Цена:
   приложение, которое в Development сохраняет документы без регистрации, после обновления падает на первом коммите. Сообщение
   содержит строку, которую нужно добавить. Варианты:
   (a) как сделано;
   (b) отказ только вне Development (где Koto не владеет схемой), а в Development — Warning в лог. Ошибку тогда увидят в
       проде, но с понятным текстом вместо 42P01;
   (c) только README. Переключение (a) → (b) — одна проверка окружения в `RegisteredDocuments.Check`.
2. **Документы, сохранённые мимо единицы работы** (`session.Store` + `session.SaveChangesAsync()` без застейдженных
   агрегатов) не проверяются ни п. 3, ни п. 4. Это вторая дорога записи, но EF её тоже разрешает
   (`db.SaveChangesAsync()` без событий). Нужно ли закрывать — решение для формы «одной дороги».

## Чужие файлы

- `src/Koto.Testing/Fakes/InMemoryUnitOfWork.cs` (владелец — поток testing-map): `CommitAsync` обёрнут в
  `try/catch → RollbackAsync`, плюс строка в XML-доке. Это тот же класс сбоев, который бриф велел проверить на хранилище в
  памяти. Дыра подтверждена тестом, правка — 12 строк. При конфликте слияния достаточно сохранить обёртку.
- `src/Koto.Messaging.Wolverine/README.md` (поток messaging), строки 63–64. Фраза «An event with neither a consumer nor
  a contract route is dropped without an error (Wolverine's rule for a message without a route)» теперь неверна.
  Замена: «An event with neither a consumer nor a contract route is refused: the start-up check names it, and the
  commit of the unit of work rolls back with an exception that says how to route it.»
- `Koto.slnx`: добавлен проект `tests/Fixtures/ForgottenContracts`.

## Проверки

- `dotnet build Koto.slnx` — без предупреждений.
- `dotnet test Koto.slnx` — зелёный целиком: 1119 прошло, 1 пропущен (как было), 0 упало (было 1099, +20 новых).
- `python3 scripts/sync-snippets.py --check` — `out of date: nothing`; `python3 scripts/check-skill-names.py` — `347
  references, all known`.
