using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Checks;
using Querithm.Intelligence.PgSql.Completion;
using Querithm.Intelligence.PgSql.Structure;

namespace Querithm.Intelligence.PgSql.Checks;

/// <summary>
/// <c>lang.check</c> for the engines without a full parser (every one but SQL Server), on the statement reader of slices 1c
/// and 1d (<see cref="StatementScope"/>, <see cref="StatementStructure"/>). It turns each finished statement into
/// <see cref="CheckQuery"/>s for the shared rules (<see cref="NameChecks"/>), and leaves out what it cannot prove: what
/// the reader does not know, a statement still being typed, templates, names the script itself changes, and everything
/// after a statement that may change what names mean (<see cref="ScriptFacts"/>).
/// </summary>
public static class TokenChecks
{
    static readonly CheckResult NotReady = new() { Ready = false, Diagnostics = [] };

    /// <param name="rules">The rules in force at the start of the script: after a statement that changes them nothing is checked.</param>
    public static CheckResult Check(CheckParams p, ISchemaSource source, PgCompletionRules rules, CancellationToken ct)
    {
        using var cancel = Tier2Cancellation.Use(ct);
        using var use = PgCompletionRules.Use(rules);
        try { return Run(p, source, rules, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { PgTier2Completion.Report(e); return NotReady; }
    }

    static CheckResult Run(CheckParams p, ISchemaSource source, PgCompletionRules rules, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (from, to) = CheckWindow.Of(p.Text.Length, p.From, p.To);
        var snapshot = source.Get(p.ProfileId, p.Database);
        if (snapshot is not { Status: SnapshotStatus.Fresh } || PgSchema.For(snapshot) is not { } schema) return NotReady;
        var doc = PgDocument.Get(p.Text, p.DocId);
        var facts = doc.Facts("checks", ScriptFacts.Of);
        // Names the script's own DDL mentions, also below: a script is often run in parts, and again.
        var touched = new HashSet<string>(rules.Names);
        var stop = int.MaxValue;
        // From here on a table the schema lacks may have been made by a routine.
        var made = int.MaxValue;
        var routines = new HashSet<string>(rules.Names);
        bool Own(string routine) => routines.Contains(routine) || schema.Routines(null, routine).Any(o => o.Schema.Length > 0 && !PgSchema.IsSystem(o));
        foreach (var (_, fact) in facts)
        {
            touched.UnionWith(fact.Touched);
            routines.UnionWith(fact.Makes);
        }
        foreach (var (at, fact) in facts)
        {
            if (made == int.MaxValue && fact.Reads.Any(Own)) made = at;
            if (stop < int.MaxValue) break;
            if (fact.Stops && !(fact.Use != null && rules.RelationNames.Equals(fact.Use, snapshot.Database))
                || fact.Calls.Any(Own)) stop = at;
        }

        var checks = new NameChecks(Facts(p.Text, rules, schema, source.SessionMayDiffer));
        var relations = new Relations(rules, schema, touched, source, p.ProfileId, snapshot);
        var cache = CheckCache.For(p.DocId, snapshot, $"{rules.Id}\0{source.SessionMayDiffer}\0{(made < int.MaxValue ? made.ToString(System.Globalization.CultureInfo.InvariantCulture) : "")}\0{string.Join('\0', touched.Order(StringComparer.Ordinal))}");
        try
        {
            for (var f = 0; f < facts.Count && facts[f].At <= stop && facts[f].At < to && !checks.Full; f++)
            {
                Tier2Cancellation.Check(f);
                // What lies before the window is skipped without its tokens being listed.
                if (!facts[f].Value.Checked || f + 1 < facts.Count && facts[f + 1].At <= from) continue;
                var k = doc.StatementAt(facts[f].At + 1);
                if (k < 0 || doc.SpanOf(k) is not { End: > 0 } span || span.End <= from || span.End - span.Start > CheckWindow.MaxStatement) continue;
                ct.ThrowIfCancellationRequested();
                relations.MayBeMade = facts[f].At > made;
                checks.Statement(cache, span.Start, span.End, () => Statement(doc.Statements[k]),
                    // An unfinished statement reaches to the next one: the cursor on the line below it is still typing it.
                    closed => p.Offset is { } at && at >= span.Start && at <= (closed ? span.End : k + 1 < doc.Statements.Count && doc.SpanOf(k + 1) is { End: > 0 } next ? next.Start - 1 : p.Text.Length));
            }
        }
        catch (OperationCanceledException)
        {
            cache.SavePartial();
            throw;
        }
        cache.Save();
        return new CheckResult { Ready = true, Diagnostics = checks.Result(), From = from, To = to };

        bool Statement(List<PgToken> tokens)
        {
            var code = new List<PgToken>(tokens.Count);
            foreach (var t in tokens) if (!t.IsTrivia) code.Add(t);
            var closed = false;
            while (code.Count > 0 && code[^1] is { Kind: PgTokenKind.Punct or PgTokenKind.Operator, Text: ";" or "/" }) { code.RemoveAt(code.Count - 1); closed = true; }
            // One statement the reader stumbles over is not checked; the others still are.
            try { if (code.Count >= 2) new StatementCheck(code, p.Text, rules, relations).Run(checks, ct); }
            catch (Exception e) when (e is not OperationCanceledException) { PgTier2Completion.Report(e); }
            return closed;
        }
    }

    static CheckFacts Facts(string text, PgCompletionRules rules, PgSchema schema, bool sessionDiffers) => new()
    {
        Text = text, Snapshot = schema.Snapshot, Names = rules.Names, Labels = rules.RelationNames, Quote = rules.Quote,
        GroupBy = rules.Dialect switch
        {
            Dialect.Sqlite => GroupByRule.None,
            Dialect.Pg or Dialect.CockroachDb => GroupByRule.PrimaryKey,
            Dialect.MySql => schema.Snapshot.NameRules?.OnlyFullGroupBy == true && !sessionDiffers ? GroupByRule.Dependent : GroupByRule.None,
            _ => GroupByRule.Strict,
        },
        RefusesAmbiguous = rules.Dialect != Dialect.ClickHouse,
        AmbiguousAmongTablesOnly = rules.Dialect == Dialect.Oracle,
        WindowsReadSelectList = rules.Dialect == Dialect.MySql,
        BareSetTarget = rules.Dialect switch { Dialect.Pg => "PostgreSQL", Dialect.CockroachDb => "CockroachDB", Dialect.Sqlite => "SQLite", Dialect.DuckDb => "DuckDB", _ => null },
        DottedColumns = rules.Dialect is Dialect.DuckDb or Dialect.ClickHouse or Dialect.Oracle,
        TableNameBesideAlias = rules.Dialect == Dialect.ClickHouse,
        SeesThroughSubqueries = rules.Dialect == Dialect.CockroachDb,
        PackagesQualify = rules.Dialect == Dialect.Oracle,
        // PostgreSQL reads t.f as f(t), Oracle a bare f as f().
        IsRoutine = n => rules.Dialect is Dialect.Pg or Dialect.CockroachDb or Dialect.Oracle && schema.ByName.TryGetValue(n, out var list) && list.Any(o => !PgSchema.IsRelation(o)),
        FindTable = (s, n) => Relations.Reach(rules, schema, s, n) is [var one] ? one : null,
        Written = o => rules.Unqualified(o.Schema) ? rules.Quote(o.Name) : rules.Quote(o.Schema) + "." + rules.Quote(o.Name),
        TableNames = () => schema.Snapshot.Objects.Where(o => schema.IsRowset(o) && rules.Unqualified(o.Schema)).Select(o => o.Name),
    };
}

/// <summary>What the table names of a statement reach, from the snapshot.</summary>
sealed class Relations(PgCompletionRules rules, PgSchema schema, HashSet<string> touched, ISchemaSource source, string? profileId, SchemaSnapshot snapshot)
{
    /// <summary>One answer: the table, when it is certain which; its columns, when they are; or that there is none.</summary>
    public readonly record struct Answer(SnapObject? Table, IReadOnlyCollection<string>? Columns, bool Missing, bool Several);
    static readonly Answer Unknown = default;

    readonly Dictionary<(string?, string?, string), Answer> _answers = [];

    /// <summary>A refresh that could not read a kind of object says so in its notes: then a missing name proves nothing.</summary>
    readonly bool _complete = snapshot.Notes is not { Length: > 0 };

    public PgSchema Schema => schema;

    /// <summary>A routine called before may have made a table: a missing one is no news.</summary>
    public bool MayBeMade { get; set; }

    /// <summary>The user's tables and views [s.]name reaches here; none when it is only found off the search path.</summary>
    public static List<SnapObject> Reach(PgCompletionRules rules, PgSchema schema, string? s, string name) =>
        !schema.ByName.TryGetValue(name, out var list) ? [] :
        [.. list.Where(o => schema.IsRowset(o) && !PgSchema.IsSystem(o) && rules.SchemaNames(o.Schema).Equals(o.Name, name) && (s == null ? rules.Unqualified(o.Schema) : rules.SchemaNames(o.Schema).Equals(o.Schema, s)))];

    public Answer Find(string? database, string? s, string name)
    {
        if (!_answers.TryGetValue((database, s, name), out var known)) _answers[(database, s, name)] = known = Look(database, s, name);
        return known.Missing && MayBeMade ? Unknown : known;
    }

    Answer Look(string? database, string? s, string name)
    {
        if (name.Length == 0 || touched.Contains(name) || s != null && touched.Contains(s)) return Unknown;
        if (database != null && !rules.SchemaNames(database).Equals(database, snapshot.Database)) return Unknown;
        // A file or an address (DuckDB "data.csv", ClickHouse): not a table's name.
        if (name.AsSpan().IndexOfAny("./\\:*{}$%<>") >= 0) return Unknown;
        var any = schema.ByName.TryGetValue(name, out var all) ? all : [];
        if (s == null)
        {
            // Temporary tables, attached files, another search path: what this session did before is not in the snapshot.
            // A system table is reached by its bare name only where its schema is on every path (not MySQL's performance_schema.users).
            any = [.. any.Where(o => !PgSchema.IsSystem(o) || rules.UnqualifiedSystemSchemas.Contains(o.Schema) || rules.Unqualified(o.Schema))];
            if (source.SessionMayDiffer || any.Any(PgSchema.IsSystem)) return Unknown;
            var found = Reach(rules, schema, null, name);
            if (found.Count > 0)
            {
                // The same name in other schemas: should the session's path differ from the snapshot's, a column none of them has is still missing.
                var others = any.Where(o => schema.IsRowset(o) && !found.Contains(o)).ToList();
                return found.Count == 1 && others.Count == 0 ? Columns(found[0]) : Union([.. found, .. others]);
            }
            if (any.Count > 0 || !_complete || IsSystemName(name) || Named(name)) return Unknown;
            return new Answer(null, null, Missing: true, false);
        }
        if (schema.Snapshot.Objects.Length > 0 && UserSchemas.Contains(s))
        {
            if (any.Any(o => PgSchema.IsSystem(o) && rules.SchemaNames(o.Schema).Equals(o.Schema, s))) return Unknown;
            var found = Reach(rules, schema, s, name);
            if (found.Count == 1) return Columns(found[0]);
            if (found.Count > 1 || !_complete || source.SessionMayDiffer || any.Any(o => rules.SchemaNames(o.Schema).Equals(o.Schema, s)) || Named(name)) return Unknown;
            // CockroachDB reads db.t too.
            if (rules.OtherDatabases == OtherDatabaseNames.BeforeSchema && source.Databases(profileId).Contains(s, rules.Names)) return Unknown;
            return new Answer(null, null, Missing: true, false);
        }
        // Another database whose snapshot is here: its columns, but never that it lacks a table.
        if (rules.OtherDatabases == OtherDatabaseNames.AreSchemas && source.Databases(profileId).FirstOrDefault(d => rules.SchemaNames(d).Equals(d, s)) is { } other
            && source.Get(profileId, other) is { Status: SnapshotStatus.Fresh } there && PgSchema.For(there) is { } far && Reach(rules, far, s, name) is [var one])
            return new Answer(null, Columns(one).Columns, false, false);
        return Unknown;
    }

    HashSet<string>? _userSchemas;
    HashSet<string> UserSchemas => _userSchemas ??= schema.Snapshot.Objects.Where(o => o.Kind is ObjectKind.Table or ObjectKind.View && o.Schema.Length > 0).Select(o => o.Schema).ToHashSet(rules.RelationNames);

    HashSet<string>? _everything;
    /// <summary>Any object has the name, in any case: a trigger, a sequence, a link, a table written in another case.</summary>
    bool Named(string name) => rules.Dialect == Dialect.Oracle && (_everything ??= schema.Snapshot.Objects.Select(o => o.Name).ToHashSet(rules.Names)).Contains(name);

    Answer Columns(SnapObject o)
    {
        var t = schema.Resolve(o);
        // An invalid view (Oracle) may list the columns it had.
        if (t.Columns is not { Length: > 0 } columns || t.Note == "invalid") return Unknown;
        return new Answer(t, columns.Select(c => c.Name).ToHashSet(rules.Names), false, false);
    }

    Answer Union(List<SnapObject> found)
    {
        var all = new HashSet<string>(rules.Names);
        foreach (var o in found)
        {
            if (Columns(o).Columns is not { } columns) return Unknown;
            all.UnionWith(columns);
        }
        return new Answer(null, all, false, Several: true);
    }

    static readonly string[] OraclePrefixes =
    [
        "ALL_", "DBA_", "USER_", "CDB_", "CTX_", "DATABASE_", "DATAPUMP_", "DBMS_", "DM_", "DV_", "HS_", "LOADER_", "LOCAL_CHUNK", "NLS_", "OLAP_", "PLAN_", "PRODUCT_", "PROXY_", "QUEUE_", "REPORT_", "RESOURCE_", "ROLE_",
        "RULE_EXPRESSION", "SCHEMA_", "SDO_", "SESSION_", "SHARD", "STMT_", "SYSTEM_", "TABLESPACE_", "TABLE_", "TRANSPORTABLE_", "UNIFIED_", "UTL_", "WITH_", "WLM_", "WM_", "XDS_", "AWR", "AUDIT",
    ];
    static readonly HashSet<string> OracleNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "COLUMN_PRIVILEGES", "DICTIONARY", "DICT_COLUMNS", "DOCUMENT_LINKS", "DUPLICATED_TABLE", "FLASHBACK_TRANSACTION_QUERY", "GLOBAL_CONTEXT", "GLOBAL_NAME", "INDEX_HISTOGRAM", "INDEX_STATS", "MAP_OBJECT",
        "MV_CAPABILITIES_TABLE", "PATH_VIEW", "PDB_ALERTS", "PUBLIC_DEPENDENCY", "RECYCLEBIN", "REWRITE_TABLE", "SQL_LOGGED_IN", "TRUSTED_SERVERS", "USABLE_EDITIONS",
    };

    /// <summary>
    /// A table, view or synonym of Oracle's own, reached by its bare name (the PUBLIC synonyms of 26ai): every short one (CAT, COLS, DICT,
    /// DUAL, IND, OBJ, SEQ, SYN, TAB, TABS) and any name of up to four letters, as a wrong warning is worse than none.
    /// </summary>
    static bool OracleOwn(string name) => name.Length < 5 || name.Contains('$') || name[0] == '_' || OracleNames.Contains(name) || OraclePrefixes.Any(p => name.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    /// <summary>MariaDB's <c>seq_1_to_10</c> and <c>seq_1_to_10_step_2</c>: tables its sequence engine makes up.</summary>
    static bool IsSequence(string name)
    {
        var parts = name.Split('_');
        bool Number(int i) => parts[i].Length > 0 && parts[i].All(char.IsAsciiDigit);
        bool Word(int i, string word) => parts[i].Equals(word, StringComparison.OrdinalIgnoreCase);
        return parts.Length is 4 or 6 && Word(0, "seq") && Number(1) && Word(2, "to") && Number(3) && (parts.Length == 4 || Word(4, "step") && Number(5));
    }

    /// <summary>Names the engine answers without any catalog listing them all.</summary>
    bool IsSystemName(string name)
    {
        bool Starts(params ReadOnlySpan<string> prefixes)
        {
            foreach (var p in prefixes) if (name.StartsWith(p, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }
        return rules.Dialect switch
        {
            Dialect.Pg => Starts("pg_"),
            Dialect.CockroachDb => Starts("pg_", "crdb_"),
            Dialect.MySql => Starts("dual") || IsSequence(name),
            Dialect.Sqlite => Starts("sqlite_", "pragma_", "json", "fts", "rtree", "geopoly") || name.ToLowerInvariant() is "dbstat" or "generate_series" or "bytecode" or "tables_used" or "completion" or "series" or "csv" or "carray",
            Dialect.DuckDb => Starts("duckdb_", "pragma_", "pg_", "sqlite_", "information_schema"),
            // Public synonyms of Oracle's own (DUAL, DICT, PLAN_TABLE, ALL_…, V$…) are not listed: a name is only missing when a
            // table of nearly that name exists, and it is not one of those.
            Dialect.Oracle => OracleOwn(name) || !NearestNames.Of(schema.Snapshot, () => schema.Snapshot.Objects.Where(o => schema.IsRowset(o) && rules.Unqualified(o.Schema)).Select(o => o.Name)).Any(name),
            _ => false,
        };
    }
}
