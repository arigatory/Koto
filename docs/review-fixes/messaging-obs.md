# Поток messaging-obs: отчёт (ADR-031)

Ветка `fix/rv-messaging-obs` от `2f1f41a`. Решения — `adr/ADR-031-messaging-idempotency-and-observability.md`.
Итог: `dotnet build Koto.slnx` без ошибок и предупреждений; `dotnet test Koto.slnx` — 17 проектов, 0 падений
(Postgres и Kafka в Testcontainers); `python3 scripts/sync-snippets.py --check` проходит.

## Находки

| Находка | Статус | Чем доказано |
|---|---|---|
| runtime **B4** — ключ идемпотентности `(consumer, EventId)`, миграция `processed_messages` | Исправлено. Ключ — полное имя типа потребителя + `EventId`; таблица `(consumer, message_id, claimed_at, completed_at)`, PK по паре; таблица preview.9 удаляется и создаётся заново под advisory lock | `IntegrationEventConsumerBaseTests.Two_consumers_of_one_event_in_one_service_both_run`, `InMemoryProcessedMessageStoreTests.A_claim_is_per_consumer`, `PostgresProcessedMessageStoreTests.Two_consumers_of_one_event_claim_it_independently`, `…The_table_of_the_previous_version_is_replaced_on_first_use`, `…Two_replicas_creating_the_schema_at_once_both_succeed` |
| runtime **I8**, probe-b **I6** — атомарность, две параллельные копии | Исправлено: захват до обработки (`INSERT … ON CONFLICT … DO UPDATE WHERE <брошен/истёк> RETURNING`), `Release` при исключении, копия «в процессе» бросает `MessageInProgressException` (ретрай), брошенный захват истекает через `IdempotencyClaimTimeout` | `ParallelCopiesTests.Two_replicas_receiving_one_event_at_once_consume_it_once_and_the_loser_is_retried` (две реплики на одном Postgres), `PostgresProcessedMessageStoreTests.Of_parallel_copies_on_two_replicas_exactly_one_claims_the_event` (20 параллельных захватов), `IntegrationEventConsumerBaseTests.Two_parallel_copies_…`, `…A_failed_attempt_releases_…`, `…An_abandoned_claim_expires_…` |
| runtime **B7** — in-memory стор вне Development; ограничение размера | Исправлено: стартовая проверка (`ProcessedMessageStoreStartupCheck`) останавливает хост вне `Development` с текстом «зарегистрируй `AddPostgresProcessedMessageStore` или поставь `AllowInMemoryProcessedMessageStore = true`»; ёмкость `InMemoryStoreCapacity` (100 000, вытеснение старых) | `ProcessedMessageStoreStartupCheckTests` (4 теста), `InMemoryProcessedMessageStoreTests.The_store_keeps_at_most_its_capacity_dropping_the_oldest` |
| runtime **I10** — `traceparent`, `correlation-id`, тип события; ключ = id агрегата | Исправлено без правки `Publishing/`: свой `IKafkaEnvelopeMapper` (`Kafka/IntegrationEventKafkaMapper.cs`) + `CustomizeOutgoing` в `PublishIntegrationEvents`; `IIntegrationEvent.PartitionKey` (в `IntegrationEvent` — `protected virtual`, вне JSON); на входе заголовки → `Envelope.CorrelationId`/`ParentId` | `KafkaWireTests` (Kafka в Testcontainers): `An_integration_event_goes_out_with_its_key_correlation_trace_and_type_over_raw_json`, `The_consumer_continues_the_correlation_and_the_trace`, `An_event_without_a_partition_key_goes_out_without_a_key`; `PartitionKeyTests` |
| runtime **I11** — число партиций в `UseKotoKafka` | Исправлено: обязательный параметр `partitions`, политика endpoint-ов ставит `NumPartitions` создаваемым топикам | `KafkaWireTests.Auto_created_topics_get_the_partitions_from_UseKotoKafka`, `WolverineOptionsExtensionsTests.UseKotoKafka_requires_at_least_one_partition` |
| runtime **I12** — один `CorrelationContext`/`ICorrelationIdAccessor` (по умолчанию `Activity.Current`), источники Wolverine/Npgsql/EF Core/Marten, `ActivitySource("Koto")`, `Meter("Koto")` | Исправлено. Корреляция в `Koto.Application` (`Observability/`); копии в FastEndpoints, Messaging и Http удалены, `NullCorrelationIdAccessor` удалён. Спан `koto.command`/`koto.query` с `koto.request.type`, `koto.outcome`, `error.code`; метрики `koto.requests`, `koto.request.duration`, `koto.errors` (по коду), `koto.messages.consumed`, `koto.messages.duplicates`. `AddKotoObservability` подписан по имени (без зависимостей) | `CorrelationContextTests`, `DispatcherTelemetryTests`, `Koto.Api.FastEndpoints.Tests/CorrelationIdMiddlewareTests` (trace id без заголовка, единый accessor), `CorrelationPropagationTests` (HTTP-клиент шлёт заголовок без проводки), `TelemetrySourcesTests`, `CorrelationIdEnricherTests`, `CorrelationIdMiddlewareTests` (Wolverine) |
| runtime **M4**, review-core **Ф14**, probe-b **M4** — `LoggerMessage`, Debug на сообщение, корреляция из конверта | Исправлено: `LoggingBehavior` — Debug старт/успех, Information неуспех с кодом, Error исключение; потребители — Debug на сообщение, Information дубль/«в процессе», Warning неудача; корреляция из `Envelope` параметром `HandleAsync` (не зависит от middleware) | `LoggingBehaviorTests` (до правки 2 из 3 красные — проверено подменой файла на HEAD), `IntegrationEventConsumerBaseTests.Each_message_is_logged_at_debug_and_the_correlation_comes_from_the_envelope`, `…A_skipped_duplicate_is_information_and_a_failure_is_a_warning` |
| probe-b **M3** — `ProcessedMessageCleanupService` и `fail` при остановке | Исправлено защитно, **не воспроизведено**: на Hosting 10.0.7 штатная остановка (и голый хост, и с Wolverine + durable outbox, остановка во время ожидания и во время очистки) не логирует ошибку и до правки. Теперь `ExecuteAsync` при остановке завершается успешно (а не отменённой задачей), а исключение Npgsql, вызванное отменой, не пишется как `Error` | `ProcessedMessageCleanupServiceTests.A_normal_stop_logs_no_error` (две вариации) — регрессионный, был зелёным и до правки |

