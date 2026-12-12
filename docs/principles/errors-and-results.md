# Error и Result — соглашения Koto (v0.5)

Решения: [ADR-026](../../adr/ADR-026-error-model-and-envelope.md) (модель ошибок и конверт),
[ADR-027](../../adr/ADR-027-simple-happy-path.md) (результат без `Unit`, неявный переход из домена в приложение).

## Три слоя, два результата, один конверт

| Слой | Возвращает | Ошибки |
|---|---|---|
| Domain | `Result` / `Result<T>` | `Error` — record из каталога |
| Application (хендлеры, диспетчер) | `AppResult` / `AppResult<T>` | `EnrichedError` |
| API / транспорт | `Envelope<T>` | `EnvelopeError`: `code`, `message`, `field`, `details` |

Доменный исход входит в прикладной неявно: ошибка, `x.Errors` и целый `Result` становятся `AppResult` без служебных
глаголов, все ошибки сохраняются. Обратной конверсии нет. Исключения между слоями не летают: отказ едет как значение.

## Error — абстрактный record, каталог — типы

```csharp
public abstract record Error(string Code, string Message);   // Koto.Domain

// Identity.Domain/Otp/OtpErrors.cs — ошибки агрегата лежат рядом с ним, файл читается как список его правил
public sealed record OtpExpired(DateTimeOffset ExpiredAt)
    : Error("identity.otp.expired", "Код истёк.");
public sealed record OtpTooManyAttempts(int RetryAfterSeconds)
    : Error("identity.otp.too-many-attempts", "Слишком много попыток.");
```

- `new Error("…", "…")` невозможен. Record определяется в слое, который обнаружил условие: домен, Application, инфраструктура.
- Свойства record — **гарантированные данные** ошибки; на проводе они становятся `details` (`{ "retryAfterSeconds": 42 }`). Типизированный идентификатор (`OrderId`) уходит своим значением.
- Код валидируется при создании: `^[a-z0-9]+(-[a-z0-9]+)*(\.[a-z0-9]+(-[a-z0-9]+)*){2,}$` — не меньше трёх kebab-case сегментов, `контекст.сущность.проблема`.
- Общие ошибки — `new Errors.General.ValueIsRequired()`, `InvalidLength(min, max)`, `CollectionIsTooSmall(min, actual)`, `CollectionIsTooLarge(max, actual)`; коды `general.value.is-required`, `general.value.invalid-length`, `general.collection.too-small`, `general.collection.too-large`. Общего «не найдено» нет: `OrderNotFound(Guid OrderId)` с кодом `shop.order.not-found` — ошибка приложения.
- Каталог проверяется тестом: `ErrorCatalog.ShouldBeValid(typeof(Order).Assembly)` из `Koto.Testing` — формат кодов, уникальность, конструируемость.

## Result и Result\<T\> (домен)

```csharp
public sealed class Result<T> : IResultBase          // операция возвращает значение
{
    bool IsSuccess; bool IsFailure;
    T Value;                       // бросает на failure
    ErrorList<Error> Errors;      // все ошибки; пустой на success
    Error FirstError;             // заголовок отказа; бросает на success
    // Success / Failure(...); Map, Bind, Tap, TapErrors, Ensure, Match, async-версии
}

public sealed class Result : IResultBase             // операция ничего не возвращает
{
    static Result Ok;             // успех
    bool IsSuccess; bool IsFailure; ErrorList<Error> Errors; Error FirstError;
    // Failure(...); Match; статические Combine(...), Sequence(...), Traverse(...)
}
```

Неявные конверсии: `T → Result<T>`, `Error → Result<T>` / `Result`, `ErrorList<Error> → Result<T>` / `Result`.
Типа `Unit` нет: операция без значения объявляется `Result` и заканчивается `return Result.Ok;`.

```csharp
public Result Cancel(string reason, DateTimeOffset now)
{
    if (IsCancelled) return new OrderAlreadyCancelled(Id);     // отказ — запись ошибки
    …
    return Result.Ok;                                           // успех
}

var email = Email.Create(value);
if (email.IsFailure) return email.Errors;      // проброс: все ошибки
// return email.FirstError; — не компилируется (KOTO002): из N ошибок уехала бы одна
```

