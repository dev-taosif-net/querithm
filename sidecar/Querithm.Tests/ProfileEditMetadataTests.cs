using System.Data.Common;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Providers.DuckDb;
using Querithm.Providers.MySql;
using Querithm.Providers.Postgres;
using Querithm.Providers.Sqlite;
using Querithm.Providers.SqlServer;
using Querithm.Tests.Security;

namespace Querithm.Tests;

/// <summary>
/// An edit that moves a profile's connection (another server, file, login or tunnel) leaves it showing what a new profile
/// would: the schema read through the old connection goes, and a refresh still reading the old one keeps nothing
/// (regression: the old server's objects stayed in the explorer and completion for up to 10 minutes, and a refresh then
/// diffed the new server against them). A rename keeps the schema.
/// </summary>
public class ProfileEditMetadataTests
{
    static readonly TimeSpan Wait = TestTime.Of(TimeSpan.FromSeconds(10));

    public static TheoryData<Engine> Engines => new() { Engine.Mssql, Engine.Pg, Engine.MySql, Engine.Oracle, Engine.Sqlite, Engine.DuckDb };

    static TestHost Host() => new(new SqlServerProvider(), new PostgresProvider(), new MySqlProvider(), TestOracle.Supported(), new SqliteProvider(), new DuckDbProvider());

    static bool IsFile(Engine e) => e is Engine.Sqlite or Engine.DuckDb;

    static Profile Make(Engine engine) => IsFile(engine)
        ? new() { Id = "", Name = "file", Engine = engine, Auth = AuthKind.None, Location = LocationKind.File, File = new FileLocation { GrantId = "g1", DisplayName = "a.db" } }
        : new() { Id = "", Name = "srv", Engine = engine, Host = "old.invalid", Auth = engine == Engine.Mssql ? AuthKind.Sql : AuthKind.Password, Username = "u", DatabaseDefault = "svc" };

    /// <summary>The edit that points the profile somewhere else: another server, or a re-picked file.</summary>
    static Profile Moved(Profile p) => IsFile(p.Engine)
        ? p with { File = new FileLocation { GrantId = "g2", DisplayName = "b.db" } }
        : p with { Host = "new.invalid" };

    static void Seed(TestHost h, string profileId) =>
        h.Services.Metadata.Store.ApplyRefresh(profileId, "db", true, [new(1, "app", "old_orders", ObjectKind.Table, 1, null)], [],
            new(Array.Empty<ColumnRow>(), [], [], []), "16");

