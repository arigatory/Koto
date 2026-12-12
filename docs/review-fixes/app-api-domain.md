# Поток app-api-domain (ADR-034)

Ветка `fix/rv-app-api-domain` от `2f1f41a`. Решения: `adr/ADR-034-sensors-instead-of-conventions.md`.
Проверка: `dotnet build Koto.slnx` — 0 ошибок, 0 предупреждений; `dotnet test Koto.slnx` — все проекты зелёные
(включая Testcontainers); `python3 scripts/sync-snippets.py --check` проходит.

## Находки

| Находка | Статус | Чем доказано |
|---|---|---|
| review-core Ф1: `null`/отсутствие ненулевого поля доходит до хендлера | Исправлено: строгая привязка JSON (`KotoJson.UseStrictBinding`) в `UseKotoFastEndpoints`/`MapKotoFastEndpoints` и `AddKotoAspNetCore` (Minimal API, MVC) → 400 `general.value.is-required` с `field`. Поля из маршрута в теле не обязательны, route-only команды работают. Ответы не стали строгими | `tests/Koto.Api.FastEndpoints.Tests/StrictBindingEndpointTests.cs` (тело `{}` и `null`, route+body, значимый тип, путь в списке `lines[1].sku`, неверный тип), `EnvelopeEndpointTests.Command_bound_entirely_from_the_route_needs_no_body`; `tests/Koto.Api.AspNetCore.Tests/StrictBindingTests.cs` (Minimal API, MVC, вложенные пути, сериализация не строгая); сценарий `Cancelling_without_a_reason_names_the_missing_field` в `samples/Shop.Behaviour.Tests` для обоих магазинов |
| review-core Ф2: валидатор не на команду/запрос молча не работает | Исправлено: стартовая проверка `ValidatorWiringCheck` со списком; дочерние валидаторы частей команды и `FastEndpoints.Validator<T>` разрешены | `tests/Koto.Validation.Tests/ValidationStartupChecksTests.cs` (фикстуры `tests/Fixtures/MisplacedValidator`, `tests/Fixtures/StartupApp`) |
| review-core Ф3: две дороги валидации, порядок зависит от вызовов | Исправлено: `AddKotoValidation` только регистрирует валидаторы, behavior ставит только `AddValidationBehavior()`; валидаторы без behavior — ошибка старта | `ServiceCollectionExtensionsTests.AddKotoValidation_registers_validators_and_no_behavior`, `.The_order_of_the_calls_does_not_move_the_behavior`, `ValidationStartupChecksTests.Validators_without_the_validation_behavior_are_refused` |
| review-core Ф4: `IUnitOfWork` без `TransactionBehavior` | Исправлено: ошибка старта, явный отказ `o.WithoutTransactions()` | `tests/Koto.Application.Tests/KotoStartupChecksTests.cs` (`A_registered_unit_of_work_without_the_transaction_behavior_is_refused`, `Commands_may_run_without_transactions_when_the_host_says_so`) |
| probe-a п.3, probe-b M6: проверки без generic host; зависимости behaviors/хендлеров; `TimeProvider` | Исправлено: `IKotoStartupCheck` + `provider.ValidateKoto()` + запуск перед первой командой диспетчера; проверка разрешает хендлер и behaviors каждой команды в scope (подсказка `services.AddLogging()`); `AddKotoApplication` регистрирует `TimeProvider.System` через `TryAdd` | `KotoStartupChecksTests` (`Without_a_host_the_first_dispatch_reports_the_problem`, `A_behavior_that_needs_logging_without_AddLogging_is_refused_at_start`, `A_handler_dependency_that_is_not_registered_is_refused_at_start`, `TimeProvider_is_registered_by_AddKotoApplication_and_a_registered_one_wins`) |
| review-core Ф8: `IQuery<T?>` | Решено в ADR-034 §3.3: ошибка при регистрации с объяснением (ссылочные `T?` по nullability `HandleAsync`, `Nullable<T>`) | `HandlerValidationTests.Throws_when_a_query_declares_a_nullable_result` |
| review-core Ф10: две дороги «не найдено» | Исправлено: `Errors.General.NotFound` удалён | `ErrorTests.There_is_no_general_not_found_error` |
| review-core Ф11: один код для всех правил FluentValidation | Исправлено: `validation.<rule>.failed` (`not-empty`, `maximum-length`, `predicate`…), правило с полным кодом Koto сохраняет его; `details.rule` остаётся | `ValidationBehaviorTests.Each_rule_has_its_own_code`, `.A_built_in_rule_failure_carries_the_rule_in_its_code`, `ValidationStartupChecksTests.The_validation_behavior_runs_where_AddKotoApplication_put_it`, `EnvelopeEndpointTests.Binding_validation_failure_uses_envelope` |
| runtime I5 (API): `Map` для исключений; отмена клиентом как 500 | Исправлено: `KotoApiOptions.Map<TException>(e => error)` (статус по коду ошибки, лог Information), `KotoExceptionResponse` — один ответ для FastEndpoints (`UseKotoApi`), Minimal API и MVC (`UseKotoExceptionHandler`): 499 без тела и лог Debug для брошенного запроса, 500 логируется один раз. `GlobalExceptionHandler` удалён | `tests/Koto.Api.AspNetCore.Tests/ExceptionResponseTests.cs`, `StrictBindingEndpointTests.cs` → `ExceptionEndpointTests` |
| review-core Ф12: `ICommand` против `FastEndpoints.ICommand` | Решено в ADR-034 §3.7: не переименовываем; рекомендация в `src/Koto.Api.FastEndpoints/README.md` (в срезе импортировать только пространства имён Koto, алиас `FE = FastEndpoints`) | `tests/Koto.Api.FastEndpoints.Tests/VerticalSliceTests.cs` — срез в одном файле компилируется и отвечает |
| review-core п.5, probe-a п.8: валидаторы singleton; кэш проверки кода `Error` | Исправлено: валидатор без параметров конструктора — singleton, с параметрами — scoped; формат кода проверяется один раз на код | `ServiceCollectionExtensionsTests.A_validator_without_dependencies_is_a_singleton_and_one_with_dependencies_is_scoped`, `ErrorTests.A_cached_code_does_not_let_a_malformed_one_through` |
| review-core Ф7, probe-a п.1–2: события читают часы и зовут `Guid.NewGuid` | Исправлено (ADR-034 §3.8): у `DomainEvent`/`IDomainEvent` нет `OccurredAt` (время — данные факта из `now`); `EventId` создаётся при первом чтении и задаётся через `init`; равенство событий без `EventId`. `IntegrationEvent.OccurredAt` — `required` | `DomainEventSerializationTests` (`A_domain_event_does_not_read_the_clock`, `The_id_can_be_set_explicitly`, `Events_with_the_same_data_are_equal_whatever_their_ids`), `IntegrationEventSerializationTests` |
| review-core Ф9/Ф4, ревью п.10: Shop | Исправлено: `AddTransactionBehavior()` поверх in-memory единицы работы; `CancelOrderCommand.Reason` честно обязателен строгой привязкой (Shop без Koto тоже требует причину — сценарий общий); мёртвая ветка двойного разбора `Email` убрана (`Email.Create(...).Value` с комментарием: валидатор уже разобрал адрес; что зарегистрированный валидатор действительно выполняется, проверяется при старте, а забытый `AddKotoValidation` в Shop поймали бы сценарии `Shop.Behaviour.Tests`) | `samples/Shop.Behaviour.Tests` (40 сценариев, оба магазина), `samples/Shop/Shop.Tests` |
| probe-a п.4: in-memory UoW и репозиторий | Исправлено: `Koto.Testing.Fakes.InMemoryStore`, `InMemoryUnitOfWork`, `InMemoryRepository<TAgg, TId>`, `AddKotoInMemoryPersistence()` | `tests/Koto.Testing.Tests/InMemoryPersistenceTests.cs` |

