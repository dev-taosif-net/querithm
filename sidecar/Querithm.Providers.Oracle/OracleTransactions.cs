using System.Data.Common;
using Oracle.ManagedDataAccess.Client;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Providers.Oracle;

/// <summary>
/// Oracle transactions (D4 S03, D0b API). Outside an explicit transaction every statement commits on its own (ODP.NET's
/// <see cref="OracleConnection.AutoCommit"/>, on by default). <see cref="BeginAsync"/> turns autocommit off and makes the
/// server allocate the transaction at once (<c>DBMS_TRANSACTION.LOCAL_TRANSACTION_ID(TRUE)</c>) — an Oracle transaction
/// otherwise starts only at its first change, so "begun, nothing changed yet" and "ended by a typed COMMIT" would look the
/// same. The state is then the server's own: a transaction id while one is open, none once a typed COMMIT / ROLLBACK, a
/// PL/SQL block's COMMIT or DDL's implicit commit ended it (<see cref="StateAsync"/> turns autocommit back on then); a
/// read-only transaction is asked of the server the same way (<see cref="ReadOnlyStillOpenAsync"/>). A
/// transaction that already holds changes when BEGIN arrives is adopted, never ended. No PL/SQL <c>BEGIN</c> block is ever
/// used to begin one (it is a block, not a transaction).
/// </summary>
public sealed class OracleTransactions : ITransactionControl
{
    public TransactionTraits Traits { get; } = new()
    {
        AutocommitDefault = true, DdlCommitsImplicitly = true, Savepoints = true, ReleaseSavepoint = false, ReadOnlyTransactions = true,
        FailedStatementAbortsTransaction = false, UserStatements = ["COMMIT [WORK]", "ROLLBACK [WORK]", "SAVEPOINT", "ROLLBACK TO [SAVEPOINT]", "SET TRANSACTION"],
    };

    internal const string IdSql = "SELECT DBMS_TRANSACTION.LOCAL_TRANSACTION_ID FROM DUAL";
    internal const string AllocateSql = "SELECT DBMS_TRANSACTION.LOCAL_TRANSACTION_ID(TRUE) FROM DUAL";

    static OracleConnection Ora(DbConnection c) => c as OracleConnection ?? throw new ArgumentException("Not an Oracle connection.", nameof(c));

    public async Task BeginAsync(DbConnection connection, CancellationToken ct)
    {
        var c = Ora(connection);
        ReadOnly.Remove(c);
        c.AutoCommit = false;
        try { await ScalarAsync(c, AllocateSql, ct).ConfigureAwait(false); }
        catch
        {
            // Nothing begun: back to autocommit (a transaction already holding changes is left as it was, for the state read).
            c.AutoCommit = true;
            throw;
        }
    }

    /// <summary>SET TRANSACTION READ ONLY must be a transaction's first statement: when one already holds changes nothing is started (false).</summary>
    public async Task<bool> BeginReadOnlyAsync(DbConnection connection, CancellationToken ct)
    {
        var c = Ora(connection);
        if (await ScalarAsync(c, IdSql, ct).ConfigureAwait(false) != null) return false;
        c.AutoCommit = false;
        try
        {
            await RunAsync(c, "SET TRANSACTION READ ONLY", ct).ConfigureAwait(false);
            return true;
        }
        catch
        {
            c.AutoCommit = true;
            throw;
        }
    }

    /// <summary>
    /// COMMIT by statement (cancellable, unlike the driver's transaction object). Read first: the server accepts a COMMIT with
    /// nothing open, which must never be reported as committed.
    /// </summary>
    public async Task CommitAsync(DbConnection connection, CancellationToken ct)
    {
        var c = Ora(connection);
        // Unknown (a cancelled probe, null): the COMMIT goes ahead; it ends whichever read-only transaction is open.
        if (await ScalarAsync(c, IdSql, ct).ConfigureAwait(false) == null && await ReadOnlyStillOpenAsync(c, ct).ConfigureAwait(false) == false)
        {
            Forget(c);
            throw new NoTransactionOpenException("No transaction was open on this connection, so nothing was committed.");
        }
        await RunAsync(c, "COMMIT", ct).ConfigureAwait(false);
        c.AutoCommit = true;
    }

    public async Task RollbackAsync(DbConnection connection, CancellationToken ct)
    {
        var c = Ora(connection);
        await RunAsync(c, "ROLLBACK", ct).ConfigureAwait(false);
        c.AutoCommit = true;
    }

    public Task SavepointAsync(DbConnection connection, string name, CancellationToken ct) => RunAsync(Ora(connection), $"SAVEPOINT {Checked(name)}", ct);
    public Task RollbackToSavepointAsync(DbConnection connection, string name, CancellationToken ct) => RunAsync(Ora(connection), $"ROLLBACK TO SAVEPOINT {Checked(name)}", ct);

    /// <summary>Oracle has no RELEASE SAVEPOINT: a savepoint ends with its transaction.</summary>
    public Task ReleaseSavepointAsync(DbConnection connection, string name, CancellationToken ct)
    {
        Checked(name);
        return Task.CompletedTask;
    }

    /// <summary>
    /// Open while the server holds a transaction id for the session. Without one, an explicit transaction a statement ended
    /// returns the connection to autocommit. A read-only transaction Querithm began is asked of the server too
    /// (<see cref="ReadOnlyStillOpenAsync"/>): Oracle 23ai gives it an id, older releases may not (it allocates no undo),
    /// and a typed COMMIT, ROLLBACK or DDL ends it either way.
    /// </summary>
    public async Task<TxState> StateAsync(DbConnection connection, CancellationToken ct)
    {
        var c = Ora(connection);
        if (await ScalarAsync(c, IdSql, ct).ConfigureAwait(false) != null)
        {
            // Changes held with autocommit on happen only through a path that bypassed it (a distributed statement, a
            // driver-side failure): adopted as open, so Core pins the connection and the user ends it.
            return TxState.Open;
        }
        switch (await ReadOnlyStillOpenAsync(c, ct).ConfigureAwait(false))
        {
            case true: return TxState.Open;
            case null: return TxState.Unknown; // a cancel during the probe: kept pinned, the user ends it (nothing rolled back blindly)
        }
        Forget(c);
        return TxState.None;
    }

