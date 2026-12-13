using System.Collections.Concurrent;
using AwesomeAssertions;
using Koto.Application;
using Koto.Domain;
using Koto.Tests.Shared;
using Marten;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.EventSourcing.Marten.Tests;

// --- A crew and its jobs, all event-sourced: a document per crew says how many jobs it has and how many are done (ADR-045) ---

public sealed record CrewId(Guid Value) : StronglyTypedId<Guid>(Value);

public sealed record JobId(Guid Value) : StronglyTypedId<Guid>(Value);

[NoHandler]
public sealed record CrewFormed(Guid CrewId) : DomainEvent;

/// <summary>The crew took a job: its sheet is stale.</summary>
public sealed record JobTaken(Guid CrewId, Guid JobId) : DomainEvent;

[NoHandler]
public sealed record JobOpened(Guid JobId, Guid CrewId) : DomainEvent;

/// <summary>A job is done: the sheet of its crew is stale.</summary>
public sealed record JobFinished(Guid JobId, Guid CrewId) : DomainEvent;

public sealed record SheetIsSealed(Guid CrewId) : Error("crews.sheet.sealed", "This sheet takes no changes.");

public sealed class Crew : EventSourcedAggregateRoot<CrewId>
{
    private readonly List<Guid> _jobs = [];

    private Crew() { }

    public IReadOnlyList<Guid> Jobs => _jobs;

    public static Crew Form(CrewId id)
    {
        var crew = new Crew();
        crew.RaiseEvent(new CrewFormed(id.Value));
        return crew;
    }

    public void Take(JobId job) => RaiseEvent(new JobTaken(Id.Value, job.Value));

    protected override void Apply(IDomainEvent @event)
    {
        switch (@event)
        {
            case CrewFormed formed:
                Id = new CrewId(formed.CrewId);
                break;
            case JobTaken taken:
                _jobs.Add(taken.JobId);
                break;
        }
    }
}

public sealed class Job : EventSourcedAggregateRoot<JobId>
{
    private Job() { }

    public Guid Crew { get; private set; }

    public bool Done { get; private set; }

    public static Job Open(JobId id, CrewId crew)
    {
        var job = new Job();
        job.RaiseEvent(new JobOpened(id.Value, crew.Value));
        return job;
    }

    public void Finish() => RaiseEvent(new JobFinished(Id.Value, Crew));

    protected override void Apply(IDomainEvent @event)
    {
        switch (@event)
        {
            case JobOpened opened:
                Id = new JobId(opened.JobId);
                Crew = opened.CrewId;
                break;
            case JobFinished:
                Done = true;
                break;
        }
    }
}

/// <summary>The read model: one document per crew.</summary>
public sealed class CrewSheet
{
    public Guid Id { get; set; }

    public int Jobs { get; set; }

    public int Done { get; set; }
}

public sealed record FormCrew(CrewId Crew) : ICommand;

public sealed class FormCrewHandler(IEventSourcedRepository<Crew, CrewId> crews) : ICommandHandler<FormCrew>
{
    public Task<AppResult> HandleAsync(FormCrew command, CancellationToken ct = default)
    {
        crews.Append(Crew.Form(command.Crew));
        return Task.FromResult(AppResult.Ok);
    }
}

public sealed record TakeJob(CrewId Crew, JobId Job) : ICommand;

public sealed class TakeJobHandler(IEventSourcedRepository<Crew, CrewId> crews, IEventSourcedRepository<Job, JobId> jobs)
    : ICommandHandler<TakeJob>
{
    public async Task<AppResult> HandleAsync(TakeJob command, CancellationToken ct = default)
    {
        var crew = (await crews.GetByIdAsync(command.Crew, ct))!;
        crew.Take(command.Job);
        crews.Append(crew);
        jobs.Append(Job.Open(command.Job, command.Crew));
        return AppResult.Ok;
    }
}

/// <summary>Finishes several jobs at once: several events about one crew.</summary>
public sealed record FinishJobs(params JobId[] Jobs) : ICommand;