Не сделано / вынесено:
- GET-запросы (query-параметры) строгой привязкой не покрыты: тело не читается, `null` в ненулевом свойстве запроса
  из query string по-прежнему возможен. Нужен либо пост-проверка после привязки FastEndpoints, либо правило в
  валидаторе.
- Корреляция в `KotoExceptionResponse` передаётся параметром: FastEndpoints отдаёт `CorrelationContext.Current`,
  Minimal API/MVC по умолчанию `null`. Когда поток messaging-obs сделает один `ICorrelationIdAccessor`, его можно
  брать прямо в `KotoExceptionResponse` и убрать параметр.

## Ломающие изменения

**Domain events have no `OccurredAt`; the id is lazy.**
```csharp
// before
public sealed record OrderCancelledDomainEvent(OrderId OrderId, string Reason) : DomainEvent;
var at = evt.OccurredAt;                          // wall clock, not the model's now
// after: the event declares the moment when it matters, from the operation's now
public sealed record OrderCancelledDomainEvent(OrderId OrderId, string Reason, DateTimeOffset CancelledAt) : DomainEvent;
AddDomainEvent(new OrderCancelledDomainEvent(Id, reason, now));
```
`EventId` is still there (created on first read, `init`-settable). Two events with the same data are now equal
(`EventId` is not compared).

