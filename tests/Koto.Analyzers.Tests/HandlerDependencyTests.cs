using AwesomeAssertions;
using Microsoft.CodeAnalysis;

namespace Koto.Analyzers.Tests;

/// <summary>
/// KOTO006 — a command never sends a command; KOTO007 — another service is called inside the command's transaction;
/// KOTO008 — a second connection next to the command's transaction.
/// </summary>
public class HandlerDependencyTests
{
    // Types of packages the analyzer tests do not reference, declared under their real names: the analyzer knows them by name.
    private const string Stubs = """
        namespace Koto.Application
        {
            public interface IDomainEventHandler<in TEvent> where TEvent : Koto.Domain.IDomainEvent
            {
                System.Threading.Tasks.Task<AppResult> HandleAsync(TEvent domainEvent, System.Threading.CancellationToken ct);
            }
        }

        namespace Koto.Infrastructure.Http
        {
            public abstract class ServiceHttpClient
            {
                protected ServiceHttpClient(System.Net.Http.HttpClient http) { }
            }
        }

        namespace System.Net.Http
        {
            public interface IHttpClientFactory { }
        }

        namespace Microsoft.EntityFrameworkCore
        {
            public class DbContext { }
            public interface IDbContextFactory<TContext> where TContext : DbContext { }
        }

        namespace Koto.Infrastructure.EFCore
        {
            public abstract class KotoDbContext : Microsoft.EntityFrameworkCore.DbContext { }
        }

        namespace Marten
        {
            public interface IDocumentStore { }
        }

        namespace Sample
        {
            using System;
            using System.Threading;
            using System.Threading.Tasks;
            using Koto.Application;
            using Koto.Domain;

            public sealed record Ship(Guid OrderId) : ICommand;
            public sealed record Place(Guid OrderId) : ICommand<Guid>;
            public sealed record Count() : IQuery<int>;
            public sealed record Verify(string Code) : ICommand, INonTransactionalCommand;
            public sealed record Placed(Guid OrderId) : DomainEvent;
            public sealed class ShopContext : Microsoft.EntityFrameworkCore.DbContext { }
            public sealed class ReportsContext : Microsoft.EntityFrameworkCore.DbContext { }
        }

        """;

    private static Task<IReadOnlyList<Found>> Analyze(string code) =>
        Analyzed.Sources([Stubs, "using System;\nusing System.Net.Http;\nusing System.Threading;\nusing System.Threading.Tasks;\n" +
                                 "using Koto.Application;\nusing Koto.Domain;\n\nnamespace Sample;\n\n" + code]);

    [Fact]
    public async Task A_command_handler_that_sends_a_command_is_an_error()
    {
        var found = await Analyze("""
            public sealed class PlaceHandler(ICqrsDispatcher dispatcher) : ICommandHandler<Place, Guid>
            {
                public async Task<AppResult<Guid>> HandleAsync(Place command, CancellationToken ct = default)
                {
                    var shipped = await dispatcher.SendAsync(new Ship(command.OrderId), ct);
                    if (shipped.IsFailure) return shipped.Errors;
                    return command.OrderId;
                }
            }
            """);

        found.Select(f => (f.Id, f.Code, f.Severity)).Should().Equal(
            ("KOTO006", "ICqrsDispatcher dispatcher", DiagnosticSeverity.Error),
            ("KOTO006", "dispatcher.SendAsync(new Ship(command.OrderId), ct)", DiagnosticSeverity.Error));
        found[1].Message.Should().Be(
            "'PlaceHandler' sends a command from inside a command: a command never sends another command. " +
            "Raise a domain event and react to it, move the shared logic into a domain or application service, " +
            "or let the caller (an endpoint, a job, a consumer) send the commands one after another, each in its own transaction.");
    }

