using System.Collections.Concurrent;
using Koto.Application;
using Koto.Messaging.Wolverine.Consuming;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Parcels;

// ── A consumer whose pipeline has a behavior of the service before TransactionBehavior (review5-runtime 1) ──

public sealed record ParcelOrdered : IntegrationEvent
{
    public string Label { get; init; } = "";
}

public sealed record OrderParcelCommand(string Label) : ICommand;

/// <summary>Ships the ordered parcel; its first run for a label fails, as a timeout of the database would.</summary>
public sealed class OrderParcelCommandHandler(IRepository<Parcel, ParcelId> parcels) : ICommandHandler<OrderParcelCommand>
{
    public static readonly ConcurrentDictionary<string, int> Runs = new();

    public Task<AppResult> HandleAsync(OrderParcelCommand command, CancellationToken ct = default)
    {
        var run = Runs.AddOrUpdate(command.Label, 1, (_, n) => n + 1);
        parcels.Add(Parcel.Ship(command.Label));
        if (run == 1)
            throw new TimeoutException("The order fails once.");
        return Task.FromResult<AppResult>(Koto.Domain.Result.Ok);
    }
}

public sealed class OrderAParcel(
    ICqrsDispatcher dispatcher, IProcessedMessageStore store, ILogger<IntegrationEventConsumerBase<ParcelOrdered>> logger)
    : IntegrationEventConsumerBase<ParcelOrdered>(dispatcher, store, logger)
{
    public static readonly ConcurrentDictionary<string, int> Runs = new();

    protected override ValueTask<ICommandBase> ToCommandAsync(ParcelOrdered ordered, CancellationToken ct)
    {
        Runs.AddOrUpdate(ordered.Label, 1, (_, n) => n + 1);
        return new(new OrderParcelCommand(ordered.Label));
    }
}

/// <summary>
/// A behavior of the service, registered before <c>AddTransactionBehavior()</c>: the first time it sees an order it
/// writes an audit row in a scope of its own and commits it, so the row would survive a rollback of the command. A
/// second unit of work for one message: the mistake the consumer's flow refuses.
/// </summary>
public sealed class AuditOrders<TRequest, TResponse>(IServiceScopeFactory scopes) : IPipelineBehavior<TRequest, TResponse>
{
    public async Task<TResponse> HandleAsync(TRequest request, Func<Task<TResponse>> next, CancellationToken ct)
    {
        if (request is OrderParcelCommand order
            && order.Label.StartsWith("ordered-", StringComparison.Ordinal)
            && AuditedOrders.FirstTime(order.Label))
        {
            await using var audit = scopes.CreateAsyncScope();
            audit.ServiceProvider.GetRequiredService<IRepository<Parcel, ParcelId>>().Add(Parcel.Ship("audit-" + order.Label));
            await audit.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync(ct);
        }

        return await next();
    }
}

public static class AuditedOrders
{
    private static readonly ConcurrentDictionary<string, bool> Seen = new();

    public static bool FirstTime(string label) => Seen.TryAdd(label, true);
}

// ── A second command for the consumer's message, sent by a wrapper of the dispatcher (round 5) ──

public sealed record NoteParcelCommand(string Label) : ICommand;

public sealed class NoteParcelCommandHandler(IRepository<Parcel, ParcelId> parcels) : ICommandHandler<NoteParcelCommand>
{
    public Task<AppResult> HandleAsync(NoteParcelCommand command, CancellationToken ct = default)
    {
        parcels.Add(Parcel.Ship(command.Label));
        return Task.FromResult<AppResult>(Koto.Domain.Result.Ok);
    }
}

/// <summary>
/// A dispatcher of the service around Koto's: for an order labelled noted-before-* it sends a note first (once per
/// label), for one labelled noted-after-* it sends the note after the order. A second command for one message: the
/// mistake the consumer's flow refuses.
/// </summary>
public sealed class NotesAroundOrders(ICqrsDispatcher inner) : ICqrsDispatcher
{
    public async Task<AppResult> SendAsync(ICommand command, CancellationToken ct = default)
    {
        if (command is not OrderParcelCommand order)
            return await inner.SendAsync(command, ct);

        var note = new NoteParcelCommand("note-" + order.Label);
        if (order.Label.StartsWith("noted-before-", StringComparison.Ordinal) && AuditedOrders.FirstTime(note.Label))
            _ = await inner.SendAsync(note, ct);
        var ordered = await inner.SendAsync(command, ct);
        if (order.Label.StartsWith("noted-after-", StringComparison.Ordinal))
            _ = await inner.SendAsync(note, ct);
        return ordered;
    }

