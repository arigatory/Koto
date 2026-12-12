using AwesomeAssertions;
using Koto.Application;
using Koto.Infrastructure.EFCore;
using Koto.Messaging.Wolverine.Postgres.Tests.Outbox;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Parcels;
using Wolverine;

using Koto.Tests.Shared;

namespace Koto.Messaging.Wolverine.Postgres.Tests.OneRoad;

// Wolverine handlers that touch storage. Named against Wolverine's conventions, so only the test that names one finds it.

public sealed record NoteA(string Label);

public static class SavesWithTheContext
{
    public static Task Handle(NoteA note, ParcelDb db) => db.SaveChangesAsync();
}

public sealed record NoteB(string Label);

public static class CommitsByHand
{
    public static Task Handle(NoteB note, IUnitOfWork unitOfWork) => unitOfWork.CommitAsync();
}

public sealed record NoteC(string Label);

public sealed class AddsThroughTheRepository(IRepository<Parcel, ParcelId> parcels)
{
    public void Handle(NoteC note) => parcels.Add(Parcel.Ship(note.Label));
}

public sealed record NoteD(string Label);

public static class PublishesByHand
{
    public static Task Handle(NoteD note, IIntegrationEventPublisher publisher) =>
        publisher.PublishAsync(new ParcelAnnounced { Label = note.Label, OccurredAt = DateTimeOffset.UnixEpoch });
}

public sealed class ParcelService(IRepository<Parcel, ParcelId> parcels)
{
    public void Ship(string label) => parcels.Add(Parcel.Ship(label));
}

public sealed record NoteE(string Label);

public static class ShipsThroughAService
{
    public static void Handle(NoteE note, ParcelService service) => service.Ship(note.Label);
}

// review4-runtime 5 and probe4-consumer 4: the forms the check of round 3 did not see.

public sealed record NoteF(string Label);

/// <summary>Wolverine's middleware method on the handler class: runs before Handle, with injected parameters.</summary>
public static class SavesBeforeHandling
{
    public static Task BeforeAsync(NoteF note, ParcelDb db) => db.SaveChangesAsync();

    public static void Handle(NoteF note)
    {
    }
}

public sealed record NoteG(string Label);

public static class SavesAfterHandling
{
    public static void Handle(NoteG note)
    {
    }

    public static Task AfterAsync(NoteG note, ParcelDb db) => db.SaveChangesAsync();
}

public sealed record NoteH(string Label);

/// <summary><c>Handles</c> is one of Wolverine's handler names too.</summary>
public static class SavesInHandles
{
    public static Task Handles(NoteH note, ParcelDb db) => db.SaveChangesAsync();
}

public sealed record NoteI(string Label);

public static class WritesThroughTheDataSource
{
    public static Task Handle(NoteI note, Npgsql.NpgsqlDataSource source) =>
        source.CreateCommand("SELECT 1").ExecuteNonQueryAsync();
}

public sealed record NoteJ(string Label);

public static class OpensAScope
{
    public static Task Handle(NoteJ note, IServiceScopeFactory scopes) =>
        scopes.CreateScope().ServiceProvider.GetRequiredService<ParcelDb>().SaveChangesAsync();
}

public sealed record NoteK(string Label);

public sealed class LocatesTheContext(IServiceProvider services)
{
    public Task Handle(NoteK note) => services.GetRequiredService<ParcelDb>().SaveChangesAsync();
}

public sealed record NoteL(string Label);

public static class RecordsOnly
{
    public static void Handle(NoteL note)
    {
    }
}

/// <summary>A middleware the service adds to every handler.</summary>
public static class SavingMiddleware
{
    public static Task AfterAsync(ParcelDb db) => db.SaveChangesAsync();
}

// review5, probe5-consumer 4.1: the registrations and the wrappers the check of round 4 did not read.

public interface IParcelWriter
{
    Task WriteAsync(string label);
}

public sealed class ParcelWriter(ParcelDb db) : IParcelWriter
{
    public Task WriteAsync(string label)
    {
        db.Add(Parcel.Ship(label));
        return db.SaveChangesAsync();
    }
}

