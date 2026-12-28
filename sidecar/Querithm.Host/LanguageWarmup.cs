using System.Collections.Concurrent;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Metadata;

namespace Querithm.Host;

/// <summary>
/// JIT warm-up of an engine's parser and completion paths, off the RPC thread, the first time a session of that engine
/// opens (§16 "Startup warm-up"; startup stays lazy, §15 rule 9; session.open still dials nothing, §6). Memory audit
/// 2026-11-27 H3: the first session of any engine warmed all of them (ScriptDom's T-SQL parser even for a SQLite-only
/// user), and the warm-up document stayed in every engine's caches.
/// </summary>
internal sealed class LanguageWarmup(ISchemaSource schema)
{
    /// <summary>The warm-up's own document id: forgotten once the warm-up ends.</summary>
    public const string DocId = "__warmup";

    const string Sql = "WITH c AS (SELECT a.x FROM dbo.t a WHERE a.y = 1) SELECT c.x FROM c JOIN dbo.u u ON u.x = c.x;";

    /// <summary>The same for CQL, which has neither CTEs nor joins: its reader would stop at the first word.</summary>
    const string Cql = "SELECT a, b FROM ks.t WHERE a = 1 AND b = 2;";

    /// <summary>
    /// The warm-up's text for a dialect, and where in it completion is asked: at a column. One of commands
    /// (<see cref="EngineTraits.CommandLines"/>) gets an empty script until it has a text of its own: SQL would warm its refusals.
    /// </summary>
    internal static (string Text, int Offset) TextFor(Dialect dialect, bool commandLines = false) =>
        commandLines ? ("", 0) : dialect == Dialect.Cql ? (Cql, 10) : (Sql, 40);

    readonly ConcurrentDictionary<Engine, Task> _started = new();

    /// <summary>The engines warmed or warming (tests).</summary>
    internal IReadOnlyCollection<Engine> Started => [.. _started.Keys];

    /// <summary>Warms <paramref name="provider"/>'s engine once; later calls for the same engine return the same task.</summary>
    public Task Request(IDbProvider provider)
    {
        if (_started.TryGetValue(provider.Engine, out var running)) return running;
        // Lazy: only the winner of a race starts the work.
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_started.TryAdd(provider.Engine, gate.Task)) return _started[provider.Engine];
        _ = Task.Run(() =>
        {
            // A deadline per engine (A#8): one shared by all, a slow first one (ScriptDom's JIT) left the others an expired token.
            using var warmup = new CancellationTokenSource(LanguageService.Tier2Deadline);
            try
            {
                // Phase 1 item 6: the engine's bundled catalog (Oracle's: about 130 ms to read), so a first completion does not pay it.
                Querithm.Intelligence.Catalog.SystemCatalog.For(CatalogKey(provider.Engine));
                var (text, offset) = TextFor(provider.Dialect, provider.Traits.CommandLines);
                provider.Language.Classify(text);
                provider.Language.Complete(new CompleteParams { DocId = DocId, Text = text, Offset = offset }, schema, warmup.Token);
            }
            catch { /* warm-up only */ }
            finally
            {
                try { provider.Language.Forget(DocId); } catch { /* warm-up only */ }
                gate.TrySetResult();
            }
        });
        return gate.Task;
    }

    /// <summary>The bundled catalog's name for an engine (Data/&lt;name&gt;.json).</summary>
    internal static string CatalogKey(Engine engine) => engine switch
    {
        Engine.Mssql => "mssql", Engine.Pg => "pg", Engine.MySql => "mysql", Engine.Oracle => "oracle", Engine.Sqlite => "sqlite", Engine.DuckDb => "duckdb", Engine.ClickHouse => "clickhouse",
        Engine.TiDb => "mysql", // Phase D7: MySQL's dialect and built-ins
        Engine.CockroachDb => "pg", // Phase D6: PostgreSQL's built-in catalog (pg_catalog functions and types CockroachDB also has)
        _ => engine.ToString().ToLowerInvariant(),
    };
}
