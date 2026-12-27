using System.Data.Common;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Core.Metadata;
using Querithm.Core.Sessions;
using Querithm.Core.Store;
using Querithm.Providers.MySql;
using Querithm.Tests.Fakes;
using Querithm.Tests.Integration;

namespace Querithm.Tests;

/// <summary>
/// A table replaced by one of the same definition while the catalog is read (RENAME TABLE t TO t_old; CREATE TABLE t …): its columns were
/// read before and its indexes in between, so it had no key, and the marker, which is made of the definition, never told the difference.
/// Its rows stayed "Read-only: … has no primary key" until a full refresh (CI run 51846728217).
/// </summary>
public class TornCatalogReadTests
{
    static readonly (string, Type)[] Cells = [.. Enumerable.Range(0, 13).Select(i => ($"c{i}", typeof(object)))];

    /// <summary>A server with one table, "late", which is away while the reads of <paramref name="away"/> run ("pass:read", passes from 1).</summary>
    static FakeDbConnection Server(string[] away, bool index, bool fk, string? comment, List<string> log)
    {
        var pass = 0;
        return new FakeDbConnection((cmd, _) =>
        {
            var sql = cmd.CommandText;
            var read = sql.Contains("information_schema.TABLES", StringComparison.Ordinal) ? "last" // names the others too: it counts them
                : sql.Contains("information_schema.COLUMNS", StringComparison.Ordinal) ? "columns" : sql.Contains("information_schema.STATISTICS", StringComparison.Ordinal) ? "indexes"
                : sql.Contains("information_schema.KEY_COLUMN_USAGE", StringComparison.Ordinal) ? "fks" : sql.Contains("information_schema.PARAMETERS", StringComparison.Ordinal) ? "params" : "";
            if (read == "columns") pass++;
            if (read.Length > 0) log.Add($"{pass}:{read}" + (cmd.Params.Count > 0 ? "(" + string.Join(",", cmd.Params.Select(p => p.Value)) + ")" : ""));
            var here = !away.Contains($"{pass}:{read}");
            FakeResult Rows(params object?[][] rows) => new([FakeResult.Table(Cells[..(rows.Length > 0 ? rows[0].Length : 1)], rows)]);
            return Task.FromResult(sql == "SELECT DATABASE()" ? FakeResult.Value("db") : read switch
            {
                "columns" when here => Rows(["late", 1, "id", "int", null, 10, 0, "NO", "", null, "", ""], ["late", 2, "up", "int", null, 10, 0, "YES", "", null, "", ""]),
                "indexes" when here && index => Rows(["late", "PRIMARY", 0, "id"]),
                // One key into another database: counted like the rest, though the snapshot leaves it out.
                "fks" when here && fk => Rows(["late", "fk_up", "up", "db", "late", "id"], ["late", "fk_out", "up", "elsewhere", "t", "id"]),
                "last" when here => Rows([["late", "rel", comment, null], .. index ? new object?[][] { ["late", "index", null, 1L] } : [], .. fk ? new object?[][] { ["late", "fk", null, 2L] } : []]),
                _ => Rows(),
            });
        });
    }

