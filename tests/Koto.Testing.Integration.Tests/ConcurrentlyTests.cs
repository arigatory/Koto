using AwesomeAssertions;
using Koto.Application;
using Microsoft.Extensions.DependencyInjection;

namespace Koto.Testing.Integration.Tests;

public sealed class ConcurrentlyTests
{
    private sealed class Scopes
    {
        public HashSet<Guid> Seen { get; } = [];
        public int Running;
        public int MostAtOnce;
    }

    private sealed class ScopeId
    {
        public Guid Value { get; } = Guid.NewGuid();
    }

    private sealed record Echo(int Index) : ICommand<int>;

    private sealed class EchoHandler(Scopes scopes, ScopeId scope) : ICommandHandler<Echo, int>
    {
        public async Task<AppResult<int>> HandleAsync(Echo command, CancellationToken ct = default)
        {
            lock (scopes) scopes.Seen.Add(scope.Value);
            var now = Interlocked.Increment(ref scopes.Running);
            InterlockedMax(ref scopes.MostAtOnce, now);
            await Task.Delay(50, ct);
            Interlocked.Decrement(ref scopes.Running);
            return command.Index;
        }

        private static void InterlockedMax(ref int target, int value)
        {
            int seen;
            while ((seen = Volatile.Read(ref target)) < value && Interlocked.CompareExchange(ref target, value, seen) != seen)
            {
            }
        }
    }

    [Fact]
    public async Task Sends_every_command_in_its_own_scope_at_the_same_time_and_keeps_the_order()
    {
        var scopes = new Scopes();
        var services = new ServiceCollection()
            .AddSingleton(scopes)
            .AddScoped<ScopeId>()
            .AddScoped<ICqrsDispatcher, CqrsDispatcher>()
            .AddTransient<ICommandHandler<Echo, int>, EchoHandler>()
            .BuildServiceProvider(validateScopes: true);

        var results = await Concurrently.SendAsync(services, 8, i => new Echo(i));

        results.Select(r => r.Value).Should().Equal(0, 1, 2, 3, 4, 5, 6, 7);
        scopes.Seen.Should().HaveCount(8);
        scopes.MostAtOnce.Should().BeGreaterThan(1);
    }
}
