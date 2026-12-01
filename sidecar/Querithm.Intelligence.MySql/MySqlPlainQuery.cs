using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Intelligence.MySql;

/// <summary>
/// Performance stress 2026-11-30 P2 (<see cref="IDialectService.IsPlainQuery"/>) on MySQL / MariaDB tokens. A stored
/// function can write (called per row, or by a view) and a stopped statement undoes its changes, so only a proven read
/// counts — every doubt answers false, which only costs the old path's time:
/// <list type="bullet">
/// <item>exactly one statement starting with SELECT, WITH, VALUES, TABLE or "(";</item>
/// <item>no word that changes data, locks rows or writes a file (INTO, FOR UPDATE / SHARE, LOCK IN SHARE MODE), no
/// <c>:=</c> (a user variable assigned per row);</item>
/// <item>every relation it reads is a CTE of the statement, DUAL, or a table of the cached schema — of the session's
/// database only (another database's objects are not in the schema, so not proven);</item>
/// <item>every call is a built-in on <see cref="Calls"/>, and no name of a view, function or other code object of the
/// schema appears;</item>
/// <item>the text reads the same in every sql_mode and server version (no <c>\</c>, no <c>"</c>, no version-gated
/// comment, see <see cref="MySqlLanguageService.ReadsTheSameInEveryMode"/>).</item>
/// </list>
/// </summary>
public static class MySqlPlainQuery
{
    static readonly HashSet<string> Writes = new(StringComparer.OrdinalIgnoreCase)
    {
        "INTO", "UPDATE", "DELETE", "LOCK", "CALL", "DO", "HANDLER", "PROCEDURE", "OUTFILE", "DUMPFILE",
    };

    /// <summary>
    /// Keywords that take a parenthesis and built-ins without side effects. Not here, so never plain: SLEEP, GET_LOCK /
    /// RELEASE_LOCK, BENCHMARK, LOAD_FILE, LAST_INSERT_ID(expr), NEXTVAL / SETVAL (MariaDB sequences), and every stored function.
    /// </summary>
    static readonly HashSet<string> Calls = new(StringComparer.OrdinalIgnoreCase)
    {
        // keywords (INDEX / KEY: index hints, USE INDEX (i))
        "SELECT", "FROM", "WHERE", "AND", "OR", "NOT", "XOR", "IN", "EXISTS", "ANY", "ALL", "SOME", "VALUES", "AS", "ON",
        "USING", "JOIN", "BY", "HAVING", "WHEN", "THEN", "ELSE", "CASE", "IS", "LIKE", "BETWEEN", "DISTINCT", "LATERAL",
        "UNION", "INTERSECT", "EXCEPT", "OVER", "ROW", "WITH", "ORDER", "PARTITION", "WINDOW", "LIMIT", "REGEXP", "RLIKE",
        "INDEX", "KEY",
        // built-ins without side effects
        "COUNT", "SUM", "AVG", "MIN", "MAX", "COALESCE", "IFNULL", "NULLIF", "IF", "GREATEST", "LEAST", "LOWER", "UPPER", "LCASE",
        "UCASE", "LENGTH", "CHAR_LENGTH", "CHARACTER_LENGTH", "OCTET_LENGTH", "BIT_LENGTH", "SUBSTR", "SUBSTRING",
        "SUBSTRING_INDEX", "MID", "LEFT", "RIGHT", "TRIM", "LTRIM", "RTRIM", "LPAD", "RPAD", "REPLACE", "CONCAT", "CONCAT_WS",
        "REPEAT", "REVERSE", "LOCATE", "INSTR", "POSITION", "FIELD", "FIND_IN_SET", "FORMAT", "HEX", "UNHEX", "MD5", "SHA1",
        "SHA2", "TO_BASE64", "FROM_BASE64", "DATE_FORMAT", "STR_TO_DATE", "NOW", "CURDATE", "CURTIME", "CURRENT_DATE",
        "CURRENT_TIME", "CURRENT_TIMESTAMP", "SYSDATE", "UTC_TIMESTAMP", "UTC_DATE", "DATE", "TIME", "YEAR", "MONTH", "DAY",
        "DAYOFMONTH", "DAYOFWEEK", "DAYOFYEAR", "WEEK", "WEEKDAY", "HOUR", "MINUTE", "SECOND", "QUARTER", "LAST_DAY",
        "DATE_ADD", "DATE_SUB", "ADDDATE", "SUBDATE", "DATEDIFF", "TIMESTAMPDIFF", "TIMESTAMPADD", "TIMEDIFF", "EXTRACT",
        "UNIX_TIMESTAMP", "FROM_UNIXTIME", "CONVERT_TZ", "MAKEDATE", "MAKETIME", "ABS", "ROUND", "TRUNCATE", "FLOOR", "CEIL",
        "CEILING", "MOD", "POWER", "POW", "SQRT", "EXP", "LN", "LOG", "LOG10", "LOG2", "SIGN", "PI", "RAND", "CRC32", "CAST",
        "CONVERT", "GROUP_CONCAT", "JSON_OBJECT", "JSON_ARRAY", "JSON_EXTRACT", "JSON_UNQUOTE", "JSON_CONTAINS", "JSON_LENGTH",
        "JSON_KEYS", "JSON_ARRAYAGG", "JSON_OBJECTAGG", "JSON_TYPE", "JSON_VALID", "JSON_SEARCH", "JSON_VALUE", "ROW_NUMBER",
        "RANK", "DENSE_RANK", "PERCENT_RANK", "CUME_DIST", "NTILE", "LAG", "LEAD", "FIRST_VALUE", "LAST_VALUE", "NTH_VALUE",
        "BIT_AND", "BIT_OR", "BIT_XOR", "STD", "STDDEV", "STDDEV_POP", "STDDEV_SAMP", "VARIANCE", "VAR_POP", "VAR_SAMP",
        "DATABASE", "SCHEMA", "USER", "CURRENT_USER", "VERSION", "CONNECTION_ID", "CHAR", "ASCII", "ORD", "BIN", "OCT", "CONV",
        "ELT", "QUOTE", "SOUNDEX", "SPACE", "STRCMP", "REGEXP_REPLACE", "REGEXP_SUBSTR", "REGEXP_INSTR", "REGEXP_LIKE",
        "INET_ATON", "INET_NTOA", "UUID", "DECIMAL", "VARCHAR", "BINARY", "SIGNED", "UNSIGNED", "DATETIME", "TIMESTAMP",
    };

