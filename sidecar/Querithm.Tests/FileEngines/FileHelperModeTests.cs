using Querithm.Contract;

namespace Querithm.Tests.FileEngines;

/// <summary>
/// The 2026-12-06 flake (<c>SignInMatrixFileEnginesTests.Allow_writes_upgrades_the_grant_and_the_next_session_writes(DuckDb)</c>,
/// about 1 in 100 runs under load): a run's metadata read, queued for a tab that closed before it began, reads the file
/// on a helper connection of its own with the grant as it was (writes allowed). A tab opening the file read-only right
/// after collided with it ("already open with writes allowed"): DuckDB holds one access mode per file in a process. The
/// tab now waits for such helpers to close (bounded); the helper here is held open on purpose, so no timing is needed.
/// </summary>
public sealed class FileHelperModeTests
{
    const string Setup = "CREATE TABLE t (id INTEGER PRIMARY KEY, v VARCHAR); INSERT INTO t VALUES (1, 'a');";

    static async Task<(DuckDbHost H, string Path, Profile Profile, System.Data.Common.DbConnection Helper)> HelperHoldsTheFileAsync()
    {
        var h = new DuckDbHost();
        var path = h.NewDatabase("sales.duckdb", Setup);
        var (p, rw) = await h.OpenFileAsync(path, FileAccessMode.ReadWrite);
        Assert.Null((await h.RunAsync(rw, "INSERT INTO t VALUES (2, 'b')")).Done.Error);
        await h.Rpc.SessionClose(new SessionCloseParams { SessionId = rw });
        // The closed tab's metadata read: a helper on the file with the grant as it was (writes allowed).
        using var open = new CancellationTokenSource(TestTime.Of(TimeSpan.FromSeconds(30)));
        var sessions = h.Services.Sessions;
        var helper = await sessions.OpenDedicatedAsync(sessions.GetProfile(p.Id), sessions.Providers.Get(Engine.DuckDb), null, open.Token);
        return (h, path, p, helper);
    }

