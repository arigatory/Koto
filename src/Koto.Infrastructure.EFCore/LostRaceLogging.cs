using System.Data;
using System.Data.Common;
using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Diagnostics.Internal;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging;

// EF Core decides the level of its "Failed executing DbCommand" and "exception while saving changes" lines inside its
// own diagnostics loggers; replacing them (ReplaceService) is the only way to lower these lines for one kind of failure
// without lowering them for every failure. Only the Logger property is overridden.
#pragma warning disable EF1001

namespace Koto.Infrastructure.EFCore;

/// <summary>
/// A statement that lost a race for a row or for a key is expected under load: <c>TransactionBehavior</c> repeats the
/// command or answers it with 409, and logs the race itself (<c>Debug</c> for a repeat, one warning when it gives up). EF Core would log the same statement at <c>Error</c> with a
/// stack trace (<c>Database.Command[20102]</c>, <c>Update[10000]</c>): these loggers write such a line at <c>Debug</c>
/// without the exception. Every other failure keeps its level and its exception.
/// </summary>
internal static class LostRaceLogging
{
    /// <summary>Installs the loggers into a context's options; the same types for every context, so EF Core's internal
    /// service provider is still shared.</summary>
    public static DbContextOptionsBuilder QuietenLostRaces(this DbContextOptionsBuilder options)
    {
        options.ReplaceService<IRelationalCommandDiagnosticsLogger, LostRaceCommandLogger>();
        // Every other category (Update, Database.Transaction, …) logs through the open generic DiagnosticsLogger<>,
        // which ReplaceService<TService, TImplementation> cannot name.
        var infrastructure = (IDbContextOptionsBuilderInfrastructure)options;
        var core = options.Options.FindExtension<CoreOptionsExtension>() ?? new CoreOptionsExtension();
        infrastructure.AddOrUpdateExtension(
            core.WithReplacedService(typeof(IDiagnosticsLogger<>), typeof(LostRaceLogger<>), currentImplementationType: null));
        return options;
    }

    /// <summary>
    /// A row changed by another command (optimistic concurrency), a serialization failure (<c>40001</c>), a deadlock
    /// (<c>40P01</c>), a lock timeout (<c>55P03</c>) or a unique violation (<c>23505</c>: a lost race for a key, as a
    /// client's repeat of a creation) anywhere in the exception chain — the states <c>TransactionBehavior</c> repeats.
    /// Outside a command the exception still reaches the caller; only EF Core's own line is lowered.
    /// </summary>
    public static bool IsLostRace(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            if (exception is DbUpdateConcurrencyException or DBConcurrencyException)
                return true;
            if (exception is DbException { SqlState: "40001" or "40P01" or "55P03" or "23505" })
                return true;
        }

        return false;
    }

    /// <summary>
    /// Writes a lost race at <c>Debug</c> without the exception; everything else as it came. EF Core's
    /// "Failed executing DbCommand" line carries no exception, so the command logger tells the race by
    /// <paramref name="lostRace"/>.
    /// </summary>
    internal sealed class Logger(ILogger inner, Func<bool>? lostRace = null) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => inner.BeginScope(state);

        public bool IsEnabled(LogLevel logLevel) => inner.IsEnabled(logLevel);

        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (logLevel >= LogLevel.Error && (IsLostRace(exception) || lostRace?.Invoke() == true))
            {
                if (inner.IsEnabled(LogLevel.Debug))
                    inner.Log(LogLevel.Debug, eventId, state, null, formatter);
                return;
            }

            inner.Log(logLevel, eventId, state, exception, formatter);
        }
    }
}

/// <summary>EF Core's command logger (<c>Microsoft.EntityFrameworkCore.Database.Command</c>) that writes a lost race at <c>Debug</c>.</summary>
internal sealed class LostRaceCommandLogger(
    ILoggerFactory loggerFactory,
    ILoggingOptions loggingOptions,
    DiagnosticSource diagnosticSource,
    LoggingDefinitions loggingDefinitions,
    IDbContextLogger contextLogger,
    IDbContextOptions contextOptions,
    IInterceptors? interceptors = null)
    : RelationalCommandDiagnosticsLogger(
        loggerFactory, loggingOptions, diagnosticSource, loggingDefinitions, contextLogger, contextOptions, interceptors)
{
    private ILogger? _logger;

    // The failed command being logged lost a race (the lock of LockAsync that waited two seconds in all is one: the
    // repository answers it with 55P03); one context runs one command at a time.
    private bool _lostRace;

    public override ILogger Logger => _logger ??= new LostRaceLogging.Logger(base.Logger, () => _lostRace);

    public override void CommandError(
        IRelationalConnection connection, DbCommand command, string logCommandText, DbContext? context,
        DbCommandMethod executeMethod, Guid commandId, Guid connectionId, Exception exception, DateTimeOffset startTime,
        TimeSpan duration, CommandSource commandSource)
    {
        _lostRace = LostRaceLogging.IsLostRace(exception) || (RowLock.Is(command) && RowLock.RanOut(exception, duration));
        try
        {
            base.CommandError(connection, command, logCommandText, context, executeMethod, commandId, connectionId,
                exception, startTime, duration, commandSource);
        }
        finally
        {
            _lostRace = false;
        }
    }

    public override async Task CommandErrorAsync(
        IRelationalConnection connection, DbCommand command, string logCommandText, DbContext? context,
        DbCommandMethod executeMethod, Guid commandId, Guid connectionId, Exception exception, DateTimeOffset startTime,
        TimeSpan duration, CommandSource commandSource, CancellationToken cancellationToken = default)
    {
        _lostRace = LostRaceLogging.IsLostRace(exception) || (RowLock.Is(command) && RowLock.RanOut(exception, duration));
        try
        {
            await base.CommandErrorAsync(connection, command, logCommandText, context, executeMethod, commandId,
                connectionId, exception, startTime, duration, commandSource, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _lostRace = false;
        }
    }
}

/// <summary>EF Core's logger of every other category (<c>Update</c>, <c>Database.Transaction</c>, …) that writes a
/// lost race at <c>Debug</c>.</summary>
internal sealed class LostRaceLogger<TLoggerCategory>(
    ILoggerFactory loggerFactory,
    ILoggingOptions loggingOptions,
    DiagnosticSource diagnosticSource,
    LoggingDefinitions loggingDefinitions,
    IDbContextLogger contextLogger,
    IInterceptors? interceptors = null)
    : DiagnosticsLogger<TLoggerCategory>(
        loggerFactory, loggingOptions, diagnosticSource, loggingDefinitions, contextLogger, interceptors)
    where TLoggerCategory : LoggerCategory<TLoggerCategory>, new()
{
    private ILogger? _logger;

    public override ILogger Logger => _logger ??= new LostRaceLogging.Logger(base.Logger);
}
