# Раунд 4, поток messaging

Ветка `fix/rv4-messaging` от `fix/review-2026-12` (`f4ab684`). Бриф: `fix4-briefs/messaging.md`, решения владельца 4 и 5
(`owner-decisions-3.md`). Тесты: было 1099, стало **1116, все зелёные** (`dotnet test Koto.slnx`). `dotnet build Koto.slnx`
без предупреждений, `sync-snippets.py --check` и `check-skill-names.py` чистые. Строки `src` по владению
(`Koto.Messaging.Wolverine*`, `.cs`): 1949 → 2225. `src/Koto.Application/Startup/**` не менялся.

Коммиты:

| Коммит | Что |
|---|---|
| `d69db7f` | решение 5: политика повторов Koto последней |
| `24b18c9` | review4-runtime 5 / consumer 4: проверка хранилища видит все методы, middleware, сервис-локатор; работает до слушателей |
| `1da8b28` | решение 4 (проверка при старте), consumer 5 (имена), «ещё рано» — Warning без стека |
| `b12a847` | consumer 5 через Kafka: слушаемое событие без консьюмера останавливает старт |
| `361cc81` | мелочь consumer 3: копия с тем же id конверта больше не выполняется дважды |

## 1. Решение 4: событие без маршрута — проверка при старте

`MessageRoutesCheck` (`IHostedLifecycleService.StartedAsync`, после старта Wolverine — маршруты известны только тогда):

- каждое конкретное `IIntegrationEvent` из сборок, **названных сервисом** (`UseKotoInProcessMessaging` / `UseKotoKafka` и
  `AddKotoApplication`), имеет маршрут: `runtime.RoutingFor(type).Routes.Length > 0` — консьюмер в сервисе или Kafka-топик.
  Иначе старт останавливается с именем события и что написать;
- консьюмер (наследник `IntegrationEventConsumerBase<>` / `IntegrationCommandConsumerBase<>`), который не публичен, —
  Wolverine его не видит — останавливает старт;
- `ListenToIntegrationEvent<T>` без консьюмера `T` останавливает старт (то же, что consumer 5, но для Kafka).

Тесты: `Discovery/MessageRoutesTests` (Postgres; фикстура `tests/Fixtures/MessagingMistakes` — событие без маршрута и
`internal`-консьюмер, сканируется только там, где тест её называет), `KafkaWireTests.An_event_read_from_kafka_without_a_consumer_stops_the_start`
(проверено, что без регистрации слушаемого события тест красный). Вторая линия (`SendAsync` в единице работы) — поток
marten-tx, здесь не трогалась.

## 2. Решение 5: политика повторов Koto последней

Общая политика (200 мс / 1 с / 3 с, затем 10 / 30 / 60 с, затем DLQ) переехала в `KotoPoliciesLast` —
`IAsyncWolverineExtension`, который Wolverine применяет в начале своего `StartAsync`, после лямбды `UseWolverine`,
`ConfigureWolverine` и синхронных расширений. Правило сервиса по типу исключения теперь выигрывает при любом порядке.
Тест: `OwnRetryPolicyTests.A_service_wide_rule_for_an_exception_wins_over_Koto_policy_in_any_order` — три порядка (до Koto,
после Koto, `services.ConfigureWolverine`), до изменения красный в двух. Прежний тест, закреплявший обратное
(«правило после Koto ничего не меняет»), удалён. `Configure(HandlerChain)` остаётся дорогой для одного обработчика (тест
`A_handler_with_its_own_rule_follows_it_…` зелёный).

## 3. review4: обходы и мелочи

**Проверка хранилища в хендлерах Wolverine** (`StorageInWolverineHandlersCheck`) теперь `IHandlerPolicy` Wolverine,
добавляется в `KotoPoliciesLast`. Выполняется в `HandlerGraph.Compile`, то есть **до запуска слушателей** (закрыта и
мелочь runtime/consumer 7 «проверка после слушателей»), и после политик middleware сервиса. Смотрит:
- все публичные методы класса хендлера (`Handle(s)`, `Consume(s)`, `Before`/`Load`/`Validate`/`After`/`Finally`…, любые);
- классы middleware, вплетённые в цепочку (`opts.Policies.AddMiddleware`);
- хранилище: добавлены `Marten.IDocumentStore`, `IDbContextFactory<>`, `DbDataSource` (`NpgsqlDataSource`), `IDbConnection`;
- сервис-локатор (`IServiceProvider`, `IServiceScopeFactory`, `IServiceScope`) — только как собственный параметр хендлера;
- в сервисы библиотек (Koto, Wolverine, JasperFx, Marten, Npgsql, Microsoft, System) не спускается.