**`IntegrationEvent.OccurredAt` is required.**
```csharp
// before
await publisher.PublishAsync(new OrderPlacedIntegrationEvent(id), ct);
// after
await publisher.PublishAsync(new OrderPlacedIntegrationEvent(id) { OccurredAt = clock.GetUtcNow() }, ct);
```
A message without `occurredAt` no longer deserializes.

**`Errors.General.NotFound` is removed.**
```csharp
// before
if (order is null) return new Errors.General.NotFound("order", id);
// after
public sealed record OrderNotFound(Guid OrderId) : Error("shop.order.not-found", "This order does not exist.");
if (order is null) return new OrderNotFound(id);
```

**`AddKotoValidation` no longer adds the behavior.**
```csharp
// before (worked, behavior appended at the end)
services.AddKotoApplication(o => o.AddLoggingBehavior().AddTransactionBehavior(), asm);
services.AddKotoValidation(asm);
// after: say where validation runs; without it the application refuses to start
services.AddKotoApplication(o => o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior(), asm);
services.AddKotoValidation(asm);
```

**Validator rule codes.** `validation.rule.failed` is gone: `NotEmpty()` → `validation.not-empty.failed`,
`MaximumLength()` → `validation.maximum-length.failed`, `Must()` → `validation.predicate.failed`,
`.WithErrorCode("X_Y")` → `validation.x-y.failed`, `.WithErrorCode("shop.order.too-big")` → `shop.order.too-big`.
Clients matching `validation.rule.failed` match `validation.` + the rule instead. `details.rule` is unchanged.

**Validators are singletons** when their constructor takes no parameters. A validator must not keep state in fields.

**Start-up checks that now fail** (all with a message saying what to write):
```csharp
// IUnitOfWork registered (AddKotoEFCore, AddKotoMarten, your own) but no transaction behavior
services.AddKotoApplication(o => o.AddLoggingBehavior().AddTransactionBehavior(), asm);
// or, when the unit of work is committed some other way (Wolverine AutoApplyTransactions):
services.AddKotoApplication(o => o.AddLoggingBehavior().WithoutTransactions(), asm);

// AddLoggingBehavior() needs logging outside the generic host
services.AddLogging();

// a validator of an HTTP DTO instead of the command
public sealed class CancelOrderValidator : AbstractValidator<CancelOrderCommand> { … }   // not AbstractValidator<CancelRequest>

// a nullable query result
public sealed record GetOrderQuery(Guid Id) : IQuery<OrderDto>;   // not IQuery<OrderDto?>; return new OrderNotFound(id)
```
Outside the generic host call `provider.ValidateKoto()` after `BuildServiceProvider()`; otherwise the first dispatch
runs the checks.

**Strict request binding.** A non-nullable property missing from the body or sent as `null` is a 400
`general.value.is-required` with `field`. Fields that are really optional become nullable:
```csharp
// before
public sealed record CancelOrderCommand(Guid OrderId, string Reason) : ICommand;   // Reason silently null
// after: either send it, or say it may be absent
public sealed record CancelOrderCommand(Guid OrderId, string? Reason) : ICommand;
```
Minimal APIs: `AddKotoAspNetCore` sets `RouteHandlerOptions.ThrowOnBadRequest = true`; add
`app.UseKotoExceptionHandler()` to answer with the envelope. MVC: `AddKotoAspNetCore` installs
`ApiBehaviorOptions.InvalidModelStateResponseFactory` (envelope). A host that replaces
`Config.Endpoints.Configurator` must call `KotoFastEndpointsConfig.ApplyKotoDefaults(ep)` (it records route parameters).

**`GlobalExceptionHandler` is removed.** `app.UseKotoApi()` uses `KotoExceptionResponse`; nothing to change unless the
type was referenced directly. Known exceptions:
```csharp
services.AddKotoApi(o => o.Map<DbUpdateConcurrencyException>(_ => new AggregateConflict()));
```

**`TransactionBehaviorStartupCheck` is replaced** by `IKotoStartupCheck` (internal type, nothing to migrate).

## Что поменять в скилле

Правила, которые теперь проверяет механизм (в скилле — одна строка «что скажет сборка/старт»):

