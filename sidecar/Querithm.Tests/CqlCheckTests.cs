using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Cassandra;
using Querithm.Intelligence.Checks;

namespace Querithm.Tests;

/// <summary>
/// Phase D8, S6: the live checks of CQL. What they say was tried on 4.1 and 5.0 (<c>CassandraEditorIntegrationTests</c>); most tests
/// here are about what they must not say, because a wrong warning is worse than none.
/// </summary>
public class CqlCheckTests
{
    static SnapColumn Column(string name, string type, KeyRole? role = null, int? place = null) =>
        new() { Name = name, Type = type, KeyRole = role, KeyPosition = place, KeyDescending = role == KeyRole.Clustering ? true : null, Pk = role is KeyRole.Partition or KeyRole.Clustering, Nullable = role is not (KeyRole.Partition or KeyRole.Clustering) };

    static SnapObject Table(string keyspace, string name, params SnapColumn[] columns) => new()
    {
        Id = StringComparer.Ordinal.GetHashCode(keyspace + "." + name), Schema = keyspace, Name = name, Kind = ObjectKind.Table, Columns = [.. columns.Select((c, i) => c with { Ordinal = i + 1 })],
        Indexes = [new IndexInfo { Name = "PRIMARY KEY", IsPrimary = true, IsUnique = true, Columns = [.. columns.Where(c => c.Pk).Select(c => c.Name)] }],
    };

    static SnapObject Readings(string name = "readings") => Table("shop", name,
        Column("sensor", "uuid", KeyRole.Partition, 1), Column("Day", "date", KeyRole.Partition, 2), Column("taken_at", "timestamp", KeyRole.Clustering, 1), Column("seq", "int", KeyRole.Clustering, 2),
        Column("site", "text", KeyRole.Static), Column("value", "double"), Column("tags", "set<text>"), Column("labels", "map<text, text>"), Column("place", "frozen<address>"), Column("shape", "vector<float, 3>"));

    internal static SchemaSnapshot Shop() => new()
    {
        ProfileId = "p1", Database = "shop", Status = SnapshotStatus.Fresh, Fks = [], ServerVersion = "5.0.9",
        Objects =
        [
            Readings(),
            Readings("indexed") with { Indexes = [new IndexInfo { Name = "by_tag", Columns = ["values(tags)"] }] },
            Table("shop", "Orders", Column("Id", "int", KeyRole.Partition, 1), Column("total", "decimal")),
            Table("shop", "readings_by_site", Column("site", "text", KeyRole.Partition, 1), Column("sensor", "uuid", KeyRole.Clustering, 1), Column("value", "double")) with { Kind = ObjectKind.View, Note = "materialized view of readings" },
            // Read before key roles were kept.
            Table("shop", "legacy", Column("id", "int") with { Pk = true }, Column("at", "timestamp") with { Pk = true }, Column("note", "text")),
            Table("shop", "clients", Column("address", "inet", KeyRole.Partition, 1), Column("port", "int", KeyRole.Clustering, 1), Column("driver", "text")) with { Note = CqlTables.VirtualNote },
            Table("shop", "unread") with { Columns = null },
            new SnapObject { Id = 99, Schema = "shop", Name = "address", Kind = ObjectKind.Type, Columns = [new SnapColumn { Name = "city", Type = "text" }] },
        ],
    };

    static SchemaSnapshot Logs() => new()
    {
        ProfileId = "p1", Database = "logs", Status = SnapshotStatus.Fresh, Fks = [], ServerVersion = "5.0.9",
        Objects = [Table("logs", "events", Column("day", "date", KeyRole.Partition, 1), Column("at", "timestamp", KeyRole.Clustering, 1), Column("text", "text"))],
    };

    static SchemaSnapshot Views() => new()
    {
        ProfileId = "p1", Database = "system_views", Status = SnapshotStatus.Fresh, Fks = [], ServerVersion = "5.0.9",
        Objects = [Table("system_views", "settings", Column("name", "text", KeyRole.Partition, 1), Column("value", "text"))],
    };

    sealed class Schemas(params SchemaSnapshot[] held) : ISchemaSource
    {
        public SchemaSnapshot? Get(string? profileId, string? database) => held.FirstOrDefault(s => s.Database == database);
        public IReadOnlyList<string> Databases(string? profileId) => [.. held.Select(s => s.Database)];
        public bool SessionMayDiffer => true; // a CQL session has no names of its own
    }

    internal static ISchemaSource Source() => new Schemas(Shop(), Logs(), Views());