    /// <summary>Autocommit off after a read-only transaction Querithm began (BeginAsync always allocates an id and forgets it).</summary>
    static bool ReadOnlyBegun(OracleConnection c) => !c.AutoCommit && ReadOnly.TryGetValue(c, out _);

    /// <summary>
    /// Whether the read-only transaction Querithm began is still open on the server, for when the session holds no
    /// transaction id. SET TRANSACTION must be a transaction's first statement: the server refuses it (ORA-01453) while
    /// one is open, and the refusal leaves that transaction as it was. Accepted, it began a new read-only transaction
    /// because a typed COMMIT, ROLLBACK or DDL had ended Querithm's; that probe is rolled back at once (it holds nothing).
    /// </summary>
    /// <returns>True (open), false (none), or null when a cancel during the probe left it unknown (see <see cref="ReadOnlyProbeAsync"/>).</returns>
    internal static async Task<bool?> ReadOnlyStillOpenAsync(OracleConnection c, CancellationToken ct, Action? accepted = null)
    {
        if (!ReadOnlyBegun(c)) return false;
        return await ReadOnlyProbeAsync((sql, t) => ExecuteAsync(c, sql, t), ex => (ex as OracleException)?.Number, ct, accepted).ConfigureAwait(false);
    }

    /// <summary>
    /// The probe itself (<see cref="ReadOnlyStillOpenAsync"/>), over <paramref name="execute"/> so a fake can drive it;
    /// <paramref name="oraNumber"/> reads an error's ORA- number.
    /// <para>
    /// A cancel while SET TRANSACTION runs leaves it unknown whether the server accepted it (a probe transaction is open) or
    /// not (the user's read-only transaction is, or none). A ROLLBACK then could end the user's own transaction, so it is not
    /// sent blindly: the probe is asked again under the cleanup bound. Accepted, nothing was open (the cancelled one never
    /// began a transaction): that new probe is rolled back and the answer is false. Refused (ORA-01453), a read-only
    /// transaction is open but it cannot be told whose: both would be read-only, and before 23ai such a transaction has
    /// no id and allocates no undo, so neither LOCAL_TRANSACTION_ID nor V$TRANSACTION tells them apart; the answer is null — the state is Unknown and the user ends it.
    /// </para>
    /// </summary>
    internal static async Task<bool?> ReadOnlyProbeAsync(Func<string, CancellationToken, Task> execute, Func<Exception, int?> oraNumber, CancellationToken ct, Action? accepted = null)
    {
        try { await execute("SET TRANSACTION READ ONLY", ct).ConfigureAwait(false); }
        catch (Exception ex) when (oraNumber(ex) == SetTransactionNotFirst) { return true; }
        catch (Exception ex) when (ct.IsCancellationRequested && (ex is OperationCanceledException || oraNumber(ex) == UserRequestedCancel))
        {
            using var again = Cleanup.Start();
            try { await execute("SET TRANSACTION READ ONLY", again.Token).ConfigureAwait(false); }
            catch (Exception ex2) when (oraNumber(ex2) == SetTransactionNotFirst) { return null; }
            catch (Exception ex2) when (ex2 is OperationCanceledException || oraNumber(ex2) is not null) { return null; } // not re-read: unknown
            await execute("ROLLBACK", again.Token).ConfigureAwait(false); // ends only this second probe: nothing else was open
            return false;
        }
        accepted?.Invoke(); // tests: the caller's token fires here
        // The probe's own transaction is ended whatever the caller's token does now: left open, it would keep the tab read-only
        // (ORA-01456 on its next write) while the state read reports Unknown (QA 2026-12-09). Bounded by the cleanup limit.
        using var cleanup = Cleanup.Start();
        await execute("ROLLBACK", cleanup.Token).ConfigureAwait(false);
        return false;
    }

    /// <summary>ORA-01013: user requested cancel of current operation (ODP.NET's cancel).</summary>
    internal const int UserRequestedCancel = 1013;

    /// <summary>ORA-01453: SET TRANSACTION must be first statement of transaction.</summary>
    internal const int SetTransactionNotFirst = 1453;

    /// <summary>No transaction of Querithm's is open any more: back to autocommit, the read-only mark dropped.</summary>
    static void Forget(OracleConnection c)
    {
        ReadOnly.Remove(c);
        c.AutoCommit = true;
    }

    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<OracleConnection, object> ReadOnly = new();

    static string Checked(string name) =>
        name.Length is > 0 and <= 30 && name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_') && char.IsAsciiLetter(name[0])
            ? name : throw new ArgumentException("Invalid savepoint name.", nameof(name));

    static async Task RunAsync(OracleConnection c, string sql, CancellationToken ct)
    {
        await ExecuteAsync(c, sql, ct).ConfigureAwait(false);
        if (sql == "SET TRANSACTION READ ONLY") ReadOnly.AddOrUpdate(c, true);
        else if (sql is "COMMIT" or "ROLLBACK") ReadOnly.Remove(c);
    }

    static async Task ExecuteAsync(OracleConnection c, string sql, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    static async Task<object?> ScalarAsync(OracleConnection c, string sql, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        var v = await cmd.ExecuteScalarAsync(ct).ConfigureAwait(false);
        return v is DBNull ? null : v;
    }
}
