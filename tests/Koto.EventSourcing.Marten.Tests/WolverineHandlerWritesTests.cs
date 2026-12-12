using AwesomeAssertions;
using Koto.Application;
using Koto.Messaging.Wolverine;
using Koto.Messaging.Wolverine.Postgres;
using Koto.Tests.Shared;
using Marten;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Npgsql;
using Vaults;
using Wolverine;
using Wolverine.ErrorHandling;
using Wolverine.Tracking;

namespace Koto.EventSourcing.Marten.Tests;

/// <summary>
/// The sensor at the point of the write (review5, probe5-consumer 4.1; ADR-042), on Marten. The start-up check follows
/// the registrations and cannot see a service built by a factory, so a Wolverine handler could still reach a session
/// (the scope's, or one it opens from the store) and save it past the unit of work. A session saved in the flow of a
/// Wolverine handler, outside the transaction of a command, throws and writes nothing; the roads through a command
/// stay open.
/// </summary>
[Trait("Category", "Integration")] // Docker
public sealed class WolverineHandlerWritesTests : IAsyncLifetime
{
    private string _db = "";
    private IHost _host = null!;

    public async Task InitializeAsync()
    {
        _db = await TestPostgres.CreateDatabaseAsync();
        _host = await StartAsync(_db, opts =>
        {
            opts.Discovery.IncludeType(typeof(WritesThroughAFactory));
            opts.Discovery.IncludeType(typeof(WritesThroughAKeyedService));
            opts.Discovery.IncludeType(typeof(WritesThroughEnumerable));
            opts.Discovery.IncludeType(typeof(WritesAfterItsCommand));
            opts.Discovery.IncludeType(typeof(LeavesThenWrites));
            opts.Discovery.IncludeType(typeof(RetriesThenOpens));
            // One queue for a message that writes and one that sends a command: what the first leaves in the flow of
            // the queue, the second would meet.
            opts.PublishMessage<WriteThroughAFactory>().ToLocalQueue("vaults");
            opts.PublishMessage<OpenVaultMessage>().ToLocalQueue("vaults");
            opts.LocalQueue("vaults").Sequential();
        });
    }

    /// <summary>A vault service as the docs show it, plus the registrations the start-up check cannot follow.</summary>
    private static Task<IHost> StartAsync(
        string db, Action<WolverineOptions> wolverine, Action<IServiceCollection>? registrations = null) =>
        Host.CreateDefaultBuilder()
            .UseEnvironment(Environments.Development) // a test host owns its schema, as WebApplicationFactory does
            .UseWolverine(opts =>
            {
                opts.UseKotoInProcessMessaging(typeof(Vault).Assembly);
                opts.PollOften();
                // The tests wait for the outcome of a message, not for Koto's retries of it.
                opts.OnException<InvalidOperationException>().MoveToErrorQueue();
                opts.OnException<NotYet>().ScheduleRetry(TimeSpan.FromMilliseconds(300));
                // Wolverine 6 refuses to locate a service built by a factory; a service that hits that refusal adds
                // this line (review5-runtime 5), and then nothing stops it at start.
                opts.CodeGeneration.AlwaysUseServiceLocationFor<IVaultWriter>();
                wolverine(opts);
            })
            .ConfigureServices(services =>
            {
                services.AddKotoMarten(db, o => o.Schema.For<VaultNote>());
                services.AddKotoWolverine();
                services.AddPostgresProcessedMessageStore(db);
                services.AddKotoApplication(o => o.AddTransactionBehavior(), typeof(Vault).Assembly);
                services.AddScoped<OpenVaultJob>();
                // What the start-up check cannot follow: a factory over the scope's session, a keyed factory over the
                // store, and IEnumerable over the first.
                services.AddScoped<IVaultWriter>(sp => new SessionVaultWriter(sp.GetRequiredService<IDocumentSession>()));
                services.AddKeyedScoped<IVaultWriter>(
                    WritesThroughAKeyedService.Key, (sp, _) => new StoreVaultWriter(sp.GetRequiredService<IDocumentStore>()));
                registrations?.Invoke(services);
            })
            .StartAsync();