Тесты: `StorageInWolverineHandlersTests` (+6 случаев в теории и middleware), `MartenWithWolverineTests` (+`IDocumentStore`).

**Консьюмер без суффикса** (consumer 5): `IntegrationEventConsumerBase<T>` и `IntegrationCommandConsumerBase<T>` реализуют
маркер Wolverine `IWolverineHandler`, поэтому публичный наследник находится по соглашению Wolverine с любым именем;
`DisableConventionalDiscovery` по-прежнему работает. Непубличный — отказ на старте (п. 1). Тест
`Discovery/ConsumerNamesTests` (консьюмер `GiftAParcel` из фикстуры `Parcels`).

**«Ещё рано» и логи.** Wolverine пишет сбой попытки с уровнем цепочки, не исключения. Политика `ConsumerFailureLog`
ставит цепочкам, где все хендлеры — консьюмеры событий Koto, `FailureLogLevel = Debug`; консьюмер пишет сам:
«команда ещё не ответила» («ещё рано» или сдалась на конфликтах) — `Warning` без исключения (EventId 2013), исключение —
`Error` со стеком, один раз (EventId 2014). Внутренний `NotAnsweredYetException` вместо `InvalidOperationException`.
Тест `Discovery/NotYetLogTests` (Postgres, с `AddLoggingBehavior`): ≥3 попытки «ещё рано», ни одной записи `Error`, все
предупреждения без исключения; юнит-тесты консьюмера обновлены.

**README о ретраях** актуализирован: консьюмер не бросает исключение, а отвечает через `IsTooEarly`; правило сервиса
выигрывает в любом порядке; маршруты; имена; логи. «Логируется один раз Wolverine» заменено правдой: при сбое коммита
строки дают ещё `LoggingBehavior` и EF Core (уровни EF — поток contention).

**Копия с тем же id конверта** (мелочь consumer 3), оценка: достижимо только в durable inbox, когда другой узел
восстанавливает конверт живого узла; Kafka-путь Koto не переносит id. Исправление дешёвое, сделано: тот же holder
перехватывает захват, только если тот не продлевался половину `IdempotencyClaimTimeout` (живой продлевается каждую треть),
другой holder — весь таймаут. Неудачная попытка по-прежнему освобождает захват, так что обычный повтор не ждёт. Цена: если
освобождение после сбоя само не прошло, повтор той же копии ждёт до половины таймаута (30 с по умолчанию) вместо немедленного
перехвата. Postgres и in-memory стор, тесты обоих.

## Ломающие изменения (для `docs/migrations/0.4-to-0.5.md`, раздел preview.9 → preview.10)

```markdown
- **An integration event without a route stops the start.** Every integration event in the assemblies the service names
  (`UseKotoInProcessMessaging` / `UseKotoKafka`, `AddKotoApplication`) needs a consumer in the service or a Kafka topic;
  Wolverine used to drop it on publish without an error. `ListenToIntegrationEvent<T>` without a consumer of `T`, and a
  consumer class that is not public, stop the start too.

  Before: `public sealed record LetterRequested(Guid UserId) : IntegrationEvent;` published, nobody consumes it — lost.
  After: the start fails with "LetterRequested has no route"; add `public sealed class SendLetter : IntegrationEventConsumerBase<LetterRequested>`
  or put the type into a contract assembly given to `PublishIntegrationEvents`.

- **Consumers are found by their base class, whatever their name.** A public class derived from
  `IntegrationEventConsumerBase<T>` / `IntegrationCommandConsumerBase<T>` in a scanned assembly is a Wolverine handler
  even without the `Consumer` suffix. A class that was silently ignored before now runs.

- **A service-wide rule for an exception type wins over Koto's retry policy, in any order.**
  Before: `opts.Policies.OnException<SmtpException>().MoveToErrorQueue();` after `UseKotoKafka` did nothing.
  After: it applies; Koto's catch-all policy is added last, when the Wolverine runtime starts.

- **The storage check of Wolverine handlers is wider and runs before the listeners.** Every public method of a handler
  class counts (`Before`, `Load`, `After`, `Handles`…), and so do middleware classes; `IDocumentStore`,
  `IDbContextFactory<T>`, `NpgsqlDataSource`/connections and `IServiceProvider`/`IServiceScopeFactory` taken by the handler
  stop the start. The exception now comes from Wolverine's start (while it builds its handlers), not after it.

  Before: `public static Task AfterAsync(Note note, AppDb db) => db.SaveChangesAsync();` started and wrote past the unit of work.
  After: the start fails; send a command through `ICqrsDispatcher` instead.

- **Consumer logs.** A failed attempt of an event consumer is logged by the consumer: "has not answered yet" at
  `Warning` without a stack (event id 2013), an exception at `Error` (2014); Wolverine's line for these chains is `Debug`.
  Alerts on Wolverine's "Failed to process message" for consumers move to the `Koto` consumer category.

- **`IProcessedMessageStore` implementations:** a claim of the same holder is taken over only after it missed its renewals
  for half of `ClaimTimeout` (it was taken over at once).
```