    static CheckResult Check(string text, int? offset = null, string? database = "shop", string? docId = null, params SchemaSnapshot[] schemas) =>
        CqlChecks.Run(new CheckParams { DocId = docId ?? Guid.NewGuid().ToString(), ProfileId = "p1", Database = database, Text = text, Offset = offset }, new Schemas(schemas.Length > 0 ? schemas : [Shop(), Logs(), Views()]), default);

    /// <summary>Each warning as its code and the text it marks.</summary>
    static string Found(string text, params SchemaSnapshot[] schemas) => Show(text, Check(text, schemas: schemas));

    static string Show(string text, CheckResult result)
    {
        Assert.True(result.Ready);
        var lines = text.Split('\n');
        return string.Join("; ", result.Diagnostics.Select(d => { Assert.Equal(d.Line, d.EndLine); return $"{d.Code}: {lines[d.Line - 1][(d.Column - 1)..(d.EndColumn - 1)]}"; }));
    }

    // ---- what is said ----

    [Theory]
    [InlineData("SELECT * FROM readngs", "unknown-table: readngs")]
    [InlineData("SELECT * FROM shop.readngs", "unknown-table: readngs")]
    [InlineData("SELECT * FROM logs.evnts", "unknown-table: evnts")]
    [InlineData("INSERT INTO nothere (a) VALUES (1)", "unknown-table: nothere")]
    [InlineData("UPDATE nothere SET a = 1 WHERE b = 1", "unknown-table: nothere")]
    [InlineData("DELETE FROM nothere WHERE b = 1", "unknown-table: nothere")]
    [InlineData("TRUNCATE nothere", "unknown-table: nothere")]
    [InlineData("SELECT * FROM Orders", "unknown-table: Orders")] // folded: the table is "Orders"
    [InlineData("SELECT * FROM address", "unknown-table: address")] // a type
    [InlineData("SELECT vale FROM readings", "unknown-column: vale")]
    [InlineData("SELECT max(vale), \"day\" FROM readings", "unknown-column: vale; unknown-column: \"day\"")]
    [InlineData("SELECT txt FROM logs.events", "unknown-column: txt")]
    [InlineData("SELECT * FROM readings WHERE sensr = ? AND \"Day\" = ?", "unknown-column: sensr")]
    [InlineData("SELECT * FROM readings WHERE token(sensr, \"Day\") > 1", "unknown-column: sensr")]
    [InlineData("INSERT INTO readings (sensor, dy) VALUES (?, ?)", "unknown-column: dy")]
    [InlineData("UPDATE readings SET vlue = 1 WHERE sensor = ? AND \"Day\" = ?", "unknown-column: vlue")]
    [InlineData("UPDATE readings SET value = 1 WHERE sensor = ? AND \"Day\" = ? IF vlue = 2", "unknown-column: vlue")]
    [InlineData("DELETE vlue FROM readings WHERE sensor = ? AND \"Day\" = ?", "unknown-column: vlue")]
    [InlineData("SELECT * FROM readings WHERE sensor = ? AND \"Day\" = ? ORDER BY tkn", "unknown-column: tkn")]
    [InlineData("SELECT sensor FROM readings GROUP BY sensr", "unknown-column: sensr")]
    // The partition key is sensor and "Day".
    [InlineData("SELECT * FROM readings WHERE sensor = ?", "partial-partition-key: WHERE")]
    [InlineData("SELECT * FROM readings WHERE value > 5", "partial-partition-key: WHERE")]
    [InlineData("SELECT * FROM readings WHERE taken_at > 5 AND \"Day\" = ? LIMIT 5", "partial-partition-key: WHERE")]
    [InlineData("SELECT * FROM readings_by_site WHERE sensor = ?", "partial-partition-key: WHERE")]
    [InlineData("SELECT * FROM logs.events WHERE at > 1", "partial-partition-key: WHERE")]
    [InlineData("UPDATE readings SET value = 1 WHERE sensor = ?", "partial-partition-key: WHERE")]
    [InlineData("DELETE FROM indexed WHERE sensor = ?", "partial-partition-key: WHERE")] // no index helps a write
    [InlineData("SELECT * FROM readings WHERE sensor = ? AND \"Day\" = ? ORDER BY value", "order-by-column: value")]
    [InlineData("SELECT * FROM readings WHERE sensor = ? AND \"Day\" = ? ORDER BY sensor DESC", "order-by-column: sensor")]
    [InlineData("SELECT * FROM readings WHERE sensor = ? AND \"Day\" = ? ORDER BY taken_at, site", "order-by-column: site")]
    [InlineData("UPDATE readings SET \"Day\" = ? WHERE sensor = ? AND \"Day\" = ?", "key-column-set: \"Day\"")]
    [InlineData("UPDATE readings SET value = 1, seq = 2 WHERE sensor = ? AND \"Day\" = ?", "key-column-set: seq")]
    [InlineData("UPDATE legacy SET at = 1 WHERE id = 1", "key-column-set: at")] // that it is in the key was always kept
    [InlineData("BEGIN BATCH UPDATE readings SET seq = 1 WHERE sensor = ? AND \"Day\" = ?; INSERT INTO nothere (a) VALUES (1); APPLY BATCH;", "key-column-set: seq; unknown-table: nothere")]
    // Without the ';' between them each line is still its own statement.
    [InlineData("SELECT value FROM readings\nSELECT text, txt FROM logs.events", "unknown-column: txt")]
    public void What_the_server_would_refuse(string cql, string expected) => Assert.Equal(expected, Found(cql));