    [Fact]
    public async Task A_read_only_tab_waits_for_a_helper_that_holds_the_file_with_writes_allowed()
    {
        var (h, path, p, helper) = await HelperHoldsTheFileAsync();
        await using var _ = h;
        // Far above the bound below: the run must end because the helper closed, not because the wait ran out.
        h.Services.Sessions.HelperWaitLimit = TimeSpan.FromMinutes(5);
        var ro = await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, FileGrant = DuckDbHost.Grant(path) });
        var run = h.RunAsync(ro.SessionId, "INSERT INTO t VALUES (3, 'c')");
        await Task.Delay(300);
        Assert.False(run.IsCompleted); // waiting for the helper, not failing on it
        await helper.DisposeAsync();
        var (done, _, _) = await run.WaitAsync(TestTime.Of(TimeSpan.FromSeconds(30)));
        // The tab opened read-only, as asked: the write is refused for that reason, not for the helper.
        Assert.Contains("read-only", done.Error?.Message ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("already open", done.Error?.Message ?? "", StringComparison.OrdinalIgnoreCase);
        var (count, batches, _) = await h.RunAsync(ro.SessionId, "SELECT CAST(count(*) AS VARCHAR) AS n FROM t");
        Assert.Null(count.Error);
        Assert.Equal("2", ((Apache.Arrow.StringArray)batches[0].Column("n")).GetString(0));
    }

    [Fact]
    public async Task The_wait_is_bounded_and_then_the_provider_says_why()
    {
        // No unbounded wait (CLAUDE.md §4): a helper that never closes delays the tab by the limit, then the open goes ahead
        // and fails on DuckDB's one-mode-per-file rule; the answer names the background read that holds the file, not "close
        // the tabs of that connection" (no tab holds it; OPEN-ITEMS 2026-12-07).
        var (h, path, p, helper) = await HelperHoldsTheFileAsync();
        await using var _ = h;
        await using var __ = helper;
        h.Services.Sessions.HelperWaitLimit = TimeSpan.FromMilliseconds(200);
        var opens = 0;
        h.Services.Sessions.AfterHelperWaitSeam = () => { opens++; return Task.CompletedTask; };
        var ro = await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, FileGrant = DuckDbHost.Grant(path) });
        var (done, _, _) = await h.RunAsync(ro.SessionId, "SELECT 1");
        Assert.Contains("A metadata read in the background still holds this database file with writes allowed", done.Error?.Message ?? "");
        Assert.DoesNotContain("Close the tabs", done.Error?.Message ?? "");
        Assert.Equal(1, opens); // the limit is one for the whole open: a wait that ran out is not followed by a second one
    }

    [Fact]
    public async Task A_second_helper_that_starts_after_the_wait_is_waited_for_too()
    {
        // The wait checked once: a helper that started just after it (or after the first one closed) still collided with the
        // tab's open. The open now retries once after waiting for it again (OPEN-ITEMS 2026-12-07).
        var (h, path, p, helper) = await HelperHoldsTheFileAsync();
        await using var _ = h;
        var sessions = h.Services.Sessions;
        sessions.HelperWaitLimit = TimeSpan.FromMinutes(5); // the run must end because the helpers closed
        System.Data.Common.DbConnection? second = null;
        sessions.AfterHelperWaitSeam = async () =>
        {
            if (second != null) return;
            // The first helper closed and the tab's wait ended: a second read for the closed tab opens the file right then.
            // It reads with the grant as it was when it was queued: writes allowed.
            using var open = new CancellationTokenSource(TestTime.Of(TimeSpan.FromSeconds(30)));
            sessions.RememberFileGrant(p.Id, DuckDbHost.Grant(path, FileAccessMode.ReadWrite));
            try { second = await sessions.OpenDedicatedAsync(sessions.GetProfile(p.Id), sessions.Providers.Get(Engine.DuckDb), null, open.Token); }
            finally { sessions.RememberFileGrant(p.Id, DuckDbHost.Grant(path)); }
        };
        var ro = await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, FileGrant = DuckDbHost.Grant(path) });
        var run = h.RunAsync(ro.SessionId, "INSERT INTO t VALUES (3, 'c')");
        await Task.Delay(300);
        Assert.False(run.IsCompleted); // waiting for the first helper
        await helper.DisposeAsync();
        var deadline = DateTime.UtcNow + TestTime.Of(TimeSpan.FromSeconds(30));
        while (second == null && DateTime.UtcNow < deadline) await Task.Delay(20);
        Assert.NotNull(second);
        await Task.Delay(300);
        Assert.False(run.IsCompleted, run.IsCompleted ? run.Result.Done.Error?.Message : null); // the open met the second helper and waits for it
        await second!.DisposeAsync();
        var (done, _, _) = await run.WaitAsync(TestTime.Of(TimeSpan.FromSeconds(30)));
        Assert.Contains("read-only", done.Error?.Message ?? "", StringComparison.OrdinalIgnoreCase); // the tab's own mode
        Assert.DoesNotContain("already open", done.Error?.Message ?? "", StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("metadata read", done.Error?.Message ?? "", StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task A_tab_in_the_helpers_own_mode_shares_the_file_at_once()
    {
        var (h, path, p, helper) = await HelperHoldsTheFileAsync();
        await using var _ = h;
        await using var __ = helper;
        h.Services.Sessions.HelperWaitLimit = TimeSpan.FromMinutes(5); // a wait would hang the test, not pass it
        var rw = await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, FileGrant = DuckDbHost.Grant(path, FileAccessMode.ReadWrite) });
        var (done, _, _) = await h.RunAsync(rw.SessionId, "INSERT INTO t VALUES (3, 'c')").WaitAsync(TestTime.Of(TimeSpan.FromSeconds(30)));
        Assert.Null(done.Error);
    }
}
