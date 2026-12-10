# Koto.Scheduling

Quartz.NET-based scheduled jobs and batch processing for Koto microservices.

## What's included

| Type | Purpose |
|---|---|
| `IScheduledJob` | Marker interface: `JobId` + `ExecuteAsync` |
| `ScheduledJobBase` | Quartz `IJob` wrapper with structured logging and error handling; never runs twice at once |
| `BatchJobBase<TItem>` | A `ScheduledJobBase` that works through a dataset page by page (keyset) |
| `AddKotoScheduling(builder => ...)` | One-liner DI registration; `JobId` is the Quartz job key |

## Setup

```csharp
// Program.cs
builder.Services.AddKotoScheduling(scheduling =>
{
    scheduling.AddJob<SendDailyDigestJob>("0 0 8 * * ?");  // 08:00 every day
    scheduling.AddJob<CleanupExpiredTokensJob>("0 */15 * * * ?"); // every 15 min

    // For HPA / multi-pod: enable PostgreSQL clustered job store
    scheduling.UseJobStore(builder.Configuration.GetConnectionString("QuartzDb")!);
});
```

`AddJob` checks the cron expression right away. At start Koto schedules every job under its `JobId`
(two jobs with one `JobId` fail the start) and replaces an existing trigger only when its cron
expression changed.

## Implementing a scheduled job

```csharp
public class SendDailyDigestJob : ScheduledJobBase
{
    private readonly IUserRepository _users;
    private readonly IEmailService _email;

    public override string JobId => "orders.send-daily-digest";

    public SendDailyDigestJob(
        IUserRepository users,
        IEmailService email,
        ILogger<ScheduledJobBase> logger) : base(logger)
    {
        _users = users;
        _email = email;
    }

    public override async Task ExecuteAsync(CancellationToken ct)
    {
        var users = await _users.GetUsersWithPendingDigestAsync(ct);
        foreach (var user in users)
            await _email.SendDigestAsync(user, ct);
    }
}
```

## Implementing a batch job

```csharp
public class SendPendingInvoicesJob(IInvoiceQueries invoices, IInvoiceSender sender, ILogger<ScheduledJobBase> logger)
    : BatchJobBase<PendingInvoice>(logger)
{
    public override string JobId => "billing.send-pending-invoices";

    protected override int BatchSize => 50;

    // Keyset: the items after the last one of the previous page (null for the first page).
    protected override Task<IReadOnlyList<PendingInvoice>> FetchBatchAsync(
        PendingInvoice? after, int batchSize, CancellationToken ct)
        => invoices.PendingAfterAsync(after?.Id, batchSize, ct);   // WHERE id > @after ORDER BY id LIMIT @batchSize

    protected override Task ProcessItemAsync(PendingInvoice invoice, CancellationToken ct)
        => sender.SendAsync(invoice, ct);   // the invoice leaves the "pending" selection
}

// registered like any other job
scheduling.AddJob<SendPendingInvoicesJob>("0 */5 * * * ?");
```

- **Keyset, not offset.** Processing usually removes an item from the selection ("send the unsent").
  With offset paging every next page would skip `BatchSize` items; with the last item as the cursor
  nothing is skipped. Order the query by a unique key and return only the items after `after`.
- **An item failure is logged and skipped**; the job goes on to the next item.
- **Cancellation stops the job.** When the host shuts down, the job ends with "cancelled" instead of
  failing every remaining item.

## Several replicas (HPA / multi-pod)

Without a job store every replica runs every job. Call `.UseJobStore(connectionString)` to switch
Quartz to the clustered PostgreSQL job store: each firing runs on one replica only, no additional
distributed lock needed.

- Job data is serialized with System.Text.Json; each scheduler gets its own instance id (host name plus a random part), even two in one process.
- The Quartz tables (`qrtz_*`) are created on start if they do not exist (`IF NOT EXISTS`, under an
  advisory lock, so replicas starting together do not race). The script is Quartz.NET's
  [tables_postgres.sql](https://github.com/quartznet/quartznet/blob/v3.18.1/database/tables/tables_postgres.sql).
- When the tables come from your migrations and the service has no DDL rights, pass
  `UseJobStore(connectionString, createSchema: false)`: Quartz then validates the schema on start and
  fails with `Database schema validation failed…` if the tables are missing.
- All replicas of one service share one cluster. Give each service its own database (or schema in the
  connection string's `Search Path`): two services in one Quartz cluster would pick up each other's jobs.
- A job deleted from the code stays in the store; remove it with `IScheduler.DeleteJob(new JobKey(jobId))`.

## Upgrading from 0.5.0-preview.9

`BatchJobBase<TItem>` now extends `ScheduledJobBase` and takes `ILogger<ScheduledJobBase>`;
`FetchBatchAsync(int offset, …)` became `FetchBatchAsync(TItem? after, …)` and `TItem` must be a class.
The Quartz job key changed from the class name to `JobId`: in a clustered store the old job
(`DEFAULT.<ClassName>`) stays behind, delete it once. `UseJobStore` now starts and creates the `qrtz_*` tables
(`createSchema: false` with migrations). Guide with before/after code: [From 0.5.0-preview.9 to preview.10](https://github.com/arigatory/Koto/blob/main/docs/migrations/0.4-to-0.5.md#from-050-preview9-to-preview10).
