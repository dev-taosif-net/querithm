using Querithm.Contract.Providers;

namespace Querithm.Intelligence.PgSql.Structure;

/// <summary>
/// Which table names a statement may take from a table or give to another one
/// (<see cref="IDbProvider.MovesTables"/>), read from its tokens for the engines that find a result's table by its name: Oracle,
/// MySQL's family, SQLite and DuckDB. Known by what it is not: a statement that only reads or changes rows, or makes something
/// else than a table, a view or a synonym, moves none; one that is not known may move any.
/// </summary>
public static class TableMovesReader
{
    /// <summary>What <c>CREATE</c> and <c>DROP</c> make and drop under a table's name.</summary>
    static readonly string[] Tables = ["TABLE", "VIEW", "SYNONYM"];

    /// <summary>And what they make beside them: no table's name changes hands.</summary>
    static readonly HashSet<string> Others = new(
        "INDEX PROCEDURE FUNCTION TRIGGER SEQUENCE SCHEMA DATABASE USER ROLE TYPE MACRO SECRET PACKAGE EVENT SERVER TABLESPACE DIRECTORY LIBRARY CONTEXT PROFILE CLUSTER OPERATOR DIMENSION OUTLINE EXTENSION PLACEMENT RESOURCE BINDING"
            .Split(' '), StringComparer.OrdinalIgnoreCase);

    /// <summary>Of these, the ones with a body of statements.</summary>
    static readonly HashSet<string> Routines = new("PROCEDURE FUNCTION TRIGGER EVENT PACKAGE TYPE".Split(' '), StringComparer.OrdinalIgnoreCase);

    /// <summary>Words of which every statement that moves a name, or runs one that may, has one.</summary>
    static readonly System.Buffers.SearchValues<string> Movers = System.Buffers.SearchValues.Create(
        ["CREATE", "ALTER", "DROP", "RENAME", "CALL", "EXEC", "BEGIN", "STATEMENT", "FLASHBACK", "RECOVER", "IMPORT", "RESTORE"], StringComparison.OrdinalIgnoreCase);

    /// <summary>The text ends with a block's END (or END and the block's label).</summary>
    static bool EndsBlock(IReadOnlyList<PgToken> all)
    {
        var last = all.Count - 1;
        while (last >= 0 && P(all[last], ";")) last--;
        return last >= 0 && all[last].Is("END") || last >= 1 && all[last - 1].Is("END");
    }

    /// <summary>Words of ALTER, DROP and RENAME that are no names, but where only a name can stand (<see cref="Place"/>).</summary>
    static readonly HashSet<string> Grammar = new(
        "TABLE TABLES VIEW SYNONYM MATERIALIZED TEMPORARY PUBLIC IF EXISTS TO AS RENAME CHANGE EXCHANGE PARTITION SUBPARTITION COLUMN CONSTRAINT INDEX KEY WITH WITHOUT VALIDATION INCLUDING EXCLUDING CASCADE RESTRICT CONSTRAINTS PURGE FORCE"
            .Split(' '), StringComparer.OrdinalIgnoreCase);

