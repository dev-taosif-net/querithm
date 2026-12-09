using Npgsql;

namespace Querithm.Providers.Postgres.CockroachDb;

/// <summary>
/// CockroachDB's transaction outcomes (Phase D6). A serializable transaction that conflicts with another fails with
/// <c>40001</c> (retry error): nothing it did is kept, and an open transaction must be rolled back before anything else
/// runs. A commit whose outcome the cluster could not learn (a node lost while it committed) fails with <c>40003</c>
/// ("result is ambiguous"): the changes may or may not be stored. Querithm never replays a user's statements after either
/// (§16 D6); only its own read-only catalog reads are retried, through <see cref="ReadAsync{T}"/>.
/// </summary>
public static class CockroachDbErrors
{
    public const string SerializationFailure = "40001";
    public const string AmbiguousResult = "40003";

    public const string RetryExplanation =
        "CockroachDB stopped this transaction because it conflicted with another one, so nothing it changed was kept (serialization failure, 40001). Querithm does not run it again for you: if a transaction of yours is open, roll it back, then run the statements again.";

    public const string AmbiguousExplanation =
        "CockroachDB could not tell whether this commit took effect (the result is ambiguous, 40003): the changes may or may not have been saved. Querithm does not run it again. Check the data before you run anything that would repeat the change.";

    /// <summary>The plain-English line that goes before the server's own text, or null for any other error.</summary>
    public static string? Explanation(Exception ex) => (ex as PostgresException)?.SqlState switch
    {
        SerializationFailure => RetryExplanation,
        AmbiguousResult => AmbiguousExplanation,
        _ => null,
    };

    /// <summary>How many times a safe app-owned read runs at most when the cluster asks for a retry.</summary>
    public const int MaxReadAttempts = 3;

    /// <summary>
    /// Runs a read-only catalog read of Querithm's own (metadata, row counts, the search path) again when CockroachDB asks
    /// for a retry (<c>40001</c>), at most <see cref="MaxReadAttempts"/> times with a short pause. Never used for anything
    /// that writes or that runs text the user wrote: a <c>40003</c>, a cancel or any other error ends it at once.
    /// </summary>
    public static async Task<T> ReadAsync<T>(Func<CancellationToken, Task<T>> read, CancellationToken ct, Func<int, TimeSpan>? pause = null)
    {
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await read(ct).ConfigureAwait(false);
            }
            catch (PostgresException ex) when (ex.SqlState == SerializationFailure && attempt < MaxReadAttempts && !ct.IsCancellationRequested)
            {
                await Task.Delay((pause ?? DefaultPause)(attempt), ct).ConfigureAwait(false);
            }
        }
    }

    static TimeSpan DefaultPause(int attempt) => TimeSpan.FromMilliseconds(25 * attempt * attempt);
}