    [Fact]
    public void The_messages_say_what_is_wrong_and_what_is_there()
    {
        string Message(string cql) => Assert.Single(Check(cql).Diagnostics).Message;
        Assert.Equal("This WHERE leaves out \"Day\" of the partition key of readings, and the table has no index. The server refuses it, because it would have to read every partition.", Message("SELECT * FROM readings WHERE sensor = ?"));
        Assert.Equal("This WHERE leaves out sensor and \"Day\" of the partition key of readings, and the table has no index. The server refuses it, because it would have to read every partition.", Message("SELECT * FROM readings WHERE value = 1"));
        Assert.Equal("An UPDATE needs the whole partition key of readings: sensor is missing.", Message("UPDATE readings SET value = 1 WHERE \"Day\" = ?"));
        Assert.Equal("ORDER BY takes the clustering columns of readings, which its rows are kept in order of: taken_at, seq.", Message("SELECT * FROM readings ORDER BY value"));
        Assert.Equal("ORDER BY takes clustering columns, and \"Orders\" has none.", Message("SELECT * FROM \"Orders\" ORDER BY total"));
        Assert.Equal("seq is part of the primary key of readings, which no UPDATE can change.", Message("UPDATE readings SET seq = 1 WHERE sensor = ? AND \"Day\" = ?"));
        Assert.Equal("The cached schema has no table or view shop.readngs.", Message("SELECT * FROM shop.readngs"));
        Assert.Equal("readings has no column vale in the cached schema.", Message("SELECT vale FROM readings"));
    }

    [Theory]
    [InlineData("SELECT * FROM readngs", "readings")]
    [InlineData("SELECT * FROM Orders", "\"Orders\"")]
    [InlineData("SELECT * FROM logs.evnts", "events")] // of that keyspace, not of the tab's
    [InlineData("SELECT vlue FROM readings", "value")]
    [InlineData("SELECT \"day\" FROM readings", "\"Day\"")]
    [InlineData("INSERT INTO readings (snsor) VALUES (1)", "sensor")]
    public void A_misspelt_name_comes_with_the_nearest_one(string cql, string fix) =>
        Assert.Equal(fix, Assert.Single(Check(cql).Diagnostics).Fixes![0].Edits[0].Text);

    // ---- what is not said ----

