# Поток consumers (раунд 2): отчёт (ADR-037)

Ветка `fix/rv2-consumers` от `7f5c45b`. Решения: `adr/ADR-037-consumer-completion-in-the-work-transaction.md`.
Итог: `dotnet build Koto.slnx` без ошибок и предупреждений; `dotnet test Koto.slnx` — 17 проектов, 0 падений
(Postgres и Kafka в Testcontainers); `python3 scripts/sync-snippets.py --check` проходит.

## Находки

| Находка | Статус | Чем доказано |
|---|---|---|
| **Б2 / N2** — консьюмер под `AutoApplyTransactions` отмечал событие до коммита Wolverine | Исправлено. Отметка — `UPDATE` строки захвата в транзакции, которую Wolverine держит вокруг хендлера (`IProcessedMessageStore.TransactionOf` + `TryCompleteInTransactionAsync`, Postgres-стор узнаёт `EfCoreEnvelopeTransaction` к своей базе). Упавший коммит откатывает и работу, и отметку. Повтор той же копии перехватывает свой захват сразу (`holder` = id конверта) | `ConsumerCommitTests.A_consumer_whose_commit_fails_is_processed_again_by_the_retry` — проба `WolverineTx` (отложенный триггер роняет COMMIT). С заглушкой `TransactionOf => null` **красный**: `found 0L`; с исправлением 1 строка, `ConsumeAsync` 2 раза. `…A_consumer_that_commits_is_marked_processed_with_its_work`, `PostgresProcessedMessageStoreTests.A_completion_in_a_rolled_back_transaction_leaves_the_message_to_the_retry`, `…in_a_committed_transaction…`, `…whose_claim_was_taken_over_refuses_the_transaction`, `…A_transaction_on_another_database_is_not_joined`, `IntegrationEventConsumerBaseTests.The_retry_of_the_same_copy_takes_its_unfinished_claim_over` |
| **N14** — сбой `CompleteAsync` вёл к повторной работе; сбой `ReleaseAsync` терял исключение | Исправлено: три попытки отметки, затем `Error` и обычное завершение без освобождения; сбой освобождения логируется `Warning`, наружу уходит исключение потребителя | `IntegrationEventConsumerBaseTests.A_completion_that_fails_after_the_work_does_not_make_the_work_run_again`, `…A_release_that_fails_keeps_the_exception_of_the_consumer` |
| **N15** — нет продления захвата | Исправлено: продление `RenewAsync` трижды за `ClaimTimeout`, пока идёт `ConsumeAsync` | `IntegrationEventConsumerBaseTests.A_long_consumer_renews_its_claim_and_a_parallel_copy_does_not_take_it`, `PostgresProcessedMessageStoreTests.A_renewed_claim_outlives_the_claim_timeout` |
| **N9** — in-memory стор блокировал старт сервиса без консьюмеров | Исправлено: проверка после старта смотрит граф хендлеров Wolverine и падает, только если есть хендлер с `IProcessedMessageStore` в конструкторе | `ProcessedMessageStoreStartupCheckTests.A_service_without_consumers_needs_no_durable_store` (+4 прежних на хосте Wolverine) |
| **N10** — rolling deploy с таблицей preview.9 | Исправлено: таблица по умолчанию `koto.consumed_messages`, таблица preview.9 не трогается; таблица старой формы под настроенным именем — понятная ошибка вместо `DROP` | `PostgresProcessedMessageStoreTests.The_table_of_the_previous_version_is_left_for_its_replicas` (вставка и чтение старой реплики работают), `…A_configured_table_with_the_previous_shape_stops_the_store_instead_of_being_dropped` |
| **N11** (Http) — тело чужого 400 уходило клиенту, наш ответ 400 | Исправлено: 400/422 без конверта → `HttpErrors.UpstreamFailed(status)` (502), тело не копируется; `HttpErrors.RequestInvalid` удалён | `ServiceHttpClientTests.A_rejection_without_an_envelope_is_a_failed_dependency_that_keeps_the_body_inside` (400 и 422; до правки **красный**), `StatusClassTests` |
| **N12** — конфликт `Koto.Application.Envelope` и `Wolverine.Envelope` | Исправлено без переименования (обоснование в ADR-037): базовые классы принимают `IMessageContext`, код потребителя и его тест не называют `Wolverine.Envelope` | `IntegrationEventConsumerBaseTests` и `ParallelCopiesTests` импортируют `Koto.Application` и `Wolverine` без алиаса и компилируются |
| **N13** — `"correlationId":null` в теле события | Исправлено удалением поля из контракта (`IIntegrationEvent`, `IntegrationEvent`): корреляция только в заголовке | `IntegrationEventSerializationTests.The_body_of_an_event_carries_no_correlation_field`, `KafkaWireTests.An_integration_event_goes_out_…` (в теле на проводе нет `correlationId`, заголовок есть) |
| **reprobe-b N7** — дубль как `fail:`, двойной лог падения | Исправлено: копия ждёт исхода другой (до `min(ClaimTimeout, 15 с)`) и пропускается как дубль (`Information`); исключение только у копии, которая не дождалась. Свой `Warning` на падение потребителя убран, логирует Wolverine | `IntegrationEventConsumerBaseTests.Two_parallel_copies_…_the_second_is_skipped_quietly` (нет записей ≥ Warning), `…A_copy_that_waits_longer_than_the_claim_timeout_is_handed_back_for_a_retry`, `…A_skipped_duplicate_is_information_and_a_failure_is_left_to_wolverines_log`, `ParallelCopiesTests` (обе копии без исключения) |