`PackageReleaseNotes` / `PLAN.md` (русский, одной строкой): «Messaging: событие без маршрута и слушаемое без консьюмера
останавливают старт; консьюмер находится по базовому классу; политика повторов Koto последней; проверка хранилища видит
все методы, middleware и сервис-локатор и работает до слушателей; «ещё рано» — Warning без стека; копия с тем же id
конверта не выполняется дважды».

## Что поменять в скилле (`skills/koto/**`, интегратор)

- В правиле о консьюмерах: «Имя любое: Wolverine находит публичного наследника `IntegrationEventConsumerBase<T>`. Не
  публичный — ошибка старта». Пример `CreditOnTransfer` в скилле теперь корректен.
- В правиле одной дороги (п. 13): к списку запрещённого добавить `IDocumentStore`, фабрику контекста, `NpgsqlDataSource`,
  `IServiceProvider`/`IServiceScopeFactory`, и что считаются все методы хендлера и middleware (`Before`/`Load`/`After`).
- Новое правило (одна строка): «У каждого интеграционного события есть консьюмер в сервисе или топик; иначе старт
  падает. Внутреннее событие после фиксации — с консьюмером».
- Ретраи: «Своё правило на тип исключения — `opts.Policies.OnException<T>()` в любом месте или `Configure(HandlerChain)` для
  одного обработчика; общая политика Koto применяется последней».
- Если где-то сказано, что консьюмер «бросает исключение, чтобы повторить», — заменить на `IsTooEarly`.

## Развилки для владельца

1. **Какие сборки «просмотренные».** Взял сборки, названные сервисом (`UseKotoInProcessMessaging`/`UseKotoKafka`,
   `AddKotoApplication`), без сборки приложения Wolverine по умолчанию (entry assembly): под тестовым раннером это тестовая
   сборка, в которой события-двойники без маршрута, и при `DisableConventionalDiscovery` проверка давала ложные отказы
   (32 упавших теста в первом прогоне). Вложенные непубличные типы не проверяются (тестовые двойники). Варианты:
   (а) как сейчас; (б) добавить entry assembly, если она не тестовая (эвристика по имени — хрупко).
2. **Нет способа сказать «это событие без маршрута намеренно».** Сейчас — только убрать сборку из названных. Если
   нужен выход (общая сборка контрактов, переданная в `AddKotoApplication`, где часть событий чужие), варианты: атрибут
   как `[NoHandler]` для доменных событий, или считать только события из сборок `UseKotoInProcessMessaging`. Рекомендую
   не добавлять, пока не встретится в приложении.
3. **Исключение вне `HandleAsync` консьюмера** (middleware сервиса на цепочке консьюмера) теперь пишется Wolverine на
   `Debug`, а DLQ — на `Warning` с исключением. Альтернатива — понижать только для `NotAnsweredYetException`, но Wolverine
   умеет уровень только на цепочку.
4. **Дубли `Error` при сбое коммита консьюмера:** консьюмер (1) + `LoggingBehavior` (1) + EF Core. Можно не писать
   исключение консьюмером, если в конвейере есть `LoggingBehavior` (узнать по `KotoApplicationSettings`), — не делал.
5. **Async-расширение сервиса, зарегистрированное после Koto,** может добавить правило после общей политики Koto — оно
   не сработает. Крайний случай, описан в коде; закрыть можно только своим `IExceptionMatch` в Wolverine (не трогал).
6. **Сервис-локатор только напрямую.** `IServiceProvider` в сервисе приложения, который берёт хендлер, не ловится
   (сервисы законно его берут). Анализатор мог бы, проверка старта — нет.

## Чужие файлы

- `tests/Koto.EventSourcing.Marten.Tests/MartenWithWolverineTests.cs` — хендлер `NotesWithTheStore` и одна строка в
  существующем тесте проверки хранилища (возможен конфликт слияния с marten-tx, тривиальный).
- `tests/Fixtures/Parcels/Parcels.cs` — добавлены `ParcelGifted`/`GiftAParcel`, `ParcelAwaited`/`ParcelAwaitedConsumer`
  (публичные консьюмеры в тестовой сборке находил бы каждый хост, сканирующий её как сборку приложения).
- Новая фикстура `tests/Fixtures/MessagingMistakes` и строка в `Koto.slnx`.
- `src/Koto.Application/Startup/**`, `skills/**`, `docs/migrations/**`, `PLAN.md`, `CLAUDE.md`, `src/Directory.Build.props` — не
  трогал.
