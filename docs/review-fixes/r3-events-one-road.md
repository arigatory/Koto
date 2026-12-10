# Поток events-one-road (раунд 3): отчёт

Ветка `fix/rv3-events-one-road` от `fix/review-2026-12` (`d049ba7`). Решения:
[ADR-040](../../adr/ADR-040-domain-events-in-the-command-transaction.md) (доменные события в транзакции команды) и
[ADR-042](../../adr/ADR-042-one-road.md) (одна дорога, консьюмер через команду, вложенных команд нет). Оба приняты,
уточнения реализации внесены (ADR-040 §7).

## Что сделано

| Пункт брифа | Статус | Чем доказано |
|---|---|---|
| 1. ADR-040 §3 | ✅ `IDomainEventHandler<TEvent>`, `DomainEventDispatcher` (круги, предел 10, цепочка в сообщении), `DomainEventRefusedException` → ответ команды в `TransactionBehavior`; раздачу вызывают `EfCoreUnitOfWork`, `MartenUnitOfWork`, `InMemoryUnitOfWork`, рукописная единица работы Shop; `[NotPublished]` → `[NoHandler]`, проверка `DomainEventHandlersCheck` в `Koto.Application` | тесты ниже |
| 1. ADR-040 §3.8 | ✅ удалено всё из списка, см. «Что удалено» | — |
| 1. ADR-040 §6 | ✅ п.1, 2, 4, 5, 6, 7, 8, 9 на Postgres; п.3 — 2000 параллельных переводов (без `kill -9`); п.10 — проба четвёртого ревью | `tests/Koto.Messaging.Wolverine.Postgres.Tests/EventRoad/DomainEventsInTheCommandTests.cs`, `tests/Koto.Infrastructure.EFCore.Tests/Consistency/DomainEventsInTheCommitTests.cs`, `tests/Koto.EventSourcing.Marten.Tests/DomainEventsInTheCommitTests.cs`, `tests/Koto.Application.Tests/DomainEventDispatcherTests.cs`, `KotoStartupChecksTests` |
| 2. Одна дорога, консьюмер через команду (ADR-042) | ✅ блокеры 1, 2 и находки 3, 4, 5, 6, 9, 10 review3-runtime | `MartenWithWolverineTests` (гонка версий один раз → баланс 10, отметка в транзакции; хендлер с `IDocumentSession`/`IUnitOfWork` останавливает старт), Postgres: консьюмер с падением COMMIT (в том числе `localhost` против `127.0.0.1`), отказ → Warning 2012, граф хендлеров без хендлеров Koto, проверка хранилища (в том числе транзитивно через сервис) |
| 3. Запрет вложенных команд | ✅ `NestedCommandException` из `CqrsDispatcher` (команда в команде, в `INonTransactionalCommand`, в обработчике доменного события) | `DomainEventDispatcherTests`, `DomainEventsInTheCommandTests` |
| 4. Решение 5(б) | ✅ `koto.transaction.duration`, Warning 1102, порог `AddTransactionBehavior(maxAttempts, slowTransaction)`, по умолчанию 500 мс (обоснование — ADR-042 §3.4) | `Observability/TransactionDurationTests.cs` |
| 5. Мелочи | ✅ probe3-b Н2: копия «в работе» откладывается `ReScheduleCurrentAsync` без `fail:`, `MessageInProgressException` удалён; `fail:` повтора реакции исчез вместе с очередью. probe3-b Н3: хендлеры Koto исключены из обнаружения Wolverine, передавать сборку приложения в `UseKotoInProcessMessaging` теперь безвредно. Находка потока: команда консьюмера, сдавшаяся на конфликте (`general.aggregate.conflict`), не считается ответом — событие повторяется | `IntegrationEventConsumerBaseTests` |
| 6. ADR | ✅ ADR-036 «Заменён ADR-040»; пометки в ADR-011, 022, 030 (ADR-040), 035, 037 (ADR-042); ADR-040/042 «Принято» | — |
| Пример Shop (ADR-040 п.5) | ✅ `CountTheOpenOrder` меняет покупателя (лимит `Customer.MaxOpenOrders`, отказ `CustomerHasTooManyOpenOrders`), `FreeTheOrderSlot`, `AnnounceTheCancellation` публикует `OrderCancelledIntegrationEvent`; единица работы Shop раздаёт события | `ShopScenarioTests.A_customer_has_a_limited_number_of_open_orders_and_a_cancellation_frees_one`, `Shop.Behaviour.Tests` |

