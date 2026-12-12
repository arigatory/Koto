using System.Data.Common;

namespace Koto.Infrastructure.EFCore;

/// <summary>
/// What <c>LockAsync</c> sends around its <c>SELECT … FOR UPDATE</c>. PostgreSQL's <c>lock_timeout</c> bounds each
/// wait for a lock, and a statement that locks a row many commands hold in turn waits many times: every wait is
/// shorter than two seconds, all of them together are not. <c>statement_timeout</c> bounds the statement as a whole,
/// so it is set for the lock alone and put back right after it.
/// </summary>
internal static class RowLock
{
    /// <summary>
    /// The lock timeout stays for the rest of the transaction, as before; the statement timeout the transaction had
    /// is kept in a setting of its own (<c>koto.statement_timeout</c>, local to the transaction).
    /// </summary>
    public const string Before =
        "SET LOCAL lock_timeout = '2s'; " +
        "SELECT set_config('koto.statement_timeout', current_setting('statement_timeout'), true); " +
        "SET LOCAL statement_timeout = '2s'; ";

    /// <summary>Puts back the statement timeout the transaction had before the lock.</summary>
    public const string After =
        "; SELECT set_config('statement_timeout', current_setting('koto.statement_timeout'), true)";

    /// <summary>The command is the lock of <c>LockAsync</c>: its text begins with <see cref="Before"/>.</summary>
    public static bool Is(DbCommand command) => command.CommandText.StartsWith(Before, StringComparison.Ordinal);

    /// <summary>
    /// PostgreSQL cancelled the statement (<c>57014</c>): for the lock, which does nothing but wait, the two seconds
    /// of the statement ran out.
    /// </summary>
    public static bool WaitedTooLong(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
        {
            if (exception is DbException { SqlState: "57014" })
                return true;
        }

        return false;
    }
}

/// <summary>
/// <c>LockAsync</c> waited two seconds in all for rows that other commands hold in turn. The attempt loses the race
/// exactly as on PostgreSQL's lock timeout, so it carries the same SQLSTATE (<c>55P03</c>), which
/// <c>TransactionBehavior</c> repeats.
/// </summary>
internal sealed class RowLockTimeout(string aggregate, Exception inner)
    : DbException(
        $"LockAsync of {aggregate} waited two seconds in all for rows that other commands hold in turn; the attempt " +
        "loses the race, as on a lock timeout (SQLSTATE 55P03), and TransactionBehavior repeats the command.",
        inner)
{
    public override string SqlState => "55P03";
}
