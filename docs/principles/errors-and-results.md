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
- Общие ошибки — `new Errors.General.ValueIsRequired()`, `InvalidLength(min, max)`, `NotFound(entity, id)`, `CollectionIsTooSmall(min, actual)`, `CollectionIsTooLarge(max, actual)`; коды `general.value.is-required`, `general.value.invalid-length`, `general.entity.not-found`, `general.collection.too-small`, `general.collection.too-large`.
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
только для необязательного. Ошибки валидатора привязывает к полю сама библиотека (`MustBeValueObject`).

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

- `success` — дискриминатор; `result` на отказе всегда `null` (и для struct-результатов); `errors` всегда массив; `field` в camelCase по сегментам; `timestamp` — UTC из `TimeProvider`.
- Успех тоже в конверте (`200`), команды без значения — `200` с `result: null`. Не-JSON ответы (файлы, SSE) вне конверта.
- Тип результата — то, что уходит на провод: `Guid`, DTO, `PagedList<T>`. Типизированный идентификатор как результат команды сериализуется объектом `{ "value": … }` — возвращайте `order.Id.Value`.
- `Envelope<T>` живёт в `Koto.Application`: SignalR-хаб или Kafka reply возвращают тот же тип.
- HTTP-статус — грубый класс для инфраструктуры, не второй код: `*.not-found` 404, `*.already-*`/`*.conflict` 409, `*.unauthorized` 401, `*.forbidden` 403, `general.*`/`validation.*`/привязано к полю 400, остальное 422, исключение 500. При нескольких ошибках статус задаёт первая (`Combine` сохраняет порядок). Переопределение: `AddKotoApi(o => o.Map("payments.gateway.failed", 502))`.

## Гарантии контракта «код → данные»

1. Компилятор: обязательные данные — параметры record, без них ошибку не создать.
1. Старт приложения: команда без хендлера, обёртка результата в `ICommand<Result<T>>`, `TransactionBehavior` без `IUnitOfWork` — приложение не запускается.
2. `EnrichmentGuard` на границе API: если для типа ошибки существует более полный record (производный от `EnrichedError` с ctor-параметром этого типа), а на провод идёт голый экземпляр — исключение в Development, предупреждение в проде.
3. `ErrorCatalog.ShouldBeValid` в тестах: формат, уникальность кодов, конструируемость.

## Исключения

Только для неожиданного: баг, упавшая база, таймаут. Их ловит один `GlobalExceptionHandler` и отдаёт тот же конверт с `general.server.internal-error` и 500. Ожидаемый исход (конфликт версий, занятый слот, лимит) — всегда `Result`, никогда исключение.

## Нет Maybe\<T\>

```csharp
Customer? customer = await repo.GetByIdAsync(id, ct);
if (customer is null)
    return new CustomerNotFound(command.CustomerId);
```
