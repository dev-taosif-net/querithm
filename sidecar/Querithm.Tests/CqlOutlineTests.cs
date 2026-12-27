using Querithm.Contract;
using Querithm.Intelligence.Cassandra;
using Querithm.Intelligence.PgSql;

namespace Querithm.Tests;

/// <summary>Phase D8, S6: after an edit the live checks read a CQL script again only around it (<see cref="CqlOutline"/>), and know the same.</summary>
[Collection("lang-caches")] // A script that another test reads meanwhile can push the one that was kept out of the cache.
public class CqlOutlineTests
{
    static readonly string[] Pieces =
    [
        "SELECT value FROM readings WHERE sensor = 1;\n", "SELECT vale FROM readings;\n", "INSERT INTO logs.evnts (day, note) VALUES (1, 'it''s; done');\n", "USE logs;\n", "USE shop;\n", "-- a comment; it's open\n",
        "/* USE nowhere; ' */", "BEGIN BATCH\nINSERT INTO nothere (a) VALUES (1);\nDELETE FROM readings WHERE sensor = 1;\nAPPLY BATCH;\n", "BEGIN UNLOGGED BATCH UPDATE readings SET seq = 1 WHERE sensor = 2; APPLY BATCH\n",
        "CREATE TABLE fresh (id int PRIMARY KEY);\n", "DROP TABLE legacy;", "SELECT * FROM fresh\nSELECT * FROM readngs;\n", "SELECT # FROM readngs;\n", "SELECT value FROM readings WHERE sensor = 1\n;\n", "DELETE FROM readings WHERE sensor = 1 ;", "SELECT value FROM readings -- all\n;\n", "SELECT value FROM readings/* ; */;", "CREATE FUNCTION f(a int) CALLED ON NULL INPUT RETURNS int LANGUAGE java AS $$ return a; $$;\n",
    ];
    static readonly string[] Typed = ["x", "'", "\"", ";", "\n", " ", "/*", "*/", "--", "$$", "#", "BATCH", "BEGIN BATCH ", "APPLY BATCH", "USE logs;", "1h", "9", "-", "\uFEFF", "SELECT ", "DROP TABLE readings;", "FROM t WHERE "];

    static CheckResult Check(string id, string text, int at) =>
        CqlChecks.Run(new CheckParams { DocId = id, ProfileId = "p1", Database = "shop", Text = text, Dialect = Dialect.Cql, Offset = at }, CqlCheckTests.Source(), CancellationToken.None);

    static string Shown(CqlOutline o)
    {
        // Two readings may cut the blanks between requests at another place; what counts is where each statement stands.
        var (at, shown) = (0, new List<string>());
        foreach (var r in o.Requests)
        {
            shown.AddRange(r.Pieces.Select(p => $"{at + p.Start}-{at + p.End} {at + p.Reach} {p.Rows} {p.Refused} {p.Closed} {p.Uses}"));
            shown.AddRange(r.Made.Select(m => "made " + m));
            shown.AddRange(r.Keyspaces.Select(k => "in " + k));
            at += r.Length;
        }
        return string.Join("\n", shown.Append($"{at}"));
    }

    [Fact]
    public void After_any_edit_the_script_is_known_as_if_read_whole()
    {
        var random = new Random(20261224);
        for (var round = 0; round < 25; round++)
        {
            var (id, fresh) = ("outline-" + Guid.NewGuid(), "fresh-" + Guid.NewGuid());
            var text = string.Concat(Enumerable.Range(0, 250).Select(_ => Pieces[random.Next(Pieces.Length)]));
            CqlOutline.Of(id, text);
            for (var k = 0; k < 60; k++)
            {
                var (at, piece) = (random.Next(text.Length + 1), Typed[random.Next(Typed.Length)]);
                var gone = random.Next(3) == 0 ? Math.Min(random.Next(random.Next(2) == 0 ? 12 : 500), text.Length - at) : 0;
                text = text[..at] + (random.Next(4) == 0 ? "" : piece) + text[(at + gone)..];
                CqlOutline.Forget(fresh);
                Assert.Equal(Shown(CqlOutline.Of(fresh, text)), Shown(CqlOutline.Of(id, text)));
            }
            new CassandraLanguageService().Forget(fresh);
            Assert.False(CqlOutline.Holds(fresh));
            Assert.Equal(Check(fresh, text, 100).Diagnostics.Select(d => d.ToString()), Check(id, text, 100).Diagnostics.Select(d => d.ToString()));
            CqlOutline.Forget(id);
            CqlOutline.Forget(fresh);
        }
    }

