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
    Customers/         RegisterCustomer; what an order placed or cancelled changes about its customer (OpenOrders);
                       the orders of a customer kept ready for reading (CustomerOrders, a read model)
    Orders/            PlaceOrder, CancelOrder, GetOrder, FindOrders, ApplyPromoCode (an outcome),
                       AnnounceTheCancellation (an integration event)
  Shop.Api/            routes, wiring, storage (in memory, so it runs anywhere)
  Shop.Tests/          the rules as sentences, handlers over in-memory storage, a Scenario, the promo code and the
                       read model over HTTP, eight one-line tests of the structure (the domain map is one)
  docs/domain-map.md   generated from the code by a test — never edited by hand
```

Start with these four files, in this order:

1. [`Orders/Order.cs`](Shop/Shop.Domain/Orders/Order.cs) — an aggregate. Every rule is one line: a condition and the error it returns.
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

## Bonus — a saga with a partner, and a transfer

[`Bonus`](Bonus/README.md) is a loyalty programme with an outside partner over HTTP, and a transfer between two
accounts. Three kinds of the partner's effect, one rule — ours + theirs is never above what there was: a hold (`TopUp`:
the deadline refuses at once, the release is repeated), a credit the partner can cancel (`Withdrawal` of miles: the
deadline starts a cancellation, the points come back only after the partner confirmed it), a credit it cannot cancel
(`Withdrawal` of a gift card: the deadline refuses nothing, the job asks under the same key and a person is told). A
message is the fast path; a job over the state in the database is the guarantee. Its tests run against a fake partner,
all but one class without Docker; `load/w5.sh` and `load/w6.sh` are the acceptance under failures.

## Shop.WithoutKoto — the same shop, by hand

[`Shop.WithoutKoto`](Shop.WithoutKoto) implements the same behaviour with plain ASP.NET Core.
[`Shop.Behaviour.Tests`](Shop.Behaviour.Tests/ShopBehaviour.cs) runs the same HTTP scenarios against
both, so the comparison is between two programs that do the same thing.

The two are close in size (the promo code and the read model exist only in `Shop`). The difference is where the complexity lives:

| | With Koto | Without |
|---|---|---|
| A rule with data for the client | a two-line record: `OrderAlreadyCancelled(OrderId OrderId)` | an exception class with a details dictionary kept in sync by hand |
| The HTTP status of a rule | follows from its code (`*.not-found`, `*.already-*`) | a `switch` in a middleware, far from the rule |
| Reporting every bad line, not the first | `Result.Traverse(...)` | a loop with `try`/`catch` around each line |
| Saying which request field was wrong | the validator knows; `ForField(...)` when the handler knows better | `try`/`catch`, set the field, rethrow |
| One response shape, correlation id, unexpected errors | `AddKotoApi()` | three classes you write, test and keep |
| Knowing that an operation can refuse | `Result` in its signature | nothing in the signature says so |
| Domain depends on infrastructure | a one-line test fails | nobody notices |

And without Koto the next service starts by copying those three classes.
