# Поток event-road (раунд 2): отчёт

Ветка `fix/rv2-event-road` (основа `fix/review-2026-12` = `7f5c45b`). Решение: [ADR-036](../../adr/ADR-036-domain-event-road.md).

## Находки

| Находка | Статус | Чем доказано |
|---|---|---|
| Решение владельца 2: одна дорога для правила на два агрегата | ✅ `DomainEventHandler<TEvent>`: `Then(e)` → команда через `ICqrsDispatcher` (валидация, UoW, коммит, повтор при конфликте), дедупликация по (полное имя обработчика, `EventId`) в `IProcessedMessageStore`, `IfRefused(e, errors)` → компенсирующая команда, остальное — `DomainEventRefusedException` (ретраи, затем DLQ) | `tests/Koto.Messaging.Wolverine.Postgres.Tests/EventRoad/RuleOverTwoAggregatesTests.cs`, фикстура `tests/Fixtures/Wallets`: 2000 параллельных переводов на 40 кошельках (50 одновременно), замороженный получатель, каждый 97-й приём падает до коммита → сумма = 40 000, замороженный ничего не получил, каждый перевод на него компенсирован, упавшие приёмы выполнились повторно. Второй тест: после остановки хоста все события доставлены заново новым процессом, по две копии параллельно → балансы не изменились. Мутация (дедупликация выключена) роняет второй тест: +200 |
| Б3 (reprobe-b N1): обработчик без коммита | ✅ `DomainEventHandlersCheck` (регистрирует `UseKotoInProcessMessaging`, после старта): обработчик доменного события, который берёт `IRepository<,>` / `IEventSourcedRepository<,>` / `IUnitOfWork` / `DbContext` и не работает под транзакцией Wolverine и не вызывает `CommitAsync` / `SaveChanges*`, останавливает старт с подсказкой `DomainEventHandler<TEvent>` | `EventRoad/DomainEventHandlersCheckTests.cs` (5 тестов: метод с репозиторием, конструктор с `IUnitOfWork` — падают; `[Transactional]`, `AutoApplyTransactions`, свой `CommitAsync` — стартуют) |
| Б4 (reprobe-b N2): VO в событии и durable-очередь | ✅ `DomainEventJson` (Koto.Application, новый файл) — модификатор System.Text.Json, `UseKotoInProcessMessaging` включает его в сериализаторе Wolverine. `DomainEvents.ShouldSurviveTheQueue(assembly)` (Koto.Testing, новый файл) — одна строка теста на весь домен | `tests/Koto.Messaging.Wolverine.Tests/DomainEventSerializationTests.cs` (сериализатор Wolverine, был красный с той же ошибкой, что в DLQ пробы); `tests/Koto.Testing.Tests/DomainEventsQueueTests.cs` (4 теста, фикстура `tests/Fixtures/QueuedEvents`: VO с приватным конструктором, id, enum, список проходят; значение в приватном поле без свойства найдено с обоими JSON; `[NotPublished]` не проверяется). Конец в конец: `Coins` в `CoinsSent` фикстуры Wallets |
| N3 (rereview-runtime): `ICqrsDispatcher` в хендлере Wolverine | ✅ `AlwaysUseServiceLocationFor<ICqrsDispatcher>()` и `<IIntegrationEventPublisher>()` в `UseKotoInProcessMessaging` | `tests/Koto.Messaging.Wolverine.Tests/DispatcherInWolverineHandlerTests.cs` (был красный с `InvalidServiceLocationException`) |
| N7: маршруты и события Marten | ✅ `DomainEventRoutesCheck` пропускает события, которые по IL создают только event-sourced агрегаты (`IEventSourcedAggregate`) сборки и не создаёт ни один EF-агрегат | `Outbox/DomainEventRoutesCheckTests.Events_of_an_event_sourced_aggregate_need_no_handler` + фикстура `Outbox/EventSourcedNeighbour.cs` (до правки падали все тесты хоста outbox) |
| reprobe-b N3: двойное зачисление | ✅ Дедупликация базового класса, см. первую строку. Окно «коммит → `Complete`» остаётся до интеграции (ниже) | там же |
| reprobe-b N4: рецепт компенсации | ✅ `IfRefused` + рецепт в ADR-036 §3 и ниже в «Что поменять в скилле» | `Two_thousand_parallel_transfers…` (переводы на замороженный кошелёк возвращены) |
| Пример в `samples/Shop` | ⏭️ Не делал: Shop не использует Wolverine, пример потребовал бы менять `Shop.Api/Program.cs` и зависимости (файлы потока analyzers-map, который как раз убирает из Shop.Api `Koto.Testing`). Скомпилированный и проверенный пример — `tests/Fixtures/Wallets/Transfers.cs` (`CreditTheRecipient`), сниппет README пакета написан по нему | — |

