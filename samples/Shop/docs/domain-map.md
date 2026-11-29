# Domain map

Generated from the code by `DomainMap` (Koto.Testing). Do not edit it: change the code and run the tests.

## Aggregates

### Customer

Someone who can place orders.

Operations:

- `Register(Email email)` → `Customer`

### Order

What a customer asked the shop to deliver.

Rules in numbers:

- `MaxLines` = 20 — An order holds at most this many lines.
- `CancellationWindow` = 00:30:00 — A customer may cancel an order this long after placing it.

Operations:

- `Place(CustomerId customerId, IReadOnlyList<OrderLine> lines, DateTimeOffset now)` → `Result<Order>`
- `Cancel(string reason, DateTimeOffset now)` → `Result`

## Value objects

- `Email` — The address a customer is known by.
  - `Create(string address)` → `Result<Email>`
  - `MaxLength` = 150 — The longest address the shop accepts.
- `OrderLine` — One product and how many of it.
  - `Create(string product, int quantity)` → `Result<OrderLine>`

## Domain events

- `CustomerRegisteredDomainEvent(CustomerId CustomerId, Email Email)`
- `OrderCancelledDomainEvent(OrderId OrderId, string Reason)`
- `OrderPlacedDomainEvent(OrderId OrderId, CustomerId CustomerId)`

## Errors

| Code | Error | Details |
|---|---|---|
| `shop.customer.not-found` | `CustomerNotFound` | `customerId`: Guid |
| `shop.email.already-registered` | `EmailAlreadyRegistered` | `email`: string |
| `shop.email.malformed` | `EmailIsMalformed` |  |
| `shop.email.required` | `EmailIsRequired` |  |
| `shop.email.too-long` | `EmailIsTooLong` | `maxLength`: int |
| `shop.order-line.product-required` | `ProductIsRequired` |  |
| `shop.order-line.quantity-not-positive` | `QuantityMustBePositive` | `quantity`: int |
| `shop.order.already-cancelled` | `OrderAlreadyCancelled` | `orderId`: Guid |
| `shop.order.cancellation-window-closed` | `CancellationWindowClosed` | `closedAt`: DateTimeOffset |
| `shop.order.no-lines` | `OrderHasNoLines` |  |
| `shop.order.not-found` | `OrderNotFound` | `orderId`: Guid |
| `shop.order.too-many-lines` | `OrderHasTooManyLines` | `maxLines`: int |

## Commands

- `CancelOrderCommand(Guid OrderId, string Reason)`
- `PlaceOrderCommand(Guid CustomerId, IReadOnlyList<PlaceOrderLine> Lines)` → `Guid`
- `RegisterCustomerCommand(string Email)` → `Guid`

## Queries

- `GetOrderQuery(Guid OrderId)` → `OrderDto`
