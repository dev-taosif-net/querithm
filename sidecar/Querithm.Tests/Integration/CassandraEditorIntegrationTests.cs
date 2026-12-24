using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Cassandra;
using Querithm.Intelligence.Catalog;
using Querithm.Providers.Cassandra;
using static Querithm.Tests.CassandraConnectionTests;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D8 S6: what the editor says about CQL, held against the fixture's two servers. The bundled functions are called on
/// each, what the live checks mark is refused by it and what they leave alone is not, and it takes the statements the completion
/// benchmark types. Everything is asked in a keyspace of the test's own, whose tables stay empty; PREPARE runs nothing.
/// </summary>
public sealed class CassandraEditorIntegrationTests
{
    public static TheoryData<string> Servers => TestCassandra.Servers;

    static async Task WithKeyspaceAsync(string version, string[] ddl, Func<CassandraConnection, string, Task> test)
    {
        await using var c = (CassandraConnection)await new CassandraProvider().OpenAsync(await TestCassandra.ProfileAsync(version, null), TestCassandra.Password(), null, null, Bound());
        var keyspace = "qcas_ed_" + Guid.NewGuid().ToString("N")[..12];
        await ReadAsync(Command(c, $"CREATE KEYSPACE {keyspace} WITH replication = {{'class': 'SimpleStrategy', 'replication_factor': 1}}"));
        try
        {
            await c.ChangeDatabaseAsync(keyspace, Bound());
            foreach (var statement in ddl) await ReadAsync(Command(c, statement));
            await test(c, keyspace);
        }
        finally
        {
            await using var cleanup = (CassandraConnection)await new CassandraProvider().OpenAsync(await TestCassandra.ProfileAsync(version, null), TestCassandra.Password(), null, null, Bound());
            await ReadAsync(Command(cleanup, $"DROP KEYSPACE {keyspace}"));
        }
    }

    /// <summary>What the server says against a statement, without running it; null when it takes it.</summary>
    static async Task<CassandraServerException?> RefusalAsync(CassandraConnection c, string cql)
    {
        try { await Command(c, cql).PrepareAsync(cql, Bound()); return null; }
        catch (CassandraServerException e) { return e; }
    }

    // ---------------------------------------------------------------- the bundled functions

    static readonly string[] Native = ["ascii", "bigint", "blob", "boolean", "date", "decimal", "double", "duration", "float", "inet", "int", "smallint", "text", "time", "timestamp", "timeuuid", "tinyint", "uuid", "varint"];

    /// <summary>An argument for a parameter as the bundled file words it.</summary>
    static string Argument(string parameter) => parameter switch
    {
        "*" or "1" => parameter,
        "varchar" => "c_text",
        "counter" => "c_counter",
        "column" or "value" => "c_int",
        "replacement" => "0",
        "value AS native type" => "c_int AS text",
        "collection or UDT column" or "map, set or list" or "any other type" => "c_list",
        "set<T> or list<T>" or "set<T> or list<T>, T numeric" => "c_set",
        "map<K, V>" => "c_map",
        "vector<float, n>" => "c_vector",
        "partition key columns…" => "id",
        "begin int" or "end int" => "1",
        "padding text" => "'*'",
        "algorithm text" => "'SHA-512'",
        "start date" or "start timestamp" => "'2026-01-01'",
        _ when Native.Contains(parameter) => "c_" + parameter,
        _ => throw new ArgumentOutOfRangeException(nameof(parameter), parameter, "a parameter this test has no argument for"),
    };

    static string Call(SnapObject f)
    {
        var parameters = (f.Params ?? []).Select(p => p.Name).ToArray();
        // The time to round down to is written, not read from a column.
        var call = $"{f.Name}({string.Join(", ", parameters.Select(p => f.Name == "floor" && p == "duration" ? parameters[0] == "date" ? "1d" : "1h" : Argument(p)))})";
        return f.Name.ToLowerInvariant() is "fromjson" or "from_json" ? $"INSERT INTO every (id, c_int) VALUES (1, {f.Name}('1'))"
            : $"SELECT {call} FROM {(parameters.Contains("counter") ? "tally" : "every")} WHERE id = 1";
    }

