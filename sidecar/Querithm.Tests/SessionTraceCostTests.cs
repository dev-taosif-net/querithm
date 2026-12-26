using System.Diagnostics;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Sessions;
using Xunit.Abstractions;

namespace Querithm.Tests;

/// <summary>What a run waits for while its text is read for what it leaves on the connection (ARCHITECTURE §6 rule 8, §14 "Session reset").</summary>
[Collection("timing")]
public sealed class SessionTraceCostTests(ITestOutputHelper output)
{
    const string Line = "SELECT a.id, a.name, b.total FROM sales_orders a JOIN customers b ON b.id = a.customer_id WHERE a.created > '2026-01-01' AND b.name LIKE 'x%' ORDER BY a.id;\n";

    [Theory]
    [InlineData(Engine.Mssql)]
    [InlineData(Engine.Pg)]
    [InlineData(Engine.CockroachDb)]
    [InlineData(Engine.MySql)]
    [InlineData(Engine.TiDb)]
    [InlineData(Engine.Oracle)]
    public void Reading_the_longest_text_costs_less_than_its_budget(Engine engine)
    {
        var provider = Provider(engine);
        double Median(int length, int rounds)
        {
            var text = string.Concat(Enumerable.Repeat(Line, Math.Max(1, length / Line.Length)));
            var took = new List<double>();
            for (var i = 0; i < rounds; i++)
            {
                var sent = text + new string(' ', i); // another text each time
                provider.Language.Classify(sent); // as a run does just before (SQL Server's reader uses that parse again)
                var clock = Stopwatch.StartNew();
                provider.LeavesOnSession(sent);
                took.Add(clock.Elapsed.TotalMilliseconds);
            }
            return took.Order().ElementAt(took.Count / 2);
        }
        Median(Line.Length, 50); // compiled
        var (one, ten, longest) = (Median(Line.Length, 41), Median(10_000, 21), Median(SessionManager.MaxTraceText - 100, 5));
        output.WriteLine($"{engine}: one statement {one:0.000} ms, 10,000 characters {ten:0.0} ms, {SessionManager.MaxTraceText} {longest:0} ms");
        Assert.True(longest < TestTime.Budget(500), $"{engine}: {longest:0} ms");
    }

    /// <summary>A script is read once per run: no reader may take longer for each statement the more there are (5,000 of them read 5,000 times take minutes).</summary>
    [Theory]
    [InlineData(Engine.Mssql, SessionTrace.None)]
    [InlineData(Engine.Oracle, SessionTrace.None)]
    [InlineData(Engine.Pg, SessionTrace.Perhaps)]
    [InlineData(Engine.CockroachDb, SessionTrace.Perhaps)]
    [InlineData(Engine.MySql, SessionTrace.Perhaps)]
    [InlineData(Engine.TiDb, SessionTrace.Perhaps)]
    public void A_script_of_many_statements_is_read_in_one_pass(Engine engine, SessionTrace expected)
    {
        var sql = string.Concat(Enumerable.Repeat("UPDATE t SET a = 1 WHERE b = 2;\n", 5_000));
        var provider = Provider(engine);
        var clock = Stopwatch.StartNew();
        Assert.Equal(expected, provider.LeavesOnSession(sql));
        Assert.True(clock.Elapsed < TestTime.Of(TimeSpan.FromSeconds(10)), $"{engine}: {clock.ElapsedMilliseconds} ms");
    }

    static IDbProvider Provider(Engine engine)
    {
        var dir = Directory.CreateTempSubdirectory("qtrace-").FullName;
        try { return Querithm.Host.EngineSetup.Providers(dir).Single(p => p.Engine == engine); }
        finally { Directory.Delete(dir, true); }
    }
}