Прогон 2000 переводов (40 кошельков, один заморожен, 50 параллельно, `maxAttempts: 20`): закоммичено 1906, отказано
`wallets.wallet.frozen` 94, сдались на конфликте 0, закоммичено после повтора 938; сумма сохранена, DLQ пуст,
`CoinsTransferred` ровно один раз на закоммиченный перевод, ни одного на отказанный.

Проверки перед сдачей: `dotnet build Koto.slnx` — 0 предупреждений; все тестовые проекты и оба теста Shop зелёные;
`python3 scripts/sync-snippets.py --check` — актуально. Тесты писались после реализации (форки по проектам), поэтому
«сначала красные» для тестов §6 не показаны: против `d049ba7` они не компилируются (нет `IDomainEventHandler`).
Красными до исправления были только находка «конфликт → событие отмечено» и маска текста стора.

## Договорённость с потоком sensors

- Обработчик доменного события: `Koto.Application.IDomainEventHandler` + "`1", метод `Task<AppResult> HandleAsync(TEvent domainEvent, CancellationToken ct)`.
- Исключение диспетчера: `Koto.Application.NestedCommandException : InvalidOperationException`, свойства `Command` (Type),
  `Sender` (string). Текст: «Koto: {Command} was sent from inside {Sender}. A command never sends another command, and a
  domain event handler does not either. Compose through domain events (an IDomainEventHandler<TEvent> changes the second
  aggregate in the same transaction), share logic in a domain or application service, or let the caller (an endpoint,
  a job, a consumer) send the commands one after another, each in its own transaction.» Анализатору стоит говорить то же.
- Консьюмер (`IntegrationEventConsumerBase<T>`) больше не держит `ICqrsDispatcher` для вызова руками: база отправляет
  команду из `ToCommand`. Ложных срабатываний на консьюмерах не будет, если анализатор смотрит только
  `ICommandHandler<>`/`ICommandHandler<,>`/`IDomainEventHandler<>`.

## Ломающие изменения

**Domain event handlers run in the command's transaction.** `DomainEventHandler<TEvent>`, `DomainEventTranslator<,>`,
`DomainEventJson`, `DomainEvents.ShouldSurviveTheQueue` are gone.

```csharp
// before
public sealed class CreditTheRecipient : DomainEventHandler<PointsSent>
{
    protected override ICommand Then(PointsSent sent) => new ReceivePointsCommand(sent.To, sent.Points);
    protected override ICommand? IfRefused(PointsSent sent, IReadOnlyList<EnrichedError> errors) => new ReturnPointsCommand(sent.From, sent.Points);
}
public sealed class OrderPlacedTranslator : DomainEventTranslator<OrderPlaced, OrderPlacedV1> { … }

// after
public sealed class CreditTheRecipient(IAccountRepository accounts) : IDomainEventHandler<PointsSent>
{
    public async Task<AppResult> HandleAsync(PointsSent sent, CancellationToken ct)
    {
        var recipient = await accounts.GetByIdAsync(sent.To, ct);
        if (recipient is null) return new AccountNotFound(sent.To);
        return recipient.Receive(sent.Points);   // a refusal refuses the transfer; nothing is saved
    }
}
public sealed class AnnounceTheOrder(IIntegrationEventPublisher publisher, TimeProvider clock) : IDomainEventHandler<OrderPlaced>
{
    public async Task<AppResult> HandleAsync(OrderPlaced placed, CancellationToken ct)
    {
        await publisher.PublishAsync(new OrderPlacedV1 { OrderId = placed.OrderId.Value, OccurredAt = clock.GetUtcNow() }, ct);
        return AppResult.Ok;
    }
}
```

