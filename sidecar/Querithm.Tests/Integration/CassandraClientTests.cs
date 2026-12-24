using System.Data;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using Querithm.Contract.Providers;
using Querithm.Providers.Cassandra;
using static Querithm.Tests.CassandraConnectionTests;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D8: the protocol client against real servers (QUERITHM_IT=1; <c>docker compose -p querithm-fixture -f
/// scripts/bench/docker/compose.yml --profile cassandra up -d --wait cassandra50 cassandra41</c>): 5.0 with TLS on 19042 and
/// 4.1 without on 19043. Everything is written in a keyspace of the test's own.
/// </summary>
public sealed class CassandraClientTests
{
    const string Address = "127.0.0.1", User = "querithm";
    public static TheoryData<string> Servers => ["5.0", "4.1"];

    static async Task<CassandraSettings> SettingsAsync(string version, CqlConsistency consistency = CqlConsistency.LocalOne, string? password = null, bool? tls = null, CertificateRule rule = CertificateRule.ChainAndName)
    {
        var encrypted = version == "5.0";
        return new CassandraSettings
        {
            Endpoint = new CassandraEndpoint { Host = Address, Port = encrypted ? 19042 : 19043, Tls = tls ?? encrypted, Rule = rule, Roots = encrypted && rule != CertificateRule.None ? await RootsAsync() : null },
            Username = User, Password = password ?? FixtureSecrets.Password("cassandra"), Consistency = consistency, ConnectTimeout = TestTime.Of(TimeSpan.FromSeconds(30)),
        };
    }

    /// <summary>The fixture's own CA, from the handshake itself: the checks then trust exactly that one.</summary>
    static async Task<X509Certificate2Collection> RootsAsync()
    {
        var roots = new X509Certificate2Collection();
        using var tcp = new TcpClient();
        await tcp.ConnectAsync(Address, 19042, Bound());
        await using var ssl = new SslStream(tcp.GetStream(), false, (_, leaf, chain, _) =>
        {
            foreach (var e in chain!.ChainElements) if (e.Certificate.Subject == e.Certificate.Issuer) roots.Add(X509CertificateLoader.LoadCertificate(e.Certificate.RawData));
            if (roots.Count == 0) roots.Add(X509CertificateLoader.LoadCertificate(leaf!.GetRawCertData()));
            return true;
        });
        await ssl.AuthenticateAsClientAsync(new SslClientAuthenticationOptions { TargetHost = "localhost" }, Bound());
        return roots;
    }

    static async Task WithKeyspaceAsync(string version, Func<CassandraConnection, List<string>, Task> test, CqlConsistency consistency = CqlConsistency.LocalOne, int replicas = 1)
    {
        await using var c = new CassandraConnection(await SettingsAsync(version, consistency));
        var messages = new List<string>();
        c.Listen(m => messages.Add(m.Message));
        await c.OpenAsync(Bound());
        var keyspace = "qcas_client_" + Guid.NewGuid().ToString("N")[..12];
        await ReadAsync(Command(c, $"CREATE KEYSPACE {keyspace} WITH replication = {{'class': 'SimpleStrategy', 'replication_factor': {replicas}}}"));
        try
        {
            await c.ChangeDatabaseAsync(keyspace, Bound());
            messages.Clear();
            await test(c, messages);
        }
        finally
        {
            await using var cleanup = new CassandraConnection(await SettingsAsync(version));
            await cleanup.OpenAsync(Bound());
            await ReadAsync(Command(cleanup, $"DROP KEYSPACE {keyspace}"));
        }
    }

    static CassandraCommand With(CassandraCommand cmd, params (string Name, string? Value)[] values)
    {
        cmd.HasQuestionMarks = cmd.CommandText.Contains('?', StringComparison.Ordinal);
        foreach (var (name, value) in values)
        {
            var p = cmd.CreateParameter();
            (p.ParameterName, p.Value) = (name, value);
            cmd.Parameters.Add(p);
        }
        return cmd;
    }

    [IntegrationTheory, MemberData(nameof(Servers))]
    public async Task Opens_signs_in_and_knows_the_server(string version)
    {
        await using var c = new CassandraConnection(await SettingsAsync(version));
        await c.OpenAsync(Bound());
        Assert.StartsWith(version, c.ServerVersion);
        Assert.Equal((CassandraProduct.Cassandra, null, null), (c.Product.Name, c.Product.Notice, c.Product.Refusal));
        Assert.Equal(["cluster_name", "data_center"], new[] { "cluster_name", "data_center" }.Where(k => !string.IsNullOrEmpty(c.Local[k])));
        await c.ValidateAsync(Bound());
        await using var wrong = new CassandraConnection(await SettingsAsync(version, password: "not-the-password"));
        var ex = await Assert.ThrowsAsync<CassandraSignInException>(() => wrong.OpenAsync(Bound()));
        Assert.StartsWith("Sign-in failed: check the user name and password.", ex.Message);
    }

    [IntegrationFact]
    public async Task Tls_is_checked_and_never_given_up()
    {
        await using var plainServer = new CassandraConnection(await SettingsAsync("4.1", tls: true, rule: CertificateRule.None));
        Assert.Equal(CassandraErrors.NoTls, (await Assert.ThrowsAsync<CassandraConnectException>(() => plainServer.OpenAsync(Bound()))).Message);
        await using var plainClient = new CassandraConnection(await SettingsAsync("5.0", tls: false));
        Assert.Contains((await Assert.ThrowsAsync<CassandraConnectException>(() => plainClient.OpenAsync(Bound()))).Message, new[] { CassandraErrors.NeedsTls, CassandraErrors.MayNeedTls });
        var settings = await SettingsAsync("5.0");
        await using var untrusted = new CassandraConnection(new CassandraSettings { Endpoint = new CassandraEndpoint { Host = Address, Port = 19042 }, Username = User, Password = "x" });
        Assert.Equal(Contract.TlsCertReason.UntrustedRoot, (await Assert.ThrowsAsync<CassandraTlsException>(() => untrusted.OpenAsync(Bound()))).Reason);
        await using var otherName = new CassandraConnection(new CassandraSettings { Endpoint = new CassandraEndpoint { Host = "db.example.com", Port = 19042, Dial = (Address, 19042), Roots = settings.Endpoint.Roots }, Username = User, Password = "x" });
        Assert.Equal(Contract.TlsCertReason.NameMismatch, (await Assert.ThrowsAsync<CassandraTlsException>(() => otherName.OpenAsync(Bound()))).Reason);
    }

    /// <summary>Every value of the recorded sheet, sent from its text through a bind marker, comes back as the same text.</summary>
    [IntegrationTheory, MemberData(nameof(Servers))]
    public Task Values_of_every_type_survive_the_round_trip(string version) => WithKeyspaceAsync(version, async (c, _) =>
    {
        var values = new List<(string Type, string Text, string Literal)>();
        foreach (var row in CassandraFrameTests.Data("type-sheet.json").GetProperty("rows").EnumerateArray())
        {
            var type = row.GetProperty("type").GetString()!;
            foreach (var s in row.GetProperty("servers").EnumerateObject())
            {
                if (!s.Name.Contains(version, StringComparison.Ordinal) || !s.Value.TryGetProperty("encodeRoundTrips", out var e) || e.GetString() != "yes") continue;
                var wire = s.Value.GetProperty("wireType").GetString()!;
                if (wire.Contains('\'') || type == "counter") continue; // custom classes; a counter cannot stand beside other columns
                values.Add((type, s.Value.GetProperty("display").GetString()!, s.Value.GetProperty("literal").GetString()!));
            }
        }
        var types = values.Select(v => v.Type).Distinct().ToArray();
        Assert.True(types.Length > 20, $"{types.Length} types");
        // The sheet's own types.
        await ReadAsync(Command(c, "CREATE TYPE addr (street text, zip int, tags frozen<set<text>>)"));
        await ReadAsync(Command(c, "CREATE TYPE person (\"Full Name\" text, home frozen<addr>, moves list<frozen<addr>>, since duration)"));
        if (version == "5.0") await ReadAsync(Command(c, "CREATE TYPE withvec (name text, v vector<float, 3>)"));
        await ReadAsync(Command(c, $"CREATE TABLE v (id int PRIMARY KEY, {string.Join(", ", types.Select((t, i) => $"c{i} {t}"))})"));
        for (var id = 0; id < values.Count; id++)
        {
            var (type, text, _) = values[id];
            var column = "c" + Array.IndexOf(types, type);
            await ReadAsync(With(Command(c, $"INSERT INTO v (id, {column}) VALUES (:id, :v)"), (":id", $"{id}"), (":v", text)));
            await using var r = (CassandraDataReader)await With(Command(c, $"SELECT {column} FROM v WHERE id = ?"), ("?1", $"{id}")).ExecuteReaderAsync(Bound());
            Assert.True(await r.ReadAsync(Bound()));
            // An empty collection that is not frozen is null to Cassandra.
            if (r.IsDBNull(0)) Assert.Contains(text, new[] { "[]", "{}" });
            else Assert.Equal(text, r.Text(0));
        }
        await ReadAsync(With(Command(c, "INSERT INTO v (id, c0) VALUES (:id, :v)"), ("id", "-1"), ("v", null)));
        Assert.Equal([DBNull.Value], (await ReadAsync(Command(c, "SELECT c0 FROM v WHERE id = -1")))[0]);
    });

    [IntegrationTheory, MemberData(nameof(Servers))]
    public Task Pages_limits_conditions_warnings_and_errors(string version) => WithKeyspaceAsync(version, async (c, messages) =>
    {
        await ReadAsync(Command(c, "CREATE TABLE n (p int, k int, v text, PRIMARY KEY (p, k))"));
        Assert.Empty(messages);
        for (var from = 0; from < 1_200; from += 100)
            await ReadAsync(Command(c, "BEGIN UNLOGGED BATCH " + string.Concat(Enumerable.Range(from, 100).Select(i => $"INSERT INTO n (p, k, v) VALUES (1, {i}, 'row {i}'); ")) + "APPLY BATCH"));
        Assert.Equal(Enumerable.Range(0, 1_200), (await ReadAsync(Command(c, "SELECT k, v FROM n WHERE p = 1 -- all"))).Select(r => (int)r[0]));
        Assert.Equal(101, (await ReadAsync(Command(c, "SELECT k FROM n WHERE p = 1", maxRows: 100))).Count);
        Assert.Equal(3, (await ReadAsync(With(Command(c, "SELECT k FROM n WHERE p = :p AND k IN :ks"), ("p", "1"), ("ks", "[5, 6, 7]")))).Count);

        messages.Clear();
        Assert.Equal(false, (await ReadAsync(Command(c, "INSERT INTO n (p, k, v) VALUES (1, 1, 'x') IF NOT EXISTS")))[0][0]);
        Assert.Equal([CassandraErrors.NotAppliedShowsRow], messages);

        var syntax = Assert.Single(CassandraErrors.Translate(await Assert.ThrowsAsync<CassandraServerException>(() => ReadAsync(Command(c, "SELECT k\nFORM n")))));
        Assert.Equal((2, 2000), (syntax.Line, syntax.Number));
        var invalid = await Assert.ThrowsAsync<CassandraServerException>(() => ReadAsync(Command(c, "SELECT nope FROM n")));
        Assert.Equal(CqlError.Invalid, invalid.Code);
        await Assert.ThrowsAsync<CassandraServerException>(() => c.ChangeDatabaseAsync("no_such_keyspace", Bound()));
        Assert.StartsWith("qcas_client_", c.Database);
        Assert.Equal(ConnectionState.Open, c.State);
        // The table changes between two pages: the server forgets the statement, and it is prepared again by itself.
        await using (var r = await With(Command(c, "SELECT k FROM n WHERE p = :p"), ("p", "1")).ExecuteReaderAsync(Bound()))
        {
            Assert.True(await r.ReadAsync(Bound()));
            await using var other = new CassandraConnection(await SettingsAsync(version));
            await other.OpenAsync(Bound());
            await ReadAsync(Command(other, $"ALTER TABLE {c.Database}.n ADD extra int"));
            var rows = 1;
            while (await r.ReadAsync(Bound())) rows++;
            Assert.Equal(1_200, rows);
        }
        Assert.Equal(4, (await ReadAsync(With(Command(c, "SELECT * FROM n WHERE p = :p AND k = :k"), ("p", "1"), ("k", "1"))))[0].Length);
    });

    /// <summary>
    /// The fixture's million rows, in 16 token ranges: with every CPU busy one count over all of them ran into the server's 10 s even
    /// in steps of 5,000 rows. That such a step is asked for is the unit test's to prove
    /// (<see cref="CassandraConnectionTests.An_aggregate_keeps_its_page_whatever_the_row_limit"/>).
    /// </summary>
    [IntegrationTheory, MemberData(nameof(Servers))]
    public async Task A_million_rows_are_counted_in_token_ranges(string version)
    {
        await using var c = new CassandraConnection(await SettingsAsync(version));
        await c.OpenAsync(Bound());
        var rows = 0L;
        for (var i = -8L; i < 8; i++)
        {
            var cmd = Command(c, $"SELECT COUNT(*) FROM querithm_bench.rows_1m WHERE token(bucket) >= {i << 60} AND token(bucket) <= {(i << 60) + ((1L << 60) - 1)}", maxRows: 100);
            cmd.AggregateOf = ("querithm_bench", "rows_1m");
            rows += (long)Assert.Single(await ReadAsync(cmd))[0];
        }
        Assert.Equal(1_000_000L, rows);
    }

    [IntegrationTheory, MemberData(nameof(Servers))]
    public Task Too_few_replicas_are_the_servers_refusal(string version) => WithKeyspaceAsync(version, async (c, _) =>
    {
        await ReadAsync(Command(c, "CREATE TABLE q (k int PRIMARY KEY)"));
        var ex = await Assert.ThrowsAsync<CassandraServerException>(() => ReadAsync(Command(c, "INSERT INTO q (k) VALUES (1)")));
        Assert.Equal("The server refused the statement: consistency QUORUM needs 2 replicas, and 1 is alive. Querithm did not try again. " + CassandraErrors.PartlyWritten, CassandraErrors.Translate(ex)[0].Message);
        Assert.True(CassandraErrors.OutcomeKnown(ex));
        // Querithm's own reads do not use the profile's level.
        await c.ValidateAsync(Bound());
    }, CqlConsistency.Quorum, replicas: 3);

    [IntegrationTheory, MemberData(nameof(Servers))]
    public Task A_cancel_ends_a_long_read_and_the_next_connection_works(string version) => WithKeyspaceAsync(version, async (c, messages) =>
    {
        await ReadAsync(Command(c, "CREATE TABLE w (p int, k int, v text, PRIMARY KEY (p, k))"));
        var wide = new string('w', 2_000);
        for (var from = 0; from < 4_000; from += 20)
            await ReadAsync(Command(c, "BEGIN UNLOGGED BATCH " + string.Concat(Enumerable.Range(from, 20).Select(i => $"INSERT INTO w (p, k, v) VALUES (1, {i}, '{wide}'); ")) + "APPLY BATCH"));
        messages.Clear();
        // Between two pages nothing is on its way: the read ends and the connection stays.
        var cmd = Command(c, "SELECT p, k, v FROM w");
        await using (var r = await cmd.ExecuteReaderAsync(Bound()))
        {
            for (var i = 0; i < 500; i++) Assert.True(await r.ReadAsync(Bound()));
            cmd.Cancel();
            await Assert.ThrowsAsync<CassandraStoppedException>(() => r.ReadAsync(Bound()));
        }
        Assert.Empty(messages);
        await c.ValidateAsync(Bound());
        // In the middle of a request (a count of a million rows takes the server seconds) the connection goes.
        var count = Command(c, "SELECT COUNT(*) FROM querithm_bench.rows_1m");
        count.AggregateOf = ("querithm_bench", "rows_1m");
        var run = ReadAsync(count);
        await Task.Delay(100);
        count.Cancel();
        Assert.True((await Assert.ThrowsAsync<CassandraStoppedException>(() => run.WaitAsync(Limit))).MayHaveRun);
        Assert.Equal(ConnectionState.Closed, c.State);
        Assert.Equal([CassandraErrors.StoppedMayWrite], messages);
        await using var next = new CassandraConnection(await SettingsAsync(version));
        await next.OpenAsync(Bound());
        await next.ValidateAsync(Bound());
    });
}