    [Theory]
    // Names it does not know, or that are none.
    [InlineData("SELECT * FROM nokeyspace.t WHERE a = 1")]
    [InlineData("SELECT * FROM unread WHERE a = 1 ORDER BY b")] // its columns were not read yet
    [InlineData("SELECT * FROM \"Orders\" WHERE \"Id\" = 1")]
    [InlineData("SELECT SENSOR, Value FROM READINGS WHERE Sensor = ? AND \"Day\" = ?")]
    [InlineData("SELECT place.city, labels['a'], tags FROM readings")]
    [InlineData("SELECT count(*), count(1), ttl(value), writetime(value), cast(value AS int), (int) value, now() FROM readings")]
    [InlineData("SELECT value AS v, max(value) AS top FROM readings")]
    [InlineData("SELECT JSON value FROM readings")]
    [InlineData("SELECT JSON (int)5 AS n, value FROM readings")]
    [InlineData("SELECT JSON (map<text, int>){'a': 1} FROM readings")]
    [InlineData("SELECT DISTINCT (int)5, sensor, \"Day\" FROM readings")]
    [InlineData("SELECT DISTINCT sensor, \"Day\" FROM readings")]
    [InlineData("SELECT value - 1, :named, ?, 'text', $$body$$, 0xff, 1h30m, NaN, true, null FROM readings")]
    [InlineData("SELECT shop.f(value), f({street: 'a', city: 'b'}) FROM readings")]
    [InlineData("SELECT similarity_cosine(shape, [1, 2, 3]) FROM readings")]
    [InlineData("INSERT INTO readings (sensor, \"Day\", taken_at, seq, place, labels) VALUES (?, ?, ?, 1, {street: 'a', city: 'b'}, {'k': 'v'})")]
    [InlineData("INSERT INTO readings JSON '{\"nothere\": 1}'")]
    // The words of a type are no columns, nor are JSON and DISTINCT before the first one.
    [InlineData("SELECT (map<text, int>) {'a': 1}, (set<text>) {'b'}, (frozen<address>) {street: 'x'} FROM readings")]
    [InlineData("SELECT similarity_cosine(shape, (vector<float, 3>) [1, 2, 3]), (list<frozen<set<int>>>) [] FROM readings")]
    [InlineData("SELECT JSON DISTINCT sensor, \"Day\" FROM readings")]
    [InlineData("UPDATE readings SET labels['a'] = 'b', place.city = 'x', tags = tags + {'x'} WHERE sensor = ? AND \"Day\" = ? AND taken_at = ? AND seq = ?")]
    [InlineData("UPDATE readings SET value = 1 WHERE sensor = ? AND \"Day\" = ? IF EXISTS")]
    [InlineData("UPDATE readings SET value = 1 WHERE sensor = ? AND \"Day\" = ? IF place.city = 'x' AND labels['a'] = 'b' AND value != null")]
    [InlineData("INSERT INTO readings (sensor) VALUES (?) IF NOT EXISTS USING TTL 5")]
    [InlineData("DELETE labels['a'], place.city FROM readings WHERE sensor = ? AND \"Day\" = ?")]
    // The partition key is there, or something else finds the rows.
    [InlineData("SELECT * FROM readings")]
    [InlineData("SELECT * FROM readings WHERE sensor = :id AND \"Day\" = ?")]
    [InlineData("SELECT * FROM readings WHERE sensor IN (?, ?) AND \"Day\" IN :days AND taken_at > ? AND taken_at <= ?")]
    [InlineData("SELECT * FROM readings WHERE sensor = ? AND \"Day\" = ? AND (taken_at, seq) > (?, 1)")]
    [InlineData("SELECT * FROM readings WHERE value > 1 ALLOW FILTERING")]
    [InlineData("SELECT * FROM readings WHERE value > 1 LIMIT 5 ALLOW FILTERING")]
    [InlineData("SELECT * FROM readings WHERE token(sensor, \"Day\") > token(?, ?)")]
    [InlineData("SELECT * FROM readings WHERE token(sensor, \"Day\") > ? AND value = 1")]
    [InlineData("SELECT * FROM indexed WHERE tags CONTAINS 'x'")]
    [InlineData("SELECT * FROM indexed WHERE value = 1")] // the index may not help, but that is not certain
    [InlineData("SELECT * FROM readings WHERE value BETWEEN 1 AND 5")]
    [InlineData("SELECT * FROM legacy WHERE note = 'x' ORDER BY note")] // its key is not known
    [InlineData("SELECT * FROM clients WHERE driver = 'x' ORDER BY driver")] // a virtual table
    [InlineData("SELECT * FROM system_views.settings WHERE value = 'x'")]
    [InlineData("SELECT * FROM system_virtual_schema.tables WHERE comment = 'x'")]
    [InlineData("CREATE MATERIALIZED VIEW v AS SELECT * FROM readings WHERE value IS NOT NULL PRIMARY KEY (value)")]
    // The order of a vector's index.
    [InlineData("SELECT * FROM readings ORDER BY shape ANN OF [1, 2, 3] LIMIT 5")]
    [InlineData("SELECT * FROM readings WHERE sensor = ? AND \"Day\" = ? ORDER BY taken_at DESC, seq ASC")]
    // What the script makes or changes itself, also further down.
    [InlineData("CREATE TABLE fresh (id int PRIMARY KEY); INSERT INTO fresh (id) VALUES (1);")]
    [InlineData("SELECT * FROM fresh; CREATE TABLE fresh (id int PRIMARY KEY);")]
    [InlineData("ALTER TABLE readings ADD unit text; SELECT unit FROM readings;")]
    [InlineData("CREATE INDEX ON readings (value); SELECT * FROM readings WHERE value = 1;")]
    [InlineData("CREATE KEYSPACE logs WITH replication = {'class': 'SimpleStrategy'}; SELECT * FROM logs.evnts;")]
    // Texts that are no whole statement.
    [InlineData("SELECT * FROM ")]
    [InlineData("SELECT * FROM shop.")]
    [InlineData("SELECT * FROM shop.;")]
    [InlineData("SELECT nothere")]
    [InlineData("SELECT * FROM readings WHERE")]
    [InlineData("SELECT * FROM readings WHERE sensor")]
    [InlineData("SELECT * FROM readings WHERE sensor =")]
    [InlineData("SELECT * FROM readings WHERE sensor = 1 AND")]
    [InlineData("SELECT value FROM readings SELECT text FROM logs.events")]
    [InlineData("SELECT * FROM readings WHERE site = 'x ALLOW FILTERING")]
    [InlineData("SELECT * FROM readings WHERE site = \u201Cx\u201D")]
    [InlineData("SELECT * FROM readngs /* open")]
    [InlineData("SELECT * FROM {table}")]
    [InlineData("SELECT * FROM <table> WHERE a = 1")]
    [InlineData("COPY readngs (a) FROM 'x.csv'")]
    [InlineData("DESCRIBE TABLE readngs; DROP TABLE IF EXISTS readngs; LIST ROLES;")]
    public void Nothing_that_is_not_certain(string cql) => Assert.Equal("", Found(cql));

