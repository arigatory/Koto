# Поток outbox-es (ADR-030): отчёт

Ветка `fix/rv-outbox-es` (основа `2f1f41a`). Решения: `adr/ADR-030-outbox-and-event-sourcing-guarantees.md`,
ревизия ADR-022. Сборка `dotnet build Koto.slnx`: 0 ошибок, 0 предупреждений. Все тестовые проекты решения зелёные
(Postgres и Marten в Testcontainers), `python3 scripts/sync-snippets.py --check` проходит.

## Находки

| Находка | Статус | Чем доказано |
|---|---|---|
| runtime B1: доменное событие доставляется ровно один раз | ✅ Исправлено. `UseKotoDurableOutbox` не включает скрейпинг Wolverine; публикует только `EfCoreUnitOfWork.CommitAsync`. Стартовая проверка не даёт включить скрейпинг вручную | `ExactlyOnceDeliveryTests` (Koto.Messaging.Wolverine.Postgres.Tests): диспетчер + `TransactionBehavior`, Wolverine-хендлер с `CommitAsync`, хендлер под транзакционным middleware (`[Transactional]`) — по 1 доставке; до исправления два последних давали 2. `DomainEventRoutesCheckTests.Wolverine_scraping_switched_on_again_stops_the_start` |
| runtime B2: интеграционное событие — только с коммитом | ✅ Исправлено. Новый порт `IIntegrationEventOutbox` (Koto.Application); публикатор отдаёт событие `IUnitOfWork` scope; `EfCoreUnitOfWork` пишет в `IDbContextOutbox`, `MartenUnitOfWork` — в `IMartenOutbox` (`AddKotoMarten` теперь `IntegrateWithWolverine`). Откат очищает. Без единицы работы — `InvalidOperationException` с подсказкой | `ExactlyOnceDeliveryTests`: отказ команды → 0 доставок и 0 строк (до исправления 1 доставка), успех → 1, из Wolverine-хендлера → 1. `MartenWithWolverineTests`: те же два случая на Marten. `WolverineIntegrationEventPublisherTests`: без UoW и с UoW без порта — исключение |
| runtime B3 / I13 (Marten): оптимистичная конкуренция | ✅ Исправлено. `EventSourcedAggregateRoot.Version`; `StartStream` для нового, `Append(id, Version + n, …)` для загруженного; конфликт → `System.Data.DBConcurrencyException` | `OptimisticConcurrencyTests`: два списания 7 со счёта на 10 — второй коммит бросает, баланс 3; то же для `SaveAsync`; два потока с одним id; версия считается и двигается |
| runtime I13: `AutoCreate`, `DaemonMode.HotCold`, длинные потоки | ✅ `AutoCreate.CreateOrUpdate` по умолчанию (не удаляет), README: `HotCold`, снапшоты, замер replay. «`None` вне Development» не сделано — обоснование в ADR-030 §3.7 | `OptimisticConcurrencyTests.The_schema_is_created_and_updated_but_never_dropped_by_default` |
| runtime I9, probe-b I5: детерминированный `EventId` | ✅ `DomainEventTranslator<TDomainEvent, TIntegrationEvent>`: `EventId` = UUIDv5(доменный `EventId`, тип), `OccurredAt` = доменного события | `DomainEventTranslatorTests` (повтор → равное событие, разные типы → разные id, версия 5); `ExactlyOnceDeliveryTests.A_translator_turns_…` на живом хосте |
| probe-b I2, I3: in-process без Kafka | ✅ `UseKotoInProcessMessaging(assemblies)`: discovery, durable local queues, correlation, та же политика ретраев; `UseKotoKafka` вызывает его же | `ExactlyOnceDeliveryTests.An_in_process_subscriber_that_fails_twice_is_retried_and_succeeds` |
| probe-b I4: событие без обработчика не теряется молча | ✅ Стартовая проверка в `UseKotoDurableOutbox` (после старта хоста) + `[NotPublished]` в Koto.Domain; помеченное, но обработанное событие — тоже ошибка старта | `DomainEventRoutesCheckTests` (нет обработчика → старт падает с именем события; помечено и обработано → «Remove the mark»; всё в порядке → стартует) |
| probe-b I7, M2: восстановление после падения узла, схема `wolverine` | ✅ Документировано в README Koto.Messaging.Wolverine.Postgres (таблицы, настройки `StaleNodeTimeout`/`StaleNodeEjectionThreshold`/`HealthCheckPollingTime`, замер ≈80 с, на что ставить алерты) | — (документация) |