    public Task<AppResult<TResult>> SendAsync<TResult>(ICommand<TResult> command, CancellationToken ct = default) =>
        inner.SendAsync(command, ct);

    public Task<AppResult<TResult>> QueryAsync<TResult>(IQuery<TResult> query, CancellationToken ct = default) =>
        inner.QueryAsync(query, ct);

    /// <summary>Puts this wrapper around the dispatcher <c>AddKotoApplication</c> registered.</summary>
    public static void Wrap(IServiceCollection services)
    {
        var koto = services.Single(d => d.ServiceType == typeof(ICqrsDispatcher));
        services.Remove(koto);
        services.AddScoped<ICqrsDispatcher>(sp =>
            new NotesAroundOrders((ICqrsDispatcher)ActivatorUtilities.CreateInstance(sp, koto.ImplementationType!)));
    }
}

// ── A task that outlives the consumer's command (review of round 5, Б-1) ──

public sealed record ParcelDelayed : IntegrationEvent
{
    public string Label { get; init; } = "";
}

public sealed record DelayParcelCommand(string Label) : ICommand;

/// <summary>
/// Fails twice, then ships the parcel. Its first run starts a task of the application that writes something later, in
/// the background; that task writes while the second run (the retry of the same message) is in the handler.
/// </summary>
public sealed class DelayParcelCommandHandler(IRepository<Parcel, ParcelId> parcels, IServiceScopeFactory scopes)
    : ICommandHandler<DelayParcelCommand>
{
    public async Task<AppResult> HandleAsync(DelayParcelCommand command, CancellationToken ct = default)
    {
        var late = LateWrites.Of(command.Label);
        switch (Interlocked.Increment(ref late.Runs))
        {
            case 1:
                late.Start(scopes, command.Label);
                throw new TimeoutException("The first attempt fails.");
            case 2:
                late.SecondRunIsInTheHandler.TrySetResult();
                await late.Written.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
                throw new TimeoutException("The second attempt fails too.");
            default:
                parcels.Add(Parcel.Ship(command.Label));
                return Koto.Domain.Result.Ok;
        }
    }
}

public sealed class DelayAParcel(
    ICqrsDispatcher dispatcher, IProcessedMessageStore store, ILogger<IntegrationEventConsumerBase<ParcelDelayed>> logger)
    : IntegrationEventConsumerBase<ParcelDelayed>(dispatcher, store, logger)
{
    protected override ValueTask<ICommandBase> ToCommandAsync(ParcelDelayed delayed, CancellationToken ct) =>
        new(new DelayParcelCommand(delayed.Label));
}

/// <summary>
/// What a service of the application does when it records something later (fire and forget, a lazy background loop):
/// for a label late-command-* it sends a command of its own, otherwise it commits a unit of work of its own.
/// </summary>
public sealed class LateWrites
{
    private static readonly ConcurrentDictionary<string, LateWrites> ByLabel = new();

    public int Runs;

    public TaskCompletionSource SecondRunIsInTheHandler { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public TaskCompletionSource Written { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>"ok", or the exception the late write ended with.</summary>
    public string? Outcome { get; private set; }

    public static LateWrites Of(string label) => ByLabel.GetOrAdd(label, _ => new LateWrites());

    public void Start(IServiceScopeFactory scopes, string label) =>
        _ = Task.Run(async () =>
        {
            await SecondRunIsInTheHandler.Task;
            try
            {
                await using var later = scopes.CreateAsyncScope();
                if (label.StartsWith("late-command-", StringComparison.Ordinal))
                {
                    var sent = await later.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new ShipParcelCommand("side-" + label));
                    Outcome = sent.IsSuccess ? "ok" : "refused";
                }
                else
                {
                    later.ServiceProvider.GetRequiredService<IRepository<Parcel, ParcelId>>().Add(Parcel.Ship("side-" + label));
                    await later.ServiceProvider.GetRequiredService<IUnitOfWork>().CommitAsync();
                    Outcome = "ok";
                }
            }
            catch (Exception ex)
            {
                Outcome = ex.GetType().Name + ": " + ex.Message;
            }

            Written.TrySetResult();
        });
}
