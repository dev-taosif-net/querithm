using System.Globalization;
using Querithm.Intelligence.Cassandra;
using Querithm.Providers.Cassandra;
using static Querithm.Tests.CassandraConnectionTests;
using Probe = Querithm.Tests.CqlTokenizerTests.Probe;

namespace Querithm.Tests.Integration;

/// <summary>
/// Phase D8: the 177 texts of spike S0 (cql-probes.json) sent to real servers again (QUERITHM_IT=1). Each server must answer
/// what was recorded, and the tokenizer must agree with the answers of today: where a statement ends, what a literal holds,
/// what a name is and which markers there are. Everything happens in a keyspace of the test's own with S0's tables: the one
/// name the texts hold (<c>s0p</c>) becomes that keyspace's.
/// </summary>
public sealed class CqlProbesIntegrationTests
{
    public static TheoryData<string> Servers => CassandraClientTests.Servers;

    static readonly string[] Schema =
    [
        "CREATE TYPE addr (street text, zip int)",
        "CREATE TABLE t (id int PRIMARY KEY, v text, f double, b blob, u uuid, d duration, m map<text, timeuuid>, a frozen<addr>, l list<int>)",
        "CREATE TABLE kw (key int PRIMARY KEY, type text, date text, time text, timestamp text, json text, ttl text, count text, values text, user text, text text, int text, "
            + "uuid text, map text, list text, contains text, static text, writetime text)",
    ];

    /// <summary>The text exactly as it is: the client itself ends every request with a line end, which some probes are about.</summary>
    static async Task<CqlResult> SendAsync(CassandraConnection c, CqlOpcode opcode, string text)
    {
        var w = c.Request(opcode);
        w.LongString(text);
        if (opcode == CqlOpcode.Query) CassandraConnection.WriteParameters(w, CqlConsistency.LocalOne, null, null, 100, null);
        return c.Take(await c.ExchangeAsync(w, null, false, null, Bound()));
    }

    /// <summary>What the server says to the text, in the words of the recording.</summary>
    static async Task<(bool Accepted, string Answer)> AskAsync(CassandraConnection c, string text, bool prepare)
    {
        try
        {
            using var r = await SendAsync(c, prepare ? CqlOpcode.Prepare : CqlOpcode.Query, text);
            if (prepare) return (true, "markers: " + (r.Markers.Length == 0 ? "none" : string.Join(", ", r.Markers.Select(m => $"{m.Name} {m.Type}"))));
            if (r.Kind == CqlResultKind.Rows) return (true, $"rows={r.RowCount}, columns {string.Join(", ", r.Columns.Select(x => x.Name))}");
            if (!text.StartsWith("INSERT", StringComparison.Ordinal)) return (true, $"{r.Kind}");
        }
        catch (CassandraServerException ex) { return (ex.Code != CqlError.Syntax, $"0x{ex.Code:X4} {ex.Message}"); }
        var column = text[(text.IndexOf(", ", StringComparison.Ordinal) + 2)..text.IndexOf(") VALUES", StringComparison.Ordinal)];
        var stored = Assert.Single(await ReadAsync(Command(c, $"SELECT {column} FROM t WHERE id = 100")))[0];
        return (true, "stored " + (stored is byte[] b ? "0x" + Convert.ToHexStringLower(b) : Convert.ToString(stored, CultureInfo.InvariantCulture)));
    }

    /// <summary>The recording, said the way this test says it: in this keyspace, and with .NET's own word for the infinite.</summary>
    static Probe Here(Probe p, string keyspace) => p with
    {
        Text = p.Text.Replace("s0p", keyspace, StringComparison.Ordinal),
        Answer = p.Answer.Replace("s0p", keyspace, StringComparison.Ordinal).Replace("\u221E", "Infinity", StringComparison.Ordinal),
    };

    /// <summary>A list of signatures comes in the order of the server's hash table.</summary>
    static string Comparable(string answer) => answer.IndexOf("known type signatures", StringComparison.Ordinal) is >= 0 and var at ? answer[..at] : answer;

    [IntegrationTheory, MemberData(nameof(Servers))]
    public async Task The_tokenizer_reads_every_probe_as_the_server_does(string version) => await CassandraClientTests.WithKeyspaceAsync(version, async (c, _) =>
    {
        foreach (var cql in Schema) await ReadAsync(Command(c, cql));
        var live = new List<Probe>();
        foreach (var recorded in CqlTokenizerTests.Probes)
        {
            var p = Here(recorded, c.Database);
            var (accepted, answer) = await AskAsync(c, p.Text, p.Prepare);
            Assert.Equal((p.Text, p.Accepted, Comparable(p.Answer)), (p.Text, accepted, Comparable(answer)));
            live.Add(p with { Accepted = accepted, Answer = answer });
            await ClearAsync(c, p.Text);
            if (!accepted) continue;

            // What the splitter cuts out of it, sent as a run sends it, is the same statement.
            var cut = CqlTokenizerTests.OnlyStatement(p.Text);
            Assert.Equal((p.Text, true, Comparable(answer)), (p.Text, true, Comparable((await AskAsync(c, cut + "\n", p.Prepare)).Answer)));
            await ClearAsync(c, p.Text);
        }
        Assert.Equal(177, live.Count);
        foreach (var p in live)
        {
            CqlTokenizerTests.AssertReadsWithoutError(p);
            CqlTokenizerTests.AssertRefusalIsReported(p);
            CqlTokenizerTests.AssertMarkers(p);
        }
        Assert.Equal((8, 18), CqlTokenizerTests.CountLiterals(live));
        Assert.Equal((27, 4), CqlTokenizerTests.CountNames(live));

        // Two statements in one text: the server refuses them together and takes each one the splitter finds.
        var two = Assert.Single(live, p => p.Text == "SELECT v FROM t; SELECT v FROM t");
        Assert.False(two.Accepted);
        var parts = CqlClassifier.Classify(two.Text).Batches;
        Assert.Equal(2, parts.Length);
        foreach (var part in parts) Assert.Equal((true, "rows=0, columns v"), await AskAsync(c, two.Text.Substring(part.StartOffset, part.Length) + "\n", false));

        // A line comment at the very end is refused as it stands and taken with the line end every request gets.
        foreach (var text in (string[])["SELECT v FROM t -- x", "SELECT v FROM t // x", "SELECT v FROM t --", "SELECT v FROM t; -- x"])
        {
            Assert.False(Assert.Single(live, p => p.Text == text).Accepted);
            Assert.Equal((text, true, "rows=0, columns v"), await Taken(text + "\n"));
        }

        async Task<(string, bool, string)> Taken(string text)
        {
            var (accepted, answer) = await AskAsync(c, text, false);
            return (text[..^1], accepted, answer);
        }
    });

    /// <summary>What a probe may have made: rows with these two keys, and one function (made again as it stands, the server answers that nothing changed).</summary>
    static async Task ClearAsync(CassandraConnection c, string text)
    {
        await ReadAsync(Command(c, "DELETE FROM t WHERE id IN (1, 100)"));
        if (text.StartsWith("CREATE", StringComparison.Ordinal)) await ReadAsync(Command(c, "DROP FUNCTION fx"));
    }
}