Про красные тесты: для B4/I8/B7/I10/I11/I12 красное состояние — сами пробы ревью (`probes/review-runtime/IdempotencyProbes.cs`,
`KafkaProbes.cs`, probe-b `runs/8`); старый API с новыми тестами не компилируется (другие сигнатуры), поэтому первый
прогон был красным по компиляции. Для `LoggingBehavior` красный прогон проверен на старой реализации.

## Ломающие изменения

```csharp
// UseKotoKafka: the partition count is required (auto-created topics had 1 partition).
// before
opts.UseKotoKafka(kafka, "orders", typeof(SomeHandler).Assembly);
// after
opts.UseKotoKafka(kafka, "orders", partitions: 12, typeof(SomeHandler).Assembly);
```

```csharp
// IProcessedMessageStore: claim / complete / release, keyed by (consumer, message id).
// before
Task<bool> IsProcessedAsync(Guid messageId, CancellationToken ct = default);
Task MarkAsProcessedAsync(Guid messageId, CancellationToken ct = default);
// after
Task<MessageClaim> TryClaimAsync(string consumer, Guid messageId, CancellationToken ct = default); // Claimed | AlreadyProcessed | InProgress
Task CompleteAsync(string consumer, Guid messageId, CancellationToken ct = default);
Task ReleaseAsync(string consumer, Guid messageId, CancellationToken ct = default);
```

```csharp
// Consumer bases take the Wolverine envelope (Wolverine passes it; only hand-written calls and tests change).
// before
await consumer.HandleAsync(@event, ct);
// after
await consumer.HandleAsync(@event, envelope, ct);   // using Envelope = Wolverine.Envelope;
```

```csharp
// One correlation context for the whole library.
// before
using Koto.Api.FastEndpoints.Middleware;          // or Koto.Messaging.Wolverine.Middleware
var id = CorrelationContext.Current.Value;        // FastEndpoints
var id = CorrelationContext.CorrelationId.Value;  // Wolverine
services.AddScoped<Koto.Infrastructure.Http.ICorrelationIdAccessor, MyAccessor>(); // GetCorrelationId()
// after
using Koto.Application;
var id = CorrelationContext.Current;              // explicit id of the request/message, else Activity trace id
ICorrelationIdAccessor accessor;                  // Koto.Application, property CorrelationId; registered by Koto packages
// NullCorrelationIdAccessor is gone: the HTTP client sends X-Correlation-ID without wiring.
```

```csharp
// Koto.Observability: no provider to wire.
// before
builder.AddKotoObservability(o => o.CorrelationIdProvider = () => CorrelationContext.Current.Value);
// after
builder.AddKotoObservability();
```