Красные тесты: Б2 проверен подменой `TransactionOf` (см. таблицу), N11 — первым прогоном. Тесты на N14, N15, N7, N9 и N10
написаны против нового API: старый с ними не компилируется (другие сигнатуры), поэтому красным было состояние
компиляции. Сами находки воспроизводят пробы ревью.

Не закрыто: Marten-потребитель под транзакцией Wolverine остаётся at-least-once. Транзакция сессии открывается только в
`SaveChanges`, а Postgres-пакет не зависит от Marten (описано в README и ADR-037). Потребитель, который коммитит через
`ICqrsDispatcher`, тоже at-least-once до слияния с tx-retry (см. «Интеграция»).

## Ломающие изменения

```csharp
// Consumers: Wolverine passes its IMessageContext; Wolverine.Envelope is no longer in the signature.
// before
public Task HandleAsync(TEvent @event, Wolverine.Envelope envelope, CancellationToken ct);   // IntegrationEventConsumerBase<T>
public Task HandleAsync(TCommand command, Wolverine.Envelope envelope, CancellationToken ct); // IntegrationCommandConsumerBase<T>
// after
public Task HandleAsync(TEvent @event, IMessageContext context, CancellationToken ct);
public Task HandleAsync(TCommand command, IMessageContext context, CancellationToken ct);

// A unit test of a consumer
// before
using Envelope = Wolverine.Envelope;
await consumer.HandleAsync(@event, new Envelope(@event), ct);
// after
var context = Substitute.For<IMessageContext>();
context.Envelope.Returns(new global::Wolverine.Envelope(@event));
await consumer.HandleAsync(@event, context, ct);
```

```csharp
// IProcessedMessageStore: every call names the holder of the claim (the envelope id); renewal and completion
// inside the consumer's database transaction.
// before
Task<MessageClaim> TryClaimAsync(string consumer, Guid messageId, CancellationToken ct = default);
Task CompleteAsync(string consumer, Guid messageId, CancellationToken ct = default);
Task ReleaseAsync(string consumer, Guid messageId, CancellationToken ct = default);
// after
TimeSpan ClaimTimeout { get; }
Task<MessageClaim> TryClaimAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default);
Task RenewAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default);
DbTransaction? TransactionOf(IMessageContext context);
Task<bool> TryCompleteInTransactionAsync(string consumer, Guid messageId, Guid holder, DbTransaction transaction, CancellationToken ct = default);
Task CompleteAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default);
Task ReleaseAsync(string consumer, Guid messageId, Guid holder, CancellationToken ct = default);
```

```csharp
// Integration events: the correlation id is not part of the contract; it travels in the `correlation-id` header.
// before
var e = new OrderPlaced { OrderId = id, OccurredAt = now, CorrelationId = "c-1" };
var corr = @event.CorrelationId;
// after
var e = new OrderPlaced { OrderId = id, OccurredAt = now };   // the header comes from CorrelationContext.Current
var corr = CorrelationContext.Current;                         // in a consumer: taken from the incoming header
```

```csharp
// ServiceHttpClient: a 400/422 without a Koto envelope is a failed dependency (502), the body stays inside.
// before
if (result.FirstError is HttpErrors.RequestInvalid invalid) …   // general.request.invalid, message = remote body, 400
// after
if (result.FirstError is HttpErrors.UpstreamFailed { StatusCode: 400 }) …   // general.remote.upstream-failed, 502
// to read a partner's own error format:
protected override Error MapErrorResponse(HttpResponseMessage response, string? body) => …;
```

