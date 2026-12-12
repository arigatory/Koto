using Bonus.Application.Accounts;
using Bonus.Application.Notices;
using Bonus.Application.TopUps;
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

var conn = Environment.GetEnvironmentVariable("BONUS_DB") ?? "Host=localhost;Port=5432;Database=bonus;Username=postgres;Password=pg;Maximum Pool Size=100";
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
builder.Services.AddScoped<ITopUpRepository, TopUpRepository>();
builder.Services.AddScoped<ITransferNoticeRepository, TransferNoticeRepository>();
builder.Services.AddKotoWolverine();
builder.Services.AddPostgresProcessedMessageStore(conn);
builder.Services.AddServiceHttpClient<IPartnerProgramme, PartnerClient>("partner", partnerUrl);
builder.AddKotoObservability(o => o.ServiceName = "bonus-worker");
#region snippet:saga-wiring
// The jobs are the guarantee: every 15 seconds each waiting withdrawal and top-up gets its step. The messages keep
// Koto's default retry policy; nothing here depends on how long they retry.
builder.Services.AddKotoScheduling(s => s
    .AddJob<SettleWithdrawals>("0/15 * * * * ?")
    .AddJob<SettleTopUps>("0/15 * * * * ?"));
#endregion
builder.UseWolverine(opts =>
{
    opts.UseKotoDurableOutbox(conn);
    opts.UseKotoInProcessMessaging(useCases, typeof(Program).Assembly);
    opts.Durability.Mode = DurabilityMode.Solo;      // one replica
});

// run: the worker serves and, in the same process, sends the intents of the saga acceptance (load/w5.sh, load/w6.sh).
if (mode == "run")
{
    builder.Services.AddSingleton(new SagaPlan(Arg("withdrawals", 100), Arg("top-ups", 0),
        args.SkipWhile(a => a != "--reward").Skip(1).FirstOrDefault() ?? "mixed"));
    builder.Services.AddHostedService<SagaAcceptance>();
}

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

await host.RunAsync();