### Интеграция с tx-retry и consumers (сделано в `fix/review-2026-12`)

- Захват по новому контракту `IProcessedMessageStore` (ADR-037): holder = id конверта Wolverine, продление захвата
  (`Consuming/ClaimRenewal`, вынесен из `IntegrationEventConsumerBase` и общий для обоих), освобождение без потери
  исходного исключения.
- Отметка «обработано» пишется в транзакции команды. `DomainEventHandler` отправляет реакцию внутренней командой
  `DomainEventReaction` (`ICommand<bool>`). Вокруг неё `TransactionBehavior` открывает транзакцию на время хендлера
  (ADR-035), команда `Then(e)` присоединяется как вложенная, затем `TryCompleteInTransactionAsync` пишет отметку в ту же
  транзакцию. Конфликт, отказ и падение откатывают отметку вместе с реакцией. Транзакцию единица работы отдаёт через новый
  член `IUnitOfWork.CurrentTransaction` (`object?`, без типов хранилища в слое приложения; EF Core возвращает
  `DbTransaction`).
- Где транзакции, в которую может писать стор, нет (Marten не отдаёт `NpgsqlTransaction` сессии, in-memory стор, стор в
  другой базе), отметка пишется `CompleteAsync` после коммита. Это окно at-least-once описано в ADR-036.
- Тест `The_mark_commits_in_the_transaction_of_the_reaction`: приём и компенсация пишут отметку в своей транзакции
  (2 из 2), отдельно `CompleteAsync` не вызывается ни разу.

## Ломающие изменения

**`UseKotoInProcessMessaging` (and `UseKotoKafka`) configure Wolverine's serializer.** A call to
`UseSystemTextJsonForSerialization` before them is replaced; call yours after and keep Koto's rule:

```csharp
// before
opts.UseSystemTextJsonForSerialization(json => json.Converters.Add(new MyConverter()));
opts.UseKotoInProcessMessaging(typeof(SomeHandler).Assembly);

// after
opts.UseKotoInProcessMessaging(typeof(SomeHandler).Assembly);
opts.UseSystemTextJsonForSerialization(json =>
{
    DomainEventJson.Configure(json);              // value objects in domain events survive the durable queue
    json.Converters.Add(new MyConverter());
});
```

**A domain event handler that changes an aggregate and commits nothing stops the start.** Before, it lost the change:

```csharp
// before — starts, the credit is lost
public static class PointsSentHandler
{
    public static async Task Handle(PointsSent sent, IAccountRepository accounts, CancellationToken ct)
    {
        var recipient = await accounts.GetByIdAsync(sent.To, ct);
        _ = recipient!.Receive(sent.Points);
    }
}

// after — a command through the pipeline, handled once, compensated when refused
public sealed class CreditTheRecipient : DomainEventHandler<PointsSent>
{
    protected override ICommand Then(PointsSent sent) => new ReceivePoints(sent.TransferId, sent.To, sent.Points);

    protected override ICommand? IfRefused(PointsSent sent, IReadOnlyList<EnrichedError> errors) =>
        new ReturnPoints(sent.TransferId, sent.From, sent.Points);
}
```