    [Fact]
    public async Task Sending_through_a_field_a_service_or_a_handler_of_a_domain_event_is_found()
    {
        var found = await Analyze("""
            public interface IShipping { Task<AppResult> ShipAsync(Guid id); }

            public sealed class Shipping(ICqrsDispatcher dispatcher) : IShipping
            {
                public Task<AppResult> ShipAsync(Guid id) => dispatcher.SendAsync(new Ship(id));
            }

            public sealed class ShipHandler : ICommandHandler<Ship>
            {
                private readonly IShipping _shipping;
                public ShipHandler(IShipping shipping) => _shipping = shipping;
                public Task<AppResult> HandleAsync(Ship command, CancellationToken ct = default) => _shipping.ShipAsync(command.OrderId);
            }

            public sealed class ShipWhenPlaced(IServiceProvider services) : IDomainEventHandler<Placed>
            {
                private ICqrsDispatcher Dispatcher => (ICqrsDispatcher)services.GetService(typeof(ICqrsDispatcher))!;
                public Task<AppResult> HandleAsync(Placed placed, CancellationToken ct) => Dispatcher.SendAsync(new Ship(placed.OrderId), ct);
            }
            """);

        found.Select(f => (f.Id, f.Code)).Should().Equal(
            ("KOTO006", "IShipping shipping"),
            ("KOTO006", "Dispatcher.SendAsync(new Ship(placed.OrderId), ct)"));
        found[0].Message.Should().Contain("through 'IShipping' → 'Shipping'");
    }

    [Fact]
    public async Task Endpoints_jobs_consumers_and_queries_send_commands_freely()
    {
        var found = await Analyze("""
            public sealed class ShipEndpoint(ICqrsDispatcher dispatcher)
            {
                public Task<AppResult> Post(Guid id) => dispatcher.SendAsync(new Ship(id));
            }

            public sealed class NightlyJob(ICqrsDispatcher dispatcher)
            {
                public async Task RunAsync()
                {
                    var placed = await dispatcher.SendAsync(new Place(Guid.NewGuid()));
                    if (placed.IsFailure) return;
                    _ = await dispatcher.SendAsync(new Ship(placed.Value));
                }
            }

            public sealed class CountHandler(ICqrsDispatcher dispatcher) : IQueryHandler<Count, int>
            {
                public Task<AppResult<int>> HandleAsync(Count query, CancellationToken ct = default) => dispatcher.QueryAsync(query, ct);
            }
            """);

        found.Should().BeEmpty();
    }

    [Fact]
    public async Task Another_service_called_inside_the_transaction_is_a_warning()
    {
        var found = await Analyze("""
            public sealed class PaymentsClient(HttpClient http) : Koto.Infrastructure.Http.ServiceHttpClient(http), IPayments;
            public interface IPayments { }

            public sealed class Direct(HttpClient http) : ICommandHandler<Ship>
            {
                public Task<AppResult> HandleAsync(Ship command, CancellationToken ct = default) => Task.FromResult(AppResult.Ok);
            }

            public sealed class Factory(IHttpClientFactory factory, PaymentsClient payments) : ICommandHandler<Place, Guid>
            {
                public Task<AppResult<Guid>> HandleAsync(Place command, CancellationToken ct = default) => Task.FromResult<AppResult<Guid>>(command.OrderId);
            }

            public sealed class OnPlaced(IPayments payments) : IDomainEventHandler<Placed>
            {
                public Task<AppResult> HandleAsync(Placed placed, CancellationToken ct) => Task.FromResult(AppResult.Ok);
            }
            """);

        found.Select(f => (f.Id, f.Code, f.Severity)).Should().Equal(
            ("KOTO007", "HttpClient http", DiagnosticSeverity.Warning),
            ("KOTO007", "IHttpClientFactory factory", DiagnosticSeverity.Warning),
            ("KOTO007", "PaymentsClient payments", DiagnosticSeverity.Warning),
            ("KOTO007", "IPayments payments", DiagnosticSeverity.Warning));
        found[0].Message.Should().Be(
            "'Direct' calls another service through 'HttpClient' inside the command's transaction: when the command is " +
            "retried after a conflict the call is made again, and the transaction holds a pool connection while it waits. " +
            "Call the service before or after the command, or make the command an INonTransactionalCommand.");
        found[3].Message.Should().Contain("through 'IPayments' → 'PaymentsClient'");
    }

