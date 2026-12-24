using System.Globalization;
using Apache.Arrow;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core;
using Querithm.Providers.ClickHouse;
using Querithm.Providers.MySql;
using Querithm.Providers.Oracle;

namespace Querithm.Tests.Integration;

/// <summary>
/// §7: a result set that fails part-way keeps the rows read before the error (QUERITHM_IT=1). Each statement numbers its
/// rows from 1 and fails at one row that the test names; nothing in it sorts or groups, so a server that sends rows as it
/// makes them has sent the ones before. How many reach the driver before the error is the server's and the driver's own
/// doing, so a test asks for "the first rows, in order, none after the bad one, then the error", and for at least one of
/// them only where that is certain. The file engines are in <c>PendingRowsFileEngineTests</c>.
/// </summary>
public sealed class PendingRowsIntegrationTests
{
    static async Task KeepsWhatCameAsync(TestHost h, string sid, string sql, int badRow, string error, bool some)
    {
        var (done, batches, id) = await h.RunAsync(sid, sql, new ExecuteOptions { MaxRows = 0 }); // the default limit would end the read before a late row
        Assert.Equal(ExecState.Failed, done.State);
        Assert.Contains(error, done.Error!.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(h.Messages(id), m => m.Contains(error, StringComparison.OrdinalIgnoreCase));
        var n = 0;
        foreach (var b in batches)
            for (var i = 0; i < b.Length; i++) Assert.Equal((++n).ToString(CultureInfo.InvariantCulture), Text(b.Column(0), i));
        Assert.True(n < badRow, $"{n} rows, although row {badRow} could not be computed");
        if (some) Assert.NotEqual(0, n);
    }

    static string? Text(IArrowArray column, int row) => column switch
    {
        Int32Array a => a.GetValue(row)?.ToString(CultureInfo.InvariantCulture),
        Int64Array a => a.GetValue(row)?.ToString(CultureInfo.InvariantCulture),
        UInt64Array a => a.GetValue(row)?.ToString(CultureInfo.InvariantCulture),
        Decimal128Array a => a.GetValue(row)?.ToString("0", CultureInfo.InvariantCulture),
        StringArray a => a.GetString(row),
        _ => throw new NotSupportedException(column.GetType().Name),
    };

    static async Task<string> OpenAsync(TestHost h, Profile profile, string secret)
    {
        var p = await h.Rpc.ProfileSave(profile);
        return (await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = secret })).SessionId;
    }

    [IntegrationFact]
    public async Task SqlServer()
    {
        // Row 50 divides by zero (error 8134). ROW_NUMBER over a constant order sorts nothing, and the division is computed
        // for each row on its way out, so rows 1 to 49 are in the reply before the error. SqlClient hands an error of this kind to
        // the messages and ends the read as if it were done (FireInfoMessageEventOnUserErrors), so these rows were never lost here;
        // the ones before a timeout or a lost connection were.
        await using var h = new TestHost();
        var (_, sid) = await h.OpenMssqlAsync();
        await KeepsWhatCameAsync(h, sid,
            "SELECT n, 100 / (50 - n) AS q FROM (SELECT TOP (100) ROW_NUMBER() OVER (ORDER BY (SELECT NULL)) AS n FROM sys.all_objects) t", 50, "divide by zero", some: true);
    }

    [IntegrationFact]
    public async Task Postgres()
    {
        // Row 50 divides by zero (22012). The select list is computed for each row as it is sent: 49 DataRow messages, then
        // the ErrorResponse.
        await using var h = new TestHost();
        var (_, sid) = await h.OpenPgAsync();
        await KeepsWhatCameAsync(h, sid, "SELECT n, 100 / (50 - n) AS q FROM generate_series(1, 100) AS g(n)", 50, "division by zero", some: true);
    }

    /// <summary>
    /// 1/0 is NULL in a SELECT on MySQL, MariaDB and TiDB; a BIGINT past its range is an error (1690) in a SELECT as well.
    /// Row 901 is the first past it. 990 levels stay below the default limit of 1,000 (cte_max_recursion_depth).
    /// </summary>
    const string PastBigint = "WITH RECURSIVE s(n) AS (SELECT 1 UNION ALL SELECT n + 1 FROM s WHERE n < 990) SELECT n, 9223372036854774907 + n AS q FROM s";

    [IntegrationTheory]
    [InlineData("mysql")]
    [InlineData("mariadb")]
    public async Task MySql(string product)
    {
        // The recursive part is stored first; the last SELECT reads it row by row and computes the sum as it sends each one.
        await MySqlIntegrationTests.EnsureDatabaseAsync(product);
        await using var h = new TestHost(new MySqlProvider());
        var sid = await OpenAsync(h, MySqlIntegrationTests.ProfileFor(product), TestHost.MySqlPassword);
        await KeepsWhatCameAsync(h, sid, PastBigint, 901, "out of range", some: true);
    }

    [IntegrationFact]
    public async Task TiDb()
    {
        // TiDB computes a chunk of rows at a time (32, growing to 1,024) and sends each finished one. Whether a chunk left
        // before the one with row 901 failed is its own choice, so none is accepted too.
        await TiDbIntegrationTests.ExecAsync("SELECT 1"); // makes the test database
        await using var h = new TestHost(new TiDbProvider());
        var sid = await OpenAsync(h, TiDbIntegrationTests.ProfileFor(), TestHost.TiDbPassword);
        await KeepsWhatCameAsync(h, sid, PastBigint, 901, "out of range", some: false);
    }

    [IntegrationFact]
    public async Task CockroachDb()
    {
        // Row 150,000 divides by zero. The server keeps the first 512 KiB of a result to itself and may drop them with the
        // error; the rows before 150,000 are more than that. How many of them were sent is not promised, so none is accepted.
        await using var h = TestCockroach.NewHost();
        var (_, sid) = await TestCockroach.OpenAsync(h);
        await KeepsWhatCameAsync(h, sid, "SELECT n, 100 // (150000 - n) AS q FROM generate_series(1, 200000) AS g(n)", 150_000, "division by zero", some: false);
    }

    [IntegrationFact]
    public async Task Oracle()
    {
        // Row 90,001 divides by zero (ORA-01476). Rows come in blocks; the block that failed is lost in the driver with its
        // good rows, and how many rows a block holds is the driver's choice, so none is accepted too.
        await using var h = new TestHost(new OracleProvider());
        var sid = await OpenAsync(h, new Profile
        {
            Id = "", Name = "ora-pending", Engine = Engine.Oracle, Host = "127.0.0.1", Port = OracleIntegrationTests.Port, Auth = AuthKind.Password,
            Username = OracleIntegrationTests.AppUser, DatabaseDefault = OracleIntegrationTests.Service, TlsMode = TlsMode.Disable, TimeoutS = 30,
        }, FixtureSecrets.Password("oracle"));
        await KeepsWhatCameAsync(h, sid, "SELECT level AS n, 1 / (90001 - level) AS q FROM dual CONNECT BY level <= 100000", 90_001, "ORA-01476", some: false);
    }

    [IntegrationFact]
    public async Task ClickHouse()
    {
        // throwIf() stops the block that holds row 20,000. Blocks of 1,000 rows of 1,000 letters fill the server's 1 MB reply
        // buffer again and again before it, so earlier blocks were sent (as in ClickHouseIntegrationTests, "boom at row 20000").
        await using var h = new TestHost(new ClickHouseProvider());
        var sid = await OpenAsync(h, TestClickHouse.Http(), TestClickHouse.Password());
        await KeepsWhatCameAsync(h, sid,
            "SELECT number + 1 AS n, randomString(1000) AS s, throwIf(number = 19999, 'stop here') AS q FROM numbers(40000) SETTINGS max_block_size = 1000, max_threads = 1",
            20_000, "stop here", some: true);
    }
}
