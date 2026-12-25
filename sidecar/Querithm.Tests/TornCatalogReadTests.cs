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
    static readonly (string, Type)[] ColumnRows = [.. Enumerable.Range(0, 13).Select(i => ($"c{i}", typeof(object)))];

    [Theory]
    [InlineData("PRI", 0, true)]
    [InlineData("MUL", 0, true)]
    [InlineData("PRI", 1, false)]
    [InlineData("", 0, false)] // a table without any key
    public async Task MySql_a_table_with_a_key_and_no_index_is_to_be_read_again(string key, int indexes, bool again)
    {
        foreach (var metadata in new MySqlMetadata[] { new(), new TiDbMetadata() })
        {
            await using var c = new FakeDbConnection((cmd, _) => Task.FromResult(cmd.CommandText switch
            {
                "SELECT DATABASE()" => FakeResult.Value("db"),
                var s when s.Contains("information_schema.COLUMNS", StringComparison.Ordinal) =>
                    new FakeResult([FakeResult.Table(ColumnRows, ["late", 1, "id", "int", null, 10, 0, "NO", "", null, "", "", key])]),
                var s when s.Contains("information_schema.STATISTICS", StringComparison.Ordinal) =>
                    new FakeResult([FakeResult.Table([("t", typeof(object)), ("i", typeof(object)), ("n", typeof(object)), ("c", typeof(object))], [.. Enumerable.Repeat<object?[]>(["late", "PRIMARY", 0, "id"], indexes)])]),
                _ => FakeResult.None,
            }));
            var id = MySqlMetadata.IdOf("db", "rel", "late");
            var details = await metadata.GetDetailsAsync(c, [id], default);
            Assert.Equal("id", Assert.Single(details.Columns).Name);
            Assert.Equal(indexes, details.Indexes.Count);
            Assert.Equal(again ? [id] : [], details.ReadAgain!);
        }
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

    [Theory]
    [InlineData(1, true)]
    [InlineData(int.MaxValue, false)] // no index to see for this login (MariaDB, one column granted): asked twice, not at every refresh
    public async Task The_next_refresh_reads_such_a_table_once_more_though_its_marker_is_the_same(int torn, bool found)
    {
        var store = LocalStore.InMemory();
        var profiles = new ProfileStore(store);
        var profile = profiles.Save(new Profile { Id = "", Name = "fake", Engine = Engine.Pg, Host = "h" });
        var metaStore = new MetadataStore(store);
        var read = new Replaced(torn);
        var sessions = new SessionManager(profiles, new ProviderRegistry([new MetadataRefreshTests.FakeProvider(read)]), new CapturingNotifier(), Log.Null);
        sessions.RememberSecret(profile.Id, "x");
        var metadata = new MetadataService(sessions, metaStore, new SchemaCache(metaStore), new CapturingNotifier(), Log.Null);
        async Task<SnapObject> Refreshed()
        {
            metadata.Refresh(new RefreshParams { ProfileId = profile.Id, Database = "db" });
            await metadata.WaitAsync(profile.Id, "db").WaitAsync(TimeSpan.FromSeconds(30));
            return Assert.Single(metaStore.Load(profile.Id, "db").Objects);
        }
        Assert.Empty((await Refreshed()).Indexes ?? []);
        for (var i = 0; i < 3; i++) Assert.Equal(found ? ["PRIMARY"] : [], ((await Refreshed()).Indexes ?? []).Select(x => x.Name));
        Assert.Equal(2, read.Details); // once more, and then no more
    }
}