/// <summary>Writes nowhere: registered under another key of the same interface.</summary>
public sealed class ParcelLog : IParcelWriter
{
    public Task WriteAsync(string label) => Task.CompletedTask;
}

public static class ParcelKeys
{
    public const string Storage = "storage";
    public const string Log = "log";
}

public sealed record NoteM(string Label);

public static class WritesThroughAKeyedService
{
    public static Task Handle(NoteM note, [FromKeyedServices(ParcelKeys.Storage)] IParcelWriter writer) =>
        writer.WriteAsync(note.Label);
}

public sealed record NoteN(string Label);

public static class SavesEveryContext
{
    public static Task Handle(NoteN note, IEnumerable<ParcelDb> contexts) => contexts.First().SaveChangesAsync();
}

public sealed record NoteO(string Label);

public static class SavesTheLazyContext
{
    public static Task Handle(NoteO note, Lazy<ParcelDb> db) => db.Value.SaveChangesAsync();
}

public sealed record NoteP(string Label);

public static class SavesTheContextOfAFunc
{
    public static Task Handle(NoteP note, Func<ParcelDb> db) => db().SaveChangesAsync();
}

public sealed class KeyedParcelService([FromKeyedServices(ParcelKeys.Storage)] IParcelWriter writer)
{
    public Task ShipAsync(string label) => writer.WriteAsync(label);
}

public sealed record NoteQ(string Label);

public static class ShipsThroughAServiceWithAKeyedWriter
{
    public static Task Handle(NoteQ note, KeyedParcelService service) => service.ShipAsync(note.Label);
}

public sealed record NoteR(string Label);

public static class WritesThroughEveryKeyedWriter
{
    public static Task Handle(NoteR note, [FromKeyedServices(ParcelKeys.Storage)] IEnumerable<IParcelWriter> writers) =>
        writers.First().WriteAsync(note.Label);
}

public sealed record NoteS(string Label);

public static class ShipsThroughLazyServices
{
    public static void Handle(NoteS note, Lazy<IEnumerable<ParcelService>> services) => services.Value.First().Ship(note.Label);
}

public sealed record NoteT(string Label);

/// <summary>Takes the writer of the other key: it reaches no storage.</summary>
public static class LogsThroughAKeyedService
{
    public static Task Handle(NoteT note, [FromKeyedServices(ParcelKeys.Log)] IParcelWriter log) => log.WriteAsync(note.Label);
}