    /// <summary>
    /// Every read a gap can hit, on tables whose columns name no key at all (a foreign key only, a key by an expression only): each is
    /// complete after one more pass, which asks for that table alone.
    /// </summary>
    [Theory]
    [InlineData("1:indexes")]
    [InlineData("1:fks")]
    [InlineData("1:last")] // its description, and nobody to say whether the rest is whole
    [InlineData("1:indexes 1:fks 1:last")]
    [InlineData("1:indexes 2:fks", 3)]
    public async Task MySql_a_table_replaced_between_two_reads_is_read_again_at_once(string away, int passes = 2)
    {
        foreach (var metadata in new MySqlMetadata[] { new(), new TiDbMetadata() })
        {
            var log = new List<string>();
            await using var c = Server(away.Split(' '), index: true, fk: true, comment: "what it is", log);
            var id = MySqlMetadata.IdOf("db", "rel", "late");
            var details = await metadata.GetDetailsAsync(c, [id], default);
            Assert.Equal(["id", "up"], details.Columns.Select(x => x.Name));
            Assert.Equal("PRIMARY", Assert.Single(details.Indexes).Name);
            Assert.Equal("fk_up", Assert.Single(details.Fks).Name);
            Assert.Equal("what it is", Assert.Single(details.Comments!).Note);
            Assert.Empty(details.ReadAgain!);
            Assert.Equal(["1:columns", "1:indexes", "1:fks", "1:params", "1:last", .. Enumerable.Range(2, passes - 1).SelectMany(p => new[] { $"{p}:columns(late)", $"{p}:indexes(late)", $"{p}:fks(late)", $"{p}:last(late)" })], log);
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)] // no key at all, or none that this login may see
    public async Task MySql_a_table_that_stayed_is_read_once(bool index, bool fk)
    {
        foreach (var metadata in new MySqlMetadata[] { new(), new TiDbMetadata() })
        {
            var log = new List<string>();
            await using var c = Server([], index, fk, comment: null, log);
            var details = await metadata.GetDetailsAsync(c, [MySqlMetadata.IdOf("db", "rel", "late")], default);
            Assert.Equal((index ? 1 : 0, fk ? 1 : 0, 0), (details.Indexes.Count, details.Fks.Count, details.Comments!.Count));
            Assert.Empty(details.ReadAgain!);
            Assert.Equal(1, log.Count(x => x.EndsWith("columns", StringComparison.Ordinal)));
        }
    }

    [Fact]
    public async Task MySql_a_table_replaced_during_every_pass_is_left_to_the_next_refresh_and_one_that_is_gone_has_no_columns()
    {
        var id = MySqlMetadata.IdOf("db", "rel", "late");
        foreach (var metadata in new MySqlMetadata[] { new(), new TiDbMetadata() })
        {
            var log = new List<string>();
            await using var c = Server(["1:indexes", "2:indexes", "3:indexes", "4:indexes"], index: true, fk: false, comment: null, log);
            Assert.Equal([id], (await metadata.GetDetailsAsync(c, [id], default)).ReadAgain!);
            Assert.Equal(1 + MySqlMetadata.Rereads, log.Count(x => x.Contains(":columns", StringComparison.Ordinal)));

            await using var dropped = Server(["1:last", "2:columns", "2:indexes", "2:fks", "2:last"], index: true, fk: true, comment: null, []);
            var details = await metadata.GetDetailsAsync(dropped, [id], default);
            Assert.Empty(details.Columns); // what MetadataService reads again by itself
            Assert.Empty(details.Indexes);
        }
    }

    /// <summary>
    /// MariaDB on Linux: T1 and t1 are two tables, and its catalog finds both for either name. Counted together they had two index
    /// parts where the read had found one each, so both were read three times at every refresh, and never settled.
    /// </summary>
    [Fact]
    public async Task MySql_two_tables_whose_names_differ_only_in_case_are_whole()
    {
        var reads = 0;
        await using var c = new FakeDbConnection((cmd, _) =>
        {
            var sql = cmd.CommandText;
            FakeResult Rows(params object?[][] rows) => new([FakeResult.Table(Cells[..(rows.Length > 0 ? rows[0].Length : 1)], rows)]);
            if (sql == "SELECT DATABASE()") return Task.FromResult(FakeResult.Value("db"));
            if (sql.Contains("information_schema.TABLES", StringComparison.Ordinal))
                return Task.FromResult(sql.Contains("s.TABLE_NAME = t.TABLE_NAME", StringComparison.Ordinal) ? Rows(["T1", "rel", null, 2L, 0L], ["t1", "rel", null, 2L, 0L])
                    : sql.Contains("GROUP BY CAST(TABLE_NAME AS BINARY)", StringComparison.Ordinal) ? Rows(["T1", "rel", null, null], ["t1", "rel", null, null], ["T1", "index", null, 1L], ["t1", "index", null, 1L])
                    : Rows(["T1", "rel", null, null], ["t1", "rel", null, null], ["T1", "index", null, 2L]));
            if (sql.Contains("information_schema.COLUMNS", StringComparison.Ordinal))
            {
                reads++;
                return Task.FromResult(Rows(["T1", 1, "id", "int", null, 10, 0, "NO", "", null, "", ""], ["t1", 1, "id", "int", null, 10, 0, "NO", "", null, "", ""]));
            }
            return Task.FromResult(sql.Contains("information_schema.STATISTICS", StringComparison.Ordinal) ? Rows(["T1", "PRIMARY", 0, "id"], ["t1", "PRIMARY", 0, "id"]) : Rows());
        });
        var details = await new MySqlMetadata().GetDetailsAsync(c, [MySqlMetadata.IdOf("db", "rel", "T1"), MySqlMetadata.IdOf("db", "rel", "t1")], default);
        Assert.Equal(2, details.Indexes.Count);
        Assert.Empty(details.ReadAgain!);
        Assert.Equal(1, reads);
    }