    static readonly HashSet<string> Starts = new(StringComparer.OrdinalIgnoreCase) { "SELECT", "WITH", "VALUES", "TABLE" };

    static readonly HashSet<string> EndsFrom = new(StringComparer.OrdinalIgnoreCase)
    {
        "WHERE", "GROUP", "HAVING", "ORDER", "LIMIT", "UNION", "INTERSECT", "EXCEPT", "WINDOW", "SELECT", "VALUES",
    };

    /// <summary>Built-ins whose arguments use FROM (EXTRACT(YEAR FROM d), SUBSTRING(x FROM 2), TRIM(… FROM x)).</summary>
    static readonly HashSet<string> FromInside = new(StringComparer.OrdinalIgnoreCase) { "EXTRACT", "SUBSTRING", "TRIM" };

    enum Clause { None, With, From }

    sealed class Frame
    {
        public Clause Clause;
        public bool ExpectRelation;
        public bool ExpectCte;
        /// <summary>The common table expressions this depth's WITH named: seen here and in the depths inside it, never outside.</summary>
        public HashSet<string>? Ctes;
        /// <summary>WITH RECURSIVE: a CTE is named before its body (it may read itself).</summary>
        public bool Recursive;
        /// <summary>A CTE whose body is being read: without RECURSIVE its name there is the real relation (round-3 audit).</summary>
        public string? Pending;
        public bool CallArgs;
    }

