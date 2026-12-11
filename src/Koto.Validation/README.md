# Koto.Validation

FluentValidation extensions and the validation pipeline behavior for the
[Koto](https://github.com/arigatory/Koto) suite.

> Uses **FluentValidation v12** (Apache 2.0 on all versions), pinned to `[12.0.0,13.0.0)`.

## Install

```bash
dotnet add package Koto.Validation
```

## What's included

| Type | Purpose |
|---|---|
| `KotoValidators.MustBeValueObject<T, TSource, TValueObject>` | Validates a property by calling a domain factory (`Func<TSource, Result<TVO>>`) — any source type |
| `KotoValidators.MustBeValueObjectOrNull<T, TSource, TValueObject>` | The same for a value that may be absent: `null` is fine, a value that is there must pass the factory |
| `KotoValidators.MustBePresent` | The request must carry this value; a missing one is `general.value.is-required` — for what is not a value object, such as a list |
| `KotoValidators.ListMustContainNumberOfItems` | Min/max count rule with `Errors.General.CollectionIsTooSmall/Large` |
| `ValidationBehavior<TRequest, TResponse>` | Runs all validators for the request **sequentially** before the handler |
| `ValidationRuleFailed` | The error for rules not backed by a domain factory, with a code per rule (`validation.not-empty.failed`, …; `details.rule` = the rule's code) |
| `AddValidationBehavior()` | Puts the behavior into the pipeline, at this position of `KotoApplicationOptions` — the only way to add it |
| `AddKotoValidation(assemblies)` | Registers the `IValidator<T>` implementations (singletons; scoped when the constructor takes services) |

## Register

```csharp
builder.Services.AddKotoApplication(
    o => o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior(),  // Logging → Validation → Transaction
    typeof(PlaceOrderHandler).Assembly);
builder.Services.AddKotoValidation(typeof(PlaceOrderHandler).Assembly);
```

With this order a validation failure never opens a transaction. The behavior is where `AddKotoApplication` says,
whatever the order of the two calls: `AddKotoValidation` only registers validators.

Before the first command the application checks that every validator will run, and stops with a message otherwise:

- validators are registered, but `AddValidationBehavior()` is missing;
- a validator validates a type that is neither a command, a query nor a part of one — typically an HTTP request
  DTO (`AbstractValidator<CancelRequest>`): the pipeline runs the validators of the dispatched command only. Child
  validators of a command's parts (`RuleForEach(x => x.Lines).SetValidator(new LineValidator())`) are fine, and so
  is FastEndpoints' own `Validator<TRequest>`.

A validator keeps no state: one without constructor parameters is a singleton (half the pipeline cost of a new
one per command); one that takes services — a DbContext for a uniqueness rule — is created per scope.

## Write a validator — one source of truth

The validation logic lives in the domain factory; the validator only calls it:

```csharp
public sealed class InviteCustomersValidator : AbstractValidator<InviteCustomersCommand>
{
    public InviteCustomersValidator()
    {
        RuleForEach(x => x.Emails).MustBeValueObject(Email.Create);   // what an email is, the domain says
        RuleFor(x => x.Emails).ListMustContainNumberOfItems(1, 100);  // how many one request may carry
        RuleFor(x => x.Bonus).MustBeValueObject(Coins.Create);        // int source — any type works
        RuleFor(x => x.InvitedBy).NotEmpty();                         // plain FluentValidation rule
    }
}
```

A limit in a validator is a limit of the request. A rule of the business (an order holds at most 20 lines)
lives in the aggregate and is not repeated here as a number.

Validators are keyed by the **concrete** command type and discovered by the pipeline automatically.

## What the handler never sees, and what the client gets

On failure the behavior returns an `AppResult` carrying **one `EnrichedError` per failure**, each
bound to its field:

- a `MustBeValueObject` failure keeps the domain error — `identity.email.invalid`, … — with its record
  properties as `details`;
- a required field that the request left out is `general.value.is-required`: the factory is not asked
  about a value that is not there (see below);
- any other rule gets a code of its own, because the code carries the meaning: `NotEmpty()` →
  `validation.not-empty.failed`, `MaximumLength()` → `validation.maximum-length.failed`, `Must()` →
  `validation.predicate.failed`, `.WithErrorCode("ORDER_TOO_BIG")` → `validation.order-too-big.failed`; a rule that
  names a full code of its own (`.WithErrorCode("shop.order.too-big")`) keeps it. `details.rule` carries the rule's
  error code as FluentValidation reports it.

`Must()` and `MustAsync()` are the exception: `validation.predicate.failed` names FluentValidation's class, not your
rule, and every predicate of the service answers with it. Give each one the code of what it checks, so a client can
tell them apart:

```csharp
RuleFor(x => x.StartsAt).Must(BeInTheFuture).WithErrorCode("meetups.meetup.starts-in-the-past");
RuleFor(x => x.Email).MustAsync(BeFree).WithErrorCode("identity.email.already-taken");   // 409 by its code
```

Nothing is collapsed into a string; the API layer renders every error inside the response envelope.

Validators run one after another, so async rules may share scoped services such as a DbContext.

## A factory parses, the request requires

`Email.Create` answers one question: is this string an email? That an email is needed at all is a rule of
the request, not of `Email`, so a factory takes a non-nullable value and has no "required" error. The
validator says both things in the open — what must be there, and what may be absent:

```csharp
public sealed record RegisterCustomerCommand(string Email, string? Phone, int? Age) : ICommand<Guid>;

RuleFor(x => x.Email).MustBeValueObject(Email.Create);         // must be there, and be an email
RuleFor(x => x.Phone).MustBeValueObjectOrNull(Phone.Create);   // may be absent; when it is there it must be a phone
RuleFor(x => x.Age).MustBeValueObjectOrNull(Age.Create);       // the same for a number
```

| The request sent | `MustBeValueObject` | `MustBeValueObjectOrNull` |
|---|---|---|
| nothing (`null`) | `general.value.is-required` | fine |
| `""` or anything the factory refuses | the factory's error | the factory's error |
| a valid value | fine | fine |

For the validator the rule decides, not the type: a missing `Phone` under `MustBeValueObject` is
`general.value.is-required` even when the property is `string?`. (Binding goes by the type: `string?` may be absent
from the body, `string` may not.) A value the handler parses itself needs no validator: the handler binds the
refusal with `ForField`.

Over HTTP a non-nullable list or object is already required by binding (400 before any validator). For a request
that does not come over HTTP — a message, a job — what is not a value object is required the same way, with the same
code:

```csharp
RuleFor(x => x.Lines).MustBePresent();   // missing → general.value.is-required; an empty list is the order's rule
```

`ListMustContainNumberOfItems` does not count a missing list; say it must be there with `MustBePresent()`.

In the handler an optional value is parsed only when it is there:

```csharp
var phone = command.Phone is null ? null : Phone.Create(command.Phone);
if (phone is { IsFailure: true }) return phone.Errors.ForField(nameof(command.Phone));

var registered = Customer.Register(email.Value, phone?.Value);   // Register(Email email, Phone? phone)
if (registered.IsFailure) return registered.Errors;
```

## Upgrading from 0.5.0-preview.10

- The order of the behaviors is checked at start: `AddValidationBehavior()` after `AddTransactionBehavior()`, or
  before `AddLoggingBehavior()` — in one `AddKotoApplication` call or across several — stops the application with the
  order to write: `o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior()`.

## Upgrading from 0.5.0-preview.9

- `AddKotoValidation` registers validators only; the behavior comes from `AddValidationBehavior()` alone. Validators
  without it, and a validator of anything but a command or query, stop the start.
- Plain rules answer `validation.<rule>.failed` (`validation.not-empty.failed`, `validation.predicate.failed`, …)
  instead of `validation.rule.failed`; `details.rule` is unchanged.
- A validator without constructor parameters is a singleton: no state in fields.

Guide with before/after code: [From 0.5.0-preview.9 to preview.10](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview9-to-preview10).

## Upgrading from 0.4

0.5 adds `AddValidationBehavior()` to position the behavior explicitly, removes `MustBeEntity`, `NotEmptyWithKotoError` and `LengthWithKotoError`, runs validators sequentially, and reports plain rules as `validation.<rule>.failed` (`details.rule`; `validation.rule.failed` until preview.9) instead of the FluentValidation error code. The step-by-step guide for the whole suite, with before/after code, is
[docs/migrations/0.4-to-0.5.md](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md).