    static Task<SchemaSnapshot> Snapshot(TestHost h, string profileId) => h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = profileId, Database = "db" });

    [Theory]
    [MemberData(nameof(Engines))]
    public async Task An_edit_that_moves_the_connection_shows_what_a_new_profile_would(Engine engine)
    {
        await using var h = Host();
        var p = await h.Rpc.ProfileSave(Make(engine));
        Seed(h, p.Id);
        p = await h.Rpc.ProfileSave(p with { Name = "renamed", Color = "#00ff00", Environment = EnvironmentKind.Test });
        Assert.Equal("old_orders", Assert.Single((await Snapshot(h, p.Id)).Objects).Name); // a rename keeps the schema

        var moved = await h.Rpc.ProfileSave(Moved(p));
        var created = await h.Rpc.ProfileSave(moved with { Id = "", Name = "fresh" });
        foreach (var id in new[] { moved.Id, created.Id })
        {
            var snap = await Snapshot(h, id);
            Assert.Equal(SnapshotStatus.Empty, snap.Status);
            Assert.Empty(snap.Objects);
        }
        Assert.Empty(h.Services.Metadata.Store.KnownDatabases(moved.Id));
        // Open explorers read the snapshot again.
        Assert.Contains(h.Notifier.Of<MetaUpdatedEvent>(), e => e.ProfileId == moved.Id && e.Database == "db" && e.Status == SnapshotStatus.Empty && e.Full);
    }

    [Theory]
    [InlineData(Engine.Mssql)]
    [InlineData(Engine.Pg)]
    [InlineData(Engine.MySql)]
    [InlineData(Engine.Oracle)]
    public async Task A_tls_or_certificate_edit_keeps_the_schema_it_still_connects_to(Engine engine)
    {
        // Regression: every connection-setting edit dropped every loaded database's schema, though TLS mode, trust and the
        // CA file change how the profile connects, not to which server (file engines have no TLS settings).
        await using var h = Host();
        var p = await h.Rpc.ProfileSave(Make(engine));
        Seed(h, p.Id);
        // Oracle takes neither trust nor Mandatory: its driver always checks the chain over TCPS.
        p = await h.Rpc.ProfileSave(engine == Engine.Oracle ? p with { TlsMode = TlsMode.VerifyCa } : p with { TlsMode = TlsMode.Mandatory, TrustCert = true });
        Assert.Equal("old_orders", Assert.Single((await Snapshot(h, p.Id)).Objects).Name);
        Assert.DoesNotContain(h.Notifier.Of<MetaUpdatedEvent>(), e => e.ProfileId == p.Id && e.Status == SnapshotStatus.Empty);
        // A login of its own may see other objects: that edit still starts afresh.
        await h.Rpc.ProfileSave(p with { Username = "someone_else" });
        Assert.Empty((await Snapshot(h, p.Id)).Objects);
    }

    /// <summary>A catalog whose read waits until released: a refresh caught reading the old server.</summary>
    sealed class GatedCatalog : IMetadataProvider
    {
        public readonly TaskCompletionSource Reading = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Fail;

        public async Task<IReadOnlyList<ObjectStamp>> GetStampsAsync(DbConnection c, CancellationToken ct)
        {
            Reading.TrySetResult();
            await Release.Task.WaitAsync(ct);
            if (Fail) throw new InvalidOperationException("the old server went away");
            return [new ObjectStamp(1, "dbo", "old_orders", ObjectKind.Table, 1, null)];
        }

        /// <summary>What the second statement of a refresh finds: nothing when the table was renamed or dropped since the first.</summary>
        public ColumnRow[] Columns = [];
        public int DetailsRead;
        public Task<MetadataBundle> GetDetailsAsync(DbConnection c, IReadOnlyList<long> objectIds, CancellationToken ct)
        {
            DetailsRead++;
            return Task.FromResult(new MetadataBundle(Columns, [], [], []));
        }
        public Task<string?> GetDefinitionAsync(DbConnection c, ObjectRef obj, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<(long Id, string? Definition)>> GetDefinitionsAsync(DbConnection c, IReadOnlyList<long> objectIds, CancellationToken ct) => throw new NotSupportedException();
        public Task<Dependency[]> GetDependenciesAsync(DbConnection c, ObjectRef obj, CancellationToken ct) => throw new NotSupportedException();
        public string ToEditableScript(string definition, Capabilities caps) => definition;
        public Task<RowCount[]> GetRowCountsAsync(DbConnection c, IReadOnlyList<long> objectIds, CancellationToken ct) => throw new NotSupportedException();
    }

    /// <summary>
    /// A refresh reading the old server when the host is edited finishes on its own (the save does not wait for it) and
    /// keeps nothing: neither the old server's objects nor its failure, and no row left 'refreshing'.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_refresh_still_reading_the_old_server_keeps_nothing(bool fails)
    {
        await using var h = new TestHostWithFake();
        var catalog = new GatedCatalog { Fail = fails };
        h.Provider.MetadataImpl = catalog;
        var p = await h.Rpc.ProfileSave(new Profile { Id = "", Name = "srv", Engine = Engine.Mssql, Host = "old.invalid", Auth = AuthKind.Sql, Username = "u" });
        h.Services.Sessions.RememberSecret(p.Id, "pw-zz1");
        await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = "db" });
        await catalog.Reading.Task.WaitAsync(Wait);

        await h.Rpc.ProfileSave(p with { Host = "new.invalid" }).WaitAsync(Wait);
        catalog.Release.SetResult();
        await h.Services.Metadata.WaitAsync(p.Id, "db").WaitAsync(Wait);

        Assert.Null(h.Services.Metadata.Store.GetSnapshotRow(p.Id, "db"));
        var snap = await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = "db" });
        Assert.Equal(SnapshotStatus.Empty, snap.Status);
        Assert.Empty(snap.Objects);
        // Its last word is the empty snapshot, so the explorer does not stay at 'refreshing' or show the old error.
        var last = h.Notifier.Of<MetaUpdatedEvent>().Last(e => e.ProfileId == p.Id);
        Assert.Equal(SnapshotStatus.Empty, last.Status);
    }

    /// <summary>
    /// The catalog is read by two statements. A table renamed away between them and back later had its marker kept without its
    /// columns, so every later refresh found it unchanged: "column metadata … is not loaded yet (checked against freshly read
    /// metadata)", until the table changed (a MariaDB test failed so once in six runs, 2026-12-16).
    /// </summary>
    [Fact]
    public async Task A_table_read_without_its_columns_is_read_again_by_the_next_refresh()
    {
        await using var h = new TestHostWithFake();
        var catalog = new GatedCatalog();
        catalog.Release.SetResult();
        h.Provider.MetadataImpl = catalog;
        var p = await h.Rpc.ProfileSave(new Profile { Id = "", Name = "srv", Engine = Engine.Mssql, Host = "h.invalid", Auth = AuthKind.Sql, Username = "u" });
        h.Services.Sessions.RememberSecret(p.Id, "pw-zz1");
        async Task<SnapObject> Read()
        {
            await h.Rpc.MetaRefresh(new RefreshParams { ProfileId = p.Id, Database = "db" });
            await h.Services.Metadata.WaitAsync(p.Id, "db").WaitAsync(Wait);
            return Assert.Single((await h.Rpc.MetaSnapshot(new SnapshotParams { ProfileId = p.Id, Database = "db" })).Objects);
        }
        Assert.Empty((await Read()).Columns ?? []);
        catalog.Columns = [new ColumnRow(1, 1, "id", "int", null, null, null, false, false, false, null)];
        Assert.Equal("id", Assert.Single((await Read()).Columns!).Name);
        // With its columns its marker is kept: an unchanged table is not read a third time.
        Assert.Equal(2, catalog.DetailsRead);
        await Read();
        Assert.Equal(2, catalog.DetailsRead);
    }
}
