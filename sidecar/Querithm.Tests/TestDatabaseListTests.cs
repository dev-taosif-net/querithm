using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Logging;
using Querithm.Core.Sessions;

namespace Querithm.Tests;

/// <summary>
/// profile.test's database list for the profile editor's Database field (TestDatabaseList): what is offered, and that a
/// list which cannot be read degrades to a reason without failing the test. Each engine against a real server is in
/// Integration/TestDatabaseListIntegrationTests; SQLite and DuckDB in FileEngines/SignInMatrixFileEnginesTests.
/// </summary>
public class TestDatabaseListTests
{
    static MetadataRefreshTests.FakeProvider Fake(Func<CancellationToken, Task<DatabaseInfo[]>>? list = null, Func<Feature, string?>? refuse = null) =>
        new(new MetadataRefreshTests.SlowMetadata()) { Databases = list, Refuse = refuse };

    static CancellationToken Bounded() => new CancellationTokenSource(TimeSpan.FromSeconds(30)).Token;

    static Profile Unsaved() => new() { Id = "", Name = "t", Engine = Engine.Pg, Host = "h", Auth = AuthKind.Password, Username = "u" };

    [Fact]
    public void Names_profile_save_would_refuse_are_left_out_and_the_order_is_kept()
    {
        var r = TestDatabaseList.Shape(
        [
            new() { Name = "sales", State = "ONLINE" },
            new() { Name = "bad\nname" },
            new() { Name = "zero\u200Bwidth" },
            new() { Name = "   " },
            new() { Name = "sales" },
            new() { Name = "archive", State = "OFFLINE" },
            new() { Name = "odd", State = "x\u0007" },
            new() { Name = "master", IsSystem = true, State = "ONLINE" },
        ]);
        Assert.Null(r.Note);
        Assert.Equal(["sales", "archive", "odd", "master"], r.Databases!.Select(d => d.Name));
        Assert.Equal("OFFLINE", r.Databases![1].State);
        Assert.Null(r.Databases![2].State); // a state with a control character is dropped, the name kept
        Assert.True(r.Databases![3].IsSystem);
    }

    [Fact]
    public void A_server_with_more_databases_than_the_cap_says_so()
    {
        var many = Enumerable.Range(0, TestDatabaseList.MaxListed + 25).Select(i => new DatabaseInfo { Name = $"db{i:D5}" }).ToArray();
        var r = TestDatabaseList.Shape(many);
        Assert.Equal(TestDatabaseList.MaxListed, r.Databases!.Length);
        Assert.Equal("db00000", r.Databases[0].Name);
        Assert.Contains($"first {TestDatabaseList.MaxListed} of {TestDatabaseList.MaxListed + 25}", r.Note);
    }

    [Fact]
    public async Task An_engine_with_one_database_per_connection_refuses_with_its_reason_and_lists_nothing()
    {
        var asked = false;
        var fake = Fake(_ => { asked = true; return Task.FromResult<DatabaseInfo[]>([new() { Name = "x" }]); }, f => f == Feature.ChangeDatabase ? "One database per connection." : null);
        var r = await TestDatabaseList.ReadAsync(fake, new MetadataRefreshTests.FakeConnection(), Bounded());
        Assert.Null(r.Databases);
        Assert.Equal("One database per connection.", r.Note);
        Assert.False(asked);
    }

