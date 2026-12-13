# Koto.Infrastructure.EFCore

EF Core 10 integration for the [Koto](https://github.com/arigatory/Koto) DDD suite: generic repository, strongly-typed ID converters, pagination, and Wolverine outbox wiring.

## Install

```bash
dotnet add package Koto.Infrastructure.EFCore
dotnet add package Npgsql.EntityFrameworkCore.PostgreSQL  # or your preferred provider
```

## What's included

| Type | Purpose |
|---|---|
| `KotoDbContext` | Abstract DbContext: strongly typed ids, an optimistic concurrency token on every aggregate, a check that aggregates load whole, and no silent loss of domain events |
| `Repository<TAgg, TId>` | Generic `IRepository` implementation backed by EF Core; takes a `RepositoryContext` |
| `HasNoConcurrencyCheck()` | Opts one aggregate out of the concurrency check (the last writer wins) |
| `StronglyTypedIdValueConverter<TId, TRaw>` | EF Core `ValueConverter` for `StronglyTypedId<T>` properties |
| `StronglyTypedIdConvention` | Auto-applies converters to all strongly-typed ID properties |
| `AddKotoEFCore<TContext>()` | Registers the DbContext via Wolverine's EF Core integration |
| `AddKotoEFCoreWithoutOutbox<TContext>()` | Registers the DbContext, repository and unit of work for a service that does not run Wolverine |

## Usage

### 1 — Define your DbContext

```csharp
public class AppDbContext : KotoDbContext
{
    public AppDbContext(DbContextOptions options) : base(options) { }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
    }
}
```

`StronglyTypedIdConvention` is applied automatically — no manual `HasConversion` calls needed.

**A value object stored in a column.** KOTO005 reports `Email.Create(v).Value` inside `HasConversion`: a converter is an
expression tree, so a statement that checks the result does not fit. Restore the value in a static method that checks it
and throws on broken data; the converter calls the method:

```csharp
// An EF Core converter is an expression tree: restore the value in a method that checks the result.
builder.Property(c => c.Email).HasConversion(email => email.Address, value => RestoreEmail(value));

// The column was valid when it was written; a value that no longer parses is broken data, not a refusal.
private static Email RestoreEmail(string value)
{
    var email = Email.Create(value);
    return email.IsSuccess ? email.Value : throw new InvalidOperationException($"Stored email '{value}' is not valid.");
}
```

Tightening a value's rule makes old rows unreadable: migrate the data to the new rule before you release it.

### Parallel requests cannot break an aggregate's rules

Every aggregate root gets an optimistic concurrency token, with no code in your configuration:

- on PostgreSQL it is the `xmin` system column (no migration: the column already exists);
- on other providers it is a `Version` column (`long`) that Koto increments; add it with a migration.

A change of any part of the aggregate (a new order line, a changed owned value) is checked against the root's token too,
so two requests that both read "9 lines of 10" cannot both add the tenth. The request that loses the race is not an
exception for the caller: `TransactionBehavior` (Koto.Application) rolls the attempt back and runs the command again in the
same scope and, if it keeps losing, answers `general.aggregate.conflict` (409). A unique-key violation is answered with `general.aggregate.already-exists` (409).
A `KotoDbContext` is not saved by a Wolverine handler. `SaveChanges` / `SaveChangesAsync` in the flow of one, outside
the transaction of a command it sent, throws before anything is written (ADR-042): the handler sends a command through
`ICqrsDispatcher`, and the command's handler makes the write. Requests, scheduled jobs and tests are not Wolverine
handlers: for them the check is one read and costs nothing.

A lost race is not an error in the log either: `AddKotoEFCore` lowers EF Core's own lines about a statement that lost a
race for a row or for a key (`Database.Command[20102]` "Failed executing DbCommand", `Update[10000]`) to `Debug` without
the exception: a row changed by another command, a serialization failure (`40001`), a deadlock (`40P01`), a lock timeout
(`55P03`) and a unique violation (`23505`, a client's repeat of a creation). Outside a command the exception still
reaches the caller. Every other database error keeps EF Core's `Error` with its stack trace. A failed commit is logged by
Koto as well (one `Error` line, answered 500); to quiet EF Core's own lines about it, set the level of the categories
`Microsoft.EntityFrameworkCore.Update` and `Microsoft.EntityFrameworkCore.Database.Command` in the service's logging
configuration (with `AddKotoObservability` that configuration does not apply, see its README).

```csharp
// The last writer wins, on purpose: an append-only log, a cache entry.
modelBuilder.Entity<AuditEntry>().HasNoConcurrencyCheck();
```

A command over two aggregates other commands change at the same time (a transfer) locks them first, so it waits in
turn instead of losing races: `await accounts.LockAsync([command.From, command.To], ct)` at the start of the handler,
before reading them. `Repository<TAgg, TId>.LockAsync` makes one round trip in the transaction of the command:
`SET LOCAL lock_timeout = '2s'`, then `SELECT 1 FROM "Accounts" WHERE "Id" IN (…) ORDER BY "Id" FOR UPDATE` under a
`statement_timeout` of two seconds, which is put back right after it. The rows are taken in the order of the key. The
lock waits two seconds in all, however many commands hold the rows in turn (`lock_timeout` alone bounds each wait, not
their sum); then the attempt is a lost race (`55P03`) that `TransactionBehavior` repeats. A `statement_timeout` of your
own shorter than two seconds does not shorten the lock, and a lock cancelled earlier than its two seconds (an
administrator's `pg_cancel_backend`) is not a lost race: it fails with `57014`.
PostgreSQL only: another provider throws `NotSupportedException`. See "Locking two aggregates" in Koto.Application.
The two-second `lock_timeout` holds only inside `LockAsync` (to the end of that command's transaction); Koto sets none for
other commands. So a command that writes a locked row without `LockAsync` waits for it with no limit, holding its pooled
connection. A timeout in the connection string would hold for everything that uses the string, migrations and
Wolverine's tables included, and has not been measured.

### An aggregate loads whole

`GetByIdAsync` returns the root with all its parts, or the model does not build. Map each part as an owned type
(`OwnsOne` / `OwnsMany`) or load it with the root:

```csharp
modelBuilder.Entity<Order>(b =>
{
    b.HasMany(o => o.Lines).WithOne();
    b.Navigation(o => o.Lines).AutoInclude();    // without it the model refuses to build
});
```

A navigation to another aggregate root is not a part and is not checked: keep that aggregate's id instead.

### 2 — Register

```csharp
// Program.cs
builder.Services.AddKotoEFCore<AppDbContext>(opts =>
    opts.UseNpgsql(builder.Configuration.GetConnectionString("Db")));

// Wolverine setup — durable outbox (required for integration events), Koto.Messaging.Wolverine.Postgres
builder.Host.UseWolverine(opts =>
{
    opts.UseKotoDurableOutbox(connectionString);                       // envelopes in Postgres + EF Core transactions
    opts.UseKotoInProcessMessaging(typeof(SomeHandler).Assembly);      // handlers: discovery, durable queues, retries
});
```

### The unit of work: the only thing that commits

`AddKotoEFCore` registers `EfCoreUnitOfWork<TContext>` as the default `IUnitOfWork` (`TryAddScoped` — your own
registration wins). It is a database transaction held while the handler runs (ADR-035): raw SQL a handler runs itself
(`ExecuteUpdateAsync`, `ExecuteSqlAsync`) commits with the command, rolls back with it and is not repeated by a lost race.
`CommitAsync`, in that transaction:

1. saves the changes and hands the domain events the aggregates raised to their `IDomainEventHandler<TEvent>`s
   (ADR-040), round after round while the handlers raise new ones; a handler sees the command's changes in its own
   queries too;
2. refreshes the read models the command asked for ([below](#a-read-model), ADR-045) and saves what their projections
   wrote;
3. lets every `ICommitParticipant` write (the mark of a consumed integration event, Koto.Messaging.Wolverine);
4. writes the integration events published through `IIntegrationEventPublisher` into Wolverine's EF Core outbox and
   commits; Wolverine sends them after the commit.

```csharp
public async Task<AppResult<Guid>> HandleAsync(PlaceOrderCommand command, CancellationToken ct = default)
{
    var placed = Order.Place(...);         // AddDomainEvent(...) inside
    if (placed.IsFailure) return placed.Errors;

    _orders.Add(placed.Value);
    return placed.Value.Id.Value;          // TransactionBehavior commits: the order, what its event handlers changed,
}                                          // the integration events they published — one transaction
```

A refusal of a domain event handler or any failure rolls everything back. A rollback also forgets the tracked changes
and the queued integration events, and every commit takes a fresh outbox, so a failed attempt never sends anything
with a later commit of the scope.

Only the unit of work commits (ADR-042): a direct `dbContext.SaveChangesAsync()` with pending domain events throws,
also inside a transaction you opened yourself, a Wolverine handler does not take the context (it sends a command), and
`IUnitOfWork.CommitAsync` called by the handler while its command runs throws: the behavior commits when it returns.

### A read model

A read model (Koto.Application, ADR-045) is a table of the same context, a row per key, written by a projection in
the transaction of the command. The row is a plain entity, not an aggregate:

```csharp
public sealed class ChoreBoard            // what GET /households/{id}/board answers, kept ready
{
    public Guid Household { get; set; }
    public int Chores { get; set; }
    public int Done { get; set; }
}

// OnModelCreating: modelBuilder.Entity<ChoreBoard>(b => { b.ToTable("chore_boards"); b.HasKey(board => board.Household); });

public sealed class ChoreBoardProjection(AppDbContext db) : IReadModelProjection<Guid>
{
    public async Task<AppResult> RefreshAsync(IReadOnlyCollection<Guid> households, CancellationToken ct)
    {
        // A query of its own: it sees what the command saved into the open transaction, and what others committed.
        var counted = await db.Chores.AsNoTracking()
            .Where(chore => households.Contains(chore.Household))
            .GroupBy(chore => chore.Household)
            .Select(group => new { Household = group.Key, Chores = group.Count(), Done = group.Count(chore => chore.Done) })
            .ToListAsync(ct);

        foreach (var each in counted)
        {
            var board = await db.Boards.FindAsync([each.Household], ct);
            if (board is null)
                db.Boards.Add(board = new ChoreBoard { Household = each.Household });
            board.Chores = each.Chores;
            board.Done = each.Done;
        }

        return AppResult.Ok;                // the unit of work saves the rows with the command
    }
}
```

- A handler of the domain event asks for the refresh, `readModels.Refresh<ChoreBoardProjection, Guid>(done.Household)`;
  the commit runs the projection once with every key the command asked for, after the last domain event handler.
- Before the projections run, the unit of work takes an advisory lock per key (`pg_advisory_xact_lock`) until the
  transaction ends: a second command that refreshes the same household waits for the first to commit, so its query
  reads what the first left and the row never misses a change. The wait is two seconds in all, then the attempt loses
  the race (`55P03`) and the command repeats. PostgreSQL only: on another database the refreshes of one key are not put
  in order.
- Read what the row shows with a query (`AsNoTracking()` or a `Select`), not through aggregates the command has
  loaded: a tracked aggregate the command only read may be older than the lock.
- The query reads the row: `db.Boards.AsNoTracking().FirstOrDefaultAsync(board => board.Household == id, ct)`.

### Without Wolverine

Domain events need no Wolverine. One call replaces the hand-written `AddDbContext` + repository + `IUnitOfWork`
registrations:

```csharp
builder.Services.AddKotoEFCoreWithoutOutbox<AppDbContext>(opts =>
    opts.UseNpgsql(builder.Configuration.GetConnectionString("Db")));
```

There is no outbox, so an integration event published by a command makes `CommitAsync` throw rather than be lost:
that is the signal to move to `AddKotoEFCore` with Wolverine.

### 3 — Use a repository

Rely on the registered `IRepository<Order, OrderId>`, or derive a repository for extra queries:

```csharp
public class OrderRepository(RepositoryContext context) : Repository<Order, OrderId>(context);
```

`AddKotoEFCore` registers `RepositoryContext` for the scope's context. In a test without a container: `new Repository<Order, OrderId>(new RepositoryContext<AppDbContext>(db))`.

## Pagination

```csharp
var page = await context.Orders
    .Where(o => o.CustomerId == customerId)
    .OrderByDescending(o => o.CreatedAt)
    .ToPagedListAsync(page: 1, pageSize: 20, ct);
```

The query must be ordered (`OrderBy`), otherwise page boundaries are undefined.

## Upgrading from 0.5.0-preview.11

Nothing to change in the code. New: the commit refreshes the read models a command asked for and locks their keys
([A read model](#a-read-model)). Guide:
[From 0.5.0-preview.11 to preview.12](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview11-to-preview12).

## Upgrading from 0.5.0-preview.10

- `LockAsync` waits two seconds in all. Before, a row that many commands held in turn could be waited for much longer
  (each wait was shorter than two seconds), up to the command timeout of Npgsql, which answered 500. Now such an attempt
  is a lost race: the command is repeated and, after `maxAttempts`, answers 409. Nothing to change in the code.
  Guide: [From 0.5.0-preview.10 to preview.11](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview10-to-preview11).

## Upgrading from 0.5.0-preview.9

- Every aggregate gets a concurrency token: `xmin` on PostgreSQL, a `Version` column (migration) elsewhere;
  `HasNoConcurrencyCheck()` to opt out.
- A part of an aggregate must be owned or `AutoInclude`d, or the model throws.
- `Repository<TAgg, TId>` takes a `RepositoryContext`; `KotoDbContext` is not registered as a service.
- A direct `SaveChangesAsync` with pending domain events throws; a hand-written unit of work calls
  `ClearDomainEvents()` before it saves. Delete `PublishDomainEventsFromEntityFrameworkCore`.
- The unit of work holds a database transaction while the handler runs; the repeat of a command after a lost race
  runs in the same scope after a full rollback (ADR-035). Raw SQL in a handler is part of the command.
- `SaveChanges` with pending domain events throws, inside an explicit transaction too: commit through the unit of work.
- `Repository<TAgg, TId>.LockAsync(ids)` locks aggregates in the order of their ids (PostgreSQL).
- Domain events are handled inside the commit (ADR-040), not through the outbox; Koto's scraper is gone and a
  Wolverine handler does not take the context (ADR-042). `EfCoreUnitOfWork` takes `DomainEventDispatcher` and
  `ICommitParticipant`s; `HasActiveTransaction` / `CurrentTransaction` are gone.
- `IUnitOfWork.CommitAsync` from a handler while its command runs throws: it committed the first half of the command,
  and the behavior opened a second transaction for the rest. Return the result; the behavior commits.
- A Wolverine handler (or a consumer in `ToCommandAsync`) that saves the context itself, through a service a factory
  built, throws at the save.

Guide with before/after code: [From 0.5.0-preview.9 to preview.10](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview9-to-preview10).

## Upgrading from 0.4

0.5 makes `EfCoreUnitOfWork.CommitAsync` throw when aggregates raised domain events and no Wolverine outbox is registered (0.4 dropped them silently), and removes `ISpecification<T>` / `Specification<T>` / `SpecificationEvaluator`. The step-by-step guide for the whole suite, with before/after code, is
[docs/migrations/0.4-to-0.5.md](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md).