(Or keep the handler and run it under Wolverine's transaction: `opts.Policies.AutoApplyTransactions()` or `[Transactional]`.)

**Events of event-sourced aggregates need no `[NotPublished]`.** The outbox check no longer asks for a handler; the mark
that was added only to pass the check can go:

```csharp
// before
[NotPublished] public sealed record CoinsMoved(LedgerId LedgerId, int Coins) : DomainEvent;   // Marten aggregate
// after
public sealed record CoinsMoved(LedgerId LedgerId, int Coins) : DomainEvent;
```

New, not breaking: `DomainEventHandler<TEvent>`, `DomainEventRefusedException`, `DomainEventJson`,
`DomainEvents.ShouldSurviveTheQueue`, metric `koto.domain_events.handled` (`koto.handler`, `koto.event.type`, outcome
`success` / `compensated` / `duplicate` / `in-progress` / `exception`), log events 2101–2106.

## Что поменять в скилле

- Рецепт «Changes A and B» (`domain-as-spec.md`, таблица «A rule over two aggregates», третья строка; пример обработчика в
  `dotnet-service.md`): вместо «a Wolverine handler that loads … and calls `Release`» — `DomainEventHandler<TEvent>` с
  `Then` и, если B может отказать, `IfRefused` (код из раздела выше или из README Koto.Messaging.Wolverine). Убрать советы
  про идемпотентность второй операции по id события — её даёт база (кроме окна, см. ниже).
- Рецепт компенсации (reprobe-b N4): отказ второй половины — бизнес-исход; `IfRefused` возвращает команду, которая
  отменяет изменение A и сама не может отказать по той же причине (возврат возможен и замороженному счёту). Без
  `IfRefused` неожиданный отказ уходит в DLQ, а не теряется. Между двумя транзакциями наблюдатель видит промежуточное
  состояние (A уже списал, B ещё не принял/вернул).
- Теперь проверяется механизмом (убрать из «помни»): «обработчик доменного события должен коммитить» — стартовая
  проверка; «поля события — примитивы» больше не нужно — VO с приватным конструктором проходят очередь. Добавить в
  чеклист тестов строку `DomainEvents.ShouldSurviveTheQueue(typeof(Account).Assembly)` рядом с `Layers.*`.
- Таблица стартовых проверок: + «обработчик доменного события берёт репозиторий/`IUnitOfWork`/`DbContext` и не коммитит»;
  проверка маршрутов не требует обработчиков для событий event-sourced агрегатов.
- Хендлер Wolverine может принимать `ICqrsDispatcher` («событие из Kafka → команда» работает без настроек).
- Предупреждение: `UseSystemTextJsonForSerialization` после `UseKotoInProcessMessaging` выключает восстановление VO —
  вызывать `DomainEventJson.Configure(json)` внутри.
- Окно at-least-once (до интеграции с tx-retry/consumers): процесс, умерший между коммитом команды и отметкой, повторит
  реакцию после `IdempotencyClaimTimeout`.

## Чужие файлы

- `src/Koto.Application/Messaging/DomainEventJson.cs` — новый файл в чужом пакете: модификатор нужен и Wolverine, и
  Koto.Testing, а общая у них зависимость только Koto.Application.
- `src/Koto.Testing/Architecture/DomainEvents.cs` — новый файл (разрешён заданием). README `Koto.Testing` (поток
  analyzers-map) не трогал: интегратору добавить строку про `DomainEvents.ShouldSurviveTheQueue` рядом с `Layers`.
- Интеграция: `src/Koto.Application/IUnitOfWork.cs` (+`CurrentTransaction`), `src/Koto.Infrastructure.EFCore/EfCoreUnitOfWork.cs`
  (его реализация), `Consuming/IntegrationEventConsumerBase.cs` (продление вынесено в `Consuming/ClaimRenewal.cs`).
- `src/Koto.Messaging.Wolverine/Koto.Messaging.Wolverine.csproj` — `InternalsVisibleTo Koto.Messaging.Wolverine.Postgres`:
  проверка маршрутов читает IL тем же `Inspection/CompiledCode`, что и проверка обработчиков.
- `src/Koto.Messaging.Wolverine/InProcessMessagingExtensions.cs` (`UseKotoInProcessMessaging`, мой по заданию) — три
  вставки: service location, сериализатор, регистрация проверки.
- `tests/Koto.Testing.Tests/Koto.Testing.Tests.csproj` (+1 `ProjectReference` на фикстуру `QueuedEvents`),
  `tests/Koto.Messaging.Wolverine.Postgres.Tests/*.csproj` (+1 `ProjectReference` на фикстуру `Wallets`),
  `Koto.slnx` (+2 фикстуры).
- `IProcessedMessageStore`, `MessageInProgressException`, `Consuming/**` (поток consumers) — только использую, не меняю.
  Если consumers поменяет сигнатуры (holder), `DomainEventHandler.HandleAsync` правится в трёх вызовах.

## Прогоны

`dotnet build Koto.slnx` — 0 предупреждений, 0 ошибок. Тесты: Koto.Messaging.Wolverine.Tests 38,
Koto.Messaging.Wolverine.Postgres.Tests 44 (из них новые: 2 правила на два агрегата, 5 проверки обработчиков, 1 Marten),
Koto.Testing.Tests 141, Koto.Application.Tests 141, Koto.Infrastructure.EFCore.Tests 38, Koto.EventSourcing.Marten.Tests 12,
Koto.Testing.Integration.Tests 9, Shop.Tests 36 — зелёные. `python3 scripts/sync-snippets.py --check` проходит.
Мои контейнеры Testcontainers удалены (Ryuk); при проверке `docker ps` работали только контейнеры соседних потоков.
