using System.Data.Common;

namespace Koto.EventSourcing.Marten;

/// <summary>
/// What <c>LockAsync</c> sends around its <c>SELECT … FOR UPDATE</c>, and the unit of work around the advisory locks of
/// the read models a commit refreshes. PostgreSQL's <c>lock_timeout</c> bounds each
/// wait for a lock, and a statement that locks a stream many commands hold in turn waits many times: every wait is
/// shorter than two seconds, all of them together are not. <c>statement_timeout</c> bounds the statement as a whole,
/// so it is set for the lock alone and put back right after it.
/// </summary>
internal static class StreamLock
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

    /// <summary>
    /// The advisory locks of the read models a commit refreshes, one per name of the array <c>@names</c>, taken in the
    /// order of the array: the subquery hands the names over in that order (it is not flattened: it has an
    /// <c>OFFSET</c>), and the lock is taken as each row is read. One statement, so the two seconds of
    /// <see cref="Before"/> are for all of them together.
    /// </summary>
    public const string ReadModels =
        Before +
        "SELECT pg_advisory_xact_lock(hashtextextended(lock_name, 0)) " +
        "FROM (SELECT lock_name FROM unnest(@names) WITH ORDINALITY AS given(lock_name, ordinal) ORDER BY ordinal OFFSET 0) AS ordered" +
        After;

    // The client's clock starts before the statement and stops after it, so it shows no less than the two seconds
    // of the server; a tenth of a second is left for two clocks that do not tick alike.
    private static readonly TimeSpan AlmostTwoSeconds = TimeSpan.FromSeconds(1.9);

    /// <summary>
    /// PostgreSQL cancelled the lock (<c>57014</c>) when its two seconds ran out. A cancellation that came earlier is
    /// not the lock's bound (an administrator's <c>pg_cancel_backend</c>) and stays what it is; the caller's own
    /// cancellation arrives as <see cref="OperationCanceledException"/>.
    /// </summary>
    public static bool RanOut(DbException exception, TimeSpan waited) =>
        exception.SqlState == "57014" && waited >= AlmostTwoSeconds;
}

/// <summary>
/// <c>LockAsync</c> waited two seconds in all for streams that other commands hold in turn. The attempt loses the
/// race exactly as on PostgreSQL's lock timeout, so it carries the same SQLSTATE (<c>55P03</c>), which
/// <c>TransactionBehavior</c> repeats.
/// </summary>
internal sealed class StreamLockTimeout(string aggregate, Exception inner)
    : DbException(
        $"LockAsync of {aggregate} waited two seconds in all for streams that other commands hold in turn; the attempt " +
        "loses the race, as on a lock timeout (SQLSTATE 55P03), and TransactionBehavior repeats the command.",
        inner)
{
    public override string SqlState => "55P03";
}

/// <summary>
/// A commit waited two seconds in all for keys of read models that other commands refresh in turn (ADR-045). The
/// attempt loses the race exactly as on PostgreSQL's lock timeout, so it carries the same SQLSTATE (<c>55P03</c>),
/// which <c>TransactionBehavior</c> repeats.
/// </summary>
internal sealed class ReadModelLockTimeout(Exception inner)
    : DbException(
        "The commit waited two seconds in all for keys of read models that other commands refresh in turn; the attempt " +
        "loses the race, as on a lock timeout (SQLSTATE 55P03), and TransactionBehavior repeats the command.",
        inner)
{
    public override string SqlState => "55P03";
}