    [Fact]
    public async Task A_non_transactional_command_may_call_another_service()
    {
        var found = await Analyze("""
            public sealed class VerifyHandler(HttpClient http, Microsoft.EntityFrameworkCore.IDbContextFactory<ShopContext> contexts) : ICommandHandler<Verify>
            {
                public Task<AppResult> HandleAsync(Verify command, CancellationToken ct = default) => Task.FromResult(AppResult.Ok);
            }

            public sealed class Endpoint(HttpClient http, System.Data.Common.DbDataSource data);
            """);

        found.Should().BeEmpty();
    }

    [Fact]
    public async Task A_second_connection_next_to_the_transaction_is_a_warning()
    {
        var found = await Analyze("""
            public interface IOrders { }
            public sealed class Orders(ShopContext db) : IOrders;
            public sealed class Reports(ReportsContext db);

            public sealed class DataSource(System.Data.Common.DbDataSource data, System.Data.Common.DbConnection connection) : ICommandHandler<Ship>
            {
                public Task<AppResult> HandleAsync(Ship command, CancellationToken ct = default) => Task.FromResult(AppResult.Ok);
            }

            public sealed class Stores(Marten.IDocumentStore store, Microsoft.EntityFrameworkCore.IDbContextFactory<ShopContext> contexts) : ICommandHandler<Place, Guid>
            {
                public Task<AppResult<Guid>> HandleAsync(Place command, CancellationToken ct = default) => Task.FromResult<AppResult<Guid>>(command.OrderId);
            }

            public sealed class TwoContexts(IOrders orders, ShopContext db, Reports reports) : IDomainEventHandler<Placed>
            {
                public Task<AppResult> HandleAsync(Placed placed, CancellationToken ct) => Task.FromResult(AppResult.Ok);
            }
            """);

        found.Select(f => (f.Id, f.Code, f.Severity)).Should().Equal(
            ("KOTO008", "System.Data.Common.DbDataSource data", DiagnosticSeverity.Warning),
            ("KOTO008", "System.Data.Common.DbConnection connection", DiagnosticSeverity.Warning),
            ("KOTO008", "Marten.IDocumentStore store", DiagnosticSeverity.Warning),
            ("KOTO008", "Microsoft.EntityFrameworkCore.IDbContextFactory<ShopContext> contexts", DiagnosticSeverity.Warning),
            ("KOTO008", "Reports reports", DiagnosticSeverity.Warning));
        found[0].Message.Should().Be(
            "'DataSource' opens a second connection through 'DbDataSource' next to the command's transaction: every such " +
            "command holds two pool connections, and as many parallel commands as the pool has connections wait for each " +
            "other until they fail. Read inside the command through the command's own connection and transaction: " +
            "a repository, the command's DbContext or IDocumentSession.");
        found[4].Message.Should().Contain("through 'Reports' → 'ReportsContext'");
    }