    /// <summary>
    /// Each overload of the bundled list, on a server that has it by the list and on one that has not: the version the list
    /// gives is right when the first takes the call and the second refuses it. The result's type is the one the list names.
    /// </summary>
    [IntegrationTheory, MemberData(nameof(Servers))]
    public async Task The_bundled_functions_are_the_servers(string version)
    {
        string[] ddl =
        [
            $"CREATE TABLE every (id int PRIMARY KEY, {string.Join(", ", Native.Select(t => $"c_{t} {t}"))}, c_list list<int>, c_set set<int>, c_map map<text, int>{(version == "5.0" ? ", c_vector vector<float, 3>" : "")})",
            "CREATE TABLE tally (id int PRIMARY KEY, c_counter counter)",
        ];
        await WithKeyspaceAsync(version, ddl, async (c, _) =>
        {
            static string Key(SnapObject f) => $"{f.Name}({string.Join(", ", (f.Params ?? []).Select(p => p.Name))})";
            var here = CqlBuiltins.For(version).Select(Key).ToHashSet(StringComparer.Ordinal);
            var all = SystemCatalog.For("cassandra")!.Routines;
            Assert.True(all.Count > 200 && here.Count > 100 && here.Count < all.Count, $"{all.Count} overloads, {here.Count} here");
            var wrong = new List<string>();
            foreach (var f in all)
            {
                var (cql, known) = (Call(f), here.Contains(Key(f)));
                var refusal = await RefusalAsync(c, cql);
                if (known != (refusal == null)) { wrong.Add($"{cql}: {(known ? "the list has it, the server says: " + refusal!.Message : "the list leaves it out, the server takes it")}"); continue; }
                if (!known || !cql.StartsWith("SELECT", StringComparison.Ordinal)) continue;
                await using var reader = await Command(c, cql).ExecuteReaderAsync(Bound());
                var (given, named) = (reader.GetDataTypeName(0), f.ReturnType == "varchar" ? "text" : f.ReturnType!);
                if ((Native.Contains(named) || named == "counter" || named.StartsWith("list<", StringComparison.Ordinal) && !named.Contains('V')) && given != named) wrong.Add($"{cql}: the list says {named}, the server gives {given}");
            }
            Assert.True(wrong.Count == 0, string.Join("\n", wrong));
        });
    }

    // ---------------------------------------------------------------- the live checks

    static readonly string[] Shop =
    [
        "CREATE TYPE address (street text, city text)",
        "CREATE TABLE readings (sensor int, \"Day\" date, taken_at timestamp, seq int, site text STATIC, value double, tags set<text>, labels map<text, text>, place address, PRIMARY KEY ((sensor, \"Day\"), taken_at, seq))",
        "CREATE TABLE indexed (sensor int, \"Day\" date, taken_at timestamp, value double, tags set<text>, PRIMARY KEY ((sensor, \"Day\"), taken_at))",
        "CREATE INDEX by_tag ON indexed (tags)",
        "CREATE TABLE \"Orders\" (\"Id\" int PRIMARY KEY, total decimal)",
        "CREATE MATERIALIZED VIEW readings_by_sensor AS SELECT sensor, \"Day\", taken_at, seq, value FROM readings WHERE sensor IS NOT NULL AND \"Day\" IS NOT NULL AND taken_at IS NOT NULL AND seq IS NOT NULL PRIMARY KEY (sensor, \"Day\", taken_at, seq)",
    ];