**Не сделано / вынесено:**
- Публикация доменных событий event-sourced агрегатов в Wolverine (подписка Marten `PublishEventsToWolverine`):
  не входило в находки, обвязки Koto нет, в README описан путь. Кандидат на следующий релиз.
- Хендлер под `AutoApplyTransactions()` проверен через `[Transactional(typeof(ParcelDb))]`: с `AutoApplyTransactions()`
  хост с `AddKotoEFCore` не стартует из-за двух DbContext (runtime I4, поток ef-consistency). После их исправления
  интегратору стоит переключить тест `A_wolverine_handler_under_the_transactional_middleware_…` на хост с
  `opts.Policies.AutoApplyTransactions()`.
- Проверка маршрутов видит только сборки EF-агрегатов (через модели DbContext). Marten-сервис её не получает:
  его доменные события не публикуются.

## Контракт конфликта (с потоком ef-consistency)

Согласован в переписке: Marten бросает BCL `System.Data.DBConcurrencyException` (исходное исключение Marten —
`InnerException`, в сообщении id потока) из `MartenUnitOfWork.CommitAsync` и `MartenEventSourcedRepository.SaveAsync`.
`TransactionBehavior` (ADR-029) ищет `DBConcurrencyException` в цепочке `InnerException`, повторяет команду в новом
scope и после исчерпания отвечает `general.aggregate.conflict` (409). `EfCoreUnitOfWork` у них заворачивает
`DbUpdateConcurrencyException` в тот же тип. Отдельного типа исключения Koto нет.

## Слияние с ef-consistency

- В `EfCoreUnitOfWork.CommitAsync` у ef-consistency перед `outbox.SaveChangesAndFlushMessagesAsync(ct)` стоит
  `_context.DomainEventsTaken();` (рукопожатие для I2). При слиянии эта строка идёт сразу после цикла публикации
  интеграционных событий (и `_integrationEvents.Clear()`), прямо перед сохранением.
- ef-consistency регистрирует в `AddKotoEFCore` свой маркер `IDomainEventScraper` (`DomainEventsTakenByWolverine`).
  Стартовая проверка outbox считает «второй дорогой» только скрейпер Wolverine `DomainEventScraper<,>` (он
  регистрируется экземпляром), поэтому маркер старт не останавливает: тест
  `A_scraper_that_is_not_Wolverines_domain_event_scraping_does_not_stop_the_start`.

## Слияние с messaging-obs (`fix/rv-messaging-obs`, f414c12, 0552559)

- `UseKotoKafka` → `UseKotoInProcessMessaging`: в `InProcessMessagingExtensions.cs` заменить
  `AddMiddleware<CorrelationIdMiddleware>()` на их `AddMiddleware(typeof(CorrelationIdMiddleware))` (middleware стал
  статическим) и добавить рядом `options.MetadataRules.Add(new WolverineCorrelation.OutgoingRule());`: корреляция
  нужна и in-process обработчикам. Из `UseKotoKafka` эти строки убрать, если они там остались после слияния.
  Только для Kafka в `UseKotoKafka` остаются параметр `partitions` и `TopicPartitionsPolicy`, `IntegrationEventKafkaMapper`
  (через `UseInterop`), `CustomizeOutgoing(StampIntegrationEvent)`. Политика ретраев одна, живёт в
  `UseKotoInProcessMessaging`.
- `WolverineIntegrationEventPublisher` `CorrelationId` не заполняет: его берёт маппер messaging-obs
  (`event.CorrelationId`, затем `Koto.Application.CorrelationContext.Current`). Если позже заполнять в публикаторе,
  то только из `Koto.Application.CorrelationContext.Current`.
- `README.md` Koto.Messaging.Wolverine переписан у messaging-obs; в него перенести мои разделы «Publishing
  integration events», «In-process handlers without Kafka», строки таблицы про публикатор, транслятор и
  `UseKotoInProcessMessaging` и снятый совет со скрейпингом.
