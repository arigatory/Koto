using AwesomeAssertions;
using Koto.Scheduling;
using Microsoft.Extensions.Logging.Abstractions;
using Quartz;

namespace Koto.Scheduling.Tests;

public class BatchJobBaseTests
{
    // ── Fakes ──────────────────────────────────────────────────────────────────

    public sealed record Item(int Id);

    /// <summary>Reads "pending" items by keyset; processing an item removes it from the pending set.</summary>
    public sealed class DrainJob : BatchJobBase<Item>
    {
        private readonly List<Item> _pending;
        public List<int> Processed { get; } = [];
        public int FetchCallCount { get; private set; }
        public Func<Item, bool> Fails { get; init; } = _ => false;
        public Action<Item> OnItem { get; init; } = _ => { };

        public override string JobId => "test.drain";
        protected override int BatchSize => 3;

        public DrainJob(IEnumerable<int> pending) : base(NullLogger<ScheduledJobBase>.Instance)
            => _pending = pending.Select(id => new Item(id)).ToList();

        protected override Task<IReadOnlyList<Item>> FetchBatchAsync(Item? after, int batchSize, CancellationToken ct)
        {
            FetchCallCount++;
            IReadOnlyList<Item> page = _pending.Where(i => after is null || i.Id > after.Id).OrderBy(i => i.Id).Take(batchSize).ToList();
            return Task.FromResult(page);
        }

        protected override Task ProcessItemAsync(Item item, CancellationToken ct)
        {
            OnItem(item);
            ct.ThrowIfCancellationRequested();
            if (Fails(item))
                throw new InvalidOperationException($"failed item {item.Id}");

            _pending.Remove(item);
            Processed.Add(item.Id);
            return Task.CompletedTask;
        }
    }

    // ── Tests ──────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Processes_all_items_across_pages()
    {
        var job = new DrainJob(Enumerable.Range(1, 7));

        await job.ExecuteAsync(CancellationToken.None);

        job.Processed.Should().Equal(Enumerable.Range(1, 7));
    }

    [Fact]
    public async Task Processing_that_removes_items_from_the_selection_skips_nothing()
    {
        var job = new DrainJob(Enumerable.Range(1, 10));

        await job.ExecuteAsync(CancellationToken.None);

        job.Processed.Should().Equal(Enumerable.Range(1, 10));
    }

    [Fact]
    public async Task Stops_when_batch_is_empty()
    {
        var job = new DrainJob([]);

        await job.ExecuteAsync(CancellationToken.None);

        job.FetchCallCount.Should().Be(1);
        job.Processed.Should().BeEmpty();
    }

    [Fact]
    public async Task Continues_after_item_level_failure_and_does_not_fetch_the_failed_item_again()
    {
        var job = new DrainJob(Enumerable.Range(1, 5)) { Fails = i => i.Id % 2 == 0 };

        await job.ExecuteAsync(CancellationToken.None);

        job.Processed.Should().Equal(1, 3, 5);
    }

    [Fact]
    public async Task Fetches_correct_number_of_pages_for_exact_multiple()
    {
        var job = new DrainJob(Enumerable.Range(1, 6));

        await job.ExecuteAsync(CancellationToken.None);

        // page 1: 1-3 (full), page 2: 4-6 (full = batch size → fetch page 3), page 3: empty → stop
        job.FetchCallCount.Should().Be(3);
        job.Processed.Should().HaveCount(6);
    }

    [Fact]
    public async Task Cancellation_stops_the_job_instead_of_failing_every_remaining_item()
    {
        using var cts = new CancellationTokenSource();
        var job = new DrainJob(Enumerable.Range(1, 10)) { OnItem = i => { if (i.Id == 3) cts.Cancel(); } };

        var act = () => job.ExecuteAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        job.Processed.Should().Equal(1, 2);
    }

    [Fact]
    public async Task An_item_timing_out_on_its_own_is_an_item_failure()
    {
        var job = new DrainJob(Enumerable.Range(1, 3)) { OnItem = i => { if (i.Id == 2) throw new TaskCanceledException("HTTP timeout"); } };

        await job.ExecuteAsync(CancellationToken.None);

        job.Processed.Should().Equal(1, 3);
    }

    [Fact]
    public void A_batch_job_is_a_scheduled_job_that_never_runs_twice_at_once()
    {
        JobBuilder.Create<DrainJob>().Build().ConcurrentExecutionDisallowed.Should().BeTrue();
        typeof(ScheduledJobBase).IsAssignableFrom(typeof(DrainJob)).Should().BeTrue();
    }
}
