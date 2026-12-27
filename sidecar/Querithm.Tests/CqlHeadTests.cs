using Querithm.Contract;
using Querithm.Intelligence.Cassandra;
using Querithm.Intelligence.PgSql;

namespace Querithm.Tests;

/// <summary>Phase D8, S6: completion reads a script on from a remembered place (<see cref="CqlHead"/>), and answers as if it had read it all.</summary>
public class CqlHeadTests
{
    static readonly string[] Pieces =
    [
        "SELECT a FROM t WHERE b = 1;\n", "INSERT INTO shop.orders (id, note) VALUES (1, 'it''s; done');\n", "USE logs;\n", "USE \"Shop\";\n", "-- a comment; it's open\n", "// another; \"one\n",
        "/* USE nowhere; ' */", "BEGIN BATCH\nINSERT INTO t (a) VALUES (1);\nDELETE FROM t WHERE a = 1;\nAPPLY BATCH;\n", "BEGIN UNLOGGED BATCH UPDATE t SET a = 1 WHERE b = 2; APPLY BATCH\n",
        "CREATE FUNCTION f(a int) CALLED ON NULL INPUT RETURNS int LANGUAGE java AS $$ return a; $$;\n", "SELECT 1h30m, 8a3c2f10-5f0e-11ee-8c99-0242ac120002, P1Y2M FROM t;", "SELECT {'k':1, 'v'::x} FROM t;\n",
        "SELECT a FROM t\n;\n", "UPDATE t SET a = 1 ;", "DELETE FROM t -- all\n;\n", "SELECT a FROM t/* ; */;",
    ];
    static readonly string[] Typed = ["x", "'", "\"", ";", "\n", " ", "/*", "*/", "--", "$$", "BATCH", "BEGIN BATCH ", "APPLY BATCH", "USE a;", "USE ", "1h", "9", "9m", "-", "P1Y", "\uFEFF", "SELECT ", "FROM t WHERE "];

    static readonly string Sound = string.Concat(Enumerable.Repeat("SELECT a FROM t;\n", 1_000));

    static string Shown(CqlCompletion.Cursor? c) => c == null ? "nothing" : $"{c.Keyspace} | {c.Batch} {c.BatchOpened} | {string.Join(" ", c.Before.Select(t => t.Text))} | {string.Join(" ", c.After.Select(t => t.Text))}";

    static string Fresh(string text, int offset)
    {
        var id = "fresh-" + Guid.NewGuid();
        try { return Shown(CqlCompletion.Cursor.At(id, text, offset)); }
        finally { CqlHead.Forget(id); }
    }

    [Fact]
    public void After_any_edit_the_cursor_is_read_as_in_the_whole_script()
    {
        var random = new Random(20261224);
        for (var round = 0; round < 25; round++)
        {
            var id = "head-" + Guid.NewGuid();
            var text = string.Concat(Enumerable.Range(0, 400).Select(_ => Pieces[random.Next(Pieces.Length)]));
            for (var k = 0; k < 40; k++)
            {
                // Mostly where the last edit was, as a user types; sometimes anywhere.
                var at = random.Next(text.Length + 1);
                for (var typed = random.Next(4); typed >= 0; typed--)
                {
                    var gone = random.Next(3) == 0 ? Math.Min(random.Next(12), text.Length - at) : 0;
                    var piece = Typed[random.Next(Typed.Length)];
                    text = text[..at] + piece + text[(at + gone)..];
                    at += piece.Length;
                    foreach (var cursor in new[] { at, random.Next(text.Length + 1), text.Length })
                        Assert.Equal(Fresh(text, cursor), Shown(CqlCompletion.Cursor.At(id, text, cursor)));
                }
            }
            // An edit may have left a string open near the top, and then nothing is kept; a sound script is.
            CqlCompletion.Cursor.At(id, Sound, Sound.Length);
            Assert.True(CqlHead.Holds(id));
            new CassandraLanguageService().Forget(id);
            Assert.False(CqlHead.Holds(id));
        }
    }