```csharp
// CorrelationIdMiddleware (Wolverine) is a static class.
// before
opts.Policies.AddMiddleware<CorrelationIdMiddleware>();
// after (UseKotoKafka does it)
opts.Policies.AddMiddleware(typeof(CorrelationIdMiddleware));
```

```csharp
// Outside Development the in-memory idempotency store stops the host.
// after: either
services.AddPostgresProcessedMessageStore(connectionString);
// or, on purpose
services.AddKotoWolverine(o => o.AllowInMemoryProcessedMessageStore = true);
```

```csharp
// IIntegrationEvent gained PartitionKey (the Kafka record key). IntegrationEvent implements it as null;
// an event of an aggregate overrides it (protected, so it stays out of the JSON body):
public sealed record OrderPlaced : IntegrationEvent
{
    public const string Topic = "orders.order-placed";
    public Guid OrderId { get; init; }
    protected override string? PartitionKey => OrderId.ToString();
}
// A type that implements IIntegrationEvent directly must add: public string? PartitionKey => null; (or the id).
```

- Таблица `processed_messages` preview.9 при первом использовании удаляется и создаётся заново (строки без потребителя
  не к чему привязать). В первые `IdempotencyWindow` после обновления повторно доставленная старая копия обработается
  ещё раз. При `AutoCreateSchema = false` — SQL новой таблицы в README `Koto.Messaging.Wolverine.Postgres`.
- `LoggingBehavior`: успешные команды больше не видны на уровне `Information` (теперь `Debug`).
- Ключ дедупликации включает полное имя класса потребителя: переименование/перенос класса сбрасывает дедупликацию.

## Что поменять в скилле

Механизмы, которые теперь проверяют правило вместо текста:
- «Зарегистрируй durable-стор идемпотентности в проде» → **стартовая проверка** `ProcessedMessageStoreStartupCheck` (сообщение с исправлением). Правило в скилле можно сократить до ссылки.
- «Число партиций ≥ maxReplicaCount» → **обязательный параметр** `UseKotoKafka(..., partitions)`; в скилле оставить только смысл числа.
- «Проводи корреляцию в Observability/Http руками» → удалить: проводки больше нет (`CorrelationContext` в `Koto.Application`, всё подключено по умолчанию). Убрать из `references/dotnet-service.md` строки про `Koto.Api.FastEndpoints.Middleware.ICorrelationIdAccessor/CorrelationContext` и про ручной `ICorrelationIdAccessor` для HTTP-клиента.

Новые правила для скилла:
- Интеграционное событие агрегата переопределяет `protected override string? PartitionKey => <AggregateId>.ToString();` — иначе нет порядка при N партициях.
- Потребитель: `IntegrationEventConsumerBase<T>`; работа, которая должна случиться ровно один раз, — бизнес-ключ с unique в своём хранилище (база даёт at-least-once). Не переименовывать класс потребителя без нужды (ключ дедупликации).
- Телеметрия: `AddKotoObservability()` без параметров корреляции; искать по спану `koto.command`, `error.code`, метрике `koto.errors`.
- `using Envelope = Wolverine.Envelope;` в файлах, где есть и `Koto.Application`, и `Wolverine` (конфликт имён `Envelope`, см. ниже).
- Чеклист миграции 0.5.0-preview.9 → next: разделы выше.

## Чужие файлы

- `src/Koto.Messaging.Wolverine.Postgres/PostgresProcessedMessageStore.cs`, `ProcessedMessageCleanupService.cs`, `README.md`
  (владелец outbox-es): новая реализация стора под новый `IProcessedMessageStore` (B4, I8), миграция таблицы, защита от
  шума при остановке (M3), README (стор, SQL, «Upgrading»; строка `UseKotoKafka` с `partitions`). `WolverineOptionsExtensions.cs`
  этого пакета не трогал.
- `src/Koto.Messaging.Wolverine/WolverineOptionsExtensions.cs` и `README.md`: поток outbox-es сообщил, что вынес в новый
  `InProcessMessagingExtensions.cs` (`UseKotoInProcessMessaging`) из `UseKotoKafka` discovery, `AddMiddleware<CorrelationIdMiddleware>()`
  и политику ретраев. При слиянии: мои строки `options.Policies.AddMiddleware(typeof(CorrelationIdMiddleware));` (middleware
  теперь static) и `options.MetadataRules.Add(new WolverineCorrelation.OutgoingRule());` перенести в `UseKotoInProcessMessaging`,
  чтобы корреляция работала и без Kafka; `TopicPartitionsPolicy`, `partitions`, маппер и `CustomizeOutgoing(StampIntegrationEvent)`
  остаются в Kafka-части. README — объединить их разделы «Publishing integration events» / «In-process handlers» с моими
  «What goes on the wire» / «Correlation» / «Upgrading». Те же шаги со стороны outbox-es — в их отчёте `docs/review-fixes/outbox-es.md`,
  раздел «Слияние с messaging-obs» (ветка `fix/rv-outbox-es`, `bc0b9a4`). Их публикатор `CorrelationId` не заполняет: маппер берёт
  `CorrelationContext.Current`.
