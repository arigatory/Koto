# Domain map

Generated from the code by `DomainMap` (Koto.Testing). Do not edit it: change the code and run the tests.

What an operation refuses with and raises, and what a use case may answer, is read from the compiled code; calls through an interface (a repository, a service) are not followed. HTTP is the status Koto's API answers by default (`KotoApiOptions`), read from the code alone: a field does not change it. A command first answers its binding: a field it must carry and left out (a field bound from the route answers in the route instead). `endpoint` is the endpoint of the command: its check before the command and its answer to an outcome (a Minimal API or MVC answer is read when it is a method or a lambda of a class).

## Aggregates

### Customer

Someone who can place orders.

Rules in numbers:

- `MaxOpenOrders` = 3 — A customer may have this many orders open at a time.

Operations:

- `Register(Email email)` → `Result<Customer>`
  - refuses: `StaffCannotRegisterAsCustomers`
  - raises: `CustomerRegisteredDomainEvent`
- `TakeOrder()` → `Result`
  - refuses: `CustomerHasTooManyOpenOrders`
- `ReleaseOrder()` → `void`

### Order

What a customer asked the shop to deliver.

Rules in numbers:

- `MaxLines` = 20 — An order holds at most this many lines.
- `CancellationWindow` = 30 minutes — A customer may cancel an order this long after placing it.
- `MaxUnknownPromoCodes` = 3 — An order stops taking promo codes after this many unknown ones.

Operations:

- `Place(CustomerId customerId, IReadOnlyList<OrderLine> lines, DateTimeOffset now)` → `Result<Order>`
  - refuses: `OrderHasNoLines`, `OrderHasTooManyLines`
  - raises: `OrderPlacedDomainEvent`
- `Cancel(string reason, DateTimeOffset now)` → `Result`
  - refuses: `OrderAlreadyCancelled`, `CancellationWindowClosed`
  - raises: `OrderCancelledDomainEvent`
- `ApplyPromoCode(PromoCode? promoCode)` → `Result<PromoCodeOutcome>`
  - refuses: `OrderAlreadyCancelled`, `PromoCodesLocked`

## Value objects

- `Email` — The address a customer is known by.
  - `Create(string address)` → `Result<Email>`
    - refuses: `EmailIsMalformed`
- `OrderLine` — One product and how many of it.
  - `Create(string product, int quantity)` → `Result<OrderLine>`
    - refuses: `OrderLineHasNoProduct`, `QuantityMustBePositive`

## Domain services and facts

- `PromoCode(string Code, int DiscountPercent)` — A code the shop gives out, and the discount it brings.

## Domain events

- `CustomerRegisteredDomainEvent(CustomerId CustomerId, Email Email)`
  - handled by `RefreshTheCustomersOrders`
- `OrderCancelledDomainEvent(OrderId OrderId, string Reason)`
  - handled by `FreeTheOrderSlot`, `RefreshTheCustomersOrders`, `AnnounceTheCancellation`
- `OrderPlacedDomainEvent(OrderId OrderId, CustomerId CustomerId)`
  - handled by `CountTheOpenOrder`, `RefreshTheCustomersOrders`

## Errors

| Code | HTTP | Error | Details |
|---|---|---|---|
| `shop.customer.not-found` | 404 | `CustomerNotFound` | `customerId`: Guid |
| `shop.customer.staff-address` | 422 | `StaffCannotRegisterAsCustomers` |  |
| `shop.customer.too-many-open-orders` | 422 | `CustomerHasTooManyOpenOrders` | `maxOpenOrders`: int |
| `shop.email.already-registered` | 409 | `EmailAlreadyRegistered` | `email`: string |
| `shop.email.malformed` | 422 | `EmailIsMalformed` |  |
| `shop.order-line.no-product` | 422 | `OrderLineHasNoProduct` |  |
| `shop.order-line.quantity-not-positive` | 422 | `QuantityMustBePositive` | `quantity`: int |
| `shop.order.already-cancelled` | 409 | `OrderAlreadyCancelled` | `orderId`: Guid |
| `shop.order.cancellation-window-closed` | 422 | `CancellationWindowClosed` | `closedAt`: DateTimeOffset |
| `shop.order.no-lines` | 422 | `OrderHasNoLines` |  |
| `shop.order.not-found` | 404 | `OrderNotFound` | `orderId`: Guid |
| `shop.order.promo-codes-locked` | 422 | `PromoCodesLocked` | `maxUnknownPromoCodes`: int |
| `shop.order.too-many-lines` | 422 | `OrderHasTooManyLines` | `maxLines`: int |
| `shop.promo-code.not-found` | 404 | `PromoCodeNotFound` | `attemptsLeft`: int |
| `shop.promo-code.rate-limited` | 429 | `TooManyPromoCodeGuesses` |  |

## Commands

### ApplyPromoCodeCommand

`ApplyPromoCodeCommand(Guid OrderId, string Code)` → `PromoCodeOutcome`