    [Fact]
    public async Task A_list_that_never_answers_ends_at_the_limit_with_a_reason()
    {
        var fake = Fake(async ct => { await Task.Delay(Timeout.Infinite, ct); return []; });
        var watch = System.Diagnostics.Stopwatch.StartNew();
        var r = await TestDatabaseList.ReadAsync(fake, new MetadataRefreshTests.FakeConnection(), Bounded(), TimeSpan.FromMilliseconds(100));
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"took {watch.Elapsed}");
        Assert.Null(r.Databases);
        Assert.Contains("took too long", r.Note);
    }

    [Fact]
    public async Task A_driver_that_reports_its_cancel_as_an_error_still_reads_as_the_timeout()
    {
        // SqlClient's cancel surfaces as SqlException ("Operation cancelled by user"), not OperationCanceledException.
        var fake = Fake(async ct =>
        {
            try { await Task.Delay(Timeout.Infinite, ct); }
            catch (OperationCanceledException) { throw new InvalidOperationException("A severe error occurred on the current command. Operation cancelled by user."); }
            return [];
        });
        var r = await TestDatabaseList.ReadAsync(fake, new MetadataRefreshTests.FakeConnection(), Bounded(), TimeSpan.FromMilliseconds(100));
        Assert.Null(r.Databases);
        Assert.Contains("took too long", r.Note);
    }

    [Fact]
    public async Task A_refused_list_says_why_without_the_secret()
    {
        LogScrubber.RegisterSecret("Tdl-s3cret-91");
        var fake = Fake(_ => throw new InvalidOperationException("permission denied for Tdl-s3cret-91"));
        var r = await TestDatabaseList.ReadAsync(fake, new MetadataRefreshTests.FakeConnection(), Bounded());
        Assert.Null(r.Databases);
        Assert.StartsWith("The databases could not be listed: permission denied", r.Note);
        Assert.DoesNotContain("Tdl-s3cret-91", r.Note);
    }

    [Fact]
    public async Task Profile_test_lists_the_databases_only_when_asked()
    {
        var fake = Fake(_ => Task.FromResult<DatabaseInfo[]>([new() { Name = "app", State = "ONLINE" }, new() { Name = "postgres", IsSystem = true, State = "ONLINE" }]));
        await using var h = new TestHost(fake);
        var plain = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = Unsaved(), Secret = "x" });
        Assert.True(plain.Ok);
        Assert.Null(plain.Databases);
        Assert.Null(plain.DatabasesNote);

        var listed = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = Unsaved(), Secret = "x", ListDatabases = true });
        Assert.True(listed.Ok);
        Assert.Equal(["app", "postgres"], listed.Databases!.Select(d => d.Name));
        Assert.True(listed.Databases![1].IsSystem);
        Assert.Equal("Fake 1", listed.ServerVersion);
    }

    [Fact]
    public async Task A_list_that_fails_still_reports_a_working_connection()
    {
        var fake = Fake(_ => throw new InvalidOperationException("no permission to list databases"));
        await using var h = new TestHost(fake);
        var r = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = Unsaved(), Secret = "x", ListDatabases = true });
        Assert.True(r.Ok);
        Assert.Null(r.Error);
        Assert.Null(r.Databases);
        Assert.Contains("no permission to list databases", r.DatabasesNote);
    }

    /// <summary>The list is for the user who does not know the name, and a login that may not enter the default database got the refusal alone.</summary>
    [Theory]
    [InlineData(true, null)]   // asked for, and the other database answers
    [InlineData(false, null)]  // not asked for: no other connection is opened
    [InlineData(true, "enter")] // the other database is closed too: the first refusal stands alone
    [InlineData(true, "list")]  // it opens, and its list fails
    public async Task A_database_the_login_may_not_enter_still_brings_the_list(bool asked, string? breaks)
    {
        var fake = new MetadataRefreshTests.FakeProvider(new MetadataRefreshTests.SlowMetadata())
        {
            ListingDatabase = "template1",
            RefuseDatabase = db => db == "template1" && breaks != "enter" ? null : new InvalidOperationException($"permission denied for database {db}"),
            Databases = _ => breaks == "list" ? throw new InvalidOperationException("no list") : Task.FromResult<DatabaseInfo[]>([new() { Name = "app", State = "ONLINE" }]),
        };
        await using var h = new TestHost(fake);
        var r = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = Unsaved() with { DatabaseDefault = "postgres" }, Secret = "x", ListDatabases = asked });
        Assert.Equal((false, "permission denied for database postgres"), (r.Ok, r.Error));
        Assert.Equal(asked ? ["postgres", "template1"] : ["postgres"], fake.OpenedOn);
        if (asked && breaks == null)
        {
            Assert.Equal(["app"], r.Databases!.Select(d => d.Name));
            Assert.Equal("The list of databases was read from template1: choose one this login may open.", r.DatabasesNote);
        }
        else Assert.Equal((null, null), (r.Databases, r.DatabasesNote));
    }

    [Fact]
    public async Task A_failed_connection_lists_nothing()
    {
        var fake = new MetadataRefreshTests.FakeProvider(new MetadataRefreshTests.SlowMetadata(), new InvalidOperationException("refused"))
        {
            Databases = _ => throw new Xunit.Sdk.XunitException("listed without a connection"),
        };
        await using var h = new TestHost(fake);
        var r = await h.Rpc.ProfileTest(new ProfileTestParams { Profile = Unsaved(), Secret = "x", ListDatabases = true });
        Assert.False(r.Ok);
        Assert.Null(r.Databases);
        Assert.Null(r.DatabasesNote);
    }
}