    [Fact]
    public async Task A_context_next_to_the_command_s_repository_is_a_second_connection()
    {
        // review4-runtime 4: the repository of the package has no source here, and the read model's context was taken
        // for the command's own. A context that is not a KotoDbContext next to Koto's storage is a second connection.
        var found = await Analyze("""
            public sealed class Item(Guid id) : AggregateRoot<Guid>(id);
            public interface IItems : IRepository<Item, Guid>;
            public sealed class WriteContext : Koto.Infrastructure.EFCore.KotoDbContext { }
            public sealed class Reports(ReportsContext db);

            public sealed class RepositoryPlusReadModel(IRepository<Item, Guid> items, ReportsContext reads) : ICommandHandler<Ship>
            {
                public Task<AppResult> HandleAsync(Ship command, CancellationToken ct = default) => Task.FromResult(AppResult.Ok);
            }

            public sealed class PortPlusReadModel(IItems items, Reports reports) : IDomainEventHandler<Placed>
            {
                public Task<AppResult> HandleAsync(Placed placed, CancellationToken ct) => Task.FromResult(AppResult.Ok);
            }

            public sealed class UnitOfWorkPlusReadModel(IUnitOfWork unitOfWork, ReportsContext reads) : ICommandHandler<Place, Guid>
            {
                public Task<AppResult<Guid>> HandleAsync(Place command, CancellationToken ct = default) => Task.FromResult<AppResult<Guid>>(command.OrderId);
            }

            // review4-core Н4-9 (F7): the command's own context is the KotoDbContext, whatever the order of the parameters.
            public sealed class ReadModelFirst(Reports reports, WriteContext db) : ICommandHandler<Ship>
            {
                public Task<AppResult> HandleAsync(Ship command, CancellationToken ct = default) => Task.FromResult(AppResult.Ok);
            }
            """);

        found.Select(f => (f.Id, f.Code)).Should().Equal(
            ("KOTO008", "ReportsContext reads"),
            ("KOTO008", "Reports reports"),
            ("KOTO008", "ReportsContext reads"),
            ("KOTO008", "Reports reports"));
        found[1].Message.Should().Contain("through 'Reports' → 'ReportsContext'");
    }

    [Fact]
    public async Task The_command_s_own_context_next_to_its_repository_is_no_second_connection()
    {
        var found = await Analyze("""
            public sealed class Item(Guid id) : AggregateRoot<Guid>(id);
            public sealed class WriteContext : Koto.Infrastructure.EFCore.KotoDbContext { }
            public interface IItems : IRepository<Item, Guid>;
            public sealed class Items(ShopContext db) : IItems
            {
                public void Add(Item item) { }
                public void Delete(Item item) { }
                public Task<Item?> GetByIdAsync(Guid id, CancellationToken ct = default) => Task.FromResult<Item?>(null);
            }

            public sealed class WithKotoContext(IRepository<Item, Guid> items, IUnitOfWork unitOfWork, WriteContext db) : ICommandHandler<Ship>
            {
                public Task<AppResult> HandleAsync(Ship command, CancellationToken ct = default) => Task.FromResult(AppResult.Ok);
            }

            public sealed class WithTheRepositoryContext(IItems items, ShopContext db) : ICommandHandler<Place, Guid>
            {
                public Task<AppResult<Guid>> HandleAsync(Place command, CancellationToken ct = default) => Task.FromResult<AppResult<Guid>>(command.OrderId);
            }
            """);

        found.Should().BeEmpty();
    }

    [Fact]
    public async Task One_context_however_it_is_reached_is_the_command_s_own()
    {
        var found = await Analyze("""
            public interface IOrders { }
            public sealed class Orders(ShopContext db) : IOrders;

            public sealed class ShipHandler(IOrders orders, ShopContext db) : ICommandHandler<Ship>
            {
                public Task<AppResult> HandleAsync(Ship command, CancellationToken ct = default) => Task.FromResult(AppResult.Ok);
            }
            """);

        found.Should().BeEmpty();
    }

    [Fact]
    public async Task Test_projects_build_such_handlers_on_purpose()
    {
        var found = await Analyzed.Sources([Stubs, """
            using System.Net.Http;
            using System.Threading;
            using System.Threading.Tasks;
            using Koto.Application;

            namespace Sample;

            public sealed class ShipHandler(ICqrsDispatcher dispatcher, HttpClient http) : ICommandHandler<Ship>
            {
                public Task<AppResult> HandleAsync(Ship command, CancellationToken ct = default) => dispatcher.SendAsync(command, ct);
            }
            """], asTests: true);

        found.Should().BeEmpty();
    }
}