```sql
-- Postgres store: new default table; the preview.9 table is left to old replicas.
-- before: koto.processed_messages (dropped and recreated by preview.10 builds)
-- after:  koto.consumed_messages (consumer, message_id, holder, claimed_at, completed_at)
-- after the rolling deploy, once no old replica runs:
DROP TABLE koto.processed_messages;
```

Для гайда миграции (N10): при rolling deploy с preview.9 старые реплики продолжают работать со своей
`koto.processed_messages`, новые — с `koto.consumed_messages`. Таблицы не делят состояние, поэтому копия, обработанная
старой репликой и переотправленная новой в пределах `IdempotencyWindow`, обработается ещё раз. Деплойте, когда потребители
догнали очередь. С `AutoCreateSchema = false` создайте новую таблицу миграцией (DDL в README пакета). Если `Table` был
явно `processed_messages`, стор теперь падает с объяснением: оставьте значение по умолчанию или задайте новое имя.

## Что поменять в скилле

- `references/dotnet-service.md:47`: совет `using Envelope = Wolverine.Envelope;` больше не нужен в коде потребителя. Базовые
  классы принимают `IMessageContext`. Алиас нужен только там, где код сам создаёт `Wolverine.Envelope` (тест: лучше
  `new global::Wolverine.Envelope(e)`).
- `references/error-model.md:200`: «the idempotency table is recreated on first use» неверно. Таблица теперь
  `koto.consumed_messages`, а таблица preview.9 остаётся старым репликам.
- Рецепт потребителя: «ровно один раз» относительно БД — когда работа коммитится транзакцией Wolverine
  (`AutoApplyTransactions()`/`[Transactional]`, EF Core, стор в той же базе). Через диспетчер, с Marten или с внешним вызовом —
  at-least-once, нужен бизнес-ключ с уникальным ограничением. Механизм: `ConsumerCommitTests`; правило «потребитель —
  одна транзакция» стоит записать явно.
- Убрать `CorrelationId = …` из примеров интеграционных событий, если есть. Корреляция идёт только заголовком
  `correlation-id`; в потребителе — `CorrelationContext.Current`.
- Таблица ошибок HTTP-клиента: строки `general.request.invalid` больше нет, 400/422 без конверта → `general.remote.upstream-failed` (502).
- In-memory стор вне Development теперь падает только у сервиса с потребителями; сервису-издателю флаг не нужен.

## Чужие файлы

- `src/Koto.Application/Integration/IIntegrationEvent.cs`, `IntegrationEvent.cs` — удалено `CorrelationId` (N13), поправлены
  равенство и хеш. Минимальная правка ради находки, файлы не закреплены за другим потоком.
- `tests/Koto.Application.Tests/IntegrationEventSerializationTests.cs` — тест под удалённое поле + регрессионный N13.
- `src/Koto.Messaging.Wolverine/WolverineOptionsExtensions.cs` (`StampIntegrationEvent`) — заголовок берётся только из
  `CorrelationContext.Current` (одна строка; файл в пакете потока, но не в `Consuming/`).
- `tests/Koto.Messaging.Wolverine.Postgres.Tests/*.csproj` — пакет `NSubstitute` для подставного `IMessageContext`.
- Новый файл `tests/Koto.Messaging.Wolverine.Postgres.Tests/Outbox/ConsumerCommitTests.cs` добавляет в тестовую сборку
  потребителя `ParcelRequestedConsumer`. Остальные хосты этой сборки ставят `AllowInMemoryProcessedMessageStore = true` и не
  меняются.

## Интеграция (event-road, tx-retry)

- С event-road договорились о шве: базовый обработчик доменного события использует тот же `IProcessedMessageStore` с
  `holder` = id конверта. Когда tx-retry откроет транзакцию БД на время команды, обработчик передаёт её транзакцию
  (`DbTransaction` из `DbContext.Database.CurrentTransaction`) в `TryCompleteInTransactionAsync` до коммита внешней
  команды-обёртки. До этого — `TryClaim → команда → CompleteAsync`.
- После слияния с tx-retry проверить `ConsumerCommitTests` и путь `KotoDomainEventScraper`: отметка пишется в транзакцию
  Wolverine (`EfCoreEnvelopeTransaction`), её не должен закрыть коммит единицы работы раньше Wolverine.