    /// <summary>The pending CTE of a WITH list counts from the end of its definition (the next comma, or the main query).</summary>
    static void EndCte(Frame f)
    {
        if (f.Pending == null) return;
        (f.Ctes ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase)).Add(f.Pending);
        f.Pending = null;
    }

    public static bool Is(string text, SchemaSnapshot? schema)
    {
        if (schema == null || !MySqlLanguageService.ReadsTheSameInEveryMode(text)) return false;
        var statements = MySqlSplitter.Split(text).Select(s => s.Tokens.Where(t => !t.IsTrivia).ToList()).Where(w => w.Count > 0).ToList();
        if (statements.Count != 1) return false;
        var w = statements[0];
        var first = 0;
        while (first < w.Count && w[first].IsP("(")) first++;
        if (first >= w.Count || w[first].Kind != MySqlTokenKind.Word || !Starts.Contains(w[first].Text)) return false;
        var names = PlainQueryNames.For(schema);
        var frames = new Stack<Frame>();
        var f = new Frame();
        bool IsCte(string n) => f.Ctes?.Contains(n) == true || frames.Any(x => x.Ctes?.Contains(n) == true);
        for (var i = 0; i < w.Count; i++)
        {
            var t = w[i];
            if (t.IsP(":=")) return false;
            if (t.IsP("("))
            {
                if (i > 0 && w[i - 1].Kind is MySqlTokenKind.String or MySqlTokenKind.Number) return false;
                var inner = new Frame
                {
                    ExpectRelation = f.ExpectRelation, Clause = f.ExpectRelation ? Clause.From : Clause.None,
                    CallArgs = i > 0 && w[i - 1].Kind == MySqlTokenKind.Word && FromInside.Contains(w[i - 1].Text),
                };
                f.ExpectRelation = false;
                frames.Push(f);
                f = inner;
                continue;
            }
            if (t.IsP(")"))
            {
                if (frames.Count == 0) return false;
                f = frames.Pop();
                continue;
            }
            if (t.IsP(","))
            {
                if (f.Clause == Clause.From) f.ExpectRelation = true;
                else if (f.Clause == Clause.With)
                {
                    EndCte(f);
                    f.ExpectCte = true;
                }
                continue;
            }
            var name = t.Kind is MySqlTokenKind.Word or MySqlTokenKind.QuotedIdent;
            if (t.Kind == MySqlTokenKind.Word)
            {
                if (Writes.Contains(t.Text)) return false;
                // FOR SHARE (MySQL 8) / FOR UPDATE (UPDATE is a write word) and LOCK IN SHARE MODE (LOCK is).
                if (t.Is("FOR") && i + 1 < w.Count && w[i + 1].Is("SHARE")) return false;
                // WITH starts a CTE list only where a statement starts (its first word, or first inside a parenthesis);
                // elsewhere it is a keyword of something else — timestamp WITH TIME ZONE, WITH ORDINALITY, WITH TIES,
                // MySQL's GROUP BY … WITH ROLLUP — and changes nothing here (round-2 audit 2026-11-30: before, any WITH
                // turned the rest of the list into "CTE names", which skipped every check).
                if (t.Is("WITH") && (i == first || w[i - 1].IsP("(")))
                {
                    f.Clause = Clause.With;
                    f.ExpectCte = true;
                    f.Recursive = false;
                    f.ExpectRelation = false;
                    continue;
                }
                if (f.ExpectCte && t.Is("RECURSIVE"))
                {
                    f.Recursive = true;
                    continue;
                }
            }
            if (f.ExpectCte && name)
            {
                if (names.IsCode(Unquote(t))) return false;
                f.Pending = Unquote(t);
                if (f.Recursive) EndCte(f);
                f.ExpectCte = false;
                continue;
            }
            if (t.Kind == MySqlTokenKind.Word)
            {
                if (t.Is("TABLE"))
                {
                    if (f.Clause == Clause.With) EndCte(f);
                    f.ExpectRelation = true;
                    f.Clause = Clause.None;
                    continue;
                }
                if (t.Is("FROM") && f.Clause != Clause.With && !f.CallArgs)
                {
                    f.Clause = Clause.From;
                    f.ExpectRelation = true;
                    continue;
                }
                if (t.Is("JOIN") || t.Is("STRAIGHT_JOIN"))
                {
                    f.Clause = Clause.From;
                    f.ExpectRelation = true;
                    continue;
                }
                if (f.ExpectRelation && t.Is("LATERAL")) continue;
                // Index hints (USE INDEX FOR ORDER BY (…), FOR GROUP BY, FOR JOIN) and MariaDB's FOR SYSTEM_TIME belong to the
                // relation before them: the FROM list goes on (FOR UPDATE / FOR SHARE are refused above).
                var hint = i > 0 && w[i - 1].Is("FOR");
                if (!hint && (EndsFrom.Contains(t.Text) || t.Is("ON") || t.Is("USING")))
                {
                    if (f.Clause == Clause.With ? t.Is("SELECT") || t.Is("VALUES") : f.Clause == Clause.From && !t.Is("ON") && !t.Is("USING"))
                    {
                        EndCte(f);
                        f.Clause = Clause.None;
                    }
                    f.ExpectRelation = false;
                }
            }
            if (f.ExpectRelation && name)
            {
                f.ExpectRelation = false;
                var parts = new List<string> { Unquote(t) };
                var j = i;
                while (j + 2 < w.Count && w[j + 1].IsP(".") && w[j + 2].Kind is MySqlTokenKind.Word or MySqlTokenKind.QuotedIdent)
                {
                    parts.Add(Unquote(w[j + 2]));
                    j += 2;
                }
                var call = j + 1 < w.Count && w[j + 1].IsP("(");
                if (!call && !Relation(parts, IsCte, names)) return false;
            }
            if (!name) continue;
            if (names.IsCode(Unquote(t))) return false;
            if (i + 1 >= w.Count || !w[i + 1].IsP("(")) continue;
            if (i > 0 && w[i - 1].Is("AS")) continue; // CAST(x AS DECIMAL(10, 2)), an alias's column list
            if (i > 0 && w[i - 1].IsP(".")) return false; // db.function(…): a stored function
            if (t.Kind == MySqlTokenKind.QuotedIdent || !Calls.Contains(t.Text)) return false;
        }
        return frames.Count == 0;
    }

    /// <summary>A relation the statement reads: its own CTE, DUAL, or a table of the session's database.</summary>
    static bool Relation(List<string> parts, Func<string, bool> isCte, PlainQueryNames names) => parts.Count switch
    {
        1 => isCte(parts[0]) || parts[0].Equals("DUAL", StringComparison.OrdinalIgnoreCase) || names.IsTable(parts[0]),
        2 => string.Equals(parts[0], names.Database, StringComparison.Ordinal) && names.IsTable(parts[1]),
        _ => false,
    };

    static string Unquote(MySqlToken t) =>
        t.Kind == MySqlTokenKind.QuotedIdent && t.Text.Length >= 2 && t.Text[0] == '`' ? t.Text[1..^1].Replace("``", "`") : t.Text;
}