    public async Task DisposeAsync()
    {
        await _host.StopAsync();
        _host.Dispose();
    }

    /// <summary>Runs the handler inline, in the flow of the caller.</summary>
    private async Task InvokeAsync(object message)
    {
        await using var scope = _host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IMessageBus>().InvokeAsync(message);
    }

    /// <summary>Publishes and returns once Wolverine is done with everything the publish started.</summary>
    private Task<ITrackedSession> PublishAndWaitAsync(object message) =>
        _host.TrackActivity().Timeout(TimeSpan.FromSeconds(30)).DoNotAssertOnExceptionsDetected()
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(c => c.PublishAsync(message).AsTask()));

    private async Task<bool> ExistsAsync(Guid vault)
    {
        await using var query = _host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        return await query.Events.FetchStreamStateAsync(vault) is not null;
    }

    private async Task<bool> NotedAsync(Guid vault)
    {
        await using var query = _host.Services.GetRequiredService<IDocumentStore>().QuerySession();
        return await query.LoadAsync<VaultNote>(vault.ToString()) is not null;
    }

    private async Task<long> ConsumedAsync(Type consumer)
    {
        await using var connection = new NpgsqlConnection(_db);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT count(*) FROM koto.consumed_messages WHERE consumer = $1 AND completed_at IS NOT NULL", connection);
        command.Parameters.AddWithValue(consumer.FullName!);
        return (long)(await command.ExecuteScalarAsync())!;
    }

    /// <summary>
    /// Publishes the message, waits until Wolverine is done with it and expects the sensor's exception. Published, not
    /// invoked: an inline invocation takes the first rule with an inline retry, which is Koto's cooldown (4 s).
    /// </summary>
    private async Task TheSensorStopsAsync(object message) => TheSensorStopped(await PublishAndWaitAsync(message), message);

    private static void TheSensorStopped(ITrackedSession tracked, object message)
    {
        var name = message.GetType().Name;
        tracked.AllExceptions().Should().Contain(e => e is InvalidOperationException
            && e.Message.Contains($"IDocumentSession was saved while Wolverine handled {name}, outside the transaction of a command")
            && e.Message.Contains("nothing was written")
            && e.Message.Contains("a Wolverine handler sends a command through ICqrsDispatcher")
            && e.Message.Contains("the command's handler makes the write"));
        tracked.MessageSucceeded.Envelopes().Should().NotContain(e => e.Message!.GetType() == message.GetType());
    }

    // The forms of the probe, letter for letter: a keyed registration by type and IEnumerable<IDocumentSession>. The
    // start-up check reads them now, so such a service does not start; the sensor is for what a factory hides.
    [Theory]
    [InlineData(typeof(WritesThroughAKeyedService), "IVaultWriter → IDocumentStore")]
    [InlineData(typeof(WritesThroughTheSessions), "IEnumerable<IDocumentSession>")]
    public async Task The_forms_of_the_probe_the_registrations_show_stop_the_start(Type handler, string path)
    {
        var start = () => StartAsync(
            _db,
            opts => opts.Discovery.IncludeType(handler),
            services => services.AddKeyedScoped<IVaultWriter, StoreVaultWriter>(WritesThroughAKeyedService.Key));

        (await start.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain($"{handler.FullName} takes {path}\n").And.Contain("ICqrsDispatcher");
    }

    // ── The three ways past the start-up check (probe5-consumer 4.1): the host starts, the write throws ──

    [Fact]
    public async Task A_handler_that_saves_the_session_through_a_service_registered_with_a_factory_writes_nothing()
    {
        var vault = Guid.NewGuid();

        await TheSensorStopsAsync(new WriteThroughAFactory(vault, "factory"));

        (await ExistsAsync(vault)).Should().BeFalse("the save threw before anything was written");
    }

    [Fact]
    public async Task A_handler_that_saves_a_session_of_the_store_through_a_keyed_service_writes_nothing()
    {
        var vault = Guid.NewGuid();

        await TheSensorStopsAsync(new WriteThroughAKeyedService(vault, "keyed"));

        (await ExistsAsync(vault)).Should().BeFalse();
    }

    [Fact]
    public async Task A_handler_that_saves_through_IEnumerable_writes_nothing()
    {
        var vault = Guid.NewGuid();

        await TheSensorStopsAsync(new WriteThroughEnumerable(vault, "enumerable"));

        (await ExistsAsync(vault)).Should().BeFalse();
    }

    // Review of round 5, В1: WolverineHandlerFlow is public (Wolverine's generated code calls it), and it is not a
    // switch. Leave ends the run it is given; the handler's own run is a local of the generated code.
    [Fact]
    public async Task A_handler_that_leaves_a_run_of_its_own_before_it_saves_writes_nothing()
    {
        var vault = Guid.NewGuid();

        await TheSensorStopsAsync(new WriteAfterLeaving(vault, "left"));

        (await ExistsAsync(vault)).Should().BeFalse();
    }

    [Fact]
    public async Task A_handler_that_saves_after_its_command_keeps_the_command_and_loses_the_save()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        await TheSensorStopsAsync(new WriteThenOpen(first, second, "after"));

        (await ExistsAsync(first)).Should().BeTrue("the command committed in its own transaction");
        (await ExistsAsync(second)).Should().BeFalse("the transaction of the command had ended");
    }

    [Fact]
    public async Task A_consumer_that_saves_in_ToCommandAsync_writes_nothing_and_consumes_nothing()
    {
        var vault = Guid.NewGuid();

        await TheSensorStopsAsync(new VaultAudited { VaultId = vault, Owner = "audit", OccurredAt = DateTimeOffset.UnixEpoch });

        (await ExistsAsync(WritesInToCommand.AuditOf(vault))).Should().BeFalse();
        (await ExistsAsync(vault)).Should().BeFalse("ToCommandAsync threw before it returned the command");
        (await ConsumedAsync(typeof(WritesInToCommand))).Should().Be(0);
    }

    // ── The roads through a command stay open ──

    [Fact]
    public async Task A_consumer_sends_its_command_and_the_mark_commits_with_it()
    {
        var vault = Guid.NewGuid();

        var tracked = await PublishAndWaitAsync(new VaultRequested { VaultId = vault, Owner = "consumer", OccurredAt = DateTimeOffset.UnixEpoch });

        tracked.MessageSucceeded.MessagesOf<VaultRequested>().Should().ContainSingle();
        (await ExistsAsync(vault)).Should().BeTrue();
        (await ConsumedAsync(typeof(VaultRequestedConsumer))).Should().Be(1);
    }

    [Fact]
    public async Task A_wolverine_handler_sends_a_command_through_the_dispatcher()
    {
        var vault = Guid.NewGuid();

        await InvokeAsync(new OpenVaultMessage(vault, "handler"));

        (await ExistsAsync(vault)).Should().BeTrue();
    }

    [Fact]
    public async Task A_wolverine_handler_sends_two_commands_in_a_row()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();

        await InvokeAsync(new OpenTwoVaultsMessage(first, second, "two"));

        (await ExistsAsync(first)).Should().BeTrue();
        (await ExistsAsync(second)).Should().BeTrue();
        (await NotedAsync(second)).Should().BeTrue("the unit of work committed the document the second command stored");
    }

    [Fact]
    public async Task A_command_of_a_request_saves_as_before()
    {
        var vault = Guid.NewGuid();
        await using var scope = _host.Services.CreateAsyncScope();

        var result = await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new OpenVaultWithANote(vault, "request"));

        result.IsSuccess.Should().BeTrue();
        (await ExistsAsync(vault)).Should().BeTrue();
        (await NotedAsync(vault)).Should().BeTrue();
    }

    [Fact]
    public async Task A_scheduled_job_sends_its_command()
    {
        var vault = Guid.NewGuid();
        OpenVaultJob.Due.Enqueue((vault, "job"));
        await using var scope = _host.Services.CreateAsyncScope();

        await scope.ServiceProvider.GetRequiredService<OpenVaultJob>().ExecuteAsync(CancellationToken.None);

        (await ExistsAsync(vault)).Should().BeTrue();
    }

    // The command publishes an integration event: Wolverine's outbox rides the save of the session, inside the commit
    // of the unit of work, in the flow of the Wolverine handler. The consumer of that event runs from the local queue
    // the commit filled, and sends a command of its own.
    [Fact]
    public async Task The_outbox_is_flushed_inside_the_commit_and_the_consumer_it_feeds_sends_its_command()
    {
        var vault = Guid.NewGuid();

        var tracked = await _host.TrackActivity().Timeout(TimeSpan.FromSeconds(30))
            .ExecuteAndWaitAsync((Func<IMessageContext, Task>)(c => c.InvokeAsync(new OpenAndAnnounceMessage(vault, "outbox"))));

        tracked.MessageSucceeded.MessagesOf<VaultAnnounced>().Should().ContainSingle();
        (await ExistsAsync(vault)).Should().BeTrue();
        (await ExistsAsync(WelcomeOnOpening.BonusOf(vault))).Should().BeTrue("the consumer of the published event sent its command");
    }

    // ── The mark of the flow does not leak ──

    [Fact]
    public async Task After_the_handler_returns_the_callers_flow_saves_as_before()
    {
        var refused = Guid.NewGuid();
        var direct = Guid.NewGuid();

        // The handler ran inline, in this flow, and sent a command; another was stopped by the sensor.
        await InvokeAsync(new OpenVaultMessage(Guid.NewGuid(), "inline"));
        await TheSensorStopsAsync(new WriteThroughAFactory(refused, "queued"));

        await using var scope = _host.Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IVaultWriter>().OpenAsync(direct, "direct");

        (await ExistsAsync(direct)).Should().BeTrue("this flow is not a Wolverine handler's");
        (await ExistsAsync(refused)).Should().BeFalse();
    }

    [Fact]
    public async Task The_next_message_of_the_queue_meets_a_clean_flow()
    {
        var first = Guid.NewGuid();
        var written = Guid.NewGuid();
        var second = Guid.NewGuid();
        var writtenLater = Guid.NewGuid();

        // One sequential queue: a command, a write past it, a command, a write past it.
        (await PublishAndWaitAsync(new OpenVaultMessage(first, "queue"))).MessageSucceeded.MessagesOf<OpenVaultMessage>().Should().ContainSingle();
        await TheSensorStopsAsync(new WriteThroughAFactory(written, "queue"));
        (await PublishAndWaitAsync(new OpenVaultMessage(second, "queue"))).MessageSucceeded.MessagesOf<OpenVaultMessage>().Should().ContainSingle();
        await TheSensorStopsAsync(new WriteThroughAFactory(writtenLater, "queue"));

        (await ExistsAsync(first)).Should().BeTrue();
        (await ExistsAsync(second)).Should().BeTrue("the refused write before it left nothing in the flow of the queue");
        (await ExistsAsync(written)).Should().BeFalse("the transaction of the command before it is not open any more");
        (await ExistsAsync(writtenLater)).Should().BeFalse();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_delayed_retry_runs_in_a_flow_of_its_own(bool write)
    {
        var vault = Guid.NewGuid();

        // The first attempt fails and Wolverine schedules the second: it sends a command, or writes past it.
        var message = new RetryThenOpen(vault, "retry", write);
        var tracked = await PublishAndWaitAsync(message);

        RetriesThenOpens.Attempts[vault].Should().Be(2);
        (await ExistsAsync(vault)).Should().Be(!write);
        if (write)
            TheSensorStopped(tracked, message);
        else
            tracked.MessageSucceeded.MessagesOf<RetryThenOpen>().Should().ContainSingle();
    }
}
