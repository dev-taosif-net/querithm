using System.Globalization;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Core.Compare;

/// <summary>
/// A saved schema model (.qschema.json) is untrusted input (CLAUDE.md §3): its text goes into a migration script, so
/// every part that is not quoted by the dialect is checked when the file is read, on the engine's own lexer, classifier
/// and parser, never as raw text.
/// <list type="bullet">
/// <item>An expression part (a column type, default, computed expression, collation, identity, check, index filter, a
/// key's or index's kind, a type's definition, a routine's argument list) holds no ';' token, closes every bracket it
/// opens and never closes one it did not open, is one batch, and passes the dialect's own check (SQL Server: ScriptDom
/// reads it as one statement, since T-SQL needs no ';' between statements).</item>
/// <item>A module, as the script will hold it, is one batch and one CREATE of its kind (the kind word in the header,
/// only header words before it); an index statement likewise is one CREATE … INDEX (MySQL: ALTER TABLE … ADD a key).</item>
/// <item>A foreign key action is one of the five SQL actions; an identity is the engine's own form (words, a sign,
/// numbers and a comma: "1,1", "always", "by default on null", "auto_increment"; TiDB's "auto_random(n[, m])").</item>
/// </list>
/// </summary>
public static class SchemaFileChecks
{
    static readonly HashSet<string> Actions = new(StringComparer.OrdinalIgnoreCase) { "NO ACTION", "CASCADE", "SET NULL", "SET DEFAULT", "RESTRICT" };