Handlers live in the application assembly passed to `AddKotoApplication`; Wolverine does not see them.

**`[NotPublished]` is `[NoHandler]`.** Every domain event of the scanned assemblies and of the assemblies they reference
needs a handler or `[NoHandler]`, events of event-sourced aggregates included.

**Consumers send one command.**

```csharp
// before
public sealed class PaymentConsumer(IProcessedMessageStore store, ICqrsDispatcher dispatcher,
    ILogger<IntegrationEventConsumerBase<PaymentProcessed>> logger) : IntegrationEventConsumerBase<PaymentProcessed>(store, logger)
{
    protected override async Task ConsumeAsync(PaymentProcessed payment, CancellationToken ct) =>
        await dispatcher.SendAsync(new MarkOrderPaidCommand(payment.OrderId), ct);
}

// after
public sealed class PaymentConsumer(ICqrsDispatcher dispatcher, IProcessedMessageStore store,
    ILogger<IntegrationEventConsumerBase<PaymentProcessed>> logger)
    : IntegrationEventConsumerBase<PaymentProcessed>(dispatcher, store, logger)
{
    protected override ICommandBase ToCommand(PaymentProcessed payment) => new MarkOrderPaidCommand(payment.OrderId);
}
```

**Wolverine handlers do not touch storage.** A handler that takes a `DbContext`, `IDocumentSession`, `IUnitOfWork`, a
repository or `IIntegrationEventPublisher` (directly or through a service) stops the start. Move the work into a command;
remove `opts.Policies.AutoApplyTransactions()` and `[Transactional]`.

```csharp
// before
public static async Task Handle(CreditAccount message, IEventSourcedRepository<Account, AccountId> accounts, IUnitOfWork uow, CancellationToken ct)
{ … accounts.Append(account); await uow.CommitAsync(ct); }

// after
public static Task Handle(CreditAccount message, ICqrsDispatcher dispatcher, CancellationToken ct) =>
    dispatcher.SendAsync(new CreditAccountCommand(message.Coins), ct);
```

**A command never sends a command** (`NestedCommandException`). Compose through a domain event handler, or send the
commands one after another from the endpoint, job or consumer.

**`IEventSourcedRepository.SaveAsync` is gone:** `Append` and let the command commit.

**Smaller removals:** `KotoApplicationOptions.WithoutTransactions()` (use `INonTransactionalCommand`),
`IUnitOfWork.HasActiveTransaction` / `CurrentTransaction`, `IProcessedMessageStore.TransactionOf`,
`MessageInProgressException`, `MartenAggregateTracker.Track/ClearAll/Reset` (internal now). Constructors of
`EfCoreUnitOfWork<T>` and `MartenUnitOfWork` take `DomainEventDispatcher` and `IEnumerable<ICommitParticipant>`. A
hand-written `IUnitOfWork` calls `DomainEventDispatcher.DispatchAsync` in its commit (sample:
`samples/Shop/Shop.Api/Infrastructure/InMemoryStorage.cs`). `AddTransactionBehavior(maxAttempts, slowTransaction)`.

## Что поменять в скилле

- SKILL.md, таблица датчиков: убрать строки «`IUnitOfWork` ⇒ … или `WithoutTransactions()`» (оставить «⇒
  `AddTransactionBehavior()`; команда, которая коммитит сама, — `INonTransactionalCommand`»), «нет Wolverine EF scraping»,
  «A domain event handler that loads aggregates commits». Добавить: «Every domain event has an `IDomainEventHandler` or
  `[NoHandler]` | start-up check»; «A Wolverine handler takes no storage | start-up check»; «A command never sends a
  command | `NestedCommandException` + analyzer».
- Конвенция 10: «One command — one transaction. A second aggregate changes in an `IDomainEventHandler<TEvent>` of the
  first one's event, in the same transaction; its refusal refuses the command.»