- `PostgresProcessedMessageStore` / `ProcessedMessageCleanupService` (их правки) и мои файлы в
  Koto.Messaging.Wolverine.Postgres (`WolverineOptionsExtensions.cs`, `DomainEventRoutesCheck.cs`, README) не пересекаются;
  README пакета: у меня раздел про outbox, у них — про стор идемпотентности.
- В файлах с `using Koto.Application;` и `using Wolverine;` `Envelope` неоднозначен: `using Envelope = Wolverine.Envelope;`.

## Ломающие изменения

1. **`UseKotoDurableOutbox` no longer switches on Wolverine's domain event scraping, and refuses it.**

   ```csharp
   // before
   opts.UseKotoDurableOutbox(cs);
   opts.PublishDomainEventsFromEntityFrameworkCore<IHasDomainEvents, IDomainEvent>(e => e.DomainEvents);
   // after — events are published by IUnitOfWork.CommitAsync only; the scraping line stops the start
   opts.UseKotoDurableOutbox(cs);
   ```

   A Wolverine handler must commit through `IUnitOfWork.CommitAsync` (or `TransactionBehavior`) for its domain events
   to be published; a handler that relied on `AutoApplyTransactions` saving the context without the unit of work
   no longer publishes them.

2. **Every domain event of an EF Core aggregate needs a handler or `[NotPublished]`** (checked once the host started).

   ```csharp
   // before: compiled and ran, the event was dropped with an "info: No routes" line
   public sealed record AccountFrozen(AccountId AccountId) : DomainEvent;
   // after
   [NotPublished] // nobody in this service reacts to it
   public sealed record AccountFrozen(AccountId AccountId) : DomainEvent;
   ```

3. **`IIntegrationEventPublisher.PublishAsync` sends with the commit, not immediately; without a unit of work it throws.**

   ```csharp
   // before: sent at once, even if the command then failed and rolled back
   await publisher.PublishAsync(new OrderPlacedV1(id), ct);
   return new OrderRejected(id);          // other services still heard "placed"
   // after: the same code sends nothing — the event waits for the commit, the rollback drops it.
   // A scope without IUnitOfWork (no AddKotoEFCore / AddKotoMarten): InvalidOperationException.
   // A Wolverine handler without a database returns the event as a cascading message instead:
   public static OrderPlacedV1 Handle(PlaceOrder command) => new(command.OrderId);
   ```

   A hand-written `IUnitOfWork` implements `IIntegrationEventOutbox` to carry integration events.

4. **`AddKotoMarten` integrates with Wolverine; the road without Wolverine is `AddKotoMartenWithoutOutbox`.**

   ```csharp
   // before
   services.AddKotoMarten(cs);                          // with or without Wolverine
   host.UseWolverine(opts => opts.UseKotoDurableOutbox(cs));
   // after, with Wolverine — no UseKotoDurableOutbox (Wolverine refuses two message stores)
   services.AddKotoMarten(cs);
   host.UseWolverine(opts => opts.UseKotoInProcessMessaging(typeof(SomeHandler).Assembly));
   // after, without Wolverine
   services.AddKotoMartenWithoutOutbox(cs);
   ```

5. **Event-sourced appends check the version.** Two commands that changed the same loaded aggregate: before, both
   were stored (lost update); after, the second commit throws `System.Data.DBConcurrencyException`
   (`TransactionBehavior` retries it, then `general.aggregate.conflict`, 409). `EventSourcedAggregateRoot` gains
   `public long Version { get; }` — an aggregate that declared its own `Version` member must rename it.

6. **Marten schema default `AutoCreate.CreateOrUpdate`** (was `All`). To keep the old behaviour:
   `services.AddKotoMarten(cs, o => o.AutoCreateSchemaObjects = AutoCreate.All);`

7. **`UseKotoKafka` now also enables durable local queues** (through `UseKotoInProcessMessaging`): local handlers of a
   Kafka service keep their messages in the message store, so the service needs `UseKotoDurableOutbox` or
   `AddKotoMarten`.

Новое (не ломает): `DomainEventTranslator<TDomainEvent, TIntegrationEvent>`, `UseKotoInProcessMessaging`,
`[NotPublished]`, `IIntegrationEventOutbox`, `AddKotoMartenWithoutOutbox`.

## Что поменять в скилле