Результат нельзя отбрасывать: `order.Cancel(...);` отдельной строкой прячет отказ и не компилируется (`KOTO001`).
Обе проверки — анализаторы внутри пакета `Koto.Domain` (ADR-028).

## EnrichedError: что хендлер может добавить (Application)

```csharp
public record EnrichedError(Error Inner) : Error(Inner.Code, Inner.Message)
{
    string? Field { get; init; }                                 // поле запроса
    IReadOnlyDictionary<string, object?> Details { get; init; }  // необязательные дополнения
}
```

Домен не знает ни `Field`, ни `Details`. Когда хендлеру нечего добавить, он возвращает исход домена как есть:

```csharp
if (order is null)     return new OrderNotFound(command.OrderId);
if (placed.IsFailure)  return placed.Errors;
return order.Cancel(command.Reason, clock.GetUtcNow());
```

Глагол нужен, только когда хендлер знает больше домена:

```csharp
if (lines.IsFailure)   return lines.Errors.ForField(nameof(command.Lines));  // какое поле запроса
if (joined.IsFailure)  return joined.Errors.Enrich<MeetupFull>(              // более полная ошибка с данными из базы
                            full => new MeetupFullWithAlternative(full, alternative.Id));
```

Гарантированные данные из базы — тоже свойства record, но уже Application-слоя:

```csharp
public sealed record MeetupFullWithAlternative(MeetupFull Cause, Guid AlternativeMeetupId) : EnrichedError(Cause);
public sealed record EmailAlreadyRegistered(string Email) : Error("shop.email.already-registered", "…");  // ошибка, обнаруженная Application
```

Правила: гарантированные данные живут в свойствах record того слоя, который ошибку обнаружил; словарь `Details` —
только для необязательного. Ошибки валидатора привязывает к полю сама библиотека; отказ разбора в хендлере —
`ForField(nameof(command.X))`.

## AppResult и AppResult\<T\>

Форма та же, что у доменных результатов, но `Errors : ErrorList<EnrichedError>` и `FirstError : EnrichedError`.
Успех — значение (`return dto;`) или `AppResult.Ok`. Неявные конверсии — из `T`, `EnrichedError`,
`ErrorList<EnrichedError>`, а также из доменных `Error`, `ErrorList<Error>`, `Result` / `Result<T>`.
API-слой (`ToHttpResult`, `ToActionResult`, эндпоинты FastEndpoints) принимает **только** прикладные результаты:
что покидает сценарий, решает хендлер.

## Envelope — один формат на все транспорты

```json
{ "success": false, "result": null,
  "errors": [ { "code": "identity.otp.too-many-attempts", "message": "Слишком много попыток.",
                "field": null, "details": { "retryAfterSeconds": 42 } } ],
  "correlationId": "0f3c…", "timestamp": "2026-11-08T02:11:09Z" }
```