    /// <summary>The words a CREATE may carry before the kind it creates (options, MySQL's DEFINER and SQL SECURITY).</summary>
    static readonly HashSet<string> HeaderWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "OR", "REPLACE", "ALTER", "TEMP", "TEMPORARY", "MATERIALIZED", "RECURSIVE", "EDITIONABLE", "NONEDITIONABLE", "EDITIONING",
        "FORCE", "NOFORCE", "NO", "ALGORITHM", "DEFINER", "SQL", "SECURITY", "INVOKER", "UNDEFINED", "MERGE", "TEMPTABLE",
        "CONSTRAINT", "AGGREGATE", "UNIQUE", "CLUSTERED", "NONCLUSTERED", "COLUMNSTORE", "BITMAP", "FULLTEXT", "SPATIAL",
    };

    static readonly HashSet<string> IdentityWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "ALWAYS", "BY", "DEFAULT", "ON", "NULL", "AUTO_INCREMENT", "AUTOINCREMENT", "ROWID", "ALIAS",
    };

    static readonly HashSet<string> KeyWords = new(StringComparer.OrdinalIgnoreCase) { "UNIQUE", "KEY", "INDEX", "FULLTEXT", "SPATIAL", "PRIMARY", "CONSTRAINT" };

    /// <summary>Why the model cannot be used (the first part that fails, and where), or null.</summary>
    public static string? Refusal(SchemaModel m, ISchemaCompareDialect d, IDialectService language)
    {
        // bracketed: every dialect writes the part inside round brackets (a computed column, a routine's argument list), where a
        // word opens no statement: PostgreSQL's argument "release text" and a column named "begin" are what they look like.
        string? Expression(string? text, ExpressionPart part, string what, bool bracketed = false)
        {
            if (string.IsNullOrEmpty(text)) return null;
            // Read behind a word, as the script holds it. Alone, a first word like MySQL's source, SQLite's '.x' or a '/' line made
            // its line one of the client's, and a string or a comment opened there ended with the line.
            var placed = "x " + text;
            var code = d.CodeTokens(placed);
            // A top-level ',' would add a clause to the statement it goes into (ALTER TABLE … SET DEFAULT 1, DROP COLUMN x);
            // a routine's argument list is the one part made of comma-separated items.
            if (code.Contains(";") || !Balanced(code) || part != ExpressionPart.Signature && TopLevelComma(code) || !ClosedAtEnd(d, placed, code: code)
                || language.Classify(bracketed ? $"x ({text})" : placed).Batches.Length > 1)
                return $"{what} is not one {(part == ExpressionPart.Kind ? "kind" : "expression")}";
            return d.ExpressionRefusal(text, part) is { } why ? $"{what} is not one {(part == ExpressionPart.Kind ? "kind" : "expression")} ({why})" : null;
        }
        string? Identity(string? text, string what)
        {
            if (string.IsNullOrEmpty(text)) return null;
            var code = d.CodeTokens(text);
            // SQL Server and Oracle write the identity as it is: like an expression, it must not end inside a comment that
            // would take in the script text after it; and text with no code token is no identity.
            if (code.Count == 0 || !ClosedAtEnd(d, text)) return $"{what} is not an identity";
            return code.All(t => IdentityWords.Contains(t) || t is "," or "-" || ExactNumber.TryParse(t, out _)) || m.Engine == Engine.TiDb && AutoRandom(text, code)
                ? null : $"{what} is not an identity";
        }
        // TiDB's AUTO_RANDOM key column, exactly as its model reader writes it and MySqlSchemaCompare.IsAutoRandom reads
        // it back: "auto_random(n)" or "auto_random(n, m)". Any other spelling would be scripted as AUTO_INCREMENT. The
        // numbers within TiDB's bounds (shard bits 1–15, range bits 32–64): others make a script TiDB refuses.
        static bool AutoRandom(string text, IReadOnlyList<string> code) =>
            code.Count is 4 or 6 && code[0] == "auto_random" && code[1] == "(" && code[^1] == ")" && Digits(code[2])
            && (code.Count == 4 ? text == $"auto_random({code[2]})" : code[3] == "," && Digits(code[4]) && text == $"auto_random({code[2]}, {code[4]})")
            && AutoRandomBounds.Within(int.Parse(code[2], CultureInfo.InvariantCulture), code.Count == 6 ? int.Parse(code[4], CultureInfo.InvariantCulture) : null);
        static bool Digits(string t) => t.Length is > 0 and <= 3 && t.All(char.IsAsciiDigit);
        string? Statement(string? text, string what) =>
            string.IsNullOrEmpty(text) || language.Classify(text).Batches.Length <= 1 ? null : $"{what} is more than one statement";

        foreach (var t in m.Tables)
        {
            var at = $"table {t.Schema}.{t.Name}";
            // A table's own CREATE TABLE (SQLite): one statement of that kind, whatever the splitter makes of the rest (a
            // trigger-like BEGIN would hide a ';' from it).
            if (Statement(t.Definition, $"the definition of {at}") is { } why) return why;
            if (t.Definition != null && (!OneCreate(d.CodeTokens(t.Definition), ["TABLE"]) || !ClosedAtEnd(d, t.Definition, statement: true, built: () => d.CreateTable(t))))
                return $"the definition of {at} is not one CREATE TABLE";
            // Phase D7's table options: only a dialect that writes them reads them, in its own canonical form.
            if (t.Options != null && d.TableOptionsRefusal(t.Options) is { } optionsWhy) return $"the table options of {at} are not usable ({optionsWhy})";
            foreach (var c in t.Columns)
            {
                var col = $"column {c.Name} of {at}";
                if (c.Hidden && m.Engine != Engine.CockroachDb) return $"{col} is NOT VISIBLE, which only CockroachDB has";
                if ((Expression(c.Type, ExpressionPart.Type, $"the type of {col}") ?? Expression(c.Default, ExpressionPart.Expression, $"the default of {col}")
                    ?? Expression(c.Computed, ExpressionPart.Expression, $"the expression of {col}", bracketed: true) ?? (d.QuotesCollationName ? QuotedName(c.Collation, $"the collation of {col}") : Name(d, c.Collation, $"the collation of {col}"))
                    ?? Identity(c.Identity, $"the identity of {col}")) is { } bad) return bad;
            }
            foreach (var k in t.PrimaryKey is { } pk ? [pk, .. t.Uniques] : t.Uniques)
                if (Expression(k.Kind, ExpressionPart.Kind, $"the kind of key {k.Name} on {at}") is { } bad) return bad;
            foreach (var k in t.Checks)
                if (Expression(k.Expression, ExpressionPart.Check, $"check {k.Name} of {at}") is { } bad) return bad;
            foreach (var i in t.Indexes)
            {
                var ix = $"index {i.Name} on {at}";
                if ((Expression(i.Filter, ExpressionPart.Filter, $"the filter of {ix}") ?? Expression(i.Kind, ExpressionPart.Kind, $"the kind of {ix}")
                    ?? Statement(i.Definition, $"the definition of {ix}")) is { } bad) return bad;
                // A key part that is no column of the table is an expression the script writes as it is (Oracle's
                // function-based indexes); a column's name is quoted.
                foreach (var c in i.Columns.Where(c => !t.Columns.Any(x => string.Equals(x.Name, c, StringComparison.Ordinal))))
                    if (Expression(c, ExpressionPart.Expression, $"a key part of {ix}") is { } part) return part;
                // The statement the script will hold (built from the parts, or the saved definition).
                string sql;
                try { sql = d.CreateIndex(t, i); }
                catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException) { continue; } // refused when scripted
                if (Statement(sql, $"the statement of {ix}") is { } many) return many;
                if (!IndexStatement(d.CodeTokens(sql)) || !ClosedAtEnd(d, sql, statement: true)) return $"the statement of {ix} is not one CREATE INDEX";
                if (d.ExpressionRefusal(sql, ExpressionPart.Index) is { } ixWhy) return $"the statement of {ix} is not one CREATE INDEX ({ixWhy})";
            }
            foreach (var f in t.Fks)
                if (!Actions.Contains(f.OnDelete) || !Actions.Contains(f.OnUpdate)) return $"foreign key {f.Name} of {at} has an action that is not one of {string.Join(", ", Actions)}";
        }
        // A module is checked as the script will hold it (MySQL wraps a routine in DELIMITER, its body's ';' inside).
        foreach (var x in m.Modules)
        {
            var what = $"{Words(x.Kind)} {x.Schema}.{x.Name}";
            if (Expression(x.Signature, ExpressionPart.Signature, $"the arguments of {what}", bracketed: true) is { } args) return args;
            if (x.Definition == null) continue;
            string script;
            try { script = d.CreateModule(x, m.MajorVersion); }
            catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException) { script = x.Definition; }
            if (Statement(script, $"the definition of {what}") is { } bad && !d.ModuleIsOneStatement(script)) return bad;
            // The header: the saved text, or the script the dialect made of it (SQL Server turns a saved ALTER into CREATE OR ALTER).
            var kind = Words(x.Kind).ToUpperInvariant().Split(' ');
            var code = d.CodeTokens(script);
            if (!Header(code, kind) && !Header(d.CodeTokens(x.Definition), kind) || !ClosedAtEnd(d, script, statement: true, code: code))
                return $"the definition of {what} is not one CREATE {string.Join(' ', kind)}";
            if (d.ExpressionRefusal(script, ExpressionPart.Module) is { } moduleWhy)
                return $"the definition of {what} is not one CREATE {string.Join(' ', kind)} ({moduleWhy})";
        }
        foreach (var s in m.Sequences)
            if (Expression(s.Type, ExpressionPart.Type, $"the type of sequence {s.Schema}.{s.Name}") is { } bad) return bad;
            else if (new[] { s.Start, s.Increment, s.Min, s.Max }.Any(v => v != null && !ExactNumber.TryParse(v, out _)))
                return $"a bound of sequence {s.Schema}.{s.Name} is not a number";
        foreach (var y in m.Types)
            if (Expression(y.Definition, ExpressionPart.TypeDefinition, $"the definition of type {y.Schema}.{y.Name}") is { } bad) return bad;
        return null;
    }

    /// <summary>
    /// The text ends with every token closed: no string, quoted name, dollar quote or comment left open to swallow what the
    /// script puts after it (review round 8: two defaults of one CREATE TABLE, each one string alone, made a GRANT between
    /// them). A ';' put after the text must come out as one more code token: an open token takes it in (that the last one is a
    /// ';' says nothing: in "…; /* x" it is the text's own). A part that goes
    /// in the middle of a line (an expression, a name) is probed on its own line, so a trailing line comment fails too; a
    /// whole statement (a module, an index, a table's definition) on the next line, as each engine's script ends a
    /// statement whose text ends in a comment (SQL Server's GO, SQLite's ';' on a line of its own): a module saved with a
    /// last-line comment is a real one (review round 9).
    /// </summary>
    /// <param name="built">
    /// The statement the script holds when it is not <paramref name="text"/> itself (a SQLite table's stored CREATE TABLE
    /// gets its ';' when the script is built); null when it cannot be built (refused).
    /// </param>
    /// <param name="code">The tokens of <paramref name="text"/>, where the caller has read them.</param>
    static bool ClosedAtEnd(ISchemaCompareDialect d, string text, bool statement = false, Func<string>? built = null, IReadOnlyList<string>? code = null)
    {
        code ??= d.CodeTokens(text);
        var probe = d.CodeTokens(text + (statement ? "\n;" : " ;"));
        if (probe.Count != code.Count + 1 || probe[^1] != ";") return false;
        if (!statement || d.EndsStepsOnOwnLine) return true;
        // A statement as the dialect wrote it must also end in its own terminator: a trailing line comment would take in
        // a ';' put on the same line (review round 10; the dialects now put it on a line of its own). Oracle's PL/SQL '/'
        // counts only on a line of its own, as the dialect writes it.
        string sql;
        try { sql = built?.Invoke() ?? text; }
        catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException or ArgumentException or NullReferenceException) { return false; }
        if (!ReferenceEquals(sql, text)) code = d.CodeTokens(sql);
        if (code.Count == 0) return false;
        if (code[^1] == ";") return true;
        var trimmed = sql.TrimEnd();
        return code[^1] == "/" && trimmed.EndsWith("\n/", StringComparison.Ordinal);
    }

    /// <summary>
    /// A collation is one name: words or quoted names with a dot between them. The text goes into the script as it is, and SQL Server needs
    /// no ';' before the next statement. No comment either: <c>/*!99999</c> and <c>/*T! … */</c>, comments to these checks, are code or
    /// left open on some servers. No line break (GO, DELIMITER) and no <c>\"</c>, which ends a quoted name in some of MySQL's modes only.
    /// </summary>
    static string? Name(ISchemaCompareDialect d, string? text, string what)
    {
        if (string.IsNullOrEmpty(text)) return null;
        var code = d.CodeTokens(text);
        return !text.Any(char.IsControl) && !text.Contains("\\\"", StringComparison.Ordinal) && ClosedAtEnd(d, text) && Visible(text).SequenceEqual(code.SelectMany(Visible))
            && code.Count % 2 == 1 && code.Select((t, i) => i % 2 == 1 ? t == "." : t.Length > 0 && (char.IsLetter(t[0]) || t[0] is '_' or '"' or '`' or '[')).All(ok => ok)
            ? null : $"{what} is not a name";

        static IEnumerable<char> Visible(string s) => s.Where(c => c != ' ');
    }

    /// <summary>A name the dialect quotes in the script: any text without control characters, at most 128 characters.</summary>
    static string? QuotedName(string? text, string what) =>
        string.IsNullOrEmpty(text) || text.Length <= 128 && !text.Any(char.IsControl) ? null : $"{what} is not a name";

    /// <summary>Every bracket closed, none closed before it was opened (round and square: PostgreSQL's ARRAY[…]).</summary>
    static bool Balanced(IReadOnlyList<string> code)
    {
        var depth = 0;
        foreach (var t in code)
        {
            if (t is "(" or "[") depth++;
            else if (t is ")" or "]" && --depth < 0) return false;
        }
        return depth == 0;
    }

    /// <summary>A ',' outside every bracket.</summary>
    static bool TopLevelComma(IReadOnlyList<string> code)
    {
        var depth = 0;
        foreach (var t in code)
        {
            if (t is "(" or "[") depth++;
            else if (t is ")" or "]") depth--;
            else if (t == "," && depth == 0) return true;
        }
        return false;
    }

    /// <summary>
    /// One CREATE of the kind: its header, no ';' but a final one, every bracket closed (a table's options may be listed
    /// with ',' after its column list: WITHOUT ROWID, STRICT).
    /// </summary>
    static bool OneCreate(IReadOnlyList<string> code, string[] kind)
    {
        var body = code.ToList();
        while (body.Count > 0 && body[^1] == ";") body.RemoveAt(body.Count - 1);
        return !body.Contains(";") && Balanced(body) && Header(body, kind);
    }

    static string Words(ModuleKind kind) => kind switch
    {
        ModuleKind.MaterializedView => "materialized view",
        ModuleKind.PackageBody => "package body",
        _ => kind.ToString().ToLowerInvariant(),
    };

    /// <summary>
    /// CREATE, then only header words (or a DEFINER value: after '=', and an @host), then the kind's words. A MATERIALIZED VIEW's
    /// kind is matched on VIEW (MATERIALIZED is a header word).
    /// </summary>
    static bool Header(IReadOnlyList<string> code, string[] kind)
    {
        if (kind is ["MATERIALIZED", "VIEW"]) kind = ["VIEW"];
        if (code.Count == 0 || !code[0].Equals("CREATE", StringComparison.OrdinalIgnoreCase)) return false;
        for (var i = 1; i < code.Count && i < 24; i++)
        {
            // PACKAGE is not PACKAGE BODY.
            if (Matches(code, i, kind)) return !(kind is ["PACKAGE"] && i + 1 < code.Count && code[i + 1].Equals("BODY", StringComparison.OrdinalIgnoreCase));
            // SQL Server keeps CREATE PROC as written, and its saved definition is that text (QA 2026-12-09).
            if (kind is ["PROCEDURE"] && code[i].Equals("PROC", StringComparison.OrdinalIgnoreCase) && code[i - 1] is not ("=" or "@")) return true;
            var t = code[i];
            // A DEFINER value: the token after '=', and MySQL's @host (one token, or '@' and the host).
            if (HeaderWords.Contains(t) || t is "=" or "@" || code[i - 1] is "=" or "@" || t.StartsWith('@')) continue;
            return false;
        }
        return false;
    }

    static bool Matches(IReadOnlyList<string> code, int at, string[] words)
    {
        if (at + words.Length > code.Count) return false;
        for (var j = 0; j < words.Length; j++)
            if (!code[at + j].Equals(words[j], StringComparison.OrdinalIgnoreCase)) return false;
        return true;
    }

    /// <summary>
    /// One CREATE … INDEX (or MySQL's ALTER TABLE name ADD a key) with no ';' but a final one, every bracket closed and no
    /// ',' outside them.
    /// </summary>
    static bool IndexStatement(IReadOnlyList<string> code)
    {
        var body = code.ToList();
        while (body.Count > 0 && body[^1] == ";") body.RemoveAt(body.Count - 1);
        // A ',' outside brackets would add a clause (MySQL: ALTER TABLE t ADD INDEX ix (a), DROP COLUMN x).
        if (body.Contains(";") || !Balanced(body) || TopLevelComma(body)) return false;
        if (Header(body, ["INDEX"])) return true;
        if (body.Count < 4 || !body[0].Equals("ALTER", StringComparison.OrdinalIgnoreCase) || !body[1].Equals("TABLE", StringComparison.OrdinalIgnoreCase)) return false;
        // ALTER TABLE schema.table ADD <key>: the name's tokens, then ADD and a key word, before any bracket.
        for (var i = 2; i + 1 < body.Count && body[i] != "("; i++)
            if (body[i].Equals("ADD", StringComparison.OrdinalIgnoreCase)) return KeyWords.Contains(body[i + 1]);
        return false;
    }
}