/// <summary>
/// ADR-042: only the Koto unit of work commits. A Wolverine handler that takes storage — directly or through a service
/// (review3-runtime 9: the old check saw only direct dependencies) — stops the start. The check is the early hint; the
/// write itself is refused by the sensor in storage (<see cref="WolverineHandlerFlow"/>), which also stops what the
/// registrations do not show: a service built by a factory.
/// </summary>
[Trait("Category", "Integration")] // Docker
public sealed class StorageInWolverineHandlersTests(OutboxPostgres postgres) : IClassFixture<OutboxPostgres>
{
    [Theory]
    [InlineData(typeof(SavesWithTheContext), "ParcelDb")]
    [InlineData(typeof(CommitsByHand), "IUnitOfWork")]
    [InlineData(typeof(AddsThroughTheRepository), "IRepository<Parcel, ParcelId>")]
    [InlineData(typeof(PublishesByHand), "IIntegrationEventPublisher")]
    [InlineData(typeof(ShipsThroughAService), "ParcelService → IRepository<Parcel, ParcelId>")]
    [InlineData(typeof(SavesBeforeHandling), "ParcelDb")]
    [InlineData(typeof(SavesAfterHandling), "ParcelDb")]
    [InlineData(typeof(SavesInHandles), "ParcelDb")]
    [InlineData(typeof(WritesThroughTheDataSource), "NpgsqlDataSource")]
    [InlineData(typeof(OpensAScope), "IServiceScopeFactory")]
    [InlineData(typeof(LocatesTheContext), "IServiceProvider")]
    [InlineData(typeof(WritesThroughAKeyedService), "IParcelWriter → ParcelDb")]
    [InlineData(typeof(SavesEveryContext), "IEnumerable<ParcelDb>")]
    [InlineData(typeof(SavesTheLazyContext), "Lazy<ParcelDb>")]
    [InlineData(typeof(SavesTheContextOfAFunc), "Func<ParcelDb>")]
    [InlineData(typeof(ShipsThroughAServiceWithAKeyedWriter), "KeyedParcelService → IParcelWriter → ParcelDb")]
    [InlineData(typeof(WritesThroughEveryKeyedWriter), "IEnumerable<IParcelWriter> → ParcelDb")]
    [InlineData(typeof(ShipsThroughLazyServices), "Lazy<IEnumerable<ParcelService>> → IRepository<Parcel, ParcelId>")]
    public async Task A_wolverine_handler_that_takes_storage_stops_the_start(Type handler, string path)
    {
        using var host = (await HostWith(handler)).Build();
        var start = () => host.StartAsync();

        (await start.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain(handler.FullName!).And.Contain($"takes {path}\n").And.Contain("ICqrsDispatcher");
    }

    // The same interface under two keys: only the key the handler names is followed.
    [Fact]
    public async Task A_wolverine_handler_that_takes_a_keyed_service_without_storage_starts()
    {
        using var host = (await HostWith(typeof(LogsThroughAKeyedService))).Build();

        await host.StartAsync();
        await host.StopAsync();
    }

    private async Task<IHostBuilder> HostWith(Type handler)
    {
        var db = await postgres.CreateDatabaseAsync("storage_" + Guid.NewGuid().ToString("N")[..8]);
        return Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseKotoDurableOutbox(db);
                opts.PollOften();
                opts.UseKotoInProcessMessaging(typeof(ParcelAnnouncedHandler).Assembly);
                opts.Discovery.IncludeType(handler);
            })
            .ConfigureServices(services =>
            {
                services.AddKotoEFCore<ParcelDb>(o => o.UseNpgsql(db));
                services.AddKotoWolverine(o => o.AllowInMemoryProcessedMessageStore = true);
                services.AddKotoApplication(o => o.AddTransactionBehavior(), typeof(ShipParcelCommandHandler).Assembly);
                services.AddScoped<ParcelService>();
                services.AddScoped<KeyedParcelService>();
                services.AddKeyedScoped<IParcelWriter, ParcelWriter>(ParcelKeys.Storage);
                services.AddKeyedScoped<IParcelWriter, ParcelLog>(ParcelKeys.Log);
            });
    }

    [Fact]
    public async Task A_middleware_of_the_service_that_takes_storage_stops_the_start()
    {
        var db = await postgres.CreateDatabaseAsync("storage_" + Guid.NewGuid().ToString("N")[..8]);
        var builder = Host.CreateDefaultBuilder()
            .UseWolverine(opts =>
            {
                opts.UseKotoDurableOutbox(db);
                opts.PollOften();
                opts.UseKotoInProcessMessaging(typeof(ParcelAnnouncedHandler).Assembly);
                opts.Discovery.IncludeType(typeof(RecordsOnly));
                opts.Policies.AddMiddleware(typeof(SavingMiddleware));
            })
            .ConfigureServices(services =>
            {
                services.AddKotoEFCore<ParcelDb>(o => o.UseNpgsql(db));
                services.AddKotoWolverine(o => o.AllowInMemoryProcessedMessageStore = true);
                services.AddKotoApplication(o => o.AddTransactionBehavior(), typeof(ShipParcelCommandHandler).Assembly);
            });

        using var host = builder.Build();
        var start = () => host.StartAsync();

        (await start.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain(typeof(SavingMiddleware).FullName!).And.Contain("takes ParcelDb");
    }

    [Fact]
    public async Task Wolverine_handlers_that_only_record_start()
    {
        var db = await postgres.CreateDatabaseAsync("storage_" + Guid.NewGuid().ToString("N")[..8]);
        using var host = await OutboxHost.StartAsync(db);
        await host.StopAsync();
    }
}