- На HTTP конверт — только отказ (ADR-041); статус отличает успех от отказа, на других транспортах — `success`. `result` на отказе всегда `null` (и для struct-результатов); `errors` всегда массив; `field` в camelCase по сегментам; `timestamp` — UTC из `TimeProvider`.
- Успех на HTTP — сам результат (`200`), команда без значения — `204` без тела; в теле успеха нет времени и корреляции. Ответы не от эндпоинта (401, 403, 404 неизвестного маршрута, 405, 415, 429, 500, 503; другой 4xx — `general.request.refused`, другой 5xx — `general.server.failed`, статус в `details.status`) — тоже конверт (`UseKotoErrorResponses()`). Исход команды (`Outcome`) не уходит телом: эндпоинт отвечает на него `Answer` (`KOTO009`/`KOTO010`), `NoBody` — 204. Не-JSON ответы (файлы, SSE) вне конверта.
- Тип результата — то, что уходит на провод: `Guid`, DTO, `PagedList<T>`. Типизированный идентификатор как результат команды сериализуется объектом `{ "value": … }` — возвращайте `order.Id.Value`.
- `Envelope<T>` живёт в `Koto.Application`: для SignalR-хаба или Kafka reply это весь ответ.
- HTTP-статус — грубый класс для инфраструктуры, не второй код: `*.not-found` 404, `*.already-*`/`*.conflict` 409, `*.unauthorized` 401, `*.forbidden` 403, `*.rate-limited` 429, `*.upstream-unavailable` 503, `*.upstream-timeout` 504, `*.upstream-failed` 502, `general.*`/`validation.*` 400 (запрос не понят), остальное 422, исключение 500. Коды самой библиотеки — по всему коду: `general.method.not-allowed` 405, `general.media-type.unsupported` 415, `general.server.internal-error`/`general.server.failed` 500, `general.server.unavailable` 503, `general.response.empty`/`general.remote.unknown-error` 502 (доменный `*.not-allowed` остаётся 422). Статус — только по коду: поле его не меняет, отказ домена с полем — 422 (ревизия ADR-026 §3.5). При нескольких ошибках статус задаёт первая (`Combine` сохраняет порядок). Переопределение: `AddKotoApi(o => o.Map("payments.gateway.failed", 502))`.

## Гарантии контракта «код → данные»

1. Компилятор: обязательные данные — параметры record, без них ошибку не создать. Анализаторы: формат кода (`KOTO003`), «не найдено» без `.not-found` (`KOTO004`), отброшенный результат (`KOTO001`), проброс одной `FirstError` (`KOTO002`), `.Value` без проверки (`KOTO005`), вложенная команда (`KOTO006`), внешний вызов и второе соединение в транзакции команды (`KOTO007`/`KOTO008`, предупреждения), ответ на каждый исход и исход не телом (`KOTO009`/`KOTO010`).
2. Старт приложения: команда без хендлера или с двумя, обёртка результата в `ICommand<Result<T>>`, nullable результат запроса, `TransactionBehavior` без `IUnitOfWork` и `IUnitOfWork` без `TransactionBehavior`, доменное событие без обработчика и `[NoHandler]`, обработчик базового доменного события, интеграционное событие без консьюмера и топика, хендлер Wolverine с хранилищем, behaviors не в порядке Logging → Validation → Transaction, валидатор не на команду, валидаторы без `AddValidationBehavior()` — приложение не запускается.
3. Привязка запроса: ненулевое свойство — в теле, маршруте, query string и заголовке (и `null` в `List<string>` и в значениях `Dictionary<string, string>`, ненулевое `init`-свойство) — без значения — 400 `general.value.is-required` с `field` до хендлера; `T?` необязателен; нечитаемое тело — `general.request.malformed`.
4. Тесты: `ErrorCatalog.ShouldBeValid` (формат, уникальность, конструируемость), `ErrorCatalog.ShouldBeCovered` (каждую ошибку называет тест), `ErrorCatalog.EnrichmentShouldBeComplete` (хендлер, который может ответить ошибкой с более полной формой, строит её).
5. `EnrichmentGuard` на границе API — то же, что п. 4, во время работы: исключение в Development, предупреждение в проде.

## Исключения

Только для неожиданного: баг, упавшая база. Их ловит один ответ на исключения (`KotoExceptionResponse`: `UseKotoApi()` / `UseKotoErrorResponses()`) и отдаёт тот же конверт с `general.server.internal-error` и 500; брошенный клиентом запрос — 499 без тела. Исключение, на которое клиент может отреагировать, превращается в ошибку каталога: `AddKotoApi(o => o.Map<PaymentGatewayTimeoutException>(e => new PaymentGatewayTimedOut(e.Gateway)))`. Ожидаемый исход — всегда `Result`, никогда исключение: конфликт версий агрегата — `general.aggregate.conflict` после повторов `TransactionBehavior`, тайм-аут другого сервиса — `general.remote.upstream-timeout` от `ServiceHttpClient`.

## Нет Maybe\<T\>

```csharp
Customer? customer = await repo.GetByIdAsync(id, ct);
if (customer is null)
    return new CustomerNotFound(command.CustomerId);
```