    /// <summary>
    /// The checks read the schema the sidecar's own catalog queries give, and every statement they mark is one the server
    /// refuses. The second half is what they say nothing about although it looks alike, and the server takes it.
    /// </summary>
    [IntegrationTheory, MemberData(nameof(Servers))]
    public async Task What_the_live_checks_mark_is_what_the_server_refuses(string version)
    {
        const string key = "sensor = 1 AND \"Day\" = '2026-01-01'";
        (string Cql, string Code)[] marked =
        [
            ("SELECT * FROM readngs", CheckCodes.UnknownTable), ("SELECT * FROM Orders", CheckCodes.UnknownTable), ("SELECT * FROM address", CheckCodes.UnknownTable),
            ("INSERT INTO nothere (a) VALUES (1)", CheckCodes.UnknownTable), ("TRUNCATE nothere", CheckCodes.UnknownTable),
            ("SELECT vale FROM readings", CheckCodes.UnknownColumn), ("SELECT \"day\" FROM readings", CheckCodes.UnknownColumn), ("SELECT max(vale) FROM readings", CheckCodes.UnknownColumn),
            ($"SELECT * FROM readings WHERE {key} AND vale = 1", CheckCodes.UnknownColumn), ("SELECT * FROM readings WHERE token(sensr, \"Day\") > 1", CheckCodes.UnknownColumn),
            ("INSERT INTO readings (sensor, dy) VALUES (1, 2)", CheckCodes.UnknownColumn), ($"UPDATE readings SET vlue = 1 WHERE {key} AND taken_at = 1 AND seq = 1", CheckCodes.UnknownColumn),
            ($"UPDATE readings SET value = 1 WHERE {key} AND taken_at = 1 AND seq = 1 IF vlue = 2", CheckCodes.UnknownColumn), ($"DELETE vlue FROM readings WHERE {key} AND taken_at = 1 AND seq = 1", CheckCodes.UnknownColumn),
            ($"SELECT * FROM readings WHERE {key} ORDER BY tkn", CheckCodes.UnknownColumn), ("SELECT sensor FROM readings GROUP BY sensr", CheckCodes.UnknownColumn),

            ("SELECT * FROM readings WHERE sensor = 1", CheckCodes.PartialPartitionKey), ("SELECT * FROM readings WHERE value > 5", CheckCodes.PartialPartitionKey),
            ("SELECT * FROM readings WHERE value = 5", CheckCodes.PartialPartitionKey), ("SELECT * FROM readings WHERE site = 'x'", CheckCodes.PartialPartitionKey),
            ("SELECT * FROM readings WHERE taken_at > 5 AND \"Day\" = '2026-01-01' LIMIT 5", CheckCodes.PartialPartitionKey), ("SELECT * FROM readings WHERE tags CONTAINS 'x'", CheckCodes.PartialPartitionKey),
            ("SELECT * FROM readings_by_sensor WHERE seq = 1", CheckCodes.PartialPartitionKey), ("SELECT * FROM \"Orders\" WHERE total = 1", CheckCodes.PartialPartitionKey),
            ("UPDATE readings SET value = 1 WHERE sensor = 1", CheckCodes.PartialPartitionKey), ("DELETE FROM readings WHERE \"Day\" = '2026-01-01'", CheckCodes.PartialPartitionKey),
            // No index helps a write.
            ("DELETE FROM indexed WHERE sensor = 1", CheckCodes.PartialPartitionKey), ("DELETE FROM indexed WHERE tags CONTAINS 'x'", CheckCodes.PartialPartitionKey),
            ("UPDATE indexed SET value = 1 WHERE sensor = 1 AND taken_at = 1", CheckCodes.PartialPartitionKey),

            ($"SELECT * FROM readings WHERE {key} ORDER BY value", CheckCodes.OrderByColumn), ($"SELECT * FROM readings WHERE {key} ORDER BY sensor DESC", CheckCodes.OrderByColumn),
            ($"SELECT * FROM readings WHERE {key} ORDER BY taken_at, site", CheckCodes.OrderByColumn), ("SELECT * FROM \"Orders\" WHERE \"Id\" = 1 ORDER BY total", CheckCodes.OrderByColumn),

            ($"UPDATE readings SET \"Day\" = '2026-01-02' WHERE {key} AND taken_at = 1 AND seq = 1", CheckCodes.KeyColumnSet), ($"UPDATE readings SET value = 1, seq = 2 WHERE {key} AND taken_at = 1 AND seq = 1", CheckCodes.KeyColumnSet),
        ];
        string[] taken =
        [
            "SELECT * FROM readings", $"SELECT * FROM readings WHERE {key}", "SELECT * FROM readings WHERE sensor IN (1, 2) AND \"Day\" IN ('2026-01-01') AND taken_at > 1 AND taken_at <= 5",
            $"SELECT * FROM readings WHERE {key} AND (taken_at, seq) > (1, 1)", "SELECT * FROM readings WHERE value > 1 ALLOW FILTERING", "SELECT * FROM readings WHERE value > 1 LIMIT 5 ALLOW FILTERING",
            "SELECT * FROM readings WHERE token(sensor, \"Day\") > token(1, '2026-01-01')", "SELECT * FROM indexed WHERE tags CONTAINS 'x'", "SELECT * FROM \"Orders\" WHERE \"Id\" = 1",
            "SELECT SENSOR, Value FROM READINGS WHERE Sensor = ? AND \"Day\" = ?", "SELECT place.city, tags FROM readings", "SELECT labels['a'] FROM readings",
            "SELECT count(*), count(1), ttl(value), writetime(value), cast(value AS int), now() FROM readings", "SELECT value AS v, max(value) AS top FROM readings", "SELECT JSON (int)5 AS n, value FROM readings", "SELECT JSON (map<text, int>){'a': 1} FROM readings", "SELECT JSON value FROM readings", "SELECT JSON DISTINCT sensor, \"Day\" FROM readings", "SELECT (int)5 FROM readings", "SELECT (map<text, int>){'a': 1} FROM readings",
            "SELECT DISTINCT sensor, \"Day\" FROM readings", $"SELECT * FROM readings WHERE {key} ORDER BY taken_at", $"SELECT * FROM readings WHERE {key} ORDER BY taken_at DESC, seq DESC",
            "SELECT * FROM readings_by_sensor WHERE sensor = 1",
            "INSERT INTO readings (sensor, \"Day\", taken_at, seq, place, labels) VALUES (1, '2026-01-01', 1, 1, {street: 'a', city: 'b'}, {'k': 'v'})", "INSERT INTO readings JSON ?",
            $"UPDATE readings SET labels['a'] = 'b', place.city = 'x', tags = tags + {{'x'}} WHERE {key} AND taken_at = 1 AND seq = 1", $"UPDATE readings SET value = 1 WHERE {key} AND taken_at = 1 AND seq = 1 IF EXISTS",
            $"UPDATE readings SET value = 1 WHERE {key} AND taken_at = 1 AND seq = 1 IF place.city = 'x' AND labels['a'] = 'b' AND value != null", $"UPDATE readings SET site = 'x' WHERE {key}",
            $"DELETE labels['a'], place.city FROM readings WHERE {key} AND taken_at = 1 AND seq = 1", $"DELETE FROM readings WHERE {key}", $"DELETE FROM readings WHERE {key} AND taken_at > 5",
            $"BEGIN BATCH UPDATE readings SET value = 1 WHERE {key} AND taken_at = 1 AND seq = 1; DELETE FROM \"Orders\" WHERE \"Id\" = 1; APPLY BATCH",
            // 5.0 filters a virtual table without being asked, 4.1 wants ALLOW FILTERING: nothing is said on either.
            "SELECT * FROM system_views.settings WHERE name = 'x'",
        ];
        await WithKeyspaceAsync(version, Shop, async (c, keyspace) =>
        {
            await using var h = new TestCassandra.Host();
            var sid = await h.OpenAsync(await TestCassandra.ProfileAsync(version, keyspace));
            var profile = h.Services.Sessions.All.Single(s => s.Id == sid).Profile.Id;
            await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = profile, Database = keyspace, Full = true });
            await h.Services.Metadata.WaitAsync(profile, keyspace);
            var snapshot = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = profile, Database = keyspace });
            Assert.Equal((null, SnapshotStatus.Fresh), (snapshot.Error, snapshot.Status));
            var schema = new FakeSchema(snapshot, keyspace);

            var wrong = new List<string>();
            foreach (var (cql, code) in marked.Concat(taken.Select(t => (t, ""))))
            {
                var check = CqlChecks.Run(new CheckParams { DocId = "it", Text = cql + ";", Dialect = Dialect.Cql, ProfileId = "p", Database = keyspace }, schema, CancellationToken.None);
                var said = string.Join(",", check.Diagnostics.Select(d => d.Code).Distinct());
                if (!check.Ready || said != code) wrong.Add($"{cql}: the checks say '{said}', expected '{code}'");
                var refusal = await RefusalAsync(c, cql);
                if (refusal == null != (code.Length == 0)) wrong.Add($"{cql}: {(refusal == null ? "marked, and the server takes it" : "not marked here, and the server says: " + refusal.Message)}");
                else if (refusal != null && refusal.Code != CqlError.Invalid) wrong.Add($"{cql}: refused for something else: {refusal.Message}");
            }
            Assert.True(wrong.Count == 0, string.Join("\n", wrong));
        });
    }

    // ---------------------------------------------------------------- the benchmark's statements

    /// <summary>The tables the completion benchmark types against, made for real.</summary>
    static string[] CorpusTables(string keyspace)
    {
        var objects = BenchSchema.Load("cassandra").Snapshot.Objects;
        string Column(SnapColumn c) => $"{CqlKeywords.Name(c.Name)} {c.Type}{(c.KeyRole == KeyRole.Static ? " STATIC" : "")}";
        string Table(SnapObject t)
        {
            var columns = t.Columns!;
            string Key(KeyRole role) => string.Join(", ", columns.Where(c => c.KeyRole == role).OrderBy(c => c.KeyPosition).Select(c => CqlKeywords.Name(c.Name)));
            var (partition, clustering) = (Key(KeyRole.Partition), Key(KeyRole.Clustering));
            if (partition.Length == 0) partition = CqlKeywords.Name(columns[0].Name); // a view of the shop, which has no key in the file
            var descending = string.Join(", ", columns.Where(c => c.KeyRole == KeyRole.Clustering).OrderBy(c => c.KeyPosition).Select(c => $"{CqlKeywords.Name(c.Name)} {(c.KeyDescending == true ? "DESC" : "ASC")}"));
            return $"CREATE TABLE {keyspace}.{CqlKeywords.Name(t.Name)} ({string.Join(", ", columns.Select(Column))}, PRIMARY KEY (({partition}){(clustering.Length > 0 ? ", " + clustering : "")})){(clustering.Length > 0 ? $" WITH CLUSTERING ORDER BY ({descending})" : "")}";
        }
        return
        [
            .. objects.Where(o => o.Kind == ObjectKind.Type).Select(t => $"CREATE TYPE {t.Name} ({string.Join(", ", t.Columns!.Select(Column))})"),
            .. objects.Where(o => o.Kind is ObjectKind.Table or ObjectKind.View && o.Columns is { Length: > 0 }).Select(Table),
            "CREATE FUNCTION to_fahrenheit(celsius double) RETURNS NULL ON NULL INPUT RETURNS double LANGUAGE java AS 'return celsius * 9 / 5 + 32;'",
        ];
    }

    /// <summary>
    /// What the completion benchmark takes for right is right: 5.0 takes each statement of its corpus and of its hold-out
    /// set, against the tables of its schema file, but the one that calls a function 5.0 has removed.
    /// </summary>
    [IntegrationFact]
    public async Task The_server_takes_every_statement_the_completion_benchmark_types()
    {
        await WithKeyspaceAsync("5.0", [], async (c, keyspace) =>
        {
            foreach (var ddl in CorpusTables(keyspace)) await ReadAsync(Command(c, ddl));
            var removed = new List<string>();
            var (wrong, seen) = (new List<string>(), 0);
            foreach (var folder in new[] { "queries", "holdout" })
            {
                var text = (await File.ReadAllTextAsync(Path.Combine(BenchSchema.Folder, folder, "cassandra.sql"))).ReplaceLineEndings("\n").Replace("northstar", keyspace, StringComparison.Ordinal);
                // The hold-out file has a statement a paragraph, and most have no ';'.
                foreach (var paragraph in folder == "holdout" ? text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [text])
                    foreach (var part in CqlScript.Split(CqlTokenizer.Tokenize(paragraph)))
                    {
                        seen++;
                        var cql = paragraph[part.Code[0].Offset..(part.Code[^1].Offset + part.Code[^1].Length)];
                        if (await RefusalAsync(c, cql) is not { } refusal) continue;
                        // GRANT … TO analyst: who may do what is the server's, and this test makes no role there.
                        if (refusal.Message == "Role analyst doesn't exist") continue;
                        (refusal.Message == "Unknown function 'dateof'" ? removed : wrong).Add($"{folder}: {cql}\n    {refusal.Message}");
                    }
            }
            Assert.True(seen > 75, $"{seen} statements read");
            Assert.True(wrong.Count == 0, string.Join("\n", wrong));
            Assert.Single(removed);
            Assert.Contains("dateOf", SystemCatalog.For("cassandra")!.Routines.Select(f => f.Name).Except(CqlBuiltins.For("5.0").Select(f => f.Name)));
        });
    }
}