- Конвенция 12, одна строка с цифрами (решение 5(г)): «The transaction holds a pooled connection for the whole handler:
  in the review, 6 of 12 commands with a 1.5 s outside call failed on a pool of 3, and reads waited too. Call other
  systems before or after the command; `koto.transaction.duration` and a Warning show transactions over 500 ms.»
- Конвенция 13: «Only integration events leave the service, with the commit. Domain event → integration event: a
  domain event handler publishes it.»
- `references/domain-as-spec.md`: таблица пометок `[NotPublished]` → `[NoHandler]`; рецепт «правило на два агрегата» —
  код `CreditTheRecipient` из «Ломающих изменений» вместо `Then`/`IfRefused`; строку теста `ShouldSurviveTheQueue` убрать.
  Сниппет из Shop: `#region snippet:domain-event-handler` (`Shop.Application/Customers/OpenOrders.cs`) и
  `snippet:publish-from-domain-event` (`Shop.Application/Orders/AnnounceTheCancellation.cs`).
- `references/dotnet-service.md`: таблицы пакетов (убрать `DomainEventTranslator`, `DomainEventHandler`); пример
  консьюмера с `ToCommand`; строку «A command sent from a Wolverine handler under `AutoApplyTransactions()` joins…» и
  абзацы про скрейпер — удалить, вместо них «Wolverine handlers send commands; they take no storage»; таблица «что
  куда»: второй агрегат — `IDomainEventHandler`, сообщить другим сервисам — обработчик публикует интеграционное событие.
- `references/error-model.md:128`: `DomainEventHandler<TEvent>` → `IDomainEventHandler<TEvent>`.
- `docs/migrations/0.4-to-0.5.md`: разделы из «Ломающих изменений».

## Расхождения

- ADR-040 §6 п.6 на Marten: обработчик видит изменение первого агрегата через репозиторий (поставленный агрегат), но не
  запросом к базе — Marten не пишет без коммита. На EF Core видит и запросом.
- ADR-040 §6 п.3 и п.10 (`kill -9`, повторная проба по скиллу) не автоматизированы в тестах потока: это пробы четвёртого
  ревью. Под нагрузкой проверено в тесте 2000 переводов.
- Конфликт на сохранении первого агрегата случается до раздачи событий, поэтому обработчики проигравшей попытки не
  запускаются вообще; конфликт внутри обработчика повторяет команду целиком (оба случая проверены).
- `ReScheduleCurrentAsync` для копии «в работе» проверен юнит-тестом с подменённым `IMessageContext`; в интеграционном
  тесте две копии одновременно не встретились.

## Развилки для владельца

1. **События event-sourced агрегатов и `[NoHandler]`.** Сейчас проверка требует обработчик или пометку и от событий
   Marten-агрегатов (они тоже раздаются, ADR-040 §3.5). Для ES это много пометок: каждое изменение состояния — событие.
   Варианты: (а) оставить; (б) не проверять события, которые создаёт только event-sourced агрегат (чтение IL, как было
   в `DomainEventRoutesCheck`, ~140 строк в `Koto.Application`); (в) отдельная пометка на агрегат.
2. **Сборки, на которые ссылается сканируемая.** Проверка смотрит и их, потому что домен обычно в отдельной сборке.
   Если приложение ссылается на домен соседнего контекста (или тестовая сборка — на фикстуры), его события требуют
   обработчиков. Варианты: (а) оставить; (б) брать домен из типов, которые упоминают обработчики и репозитории
   сканируемых сборок; (в) явный список доменных сборок в `AddKotoApplication`.
3. **Отказ команды консьюмера.** Сейчас отказ — ответ: событие отмечено, `Warning`, без повтора (кроме
   `general.aggregate.conflict`, который повторяется). Вариант: виртуальный метод «повторить ли этот отказ» для гонок
   «предпосылка ещё не обработана». Не добавлял: новый механизм без запроса.