| Правило скилла | Механизм |
|---|---|
| Ненулевое свойство команды обязательно | Строгая привязка JSON: 400 `general.value.is-required` + `field`. `MustBePresent()` — только для того, что тип не выражает |
| Валидатор пишется на команду или запрос | Стартовая проверка `Koto.Validation` |
| Validation раньше Transaction; одна дорога подключения | `AddValidationBehavior()` — единственный способ; валидаторы без него — ошибка старта |
| Есть `IUnitOfWork` — есть транзакция | Стартовая проверка; отказ `o.WithoutTransactions()` |
| Зависимости хендлеров и behaviors (`ILogger`, `TimeProvider`) | Стартовая проверка; `TimeProvider.System` регистрирует `AddKotoApplication` |
| Время только параметром (для событий) | `DomainEvent` без `OccurredAt`, `IntegrationEvent.OccurredAt` — `required` (компилятор) |
| Результат запроса не nullable | Ошибка регистрации |
| «Не найдено» — типизированная ошибка | `Errors.General.NotFound` больше нет |

Новые правила и правки:
- Консоль, воркер, тест без generic host: `provider.ValidateKoto()` после `BuildServiceProvider()`; диспетчер
  scoped — scope на команду; `services.AddLogging()` при `AddLoggingBehavior()`.
- Прототип без БД: `services.AddKotoInMemoryPersistence()` + репозитории от `InMemoryRepository<TAgg, TId>` (scoped)
  + `AddTransactionBehavior()`; так делает Shop.
- Исключения на HTTP: `Map<TException>(e => error)` только для того, на что клиент может отреагировать.
- Коды правил валидации: `validation.<rule>.failed`; в примерах ответов заменить `validation.rule.failed`.
- Vertical Slice с FastEndpoints: в файле среза не импортировать `FastEndpoints`; типы FastEndpoints — через
  `using FE = FastEndpoints;`.
- Событие, которому важно время, объявляет его полем и получает из `now`; в примерах убрать `OccurredAt` доменных
  событий; интеграционное событие создаётся с `{ OccurredAt = clock.GetUtcNow() }`.
- CLAUDE.md:71 (`new Errors.General.NotFound("order", id)`) и строку про `KotoApiOptions.Map(...)` для исключений
  привести к новому API (это сделает интегратор).

## Чужие файлы

- `tests/Koto.Messaging.Wolverine.Tests/IntegrationEventConsumerBaseTests.cs`,
  `tests/Koto.Messaging.Wolverine.Tests/WolverineIntegrationEventPublisherTests.cs`,
  `tests/Koto.Testing.Tests/FakesTests.cs`: в создание интеграционных событий добавлено
  `{ OccurredAt = DateTimeOffset.UnixEpoch }` (иначе не компилируется из-за `required`). Ничего больше.
- `src/Koto.Application/CQRS/CqrsDispatcher.cs` (инструментирование — у messaging-obs): добавлен вызов
  `EnsureWiringChecked()` в начале `SendAsync`/`QueryAsync` и поле `_checked`. Инструментирование не трогал.
- `README.md` (корень): изменения сгенерированы `python3 scripts/sync-snippets.py` из `samples/` (wiring с
  `AddTransactionBehavior()`, обработчик отмены в Shop без Koto). Руками не правил.
- `tests/Koto.Testing.Tests/Koto.Testing.Tests.csproj`: добавлен пакет `Microsoft.Extensions.DependencyInjection`
  для теста `AddKotoInMemoryPersistence`.
- `src/Koto.Testing/README.md` (поток analyzers-testing) не трогал: нужна строка в таблицу «What's included» —
  `InMemoryUnitOfWork` / `InMemoryRepository<TAgg, TId>` / `AddKotoInMemoryPersistence()`: «In-memory storage with a
  real unit of work: writes land on commit, a commit releases and clears domain events».
- `Koto.slnx`: добавлены фикстуры `tests/Fixtures/StartupApp` и `tests/Fixtures/MisplacedValidator`.

Договорённости с соседними потоками:
- outbox-es: детерминированный `EventId` задаётся через `init` (`new X(...) { EventId = … }`) у доменных и
  интеграционных событий; `IntegrationEvent.OccurredAt` обязателен — транслятор берёт время из `TimeProvider`
  (у доменного события `OccurredAt` больше нет). Равенство событий не учитывает `EventId`.
- ef-consistency: конфликт можно отдать на HTTP-краю как `Map<DbUpdateConcurrencyException>(_ => new …Conflict())`
  (`general.aggregate.conflict` → 409), если behavior не превращает его в значение сам.
- messaging-obs: `KotoExceptionResponse.WriteAsync(httpContext, exception, correlationId)` и
  `UseKotoExceptionHandler(Func<HttpContext, string?>)` принимают корреляцию параметром; `UseKotoApi()` передаёт
  `CorrelationContext.Current.Value`.