    /// <summary>Where the ';' stands apart, what is typed before it goes on with the statement.</summary>
    [Fact]
    public void A_request_can_go_on_until_what_closes_it()
    {
        foreach (var piece in (string[])["SELECT * FROM readings WHERE sensor = 1\n;\n", "SELECT * FROM readings WHERE sensor = 1 ;", "SELECT * FROM readings WHERE sensor = 1;", "SELECT * FROM readings WHERE sensor = 1 -- one\n;\n"])
        {
            var text = string.Concat(Enumerable.Repeat(piece, 8_000 / piece.Length));
            var end = piece.IndexOf('1') + 1;
            for (var at = end; at < text.Length; at += piece.Length)
                for (var by = 0; by <= piece.Length - end; by++)
                {
                    CqlOutline.Of("goes-on", text);
                    var edited = text[..(at + by)] + "\nAND \"Day\" = ? " + text[(at + by)..];
                    CqlOutline.Forget("goes-on-fresh");
                    Assert.Equal(Shown(CqlOutline.Of("goes-on-fresh", edited)), Shown(CqlOutline.Of("goes-on", edited)));
                }
        }
        CqlOutline.Forget("goes-on");
        CqlOutline.Forget("goes-on-fresh");
    }

    /// <summary>Read piece by piece, a cut in the middle of a string, a comment, a word or a batch changes nothing.</summary>
    [Fact]
    public void A_script_read_in_pieces_is_read_as_a_whole()
    {
        var random = new Random(20261226);
        for (var round = 0; round < 40; round++)
        {
            var text = string.Concat(Enumerable.Range(0, 300).Select(_ => random.Next(12) == 0 ? Typed[random.Next(Typed.Length)] : Pieces[random.Next(Pieces.Length)]));
            CqlOutline.Forget("whole");
            var whole = Shown(CqlOutline.Of("whole", text));
            foreach (var piece in new[] { random.Next(1, 40), random.Next(40, 6_000) })
            {
                CqlOutline.Forget("pieces");
                Assert.Equal(whole, Shown(CqlOutline.Of("pieces", text, piece)));
            }
        }
        CqlOutline.Forget("whole");
        CqlOutline.Forget("pieces");
    }

    /// <summary>OPEN-ITEMS 2026-12-24: a script that takes longer than the time a request has started again with each one. Edited in between, in the part that is read or in the rest, it goes on too.</summary>
    [Fact]
    public void What_was_read_when_the_time_ran_out_is_kept()
    {
        var script = string.Concat(Enumerable.Range(0, 60_000).Select(i => $"INSERT INTO shop.orders (customer_id, status) VALUES ({i}, 'open');\n"));
        foreach (var edit in new[] { -1, 40, script.Length - 40 })
        {
            var id = "outline-" + Guid.NewGuid();
            var (text, kept, edited) = (script, false, false);
            CqlOutline? read = null;
            // Twice the time with each request; one of them is long enough for a part of it and too short for all.
            for (var ms = 1; read == null; ms *= 2)
            {
                using var time = new CancellationTokenSource(ms);
                using var _ = Tier2Cancellation.Use(time.Token);
                try { read = CqlOutline.Of(id, text); }
                catch (OperationCanceledException)
                {
                    kept |= CqlOutline.Holds(id);
                    if (!kept || edited || edit < 0) continue;
                    (text, edited) = (text[..edit] + "\nUSE logs;\n" + text[edit..], true);
                }
            }
            Assert.True(kept);
            Assert.Same(read, CqlOutline.Of(id, text)); // asked first: two texts of this size nearly fill the cache, so a third may push it out
            CqlOutline.Forget("fresh");
            Assert.Equal(Shown(CqlOutline.Of("fresh", text)), Shown(read));
            CqlOutline.Forget(id);
        }
        CqlOutline.Forget("fresh");
    }

    /// <summary>The lexer lists a hundred errors and no more; the statements behind them are still told apart.</summary>
    [Fact]
    public void A_script_full_of_refused_characters_still_tells_which_statements_are_refused()
    {
        var text = string.Concat(Enumerable.Range(0, 600).Select(i => $"SELECT {(i % 3 == 0 ? "#" : "value")} FROM readings;\n"));
        var pieces = CqlOutline.Of("refused", text).Requests.SelectMany(r => r.Pieces).ToList();
        Assert.Equal(600, pieces.Count);
        Assert.All(pieces.Select((p, i) => (p.Refused, Want: i % 3 == 0)), p => Assert.Equal(p.Want, p.Refused));
        // Once the characters are gone, nothing remembers them.
        Assert.All(CqlOutline.Of("refused", text.Replace("#", "value")).Requests.SelectMany(r => r.Pieces), p => Assert.False(p.Refused));
        CqlOutline.Forget("refused");
        Assert.False(CqlOutline.Holds("refused"));
    }

    [Theory]
    [InlineData(";\n")]
    [InlineData("\n;\n")]
    [InlineData(" ;\n")]
    public void An_edit_reads_its_own_request_and_keeps_the_others(string end)
    {
        var script = string.Concat(Enumerable.Range(0, 5_000).Select(i => $"INSERT INTO readings (sensor, value) VALUES ({i}, 1){end}"));
        var id = "outline-" + Guid.NewGuid();
        var known = CqlOutline.Of(id, script).Requests.ToHashSet(ReferenceEqualityComparer.Instance);
        var middle = script.IndexOf(end, script.Length / 2, StringComparison.Ordinal) + end.Length;
        foreach (var typed in new[] { "x", "-- x\n", "SELECT value FROM readings;\n" })
            Assert.InRange(CqlOutline.Of(id, script[..middle] + typed + script[middle..]).Requests.Count(r => !known.Contains(r)), 1, 5);
        CqlOutline.Forget(id);
    }
}