4. **I13 (Marten меняет схему на старте в проде)** не исправлен. Варианты: `AutoCreate.None` вне Development по умолчанию
   (сервис без миграций упадёт на первом запросе, а не на старте) или оставить и описать в README.

## Чужие файлы

- `src/Koto.Domain/Events/NoHandlerAttribute.cs` (переименование `NotPublishedAttribute`, ADR-040 §3.7) и одна строка
  `src/Koto.Domain/README.md`.
- `samples/Shop` (поток map-testing): `Shop.Domain/Customers/Customer.cs`, `CustomerErrors.cs` (лимит открытых заказов,
  `[NoHandler]`), `Shop.Api/Program.cs` (регистрация публикатора, вне сниппета), `Shop.Api/Infrastructure/InMemoryStorage.cs`
  (единица работы раздаёт события), `Shop.Tests/ShopScenarioTests.cs` (публикатор и сценарий), `docs/domain-map.md`
  (перегенерирован тестом). Новые: `Shop.Application/Customers/OpenOrders.cs`, `Shop.Application/Orders/AnnounceTheCancellation.cs`.
- `src/Koto.Testing/README.md` — удалено упоминание `ShouldSurviveTheQueue`, строка про раздачу в хранилище в памяти.
- Тестовые фикстуры: `tests/Fixtures/Meetups` (`[NoHandler]`), новые `tests/Fixtures/EventRules`, `tests/Fixtures/Parcels`;
  удалена `tests/Fixtures/QueuedEvents`. `Koto.slnx`.

## Что удалено

Строки `.cs` в `src` по владению (до — `d049ba7`, после — эта ветка):

| Пакет | До | После |
|---|---|---|
| Koto.Application | 2675 | 2991 |
| Koto.Infrastructure.EFCore | 1058 | 863 |
| Koto.EventSourcing.Marten | 433 | 505 |
| Koto.Messaging.Wolverine | 1897 | 1439 |
| Koto.Messaging.Wolverine.Postgres | 652 | 459 |
| Koto.Testing/Fakes + Architecture/DomainEvents.cs | 441 + 240 | 451 |
| **Итого по владению** | **7396** | **6708** |
| Весь `src` | 14882 | 14193 |

Удалены файлы: `DomainEvents/*` (6 файлов) и `Translating/DomainEventTranslator.cs`, `Inspection/CompiledCode.cs`,
`Consuming/MessageInProgressException.cs` (Wolverine); `DomainEventRoutesCheck.cs`, `RaisedEvents.cs` (Postgres);
`KotoDomainEventScraper.cs`, `DomainEventsCommitGuard.cs` (EF Core); `Messaging/DomainEventJson.cs` (Application);
`Architecture/DomainEvents.cs` (Testing). Добавлены: `DomainEvents/{IDomainEventHandler,DomainEventDispatcher,DomainEventHandlersCheck}.cs`,
`CQRS/NestedCommandException.cs` (Application), `Consuming/StorageInWolverineHandlersCheck.cs` (Wolverine).
README пакетов: 10 452 → 9 960 слов. Скилл не трогал.

## Решения владельца 2

Ответы владельца на развилки (`fix3-briefs/owner-decisions-2.md`), решения 1–4. Ветка перемотана на
`fix/review-2026-12` (`7fe0140`, слиты все потоки раунда 3).

