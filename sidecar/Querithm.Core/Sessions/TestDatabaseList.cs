using System.Data.Common;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Core.Sessions;

/// <summary>
/// profile.test's list of databases for the profile editor's Database field: read on the connection the test opened,
/// within <see cref="Limit"/>. Reading it never fails the test; a list that cannot be read comes back as a note.
/// </summary>
public static class TestDatabaseList
{
    /// <summary>The most names sent to the editor; a server with more says so in the note.</summary>
    public const int MaxListed = 1000;
    /// <summary>The longest the list may take after the test connected (the test's own deadline also ends it).</summary>
    public static readonly TimeSpan Limit = TimeSpan.FromSeconds(5);
    /// <summary>The longest state text kept (SQL Server's state_desc is at most 60).</summary>
    const int MaxStateLength = 60;

    public sealed record Result(DatabaseInfo[]? Databases, string? Note);

    /// <summary>How long a cancelled read may take to stop before the test's connection is closed under it (see <see cref="ReadAsync"/>).</summary>
    public static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(5);

    /// <param name="within">The time the list may take; <see cref="Limit"/> unless a test shortens it.</param>
    /// <param name="grace">How long a cancelled read may take to stop; <see cref="StopGrace"/> unless a test shortens it.</param>
    public static async Task<Result> ReadAsync(IDbProvider provider, DbConnection connection, CancellationToken ct, TimeSpan? within = null, TimeSpan? grace = null)
    {
        // One database per connection (Oracle's service, a SQLite or DuckDB file): there is nothing to choose from.
        if (provider.FeatureRefusal(Feature.ChangeDatabase) is { } refused) return new(null, refused);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(within ?? Limit);
        DatabaseInfo[] all;
        try
        {
            // Where closing aborts the command (SQL Server, whose driver waits for the server to acknowledge a cancel for
            // good), a read still running a grace after the limit has the test's own connection closed under it, so the
            // test always answers (§7 step 4). The connection is the test's alone and is disposed right after.
            using var stuck = CloseIfStuck(provider, connection, limit.Token, grace ?? StopGrace);
            all = await provider.ListDatabasesAsync(connection, limit.Token).ConfigureAwait(false);
        }
        // Any failure once the limit or the test's deadline fired is that timeout (SqlClient reports its cancel as a
        // SqlException "Operation cancelled by user", not as OperationCanceledException).
        catch (Exception) when (limit.IsCancellationRequested)
        {
            return new(null, "The server took too long to list its databases. Type the database name instead.");
        }
        catch (Exception ex)
        {
            var why = provider.TranslateException(ex).FirstOrDefault()?.Message ?? ex.Message;
            why = Logging.LogScrubber.Scrub(why).Trim();
            return new(null, why.Length == 0 ? "The databases could not be listed. Type the database name instead." : $"The databases could not be listed: {why}");
        }
        return Shape(all);
    }

    static IDisposable? CloseIfStuck(IDbProvider provider, DbConnection connection, CancellationToken token, TimeSpan grace)
    {
        if (!provider.CloseAbortsCommand) return null;
        var finished = new CancellationTokenSource();
        var registration = token.Register(() => _ = Task.Delay(grace, finished.Token).ContinueWith(t =>
        {
            if (t.IsCanceled) return;
            try { connection.Close(); } catch { /* the read fails either way */ }
        }, TaskScheduler.Default));
        return new Stopper(registration, finished);
    }

    sealed class Stopper(CancellationTokenRegistration registration, CancellationTokenSource finished) : IDisposable
    {
        public void Dispose()
        {
            registration.Dispose();
            finished.Cancel();
            finished.Dispose();
        }
    }

    /// <summary>
    /// The names the editor may offer, in the provider's order (the user's databases first): server-returned text is
    /// untrusted, so a name profile.save would refuse is left out, as are repeats, and at most <see cref="MaxListed"/> are kept.
    /// </summary>
    public static Result Shape(IReadOnlyList<DatabaseInfo>? all)
    {
        if (all == null) return new([], null);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var kept = new List<DatabaseInfo>();
        var total = 0;
        foreach (var d in all)
        {
            if (d?.Name is not { } name || string.IsNullOrWhiteSpace(name) || ProfileRules.Text(name, "databaseDefault", "database name") != null || !seen.Add(name)) continue;
            total++;
            if (kept.Count >= MaxListed) continue;
            var state = d.State is { } s && s.Length <= MaxStateLength && ProfileRules.CleanText(s, visible: true) ? s : null;
            kept.Add(new DatabaseInfo { Name = name, IsSystem = d.IsSystem, State = state });
        }
        return new([.. kept], total > kept.Count ? $"Showing the first {kept.Count} of {total} databases. Type a name to use another one." : null);
    }
}