public sealed class FinishJobsHandler(IEventSourcedRepository<Job, JobId> jobs) : ICommandHandler<FinishJobs>
{
    public async Task<AppResult> HandleAsync(FinishJobs command, CancellationToken ct = default)
    {
        foreach (var id in command.Jobs)
        {
            var job = (await jobs.GetByIdAsync(id, ct))!;
            job.Finish();
            jobs.Append(job);
        }

        return AppResult.Ok;
    }
}

public sealed class RefreshTheSheet(IReadModels readModels) : IDomainEventHandler<JobTaken>, IDomainEventHandler<JobFinished>
{
    public Task<AppResult> HandleAsync(JobTaken taken, CancellationToken ct)
    {
        readModels.Refresh<CrewSheetProjection, CrewId>(new CrewId(taken.CrewId));
        return Task.FromResult(AppResult.Ok);
    }

    public Task<AppResult> HandleAsync(JobFinished finished, CancellationToken ct)
    {
        readModels.Refresh<CrewSheetProjection, CrewId>(new CrewId(finished.CrewId));
        return Task.FromResult(AppResult.Ok);
    }
}

/// <summary>Builds the sheet again from the streams: the crew's own, then one per job; the staged ones as they are now.</summary>
public sealed class CrewSheetProjection(
    IEventSourcedRepository<Crew, CrewId> crews, IEventSourcedRepository<Job, JobId> jobs, IDocumentSession session)
    : IReadModelProjection<CrewId>
{
    public static readonly ConcurrentDictionary<CrewId, int> Runs = new();

    /// <summary>Crews whose sheet refuses to be refreshed.</summary>
    public static readonly ConcurrentDictionary<CrewId, bool> Sealed = new();

    /// <summary>Crews whose first refresh stops between its read and its write until the test lets it go.</summary>
    public static readonly ConcurrentDictionary<CrewId, Pause> Pauses = new();

    public sealed class Pause
    {
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public async Task<AppResult> RefreshAsync(IReadOnlyCollection<CrewId> keys, CancellationToken ct)
    {
        foreach (var key in keys)
        {
            Runs.AddOrUpdate(key, 1, (_, n) => n + 1);
            if (Sealed.ContainsKey(key))
                return new SheetIsSealed(key.Value);

            var crew = (await crews.GetByIdAsync(key, ct))!;
            var done = 0;
            foreach (var id in crew.Jobs)
            {
                if ((await jobs.GetByIdAsync(new JobId(id), ct))!.Done)
                    done++;
            }

            if (Pauses.TryRemove(key, out var pause))
            {
                pause.Reached.SetResult();
                await pause.Released.Task;
            }

            session.Store(new CrewSheet { Id = key.Value, Jobs = crew.Jobs.Count, Done = done });
        }

        return AppResult.Ok;
    }
}

/// <summary>
/// ADR-045 on Marten: the read models a command asked for are refreshed once, inside
/// <see cref="MartenUnitOfWork.CommitAsync"/>; a document the projection stores is written with the streams and rolled
/// back with them; two commands that refresh one key at the same time wait for each other.
/// </summary>
[Trait("Category", "Integration")] // Docker
public sealed class ReadModelsInTheCommitTests : IAsyncLifetime
{
    private ServiceProvider _provider = null!;

    public async Task InitializeAsync()
    {
        var connectionString = await TestPostgres.CreateDatabaseAsync();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddKotoMartenWithoutOutbox(connectionString, opts => opts.Schema.For<CrewSheet>());
        services.AddKotoApplication(o => { o.AddTransactionBehavior(); o.ValidateHandlers = false; });
        services.AddTransient<ICommandHandler<FormCrew>, FormCrewHandler>();
        services.AddTransient<ICommandHandler<TakeJob>, TakeJobHandler>();
        services.AddTransient<ICommandHandler<FinishJobs>, FinishJobsHandler>();
        services.AddTransient<IDomainEventHandler<JobTaken>, RefreshTheSheet>();
        services.AddTransient<IDomainEventHandler<JobFinished>, RefreshTheSheet>();
        services.AddTransient<CrewSheetProjection>();
        _provider = services.BuildServiceProvider(validateScopes: true);
    }

    public async Task DisposeAsync()
    {
        await _provider.DisposeAsync();
    }

    private async Task<AppResult> Send(ICommand command)
    {
        await using var scope = _provider.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(command);
    }

    private async Task<(CrewId Crew, JobId[] Jobs)> ACrewWithJobs(int jobs)
    {
        var crew = new CrewId(Guid.NewGuid());
        (await Send(new FormCrew(crew))).IsSuccess.Should().BeTrue();
        var taken = new JobId[jobs];
        for (var i = 0; i < jobs; i++)
        {
            taken[i] = new JobId(Guid.NewGuid());
            (await Send(new TakeJob(crew, taken[i]))).IsSuccess.Should().BeTrue();
        }

        return (crew, taken);
    }

    private async Task<(int Jobs, int Done)?> Sheet(CrewId crew)
    {
        await using var session = _provider.GetRequiredService<IDocumentStore>().QuerySession();
        return await session.LoadAsync<CrewSheet>(crew.Value) is { } sheet ? (sheet.Jobs, sheet.Done) : null;
    }

    [Fact]
    public async Task The_document_is_stored_in_the_commit_of_the_command_once_for_several_events()
    {
        var (crew, jobs) = await ACrewWithJobs(3);
        var before = CrewSheetProjection.Runs[crew];

        var result = await Send(new FinishJobs(jobs[0], jobs[1]));

        result.IsSuccess.Should().BeTrue();
        (CrewSheetProjection.Runs[crew] - before).Should().Be(1, "two jobs done raise two events about one sheet");
        (await Sheet(crew)).Should().Be((3, 2));
    }

    [Fact]
    public async Task A_command_over_several_keys_refreshes_each_of_them()
    {
        var (first, firstJobs) = await ACrewWithJobs(1);
        var (second, secondJobs) = await ACrewWithJobs(1);

        var result = await Send(new FinishJobs(firstJobs[0], secondJobs[0]));

        result.IsSuccess.Should().BeTrue();
        (await Sheet(first)).Should().Be((1, 1));
        (await Sheet(second)).Should().Be((1, 1));
    }

    [Fact]
    public async Task A_refusal_of_the_projection_rolls_the_streams_back_and_answers_the_command()
    {
        var (crew, jobs) = await ACrewWithJobs(1);
        CrewSheetProjection.Sealed[crew] = true;

        var result = await Send(new FinishJobs(jobs[0]));

        result.FirstError.Code.Should().Be("crews.sheet.sealed");
        (await Sheet(crew)).Should().Be((1, 0));
        await using var scope = _provider.CreateAsyncScope();
        var job = await scope.ServiceProvider.GetRequiredService<IEventSourcedRepository<Job, JobId>>().GetByIdAsync(jobs[0]);
        job!.Done.Should().BeFalse("the event of the job is rolled back with the refusal");
    }

    [Fact]
    public async Task Two_commands_that_refresh_one_key_at_the_same_time_leave_a_document_that_shows_both()
    {
        var (crew, jobs) = await ACrewWithJobs(2);
        var runsBefore = CrewSheetProjection.Runs[crew];
        var pause = CrewSheetProjection.Pauses[crew] = new CrewSheetProjection.Pause();

        // The first command has read the streams (its own job is done, the other is not) and stops before it stores.
        var finishingTheFirst = Send(new FinishJobs(jobs[0]));
        await pause.Reached.Task.WaitAsync(TimeSpan.FromSeconds(30));
        // The second waits for the key: its projection does not start.
        var finishingTheSecond = Send(new FinishJobs(jobs[1]));
        await Task.Delay(TimeSpan.FromMilliseconds(500));
        (CrewSheetProjection.Runs[crew] - runsBefore).Should().Be(1, "the second command waits for the key of the sheet");

        pause.Released.SetResult();
        (await finishingTheFirst).IsSuccess.Should().BeTrue();
        (await finishingTheSecond).IsSuccess.Should().BeTrue();

        // Without the lock the second would have read the first job before its commit, and the sheet would say 1.
        (await Sheet(crew)).Should().Be((2, 2));
    }
}