Правила, которые теперь проверяет механизм (из скилла можно убрать «как нельзя», оставить «как надо»):
- «Не включай `PublishDomainEventsFromEntityFrameworkCore`» — ошибка старта (`UseKotoDurableOutbox`).
- «Транслятор называй `*Handler`» — больше не нужно: `DomainEventTranslator<,>` находится при любом имени; а событие
  без обработчика — ошибка старта с подсказкой.
- «Интеграционное событие публикуй после коммита / не публикуй при отказе» — механизм: публикатор едет с коммитом.
- Конкуренция event-sourced агрегатов — механизм (версия + повтор `TransactionBehavior`).

Новые правила / рецепты:
- Доменное событие → интеграционное: только `DomainEventTranslator<,>` (рецепт с примером из README Wolverine).
  `EventId` вручную не задавать.
- Событие, на которое никто не реагирует, помечается `[NotPublished]`.
- Интеграционное событие из команды — `IIntegrationEventPublisher` + обычный коммит; из Wolverine-хендлера без базы —
  каскадное сообщение.
- Рецепт воркера без Kafka: `UseKotoDurableOutbox(cs)` + `UseKotoInProcessMessaging(asm)`; тест после `kill -9`
  ждёт не меньше ~80 с (README Postgres).
- Marten-сервис: `AddKotoMarten` + `UseKotoInProcessMessaging`, без `UseKotoDurableOutbox`; `DaemonMode.HotCold` при
  нескольких репликах; без Wolverine — `AddKotoMartenWithoutOutbox`.
- Чеклист миграции: пункты 1–7 из «Ломающих изменений».

## Чужие файлы

| Файл | Владелец | Что изменено |
|---|---|---|
| `src/Koto.Application/Integration/IIntegrationEventOutbox.cs` | app-api-domain (пакет) | Новый файл: порт «единица работы несёт интеграционные события» |
| `src/Koto.Application/Integration/IIntegrationEventPublisher.cs` | app-api-domain | Только XML-доки: публикация через outbox текущей единицы работы |
| `src/Koto.Domain/Events/NotPublishedAttribute.cs` | app-api-domain (пакет) | Новый файл: атрибут `[NotPublished]` |
| `src/Koto.Infrastructure.EFCore/EfCoreUnitOfWork.cs` | ef-consistency (транзакция) / outbox-es (публикация) | Только код публикации: `IIntegrationEventOutbox`, список интеграционных событий, фильтр `[NotPublished]`, очистка в `RollbackAsync`. Транзакцию не трогал; поток ef-consistency предупреждён, детали правки отправлены |
| `src/Koto.Infrastructure.EFCore/ServiceCollectionExtensions.cs` | ef-consistency | Только `<remarks>`: убран совет включить скрейпинг |
| `src/Koto.Infrastructure.EFCore/README.md` | ef-consistency | Разделы регистрации Wolverine и «Domain events: one road» (публикация, интеграционные события, `[NotPublished]`) |
| `src/Koto.Messaging.Wolverine/WolverineOptionsExtensions.cs` | messaging-obs | `UseKotoKafka`: discovery, `CorrelationIdMiddleware` и политика ретраев вынесены в `UseKotoInProcessMessaging` (новый файл), `UseKotoKafka` его вызывает. Поток messaging-obs предупреждён |
| `src/Koto.Messaging.Wolverine/README.md` | messaging-obs | Строки таблицы публикатора/транслятора/in-process, разделы «Publishing integration events», «In-process handlers without Kafka», удалён совет со скрейпингом |
| `adr/ADR-022-…md` | — | Пометка о ревизии ADR-030 |
| `tests/Koto.Messaging.Wolverine.Postgres.Tests/*.csproj` | — | Ссылки на Koto.Infrastructure.EFCore и Npgsql EF (сквозные тесты outbox), DI 10.0.10 (иначе NU1605) |

## Прочее

- `PostgresProcessedMessageStoreTests.DeleteExpired_removes_only_entries_outside_window` (окно 50 мс) один раз упал
  при параллельном прогоне всего решения и прошёл при повторах; тест существовал до потока (зона messaging-obs,
  им сообщено).
- Контейнеры Postgres тестов удалены Testcontainers; оставшийся `testcontainers-ryuk` общий для параллельных
  сессий и завершается сам.
