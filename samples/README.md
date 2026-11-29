# Samples

## Shop — a small service the way Koto means it

A shop that registers customers, takes orders and lets a customer cancel an order for half an hour.
It is the reference for how Koto code is meant to read: **the domain is the specification.**

```
samples/Shop/
  Shop.Domain/         the model — references Koto.Domain and nothing else
    Customers/         Customer, Email, the rules an email can break
    Orders/            Order, OrderLine, the rules an order can break, what happened to it
  Shop.Application/    the use cases — one file per use case
    Customers/         RegisterCustomer
    Orders/            PlaceOrder, CancelOrder, GetOrder
  Shop.Api/            routes, wiring, storage (in memory, so it runs anywhere)
  Shop.Tests/          the rules as tests + three architecture tests + the domain map
  docs/domain-map.md   generated from the code by a test — never edited by hand
```

Start with these four files, in this order:

1. [`Orders/Order.cs`](Shop/Shop.Domain/Orders/Order.cs) — an aggregate. Every rule is one line: a condition and the error it breaks.
2. [`Orders/OrderErrors.cs`](Shop/Shop.Domain/Orders/OrderErrors.cs) — the rules by name. Each error is a type; its properties reach the client as `details`.
3. [`Orders/CancelOrder.cs`](Shop/Shop.Application/Orders/CancelOrder.cs) — a use case: load, ask the aggregate, return what it said.
4. [`OrderTests.cs`](Shop/Shop.Tests/OrderTests.cs) — the same rules as sentences that run.

Run it:

```bash
dotnet run --project samples/Shop/Shop.Api
dotnet test samples/Shop/Shop.Tests
```

The sample references Koto by project so that it always compiles against the current sources. In your service
use the packages: `Koto.Domain`, `Koto.Application`, `Koto.Validation`, `Koto.Api.FastEndpoints`, `Koto.Testing`.

What the sample leaves out on purpose: a database and message delivery. With EF Core the context derives from
`KotoDbContext`, `AddKotoEFCore<TContext>()` registers the repositories and the unit of work, and
`AddTransactionBehavior()` commits after each command — the domain and the handlers stay as they are.

## Shop.WithoutKoto — the same shop, by hand

[`Shop.WithoutKoto`](Shop.WithoutKoto) implements the same behaviour with plain ASP.NET Core.
[`Shop.Behaviour.Tests`](Shop.Behaviour.Tests/ShopBehaviour.cs) runs the same thirteen HTTP scenarios against
both, so the comparison is between two programs that do the same thing.

The two are close in size: about 200 lines with Koto, about 230 without (blank lines, comments, usings and
lone braces not counted). The difference is where the complexity lives:

| | With Koto | Without |
|---|---|---|
| A rule with data for the client | a two-line record: `OrderAlreadyCancelled(OrderId OrderId)` | an exception class with a details dictionary kept in sync by hand |
| The HTTP status of a rule | follows from its code (`*.not-found`, `*.already-*`) | a `switch` in a middleware, far from the rule |
| Reporting every bad line, not the first | `Result.Traverse(...)` | a loop with `try`/`catch` around each line |
| Saying which request field was wrong | the validator knows; `ForField(...)` when the handler knows better | `try`/`catch`, set the field, rethrow |
| One response shape, correlation id, unexpected errors | `AddKotoApi()` | three classes you write, test and keep |
| A broken rule can be ignored | the result is a value you have to return | nothing to ignore — and nothing in the signature says the method can refuse |
| Domain depends on infrastructure | a one-line test fails | nobody notices |

And without Koto the next service starts by copying those three classes.
