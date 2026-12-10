# Соглашения по именованию — Koto

## Пакеты и неймспейсы

```
Koto.Domain
Koto.Application
Koto.Validation
Koto.Infrastructure.EFCore
Koto.Infrastructure.Http
Koto.EventSourcing.Marten
Koto.Messaging.Wolverine
Koto.Api.FastEndpoints
Koto.Observability
Koto.Testing
```

## Классы домена

| Тип | Суффикс | Пример |
|---|---|---|
| Агрегат | нет | `Order`, `Customer` |
| Strongly Typed ID | `Id` | `OrderId`, `CustomerId` |
| Value Object | нет | `Email`, `Money`, `Address` |
| Domain Event | `DomainEvent` | `OrderPlacedDomainEvent` |
| Integration Event | `IntegrationEvent` или версия контракта | `OrderPlacedIntegrationEvent`, `OrderPlacedV1` |
| Integration Command | `IntegrationCommand` | `ShipOrderIntegrationCommand` |
| Domain Error | record, имя — нарушенное правило | `OrderAlreadyCancelled`, `OtpExpired` (файл `Orders/OrderErrors.cs` рядом с агрегатом, namespace агрегата) |
| Application Error (обнаруживает хендлер) | record : `Error` или `: EnrichedError(Cause)` | `OrderNotFound`, `EmailAlreadyRegistered`, `MeetupFullWithAlternative` |
| Repository interface | `IRepository` suffix or `I{Agg}Repository` | `IOrderRepository` |
| Domain Service interface | `I{Name}` | `IShippingCostCalculator` |

## CQRS

| Тип | Суффикс | Пример |
|---|---|---|
| Локальная команда | `Command` | `PlaceOrderCommand` |
| Локальный запрос | `Query` | `GetOrderQuery` |
| Command Handler | `Handler` | `PlaceOrderHandler` |
| Query Handler | `Handler` | `GetOrderHandler` |
| DTO (response) | `Dto` | `OrderDto`, `OrderSummaryDto` |

## Методы агрегата

- Поведение: глагол из языка предметной области — `Cancel()`, `AddItem()`, `Confirm()`. Операция без значения возвращает `Result`.
- Фабричный метод агрегата назван бизнес-глаголом (`Order.Place(...)`, `Customer.Register(...)`) и возвращает `Result<TAgg>`, если может отказать; value object — `Create(...)`.
- Условие, которому нужно имя, — свойство-фраза: `IsCancelled`, `CancellableUntil`. Число правила — именованная константа с `<summary>`: `Order.MaxLines`.
- Время — параметр `DateTimeOffset now`.
- Применение события (event sourcing): `Apply(TEvent event)` — private или protected.

## События

Имена в **прошедшем времени**, агрегат + действие:
```
OrderPlaced, OrderCancelled, OrderItemAdded
PaymentProcessed, PaymentFailed
CustomerRegistered, CustomerEmailChanged
```

## Коды ошибок

Не меньше трёх kebab-case сегментов через точку (проверяется при компиляции, `KOTO003`, и при создании `Error`):

```
general.value.is-required
general.value.invalid-length
general.collection.too-small
general.collection.too-large
general.aggregate.conflict          ← команда проиграла гонку записи и после повторов (409)
general.remote.upstream-unavailable ← другой сервис недоступен (503); также -timeout 504, -failed 502, rate-limited 429
validation.<rule>.failed            ← правило FluentValidation без доменной фабрики: validation.not-empty.failed
general.server.internal-error       ← необработанное исключение (500)
{service}.{entity}.{description}    ← orders.order.already-cancelled
```

Суффиксы несут HTTP-класс: `*.not-found` → 404, `*.already-*` / `*.conflict` → 409, `*.unauthorized` → 401, `*.forbidden` → 403.
Сопоставление идёт по тексту кода: `shop.order.not-found` — 404, `shop.order.missing` — 422 (предупреждение `KOTO004`),
а `shop.order-not-found` не компилируется (`KOTO003`). «Не найдено» — всегда типизированная ошибка `*.not-found`.

## Поля `details`

camelCase, скаляры и массивы скаляров; идентификаторы именуются по сущности (`orderId`, не `id`), чтобы ключи не конфликтовали при нескольких ошибках. Ключи — имена свойств record (`RetryAfterSeconds` → `retryAfterSeconds`).

## Файлы и папки

- Папка — понятие предметной области (`Orders/`, `Customers/`), а не вид класса (`Entities/`, `ValueObjects/`, `Errors/`).
- Один файл — одно понятие. Обычно это один тип (`Order.cs`, `Email.cs`), но то, что читается вместе, лежит вместе:
  ошибки агрегата — `OrderErrors.cs`, его события — `OrderEvents.cs`, сценарий (команда, валидатор, хендлер) — `PlaceOrder.cs`.
- Конфигурации EF Core: `{Entity}Configuration.cs` — `OrderConfiguration.cs`.
- Extension methods: `{Subject}Extensions.cs` — `ResultExtensions.cs`, `FluentValidationExtensions.cs`.