    /// <summary>One table whose marker never changes; its index is missing in the first <paramref name="torn"/> reads.</summary>
    sealed class Replaced(int torn) : IMetadataProvider
    {
        public int Details;
        public Task<IReadOnlyList<ObjectStamp>> GetStampsAsync(DbConnection connection, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ObjectStamp>>([new ObjectStamp(7, "db", "late", ObjectKind.Table, 42, null, null)]);
        public Task<MetadataBundle> GetDetailsAsync(DbConnection connection, IReadOnlyList<long> objectIds, CancellationToken ct)
        {
            var missing = ++Details <= torn;
            return Task.FromResult(new MetadataBundle([new ColumnRow(7, 1, "id", "int", null, null, null, false, false, false, null)], [],
                missing ? [] : [new IndexRow(7, "PRIMARY", true, true, ["id"])], [], ReadAgain: missing ? [7] : []));
        }
        public Task<string?> GetDefinitionAsync(DbConnection connection, ObjectRef obj, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<(long Id, string? Definition)>> GetDefinitionsAsync(DbConnection connection, IReadOnlyList<long> objectIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<Dependency[]> GetDependenciesAsync(DbConnection connection, ObjectRef obj, CancellationToken ct) => throw new NotSupportedException();
        public string ToEditableScript(string definition, Capabilities caps) => definition;
        public Task<RowCount[]> GetRowCountsAsync(DbConnection connection, IReadOnlyList<long> objectIds, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>Also a full reload that meets the gap: before, a table marked by an earlier refresh was then kept without its index for good.</summary>
    [Theory]
    [InlineData(1, false)]
    [InlineData(2, false)] // replaced during two refreshes in a row
    [InlineData(2, true)]
    [InlineData(4, true)]
    public async Task The_next_refreshes_read_such_a_table_until_it_is_whole_though_its_marker_is_the_same(int torn, bool full)
    {
        var store = LocalStore.InMemory();
        var profiles = new ProfileStore(store);
        var profile = profiles.Save(new Profile { Id = "", Name = "fake", Engine = Engine.Pg, Host = "h" });
        var metaStore = new MetadataStore(store);
        var read = new Replaced(torn);
        var sessions = new SessionManager(profiles, new ProviderRegistry([new MetadataRefreshTests.FakeProvider(read)]), new CapturingNotifier(), Log.Null);
        sessions.RememberSecret(profile.Id, "x");
        var metadata = new MetadataService(sessions, metaStore, new SchemaCache(metaStore), new CapturingNotifier(), Log.Null);
        async Task<string[]> Refreshed(bool all = false)
        {
            metadata.Refresh(new RefreshParams { ProfileId = profile.Id, Database = "db", Full = all });
            await metadata.WaitAsync(profile.Id, "db").WaitAsync(TimeSpan.FromSeconds(30));
            return [.. (Assert.Single(metaStore.Load(profile.Id, "db").Objects).Indexes ?? []).Select(x => x.Name)];
        }
        for (var i = 1; i <= torn; i++) Assert.Empty(await Refreshed(all: full && i == torn));
        for (var i = 0; i < 3; i++) Assert.Equal(["PRIMARY"], await Refreshed());
        Assert.Equal(torn + 1, read.Details); // whole, and then no more
    }
}
