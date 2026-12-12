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
        if (request is OrderParcelCommand order && AuditedOrders.FirstTime(order.Label))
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