- `src/Koto.Application/Integration/IIntegrationEvent.cs`, `IntegrationEvent.cs` (app-api-domain): добавлено `PartitionKey`
  (I10). Поток app-api-domain меняет в `IntegrationEvent.cs` инициализацию `EventId`/`OccurredAt` (Ф7) — конфликт возможен
  только текстовый, рядом.
- `src/Koto.Application/README.md` (app-api-domain): дописан раздел «Correlation and telemetry» в конец.
- `src/Koto.Api.FastEndpoints/KotoFastEndpointsConfig.cs`, `Middleware/GlobalExceptionHandler.cs`, `Endpoints/EndpointResultExtensions.cs`,
  `ServiceCollectionExtensions.cs`, `README.md` (app-api-domain): `CorrelationContext.Current.Value` → `CorrelationContext.Current`,
  `using Koto.Application`, регистрация accessor через `TryAdd`, строка таблицы README.
- `src/Koto.Infrastructure.Http/ServiceCollectionExtensions.cs`, `README.md` (http-scheduling): одна строка регистрации
  (`NullCorrelationIdAccessor` → `CorrelationIdAccessor`) и абзац README про корреляцию.
- Тесты: `tests/Koto.Api.FastEndpoints.Tests/KotoFastEndpointsConfigTests.cs` (одна строка), `tests/Koto.Infrastructure.Http.Tests/ServiceHttpClientTests.cs`
  (`GetCorrelationId()` → `CorrelationId`). Новый фикстурный проект `tests/Fixtures/ParcelContracts` добавлен в `Koto.slnx`.

## Замечания для интегратора

- **`Envelope`**: `Koto.Application.Envelope` (конверт ответа API) и `Wolverine.Envelope` конфликтуют в любом файле с обоими
  `using`. В библиотеке и тестах — алиас `using Envelope = Wolverine.Envelope;`. Потребители, которые пишут Wolverine-хендлеры
  рядом с Koto, наткнутся на это же; стоит решить (переименовать конверт API или задокументировать алиас).
- `Koto.Api.AspNetCore`: `ToHttpResult(..., correlationId = null)` / `ToActionResult` по умолчанию могли бы брать
  `CorrelationContext.Current`, и `CorrelationIdMiddleware` стоит перенести из FastEndpoints в AspNetCore, чтобы Minimal API/MVC
  получили корреляцию тем же путём. Это файлы app-api-domain, я их не трогал.
- Поток outbox-es заполняет `IntegrationEvent.CorrelationId` в публикаторе: маппер берёт `event.CorrelationId` первым,
  затем `CorrelationContext.Current`.
- `Observability` теперь ссылается на `Koto.Application`.

## Слияние в fix/review-2026-12

- `GlobalExceptionHandler` удалён потоком app-api-domain; ответ на исключения — `KotoExceptionResponse` /
  `UseKotoExceptionHandler` (Koto.Api.AspNetCore). Две перегрузки (`()` с `null` и `(Func<HttpContext, string?>)`)
  свёрнуты в одну: конверт берёт `CorrelationContext.Current`, `UseKotoApi()` вызывает `app.UseKotoExceptionHandler()`.
  Ломающее: `UseKotoExceptionHandler(ctx => …)` → `UseKotoExceptionHandler()`.
- Корреляция для in-process обмена: `UseKotoInProcessMessaging` регистрирует `CorrelationIdMiddleware` (static) и
  `WolverineCorrelation.OutgoingRule`; `UseKotoKafka` добавляет только `TopicPartitionsPolicy` и зовёт `UseKotoInProcessMessaging`.
- README `Koto.Messaging.Wolverine` и `Koto.Messaging.Wolverine.Postgres` собраны из обеих версий.
- Тесты: `OccurredAt` обязателен — проставлен в новых тестах; тестовые хосты outbox-es (`OutboxHosts`,
  `MartenWithWolverineTests`) в Production явно включают `AllowInMemoryProcessedMessageStore` (в них нет потребителей);
  `KafkaWireTests` — хендлер без БД возвращает событие каскадом (публикатор outbox-es требует unit of work).
- `ProcessedMessageStoreStartupCheck` оставлен `IHostedService`, а не `IKotoStartupCheck`: он должен работать в сервисе
  без `AddKotoApplication` (так же устроен `DomainEventRoutesCheck` outbox-es).
