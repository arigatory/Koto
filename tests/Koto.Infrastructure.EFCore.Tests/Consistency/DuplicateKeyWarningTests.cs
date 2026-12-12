using System.Collections.Concurrent;
using AwesomeAssertions;
using Koto.Application;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Koto.Infrastructure.EFCore.Tests.Consistency;

/// <summary>
/// A command that gave up on a unique violation answers <c>general.aggregate.already-exists</c>; Warning 1104 names the
/// key PostgreSQL named, so a second unique index (an email, a number) can be told from the primary key. The values of
/// the row are in the DETAIL of the database's message and stay out of the log.
/// </summary>
[Trait("Category", "Integration")] // Docker
public sealed class DuplicateKeyWarningTests(PostgresFixture postgres) : IClassFixture<PostgresFixture>
{
    private sealed class Warnings : ILoggerProvider
    {
        public ConcurrentQueue<(int Id, string Message)> Entries { get; } = new();

        public ILogger CreateLogger(string categoryName) => new Logger(this);

        public void Dispose()
        {
        }

        private sealed class Logger(Warnings owner) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (logLevel >= LogLevel.Warning)
                    owner.Entries.Enqueue((eventId.Id, formatter(state, exception)));
            }
        }
    }

    [Fact]
    public async Task A_duplicate_that_gave_up_names_the_constraint_and_not_the_values_of_the_row()
    {
        var warnings = new Warnings();
        var services = new ServiceCollection();
        services.AddLogging(logging => logging.AddProvider(warnings));
        // The service asked Npgsql for the DETAIL of its errors: the key's value is in the exception, not in the warning.
        services.AddKotoEFCoreWithoutOutbox<BankDb>(o => o.UseNpgsql(postgres.ConnectionString + ";Include Error Detail=true"));
        services.AddKotoApplication(o => { o.AddTransactionBehavior(maxAttempts: 2); o.ValidateHandlers = false; });
        services.AddTransient<ICommandHandler<OpenAccount>, OpenAccountHandler>();
        await using var service = services.BuildServiceProvider(validateScopes: true);
        var id = AccountId.New();
        await using (var scope = service.CreateAsyncScope())
            (await scope.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new OpenAccount(id, 10))).IsSuccess.Should().BeTrue();

        await using var again = service.CreateAsyncScope();
        var result = await again.ServiceProvider.GetRequiredService<ICqrsDispatcher>().SendAsync(new OpenAccount(id, 10));

        result.FirstError.Code.Should().Be("general.aggregate.already-exists");
        var gaveUp = warnings.Entries.Should().ContainSingle(e => e.Id == 1104).Subject.Message;
        gaveUp.Should().Contain("the same key written by another command: 23505: duplicate key value violates unique constraint \"PK_Accounts\"")
            .And.NotContain("DETAIL").And.NotContain(id.Value.ToString());
    }
}