Calls `Order.ApplyPromoCode`.

Outcomes: `PromoCodeApplied`, `PromoCodeUnknown`.

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `general.value.is-required` | 400 | `orderId`, `code` | `ValueIsRequired` | binding |
| `shop.promo-code.rate-limited` | 429 |  | `TooManyPromoCodeGuesses` | endpoint |
| `shop.order.not-found` | 404 |  | `OrderNotFound` | handler |
| `shop.order.already-cancelled` | 409 |  | `OrderAlreadyCancelled` | `Order.ApplyPromoCode` |
| `shop.order.promo-codes-locked` | 422 |  | `PromoCodesLocked` | `Order.ApplyPromoCode` |
| `shop.promo-code.not-found` | 404 |  | `PromoCodeNotFound` | endpoint |

### CancelOrderCommand

`CancelOrderCommand(Guid OrderId, string Reason)`

Calls `Order.Cancel`. Raises `OrderCancelledDomainEvent`.

In the same transaction:

- `OrderCancelledDomainEvent` → `FreeTheOrderSlot`: changes `Customer` (`Customer.ReleaseOrder`)
- `OrderCancelledDomainEvent` → `RefreshTheCustomersOrders`: refreshes `CustomerOrdersProjection`
- `OrderCancelledDomainEvent` → `AnnounceTheCancellation`: publishes `OrderCancelledIntegrationEvent`

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `general.value.is-required` | 400 | `orderId`, `reason` | `ValueIsRequired` | binding |
| `shop.order.not-found` | 404 |  | `OrderNotFound` | handler |
| `shop.order.already-cancelled` | 409 |  | `OrderAlreadyCancelled` | `Order.Cancel` |
| `shop.order.cancellation-window-closed` | 422 |  | `CancellationWindowClosed` | `Order.Cancel` |
| `shop.customer.not-found` | 404 |  | `CustomerNotFound` | `FreeTheOrderSlot` |

### PlaceOrderCommand

`PlaceOrderCommand(Guid CustomerId, IReadOnlyList<PlaceOrderLine> Lines)` → `Guid`

Calls `OrderLine.Create`, `Order.Place`. Raises `OrderPlacedDomainEvent`.

In the same transaction:

- `OrderPlacedDomainEvent` → `CountTheOpenOrder`: changes `Customer` (`Customer.TakeOrder`)
- `OrderPlacedDomainEvent` → `RefreshTheCustomersOrders`: refreshes `CustomerOrdersProjection`

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `general.value.is-required` | 400 | `customerId`, `lines` | `ValueIsRequired` | binding |
| `shop.customer.not-found` | 404 |  | `CustomerNotFound` | handler |
| `shop.order-line.no-product` | 422 | `lines` | `OrderLineHasNoProduct` | `OrderLine.Create` |
| `shop.order-line.quantity-not-positive` | 422 | `lines` | `QuantityMustBePositive` | `OrderLine.Create` |
| `shop.order.no-lines` | 422 |  | `OrderHasNoLines` | `Order.Place` |
| `shop.order.too-many-lines` | 422 |  | `OrderHasTooManyLines` | `Order.Place` |
| `shop.customer.too-many-open-orders` | 422 |  | `CustomerHasTooManyOpenOrders` | `Customer.TakeOrder` |

### RegisterCustomerCommand

`RegisterCustomerCommand(string Email)` → `Guid`

Calls `Email.Create`, `Customer.Register`. Raises `CustomerRegisteredDomainEvent`.

In the same transaction:

- `CustomerRegisteredDomainEvent` → `RefreshTheCustomersOrders`: refreshes `CustomerOrdersProjection`

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `general.value.is-required` | 400 | `email` | `ValueIsRequired` | binding |
| `shop.email.malformed` | 422 | `email` | `EmailIsMalformed` | `Email.Create` |
| `shop.email.already-registered` | 409 | `email` | `EmailAlreadyRegistered` | handler |
| `shop.customer.staff-address` | 422 | `email` | `StaffCannotRegisterAsCustomers` | `Customer.Register` |

## Queries

### FindOrdersQuery

`FindOrdersQuery(OrderStatus? Status, int Page, int PageSize)` → `PagedList<OrderDto>` — Finds orders page by page, the newest first; Status left out finds every order.

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `validation.…` | 400 | `page` | rule `GreaterThanOrEqualTo` | validator |
| `validation.…` | 400 | `pageSize` | rule `InclusiveBetween` | validator |

### GetCustomerOrdersQuery

`GetCustomerOrdersQuery(Guid CustomerId)` → `CustomerOrders`

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `shop.customer.not-found` | 404 |  | `CustomerNotFound` | handler |

### GetOrderQuery

`GetOrderQuery(Guid OrderId)` → `OrderDto`

| Answer | HTTP | Field | Error | From |
|---|---|---|---|---|
| `shop.order.not-found` | 404 |  | `OrderNotFound` | handler |