    [Fact]
    public void A_wrong_column_beside_a_type_is_still_reported() =>
        Assert.Equal("unknown-column: vale", Found("SELECT (map<text, int>) {'a': 1}, vale FROM readings"));

    [Fact]
    public void Without_a_whole_and_fresh_schema_nothing_is_checked()
    {
        const string cql = "SELECT * FROM readngs";
        Assert.False(Check(cql, database: null).Ready);
        Assert.False(Check(cql, database: "nothere").Ready);
        foreach (var status in Enum.GetValues<SnapshotStatus>().Where(s => s != SnapshotStatus.Fresh))
            Assert.False(Check(cql, schemas: Shop() with { Status = status }).Ready);
        Assert.Equal("", Found(cql, Shop() with { Objects = [] })); // a keyspace just made, or one that could not be read
        Assert.Equal("", Found(cql, Shop() with { Notes = ["Not everything could be read."] }));
        Assert.Equal("unknown-column: vale", Found("SELECT vale FROM readings", Shop() with { Notes = ["Not everything could be read."] })); // what was read still counts
        // An index it could not read may answer this SELECT; an UPDATE needs its key whatever there is.
        Assert.Equal("", Found("SELECT * FROM readings WHERE value = 1", Shop() with { Notes = ["Not everything could be read."] }));
        Assert.Equal("partial-partition-key: WHERE", Found("UPDATE readings SET value = 1 WHERE sensor = ?", Shop() with { Notes = ["Not everything could be read."] }));
        Assert.Equal("", Found("SELECT * FROM logs.evnts", Shop())); // that keyspace is not in memory
        Assert.Equal("", Found("SELECT * FROM logs.evnts", Shop(), Logs() with { Status = SnapshotStatus.Stale }));
    }

    /// <summary>A USE that has not run counts for what stands after it, and the same text under another keyspace is another statement.</summary>
    [Fact]
    public void Use_changes_where_a_name_is_looked_up()
    {
        Assert.Equal("unknown-table: events", Found("SELECT * FROM events; USE logs; SELECT * FROM events;"));
        Assert.Equal("unknown-table: readings", Found("USE logs; SELECT * FROM readings; USE shop; SELECT * FROM readings;"));
        Assert.Equal("", Found("USE nothere; SELECT * FROM whatever;"));
        Assert.Equal("", Found("USE \"Logs\"; SELECT * FROM evnts;")); // not logs
    }

