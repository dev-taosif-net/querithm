using System.Diagnostics;
using Querithm.Contract;
using Querithm.Providers.Postgres;
using Querithm.Providers.Postgres.CockroachDb;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D6: the pinned CockroachDB fixture (scripts/bench/docker/compose.yml, profile <c>cockroach</c>): one secure node on
/// 127.0.0.1:26258, database <c>querithm</c>, admin user <c>querithm</c> and least-privileged <c>querithm_ro</c>. Its dev CA
/// is generated inside the container when it is created, so it is read with <c>docker exec</c> (QUERITHM_IT_COCKROACH_CONTAINER
/// names another container). Start it with
/// <c>docker compose -p querithm-fixture -f scripts/bench/docker/compose.yml --profile cockroach up -d --wait cockroach</c>.
/// </summary>
public static class TestCockroach
{
    public const string Host = "127.0.0.1";
    public const int Port = 26258;
    public const string Database = "querithm";

    public static string Container => Environment.GetEnvironmentVariable("QUERITHM_IT_COCKROACH_CONTAINER") is { Length: > 0 } c ? c : "querithm-fixture-cockroach-1";

    public static string Password => FixtureSecrets.Password("cockroach");
    public static string RoPassword => FixtureSecrets.Password("cockroach-ro");

    static readonly Lazy<string> Ca = new(ReadCa);

    /// <summary>A file holding the fixture's CA certificate (public), for Verify full.</summary>
    public static string CaPath => Ca.Value;

    static string ReadCa()
    {
        var pem = Docker("exec", Container, "cat", "/cockroach/certs/ca.crt");
        if (!pem.Contains("BEGIN CERTIFICATE", StringComparison.Ordinal)) throw new InvalidOperationException("No CA certificate in the CockroachDB fixture container.");
        var path = Path.Combine(Path.GetTempPath(), $"querithm-crdb-ca-{Environment.ProcessId}.crt");
        File.WriteAllText(path, pem);
        return path;
    }

    /// <summary>Runs the docker CLI (bounded at 60 s) and returns its standard output.</summary>
    public static string Docker(params string[] args)
    {
        var psi = new ProcessStartInfo("docker") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args) psi.ArgumentList.Add(a);
        using var p = Process.Start(psi)!;
        var stdout = p.StandardOutput.ReadToEndAsync();
        var stderr = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(60_000))
        {
            p.Kill(true);
            throw new TimeoutException($"docker {string.Join(' ', args)} did not finish in 60 s");
        }
        if (p.ExitCode != 0) throw new InvalidOperationException($"docker {string.Join(' ', args)} failed: {stderr.Result}");
        return stdout.Result;
    }

    public static Profile Profile(string name = "Fixture CockroachDB", TlsMode tls = TlsMode.Default, string user = "querithm", string? ca = null,
        EnvironmentKind env = EnvironmentKind.Dev, string database = Database, string host = Host, int port = Port) => new()
        {
            Id = "", Name = name, Engine = Engine.CockroachDb, Host = host, Port = port, Auth = AuthKind.Password, Username = user,
            Environment = env, TlsMode = tls, CaPath = ca, DatabaseDefault = database,
        };

    /// <summary>A TestHost with CockroachDB exposed (and PostgreSQL, for the product checks).</summary>
    public static TestHost NewHost() => new(new CockroachDbProvider(), new PostgresProvider());

    public static async Task<(Profile Profile, string SessionId)> OpenAsync(TestHost h, string user = "querithm", TlsMode tls = TlsMode.Default,
        EnvironmentKind env = EnvironmentKind.Dev, string database = Database)
    {
        var p = await h.Rpc.ProfileSave(Profile(user: user, tls: tls, env: env, database: database));
        var s = await h.Rpc.SessionOpen(new SessionOpenParams { ProfileId = p.Id, Secret = user == "querithm" ? Password : RoPassword, Database = database });
        return (p, s.SessionId);
    }

    /// <summary>A schema of the test's own, so tests in parallel never see each other's objects.</summary>
    public static string NewSchema() => "q" + Guid.NewGuid().ToString("N")[..10];
}