| Решение | Что сделано | Тест (сначала красный) |
|---|---|---|
| 1. События Marten без IL, `[NoHandler]` наследуется | `NoHandlerAttribute(Inherited = true)`, проверка читает пометку с базовых типов; событие с обработчиком под помеченной базой останавливает старт: «inherits [NoHandler] from … derive it from DomainEvent directly» | `KotoStartupChecksTests.Domain_events_without_a_handler…` (фикстура `EventRules`: `LedgerEvent`/`LedgerOpened`/`LedgerClosed`) |
| 2. Доменные сборки — из упомянутых типов | `KotoApplicationAssemblies.DomainAssemblies` (публичное): сканируемые сборки и сборки типов, которые называют их обработчики команд/запросов/событий и репозитории (параметры конструкторов, аргументы типов, агрегаты интерфейса репозитория), собранные против `Koto.Domain`. Явного списка нет | тот же тест: фикстуры `EventRules.Domain` (упомянута репозиторием в хендлере → `ShelfEmptied` без обработчика останавливает старт) и `EventRules.Neighbour` (только ссылка → `RackMoved` не проверяется) |
| 3. «Ещё рано» | `protected virtual bool IsTooEarly(IReadOnlyList<Error> errors) => false` в `IntegrationEventConsumerBase`; при `true` захват освобождается, отметки нет, исключение уходит в политику повторов Wolverine (DLQ в конце). Ошибки — доменные, без `EnrichedError`. Тот же путь у `general.aggregate.conflict`. Случай уже есть в `review4-briefs/probe4-consumer.md` (п. 6) | `IntegrationEventConsumerBaseTests.A_refusal_the_consumer_calls_too_early_is_retried_and_leaves_no_mark` |
| 4. Схема Marten вне Development | `AutoCreate.None` + `AssertDatabaseMatchesConfigurationOnStartup()` вне `Development`; в `Development` и без хоста — `CreateOrUpdate`. `AddKotoMarten`/`…WithoutOutbox` возвращают `MartenConfigurationExpression`, отсюда одна строка `.ApplyAllDatabaseChangesOnStartup()`. ADR-030 §8, README Marten (оба пути), README Testing.Integration | `SchemaOnStartupTests` (3: прод без схемы падает на старте с «Schema Validation», прод с `ApplyAll…` стартует и работает, после этого прод без `ApplyAll…` стартует; `Development` создаёт схему сам) |

Что выяснилось по решению 4 (записано в ADR-030 §8):
- Флаги старта Marten внутренние; окружение читается из регистрации `IHostEnvironment` в момент `AddKotoMarten`.
- Без зарегистрированных типов событий ни сверка, ни `ApplyAll…` не видят таблиц событий (первый `Append` падал на
  `mt_quick_append_events`). Koto регистрирует события event-sourced агрегатов `DomainAssemblies` заранее.
- `ApplyAll…` не создаёт таблицы Wolverine (`wolverine_nodes`), а Wolverine по умолчанию следует `AutoCreate` Marten.
  Решение реализации: таблицы конвертов — инфраструктура Koto, Wolverine создаёт их сам в любом окружении. Если
  нужно и их отдать миграциям — развилка для владельца.
- Тестовый хост: `WebApplicationFactory` (Koto.Testing.Integration) работает в `Development` — ничего не ломается;
  хосты тестов на `Host.CreateDefaultBuilder()` получили `.UseEnvironment(Environments.Development)` (по умолчанию там
  `Production`). В `Development` включается проверка scope: два теста Marten брали `IMessageBus` из корня — исправлено.

Ломающие изменения (англ.):
- `AddKotoMarten(...)` / `AddKotoMartenWithoutOutbox(...)` return `MartenConfigurationExpression`, not `IServiceCollection`:
  chain other registrations on `services`. Outside `Development` the schema is not changed on start — migrate it or add
  `.ApplyAllDatabaseChangesOnStartup()`.
- `[NoHandler]` is inherited: an event derived from a marked base type counts as marked.
- New `IntegrationEventConsumerBase<T>.IsTooEarly(errors)` (virtual, default `false`).

Для скилла: в `domain-as-spec.md` к `[NoHandler]` — «inherited: mark one base type of an event-sourced aggregate's
events»; в `dotnet-service.md` пример консьюмера — строка `IsTooEarly`; таблица Marten — оба пути схемы.

Проверки: `dotnet build Koto.slnx` — 0 предупреждений; `dotnet test Koto.slnx` — 17 проектов, 1085 прошли, 1 пропущен
(прежний в Koto.Testing.Tests), 0 упали; `sync-snippets --check` — актуально.
