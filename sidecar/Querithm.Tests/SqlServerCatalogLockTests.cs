using System.Data;
using System.Reflection;
using Microsoft.Data.SqlClient;
using Querithm.Providers.SqlServer;
using Querithm.Tests.Fakes;

namespace Querithm.Tests;

/// <summary>
/// Completion audit 2026-11-25, M25: a SQL Server catalog read behind another session's open DDL transaction waited up to
/// the refresh's 5-minute budget. It now runs under a lock timeout, gives a clear reason when it hits it, and always puts
/// the pooled connection's lock timeout back.
/// </summary>
public class SqlServerCatalogLockTests
{
    static readonly DataTable EmptyStamps = FakeResult.Table([
        ("object_id", typeof(int)), ("schema", typeof(string)), ("name", typeof(string)), ("type", typeof(string)),
        ("modified", typeof(long)), ("rtype", typeof(string)), ("parent", typeof(int))]);

    static FakeDbConnection Conn(Func<string, FakeResult> answer) => new((cmd, _) => Task.FromResult(answer(cmd.CommandText)));

    [Fact]
    public async Task Stamps_are_read_under_a_lock_timeout_that_is_reset_afterwards()
    {
        var c = Conn(sql => sql.StartsWith("SET", StringComparison.Ordinal) ? FakeResult.None : new FakeResult([EmptyStamps]));
        await new SqlServerMetadata().GetStampsAsync(c, CancellationToken.None);
        var log = c.Log.ToArray();
        Assert.Equal($"SET LOCK_TIMEOUT {SqlServerMetadata.CatalogLockTimeoutMs}", log[0]);
        Assert.Contains("FROM sys.objects", log[1]);
        Assert.Equal("SET LOCK_TIMEOUT -1", log[^1]);
    }

    [Fact]
    public async Task Details_are_read_under_a_lock_timeout_that_is_reset_afterwards()
    {
        var c = Conn(_ => FakeResult.None);
        await new SqlServerMetadata().GetDetailsAsync(c, [1, 2], CancellationToken.None);
        var log = c.Log.ToArray();
        Assert.Equal($"SET LOCK_TIMEOUT {SqlServerMetadata.CatalogLockTimeoutMs}", log[0]);
        Assert.Equal("SET LOCK_TIMEOUT -1", log[^1]);
        Assert.Equal(2, log.Count(l => l.StartsWith("SET LOCK_TIMEOUT", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task A_lock_timeout_says_why_and_still_resets_the_connection()
    {
        var c = Conn(sql => sql.StartsWith("SET", StringComparison.Ordinal) ? FakeResult.None : throw LockTimeout());
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() => new SqlServerMetadata().GetStampsAsync(c, CancellationToken.None));
        Assert.Equal(SqlServerMetadata.CatalogLockedMessage, e.Message);
        Assert.Equal("SET LOCK_TIMEOUT -1", c.Log.ToArray()[^1]);
        Assert.Equal(ConnectionState.Open, c.State); // reset worked: the pool may keep it
    }

    [Fact]
    public async Task Another_failure_passes_through_unchanged_and_still_resets_the_connection()
    {
        var c = Conn(sql => sql.StartsWith("SET", StringComparison.Ordinal) ? FakeResult.None : throw new FakeDbException("permission denied"));
        var e = await Assert.ThrowsAsync<FakeDbException>(() => new SqlServerMetadata().GetStampsAsync(c, CancellationToken.None));
        Assert.Equal("permission denied", e.Message);
        Assert.Equal("SET LOCK_TIMEOUT -1", c.Log.ToArray()[^1]);
    }

    [Fact]
    public async Task A_cancelled_read_still_resets_the_lock_timeout()
    {
        using var cts = new CancellationTokenSource();
        var c = new FakeDbConnection((cmd, ct) =>
        {
            if (cmd.CommandText.StartsWith("SET", StringComparison.Ordinal)) return Task.FromResult(FakeResult.None);
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.FromResult(FakeResult.None);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new SqlServerMetadata().GetStampsAsync(c, cts.Token));
        Assert.Equal("SET LOCK_TIMEOUT -1", c.Log.ToArray()[^1]);
        Assert.Equal(ConnectionState.Open, c.State);
    }

    /// <summary>Review round 3: the first SET was outside the try, so a cancel landing on it (after the server applied it) skipped the reset.</summary>
    [Fact]
    public async Task A_cancel_on_the_first_set_still_resets_the_lock_timeout()
    {
        using var cts = new CancellationTokenSource();
        var c = new FakeDbConnection((cmd, ct) =>
        {
            if (cmd.CommandText == $"SET LOCK_TIMEOUT {SqlServerMetadata.CatalogLockTimeoutMs}") { cts.Cancel(); ct.ThrowIfCancellationRequested(); }
            return Task.FromResult(FakeResult.None);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new SqlServerMetadata().GetStampsAsync(c, cts.Token));
        Assert.Equal("SET LOCK_TIMEOUT -1", c.Log.ToArray()[^1]);
    }

    [Fact]
    public async Task A_reset_that_fails_closes_the_connection_so_the_pool_discards_it()
    {
        var c = Conn(sql => sql == "SET LOCK_TIMEOUT -1" ? throw new FakeDbException("connection lost")
            : sql.StartsWith("SET", StringComparison.Ordinal) ? FakeResult.None : new FakeResult([EmptyStamps]));
        await new SqlServerMetadata().GetStampsAsync(c, CancellationToken.None);
        Assert.Equal(ConnectionState.Closed, c.State); // never pooled with a 10-second lock timeout a user's query would inherit
    }

    [Fact]
    public void Only_error_1222_counts_as_a_lock_timeout()
    {
        Assert.True(SqlServerMetadata.IsLockTimeout(LockTimeout()));
        Assert.False(SqlServerMetadata.IsLockTimeout(SqlError(229, "permission denied")));
        Assert.False(SqlServerMetadata.IsLockTimeout(new FakeDbException("Lock request time out period exceeded.")));
    }

    static SqlException LockTimeout() => SqlError(1222, "Lock request time out period exceeded.");

    /// <summary>SqlException has no public constructor: built the way the driver builds one.</summary>
    internal static SqlException SqlError(int number, string message, byte severity = 16)
    {
        var ctor = typeof(SqlError).GetConstructors(BindingFlags.NonPublic | BindingFlags.Instance).OrderByDescending(x => x.GetParameters().Length).First();
        var args = ctor.GetParameters().Select(p => p.ParameterType switch
        {
            var t when t == typeof(int) && p.Name == "infoNumber" => (object?)number,
            var t when t == typeof(int) => p.Name == "batchIndex" ? -1 : 0,
            var t when t == typeof(uint) => 0u,
            var t when t == typeof(byte) => p.Name == "errorClass" ? severity : (byte)1,
            var t when t == typeof(string) => p.Name == "errorMessage" ? message : "",
            _ => null,
        }).ToArray();
        var error = (SqlError)ctor.Invoke(args);
        var errors = (SqlErrorCollection)Activator.CreateInstance(typeof(SqlErrorCollection), nonPublic: true)!;
        typeof(SqlErrorCollection).GetMethod("Add", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(errors, [error]);
        var create = typeof(SqlException).GetMethods(BindingFlags.NonPublic | BindingFlags.Static)
            .First(m => m.Name == "CreateException" && m.GetParameters() is [{ } a, { } b] && a.ParameterType == typeof(SqlErrorCollection) && b.ParameterType == typeof(string));
        return (SqlException)create.Invoke(null, [errors, "16.0"])!;
    }
}