    /// <summary>Where the ';' stands apart, what is typed before it goes on with the statement; and at its last word the cursor is in it.</summary>
    [Fact]
    public void A_request_can_go_on_until_what_closes_it()
    {
        foreach (var piece in (string[])["SELECT * FROM readings\n;\n", "SELECT * FROM readings ;", "SELECT * FROM readings;", "BEGIN BATCH INSERT INTO t (a) VALUES (1); APPLY BATCH;\n", "BEGIN BATCH INSERT INTO t (a) VALUES (1); APPLY BATCH\n"])
        {
            var text = string.Concat(Enumerable.Repeat(piece, 9_000 / piece.Length));
            var end = piece.TrimEnd(';', '\n', ' ').Length;
            for (var at = end; at < text.Length; at += piece.Length)
            {
                var id = "head-" + Guid.NewGuid();
                CqlCompletion.Cursor.At(id, text, text.Length);
                for (var cursor = at - 1; cursor <= at - end + piece.Length; cursor++) Assert.Equal(Fresh(text, cursor), Shown(CqlCompletion.Cursor.At(id, text, cursor)));
                for (var by = 0; by <= piece.Length - end; by++)
                {
                    CqlCompletion.Cursor.At(id, text, text.Length);
                    var edited = text[..(at + by)] + " WHERE " + text[(at + by)..];
                    foreach (var cursor in new[] { at + by + 7, edited.Length }) Assert.Equal(Fresh(edited, cursor), Shown(CqlCompletion.Cursor.At(id, edited, cursor)));
                }
                CqlHead.Forget(id);
            }
        }
    }

    [Fact]
    public void A_keystroke_reads_its_own_statement_and_not_the_script()
    {
        var script = string.Concat(Enumerable.Range(0, 5_000).Select(i => $"INSERT INTO shop.orders (customer_id, status) VALUES ({i}, 'open');\n"));
        var id = "head-" + Guid.NewGuid();
        CqlCompletion.Cursor.At(id, script + "SELECT ", script.Length + 7);
        Assert.InRange(script.Length - new CqlHead(id, script + "SELECT a", script.Length + 8).From.Offset, 0, CqlHead.Apart + 200);
        // Above the edit the places stay, below it they are read again.
        var half = script.Length / 2;
        var edited = script[..half] + "\n" + script[half..];
        Assert.InRange(half - new CqlHead(id, edited, half + 1).From.Offset, 0, CqlHead.Apart + 200);
        Assert.InRange(half - new CqlHead(id, edited, edited.Length).From.Offset, 0, CqlHead.Apart + 200);
        CqlHead.Forget(id);
    }

    /// <summary>Read piece by piece, a cut in the middle of a string, a comment, a word or a batch changes nothing.</summary>
    [Fact]
    public void A_script_read_in_pieces_is_read_as_a_whole()
    {
        var random = new Random(20261226);
        for (var round = 0; round < 40; round++)
        {
            var text = string.Concat(Enumerable.Range(0, 300).Select(_ => random.Next(12) == 0 ? Typed[random.Next(Typed.Length)] : Pieces[random.Next(Pieces.Length)]));
            foreach (var piece in new[] { random.Next(1, 40), random.Next(40, 6_000) })
            {
                var id = "head-" + Guid.NewGuid();
                foreach (var cursor in new[] { random.Next(text.Length + 1), text.Length })
                    Assert.Equal(Fresh(text, cursor), Shown(CqlCompletion.Cursor.At(id, text, cursor, piece: piece)));
                CqlHead.Forget(id);
            }
        }
    }

    /// <summary>OPEN-ITEMS 2026-12-24: a script that takes longer than the time a request has started again with each one.</summary>
    [Fact]
    public void What_was_read_when_the_time_ran_out_is_kept()
    {
        var script = string.Concat(Enumerable.Range(0, 60_000).Select(i => $"INSERT INTO shop.orders (customer_id, status) VALUES ({i}, 'open');\n")) + "USE logs;\nSELECT ";
        var id = "head-" + Guid.NewGuid();
        CqlCompletion.Cursor? read = null;
        // Twice the time with each request; one of them is long enough for a part of it and too short for all.
        var kept = false;
        for (var ms = 1; read == null; ms *= 2)
        {
            using var time = new CancellationTokenSource(ms);
            using var _ = Tier2Cancellation.Use(time.Token);
            try { read = CqlCompletion.Cursor.At(id, script, script.Length); }
            catch (OperationCanceledException) { kept |= new CqlHead(id, script, script.Length).From.Offset > 0; }
        }
        Assert.True(kept);
        Assert.Equal(Fresh(script, script.Length), Shown(read));
        CqlHead.Forget(id);
    }

    [Fact]
    public void A_short_text_is_not_kept()
    {
        CqlCompletion.Items(new CompleteParams { DocId = "short", Text = "USE a; SELECT ", Offset = 14 }, new FakeSchema(null), default);
        Assert.False(CqlHead.Holds("short"));
        // Nor is what a long one left, once it was cut down.
        CqlCompletion.Cursor.At("short", Sound, Sound.Length);
        Assert.True(CqlHead.Holds("short"));
        CqlCompletion.Cursor.At("short", "SELECT ", 7);
        Assert.False(CqlHead.Holds("short"));
    }
}