    /// <param name="code">The code tokens of a text (no whitespace, no comments); null where it is not read.</param>
    /// <param name="harmless">The engine's own first words, beside <see cref="NameChanges"/>', of statements that move no table's name.</param>
    /// <param name="undoes">A ROLLBACK undoes DDL here (SQLite, DuckDB).</param>
    /// <param name="blocks">BEGIN opens a block that may run anything, and WITH may define a function (Oracle).</param>
    /// <param name="several">The text may hold several statements (MySQL under a DELIMITER).</param>
    public static TableMoves Read(string statement, Func<string, IReadOnlyList<PgToken>?> code, IReadOnlySet<string> harmless, bool undoes = false, bool blocks = false, bool several = false)
    {
        // Asked of every batch of a run: most are told by their first word, without a token. A ';' in the data of an INSERT is no second statement.
        var one = !several || statement.AsSpan().TrimEnd().TrimEnd(';').IndexOf(';') < 0 || !statement.AsSpan().ContainsAny(Movers);
        if (one && NameChanges.FirstWord(statement, t => code(t) ?? []) is { Length: > 0 } first && !Careful(first, statement) && Plain(first) is { } plain) return plain;
        // Several statements, or an INSERT with a ';' and such a word in its data: past the proof's own limit it is not read either.
        if (statement.Length > ResultProof.MaxText || code(statement) is not { } all) return TableMoves.Unknown;

        var names = new List<(string? Schema, string Name)>();
        bool undone = false, settled = false, begins = false, commits = false, own = true;
        string? used = null;
        for (var i = 0; i < all.Count;)
        {
            var end = i;
            while (end < all.Count && !P(all[end], ";")) end++;
            if (end > i)
            {
                List<PgToken> s = [.. all.Skip(i).Take(end - i)];
                var part = One(s);
                // A block, maybe: what follows is inside it, its END too.
                if (part.Any) return TableMoves.Unknown;
                if (several && s[0].Is("USE") && Chain(s, 1) is var (to, _)) used = to.Name;
                own &= part.Own || part.Names.Count == 0;
                names.AddRange(used == null ? part.Names : part.Names.Select(n => (n.Schema ?? used, n.Name)));
                (undone, settled, begins, commits) = (undone || part.Undone, settled || part.Settled, begins || part.Begins, part.Commits || commits && !part.Begins);
                // The body of a routine is not run now, and goes on to the end of the text, its own semicolons included.
                if (s[0].Is("CREATE") && Kind(s) is var (at, _) && Routines.Contains(s[at].Text) && (!several || EndsBlock(all))) break;
            }
            i = end + 1;
        }
        return names.Count == 0 && !undone && !settled && !begins ? TableMoves.None : new TableMoves(names, Undone: undone, Settled: settled, Begins: begins, Commits: commits) { Own = own && names.Count > 0 };

        // Its first word does not say all: a block, a function in a WITH, EXPLAIN ANALYZE of what is no query.
        bool Careful(string word, string text) => word switch
        {
            "BEGIN" or "SET" => true,
            "ROLLBACK" or "ABORT" => undoes,
            "WITH" => blocks && text.Contains("FUNCTION", StringComparison.OrdinalIgnoreCase),
            "EXPLAIN" => text.Contains("ANALYZE", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };

        // Null: its tokens say.
        TableMoves? Plain(string word) => word.ToUpperInvariant() switch
        {
            "ROLLBACK" or "ABORT" => undoes ? new TableMoves([], Undone: true, Settled: true) : TableMoves.None,
            "BEGIN" or "START" => new TableMoves([], Settled: true, Begins: true),
            "COMMIT" or "END" => new TableMoves([], Settled: true, Commits: true),
            // SQLite: outside a transaction it begins one. Its RELEASE there is a COMMIT, which only the state after the run tells.
            "SAVEPOINT" when undoes => new TableMoves([], Begins: true),
            "CREATE" or "ALTER" or "DROP" or "RENAME" => null,
            var w => NameChanges.IsHarmless(w) || harmless.Contains(w) ? TableMoves.None : TableMoves.Unknown,
        };

        TableMoves One(List<PgToken> s)
        {
            if (P(s[0], "(")) return TableMoves.None; // (SELECT …)
            if (s[0].Kind != PgTokenKind.Word) return TableMoves.Unknown;
            var second = s.Count > 1 ? s[1] : default;
            switch (s[0].Text.ToUpperInvariant())
            {
                case "BEGIN" when blocks || s.Count > 1 && !Transaction(second):
                case "SET" when second.Is("STATEMENT"): // MariaDB: SET STATEMENT … FOR any statement
                case "WITH" when blocks && s.Exists(t => t.Is("FUNCTION")):
                case "EXPLAIN" when s.Exists(t => t.Is("ANALYZE")) && s.Exists(t => t.Is("CREATE") || t.Is("DROP") || t.Is("ALTER") || t.Is("CALL") || t.Is("EXECUTE")):
                    return TableMoves.Unknown;
                case "ROLLBACK" or "ABORT" when undoes:
                    return new TableMoves([], Undone: true, Settled: !s.Exists(t => t.Is("TO"))); // TO a savepoint: the rest of the transaction stands
                case "CREATE":
                    return Made(s);
                case "DROP":
                    return Kind(s) is var (at, tables) ? tables ? new TableMoves(Names(s, at + 1)) { Own = Temporary(s, at) } : TableMoves.None : TableMoves.Unknown;
                case "ALTER":
                    return s.Exists(t => t.Is("RENAME") || t.Is("EXCHANGE") || t.Is("CHANGE")) ? new TableMoves(Names(s, 1)) : TableMoves.None;
                case "RENAME":
                    return new TableMoves(Names(s, 1));
                default:
                    return Plain(s[0].Text) ?? TableMoves.Unknown;
            }
        }
    }

    static bool Transaction(PgToken t) => t.Is("TRANSACTION") || t.Is("WORK") || t.Is("DEFERRED") || t.Is("IMMEDIATE") || t.Is("EXCLUSIVE") || t.Is("PESSIMISTIC") || t.Is("OPTIMISTIC") || t.Is("READ") || t.Is("ISOLATION");

    /// <summary>The word that says what a CREATE or DROP is about, and whether it has a table's name; null when it is not known.</summary>
    static (int At, bool Table)? Kind(List<PgToken> s)
    {
        for (var i = 1; i < s.Count; i++)
        {
            if (s[i].Kind != PgTokenKind.Word) continue;
            if (Tables.Contains(s[i].Text, StringComparer.OrdinalIgnoreCase)) return (i, true);
            if (Others.Contains(s[i].Text)) return (i, false);
        }
        return null;
    }

    static TableMoves Made(List<PgToken> s)
    {
        if (Kind(s) is not var (at, table)) return TableMoves.Unknown;
        // Oracle: CREATE SCHEMA AUTHORIZATION u CREATE TABLE … CREATE VIEW ….
        if (!table) return s[at].Is("SCHEMA") && s.Skip(at).Any(t => t.Is("CREATE")) ? TableMoves.Unknown : TableMoves.None;
        var own = Temporary(s, at);
        at++;
        if (at + 2 < s.Count && s[at].Is("IF") && s[at + 1].Is("NOT") && s[at + 2].Is("EXISTS")) at += 3;
        return Chain(s, at) is var (name, _) ? new TableMoves([name]) { Own = own } : TableMoves.Unknown;
    }

    /// <summary>CREATE TEMP TABLE, DROP TEMPORARY TABLE; not Oracle's GLOBAL TEMPORARY, which every session has.</summary>
    static bool Temporary(List<PgToken> s, int kind) => s.Take(kind).Any(t => t.Is("TEMP") || t.Is("TEMPORARY")) && !s.Take(kind).Any(t => t.Is("GLOBAL"));

    /// <summary>Every name from <paramref name="i"/> on, <c>schema.name</c> as one, the words of the grammar left out.</summary>
    static List<(string? Schema, string Name)> Names(List<PgToken> s, int i)
    {
        var names = new List<(string? Schema, string Name)>();
        while (i < s.Count)
        {
            if (Chain(s, i) is not var (name, next)) { i++; continue; }
            if (next > i + 1 || s[i].Kind != PgTokenKind.Word || !Grammar.Contains(s[i].Text) || Place(s, i)) names.Add(name);
            i = next;
        }
        return names;
    }

    /// <summary>Only a name can stand here, whatever word it is: DROP TABLE exchange, RENAME TO exchange, DROP TABLE IF EXISTS a, exchange.</summary>
    static bool Place(List<PgToken> s, int i) =>
        s[i - 1].Is("TO") || s[i - 1].Is("EXISTS")
        || (s[i - 1].Is("TABLE") || s[i - 1].Is("VIEW") || s[i - 1].Is("SYNONYM")) && !s[i].Is("IF")
        || P(s[i - 1], ",") && (s[0].Is("DROP") || s[0].Is("RENAME"))
        || i == 1 && s[0].Is("RENAME") && !s[i].Is("TABLE") && !s[i].Is("TABLES");

    static ((string? Schema, string Name) Name, int Next)? Chain(List<PgToken> s, int i)
    {
        if (i >= s.Count || !Named(s[i])) return null;
        var (schema, name) = ((string?)null, Unquote(s[i++]));
        while (i + 1 < s.Count && P(s[i], ".") && Named(s[i + 1])) (schema, name, i) = (name, Unquote(s[i + 1]), i + 2);
        return ((schema, name), i);
    }

    /// <summary>A string too: SQLite takes 'emp' for a name, and MySQL "emp" as its sql_mode says. One that is none costs an edit at most.</summary>
    static bool Named(PgToken t) => t.Kind is PgTokenKind.Word or PgTokenKind.QuotedIdent or PgTokenKind.String;

    static string Unquote(PgToken t)
    {
        if (t.Kind == PgTokenKind.Word || t.Text.Length < 2) return t.Text;
        var inner = t.Text[1..^1];
        return t.Text[0] == '[' ? inner : inner.Replace(new string(t.Text[0], 2), t.Text[..1]);
    }

    static bool P(PgToken t, string punct) => t.Kind is PgTokenKind.Punct or PgTokenKind.Operator && t.Text == punct;
}