    /// <summary>The rest of the key may be what is typed next; a statement that has its ';' is finished.</summary>
    [Fact]
    public void Half_a_key_is_not_reported_while_it_is_typed()
    {
        const string open = "SELECT value FROM readings WHERE sensor = 1 ";
        Assert.Equal("", Show(open, Check(open, offset: open.Length)));
        Assert.Equal("partial-partition-key: WHERE", Show(open, Check(open)));
        const string closed = "SELECT value FROM readings WHERE sensor = 1;";
        Assert.Equal("partial-partition-key: WHERE", Show(closed, Check(closed, offset: 20)));
        // Also when the next statement stands there already, or the end of the batch, and no ';' between.
        const string above = "SELECT value FROM readings WHERE sensor = 1 \nSELECT value FROM readings;";
        Assert.Equal("", Show(above, Check(above, offset: open.Length)));
        Assert.Equal("partial-partition-key: WHERE", Show(above, Check(above, offset: above.Length)));
        const string batch = "BEGIN BATCH\nUPDATE readings SET value = 1 WHERE sensor = 1 \nAPPLY BATCH;";
        Assert.Equal("", Show(batch, Check(batch, offset: batch.IndexOf("\nAPPLY", StringComparison.Ordinal))));
        Assert.Equal("partial-partition-key: WHERE", Show(batch, Check(batch, offset: batch.Length)));
        // What was typed wrong is still said, marked as at the cursor.
        const string wrong = "SELECT vale FROM readings WHERE sensor = 1 ";
        var only = Assert.Single(Check(wrong, offset: wrong.Length).Diagnostics);
        Assert.Equal((CheckCodes.UnknownColumn, true), (only.Code, only.AtCursor));
        // The one being typed hides nothing of the others.
        const string two = "SELECT value FROM readings WHERE sensor = 1;\nSELECT value FROM readings WHERE sensor = 2 ";
        Assert.Equal("partial-partition-key: WHERE", Show(two, Check(two, offset: two.Length)));
    }

    /// <summary>A kept answer is not used again once a schema it came from is another one, the tab's or a named keyspace's.</summary>
    [Fact]
    public void A_new_schema_is_checked_again()
    {
        const string cql = "SELECT * FROM logs.evnts; SELECT * FROM readngs;";
        SchemaSnapshot shop = Shop(), logs = Logs();
        CheckResult Again(params SchemaSnapshot[] schemas) => Check(cql, docId: "kept", schemas: schemas);
        Assert.Equal(2, Again(shop, logs).Diagnostics.Length);
        Assert.Equal(2, Again(shop, logs).Diagnostics.Length);
        Assert.Equal("unknown-table: readngs", Show(cql, Again(shop, logs with { Objects = [Table("logs", "evnts", Column("a", "int", KeyRole.Partition, 1))] })));
        Assert.Equal("unknown-table: evnts", Show(cql, Again(shop with { Objects = [Readings("readngs")] }, logs)));
        new CassandraLanguageService().Forget("kept");
        Assert.Equal(0, CheckCache.Held("kept"));
    }

    sealed class Broken : ISchemaSource
    {
        public SchemaSnapshot? Get(string? profileId, string? database) => throw new InvalidOperationException("no snapshot");
        public IReadOnlyList<string> Databases(string? profileId) => [];
    }

    [Fact]
    public void A_schema_that_fails_and_a_cancelled_request_break_nothing()
    {
        var p = new CheckParams { DocId = "d", ProfileId = "p1", Database = "shop", Text = "SELECT * FROM readngs" };
        Assert.False(new CassandraLanguageService().Check(p, new Broken(), default).Ready);
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => new CassandraLanguageService().Check(p, new Schemas(Shop()), cts.Token));
    }

    /// <summary>Whatever is typed: no exception, and every warning marks a place in the text.</summary>
    [Fact]
    public void Any_beginning_of_a_statement_is_read()
    {
        foreach (var cql in new[]
        {
            "BEGIN UNLOGGED BATCH USING TIMESTAMP 1 UPDATE shop.readings SET labels['a'] = 'b' WHERE sensor = ? AND token(\"Day\") > 1 IF value = 1; DELETE FROM nothere WHERE (a, b) = (1, 2); APPLY BATCH;",
            "SELECT DISTINCT max(vale), {a: b} FROM logs.events WHERE at > 1 GROUP BY day ORDER BY text DESC PER PARTITION LIMIT 1 LIMIT 2 ALLOW FILTERING;",
            "USE logs; CREATE MATERIALIZED VIEW v AS SELECT * FROM t WHERE a IS NOT NULL PRIMARY KEY (a);",
        })
            for (var length = 0; length <= cql.Length; length++)
            {
                var text = cql[..length];
                foreach (var d in Check(text, offset: length).Diagnostics) Assert.InRange(d.EndColumn, d.Column + 1, text.Length + 1);
            }
    }
}
