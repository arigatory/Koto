using Bonus.Application.Accounts;
using Bonus.Application.Notices;
using Bonus.Application.Transfers;
using Bonus.Application.Withdrawals;
using Bonus.Worker.Jobs;
using Bonus.Worker.Load;
using Bonus.Worker.Partner;
using Bonus.Worker.Storage;
using JasperFx.Resources;
using Koto.Application;
using Koto.Infrastructure.EFCore;
using Koto.Infrastructure.Http;
using Koto.Messaging.Wolverine;
using Koto.Messaging.Wolverine.Postgres;
using Koto.Observability;
using Koto.Scheduling;
using Koto.Validation;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Wolverine;

var conn = Environment.GetEnvironmentVariable("BONUS_DB") ?? "Host=localhost;Port=55611;Database=bonus;Username=postgres;Password=pg;Maximum Pool Size=100";
var partnerUrl = Environment.GetEnvironmentVariable("PARTNER_URL") ?? "http://localhost:5091";
var mode = args.FirstOrDefault() ?? "serve";
int Arg(string name, int fallback) => args.SkipWhile(a => a != "--" + name).Skip(1).Select(int.Parse).DefaultIfEmpty(fallback).First();

var builder = Host.CreateApplicationBuilder(args);
var useCases = typeof(TransferPointsHandler).Assembly;

builder.Services.AddKotoApplication(o => o.AddLoggingBehavior().AddValidationBehavior().AddTransactionBehavior(), useCases);
builder.Services.AddKotoValidation(useCases);
builder.Services.AddKotoEFCore<BonusDb>(o => o.UseNpgsql(conn));
builder.Services.AddScoped<IAccountRepository, AccountRepository>();
builder.Services.AddScoped<ITransferRepository, TransferRepository>();
builder.Services.AddScoped<IWithdrawalRepository, WithdrawalRepository>();
builder.Services.AddScoped<ITransferNoticeRepository, TransferNoticeRepository>();
builder.Services.AddKotoWolverine();
builder.Services.AddPostgresProcessedMessageStore(conn);
builder.Services.AddServiceHttpClient<IPartnerProgramme, PartnerClient>("partner", partnerUrl);
builder.AddKotoObservability(o => o.ServiceName = "bonus-worker");
builder.Services.AddKotoScheduling(s => s.AddJob<CloseOverdueWithdrawals>("0/15 * * * * ?"));
builder.UseWolverine(opts =>
{
    opts.UseKotoDurableOutbox(conn);
    opts.UseKotoInProcessMessaging(useCases, typeof(Program).Assembly);
    opts.Durability.Mode = DurabilityMode.Solo;      // one replica
});

if (mode == "run")
    builder.Services.AddSingleton(new LoadPlan(Arg("transfers", 2000), Arg("concurrency", 50), Arg("withdrawals", 0), Arg("repeat-every", 0), args.Contains("--freeze"), Arg("pace-ms", 0)));
if (mode == "run") builder.Services.AddHostedService<LoadRunner>();

var host = builder.Build();
if (mode == "transfer") { await TransferAcceptance.RunAsync(host, args); return; }   // load/transfer-*.sh

if (mode == "setup")
{
    await using (var scope = host.Services.CreateAsyncScope())
    {
        var db = scope.ServiceProvider.GetRequiredService<BonusDb>();
        await db.Database.EnsureDeletedAsync();
        await db.Database.EnsureCreatedAsync();
    }
    await host.StartAsync();
    for (var n = 0; n < TestAccounts.Count; n++)
    {
        await using var scope = host.Services.CreateAsyncScope();
        var opened = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>()
            .SendAsync(new OpenAccountCommand(TestAccounts.Id(n), TestAccounts.WelcomePoints));
        if (opened.IsFailure) Console.WriteLine($"OPEN {n}: {opened.FirstError.Code}");
    }
    Console.WriteLine("SETUP-DONE");
    await host.StopAsync();
    return;
}

if (mode == "replay")
{
    await host.StartAsync();
    var store = host.Services.GetRequiredService<Wolverine.Persistence.Durability.IMessageStore>();
    await store.DeadLetters.ReplayMatchingAsync(new Wolverine.Persistence.Durability.DeadLetterManagement.DeadLetterEnvelopeQuery(JasperFx.Core.TimeRange.AllTime()), CancellationToken.None);
    Console.WriteLine("REPLAYED");
    await Task.Delay(TimeSpan.FromSeconds(30));
    await host.StopAsync();
    return;
}

if (mode == "dup")
{
    // The same integration event (one EventId) delivered twice: the subscriber must hear it once.
    await host.StartAsync();
    var copy = new Bonus.Application.Contracts.PointsTransferred
    {
        TransferId = Guid.Parse("dddddddd-0000-0000-0000-000000000001"), From = TestAccounts.Id(0), To = TestAccounts.Id(1), Points = 1,
        OccurredAt = DateTimeOffset.UtcNow,
    };
    var bus = host.Services.GetRequiredService<IMessageBus>();
    await bus.PublishAsync(copy);
    await bus.PublishAsync(copy);
    await Task.WhenAll(bus.PublishAsync(copy).AsTask(), bus.PublishAsync(copy).AsTask());
    Console.WriteLine($"DUP-SENT 4 copies of event {copy.EventId}");
    await Task.Delay(TimeSpan.FromSeconds(40));
    await host.StopAsync();
    return;
}

await host.RunAsync();
