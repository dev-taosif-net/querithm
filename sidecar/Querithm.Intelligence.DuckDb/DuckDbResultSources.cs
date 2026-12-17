using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.PgSql.Structure;

namespace Querithm.Intelligence.DuckDb;

/// <summary>
/// The table column behind each result column, predicted from the statement's tokens (Phase D3): the DuckDB driver reports
/// no base table or column. The statement is read by the shared <see cref="ResultTracer"/> (completion Phase 2 slice 1c):
/// one SELECT from tables, joined or listed, with WHERE, ORDER BY and LIMIT, or DuckDB's <c>FROM t …</c> without a SELECT.
/// DISTINCT, GROUP BY, HAVING, QUALIFY, set operations, samples, <c>AT (VERSION …)</c> and PIVOT predict nothing, and the
/// result stays read-only with the reason <see cref="Trace"/> gives.
/// <para>
/// Measured on the bundled DuckDB 1.5.6: an unaliased column's result name is the column's own spelling, whatever case or
/// quotes the query wrote, and <c>*</c> over a join repeats equal names unchanged; <c>t.*</c> beside USING gives all of t's
/// columns, and <c>*</c> gives a merged column once.
/// </para>
/// </summary>
public static class DuckDbResultSources
{
    /// <summary>What the user is told when the statement is not a shape the tracer reads.</summary>
    const string NotRead = "on DuckDB only a plain SELECT from tables, joined or not, can be edited (no DISTINCT, GROUP BY, HAVING, QUALIFY, set operation, sample or PIVOT)";

    public static List<PgToken> Code(string statement) => DuckDbTokenizer.Tokenize(statement).Where(t => !t.IsTrivia).ToList();

    /// <summary>One origin per result column, or null when the statement's shape is not predicted (or no table is known).</summary>
    public static ColumnOrigin?[]? Predict(string statement, SchemaSnapshot snapshot, string defaultSchema, IReadOnlyList<string> resultNames) =>
        Trace(statement, snapshot, defaultSchema, resultNames).Columns;

    /// <summary>
    /// <see cref="Predict"/> with the reason when nothing is predicted, and whether newer metadata may change that: a
    /// table is not in the snapshot, or the result's columns are not the ones the snapshot lists.
    /// </summary>
    /// <param name="session">What the connection's names meant when it ran; null: not known, so a name in several schemas is not resolved.</param>
    public static TracedOrigins Trace(string statement, SchemaSnapshot snapshot, string defaultSchema, IReadOnlyList<string> resultNames, Session? session = null) =>
        ResultTracer.Trace(Read(statement), new TraceRules { NotRead = NotRead, Resolve = item => session == null ? Source(snapshot, item, defaultSchema) : Source(snapshot, item, session) }, resultNames);

    static StatementScope Read(string statement)
    {
        var code = Code(statement);
        while (code.Count > 0 && code[^1].Text == ";") code.RemoveAt(code.Count - 1);
        return StatementScope.Read(code, DuckDbLanguageService.RulesFor("main"));
    }

    /// <summary>
    /// The state of a connection its statements' names depend on. Measured on 1.5.6: a bare name is the temporary table of that
    /// name, else the search path's first that has it (<c>USE s</c>: s, then main); <c>schema.t</c> is in the current database,
    /// which <c>USE m</c> makes an attached one.
    /// </summary>
    /// <param name="Database">current_database().</param>
    /// <param name="Schema">current_schema().</param>
    /// <param name="OneSchema">The search path names one schema at most.</param>
    /// <param name="Hidden">The statement's table names, bare or written <c>main.t</c>, that a temporary table or view has: DuckDB looks in temp.main for both (measured).</param>
    public sealed record Session(string Database, string Schema, bool OneSchema, IReadOnlySet<string> Hidden)
    {
        public string Write() => string.Join('\0', [Database, Schema, OneSchema ? "1" : "0", .. Hidden]);

        public static Session? Parse(string? text) =>
            text?.Split('\0') is [var database, var schema, var one, .. var hidden] ? new Session(database, schema, one == "1", hidden.ToHashSet(StringComparer.OrdinalIgnoreCase)) : null;
    }

    /// <summary>Every table name of the statement, without its schema; null when it is not read.</summary>
    public static IReadOnlyList<string>? AllTables(string statement) =>
        statement.Length > ResultProof.MaxText ? null : ResultProof.Tables(Code(statement), DuckDbLanguageService.RulesFor("main"))?.Select(t => t.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>The names of the tables a result's columns may come from, bare or in schema main: what a temporary table may hide.</summary>
    public static IReadOnlyCollection<string> BareTables(string statement)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var operand in Read(statement).Structure.Levels[0].Operands)
            foreach (var item in operand.Items)
                if (item is { Kind: ScopeItemKind.Table, Chain.Count: 1 } || item is { Kind: ScopeItemKind.Table, Chain.Count: 2 } && names.Comparer.Equals(item.Schema, "main")) names.Add(item.Name!);
        return names;
    }

    static TraceSource Source(SchemaSnapshot snapshot, ScopeItem item, Session session)
    {
        var names = StringComparer.OrdinalIgnoreCase;
        // database.schema.table says it all; anything shorter is read in the session's current database.
        if (item.Chain.Count < 3 && !names.Equals(session.Database, snapshot.Database))
            return new TraceSource(null, Why: $"the session uses database {session.Database} (USE), not this tab's — write {snapshot.Database}.schema.{item.Name} to edit it");
        if (item.Chain.Count < 3 && (item.Chain.Count == 1 || names.Equals(item.Schema, "main")) && session.Hidden.Contains(item.Name!))
        {
            var saved = snapshot.Objects.Where(o => o.Kind == ObjectKind.Table && names.Equals(o.Name, item.Name) && !names.Equals(o.Schema, "temp")).ToList();
            return new TraceSource(null, Why: (saved.Find(o => names.Equals(o.Schema, item.Schema ?? session.Schema)) ?? saved.FirstOrDefault()) is { } table
                ? $"a temporary table or view hides {item.Name} — write {snapshot.Database}.{table.Schema}.{table.Name} to edit the saved table of that name"
                : $"{item.Name} is a temporary table or view — save its rows in a table to edit them in the grid");
        }
        if (item.Chain.Count > 1) return Source(snapshot, item, session.Schema);
        bool Has(string schema) => snapshot.Objects.Any(o => o.Kind is ObjectKind.Table or ObjectKind.View && names.Equals(o.Name, item.Name) && names.Equals(o.Schema, schema));
        // After USE s a name s does not have is main's — unless s has got it since the metadata was read.
        if (!session.OneSchema || !Has(session.Schema) && Has("main")) return new TraceSource(null, Why: $"which schema's {item.Name} the search path reaches is not known — write it with its schema ({item.Name} alone is not enough)");
        return Source(snapshot, item, session.Schema, exact: true);
    }

    /// <summary>
    /// The table a FROM item names, or why there is none. <c>catalog.schema.table</c>: only the session's own catalog — the
    /// snapshot's database, where Apply writes schema.table — is this snapshot's. Another catalog (temp included, whose
    /// tables the snapshot files under schema "temp") is not.
    /// </summary>
    /// <param name="exact">The default schema is where a bare name is looked up: known, not assumed.</param>
    static TraceSource Source(SchemaSnapshot snapshot, ScopeItem item, string defaultSchema, bool exact = false)
    {
        var names = StringComparer.OrdinalIgnoreCase;
        if (item.Chain.Count > 3 || (item.Chain.Count == 3 && !names.Equals(item.Catalog, snapshot.Database))) return new TraceSource(null, Why: NotRead);
        var (schema, table) = (item.Schema ?? defaultSchema, item.Name!);
        var named = snapshot.Objects.Where(o => names.Equals(o.Name, table) && names.Equals(o.Schema, schema)).ToList();
        // Which schema a bare name reaches is the session's state (USE s, and temp comes first: measured), which the driver does
        // not report: a name in several schemas is not resolved, as on SQL Server. Before, after `USE s2` the rows of s2.emp
        // were editable as main.emp's.
        if (!exact && item.Schema == null && named.Count > 0 && snapshot.Objects.Any(o => names.Equals(o.Name, table) && !names.Equals(o.Schema, schema) && o.Kind is ObjectKind.Table or ObjectKind.View))
            return new TraceSource(null, Why: $"table {table} exists in more than one schema — write it with its schema ({schema}.{table})");
        var tables = named.Where(o => o.Kind == ObjectKind.Table && o.Columns != null).Take(2).ToList();
        if (tables.Count == 1 && named.Exists(o => o.Kind == ObjectKind.View))
            return new TraceSource(null, Why: $"{schema}.{table} is both a table and a view in this database's cached metadata", Stale: true);
        if (tables.Count == 1)
        {
            var columns = tables[0].Columns!.OrderBy(c => c.Ordinal).ToList();
            return new TraceSource(tables[0], columns, columns);
        }
        // A view or another object of that name is in the snapshot: nothing newer metadata would turn into a table.
        if (named.Find(o => o.Kind != ObjectKind.Table) is { } other) return new TraceSource(null, Why: $"{other.Schema}.{other.Name} is not a table");
        return tables.Count == 0 ? new TraceSource(null, Why: $"{schema}.{table} is not in this database's cached metadata", Stale: true) : new TraceSource(null, Why: NotRead);
    }

    /// <summary>Why the result of this statement cannot be edited whatever its origins say: one table read twice, a set operator, another catalog's table; or null.</summary>
    public static string? EditRefusal(string statement, SchemaSnapshot? snapshot) =>
        statement.Length > ResultProof.MaxText ? ResultProof.TooLong : ResultProof.Read(Code(statement), DuckDbLanguageService.RulesFor("main"), ResultProof.Tracing.Predicted).Refusal ?? OtherCatalogRefusal(statement, snapshot);

    /// <summary>
    /// Why the result cannot be edited when it reads <c>catalog.schema.table</c> of another catalog than the session's (the
    /// snapshot's database): the snapshot does not know that table and Apply would write the session's. Null otherwise.
    /// </summary>
    public static string? OtherCatalogRefusal(string statement, SchemaSnapshot? snapshot)
    {
        if (snapshot == null) return null;
        var code = Code(statement);
        for (var i = 0; i + 5 < code.Count; i++)
        {
            if (!(code[i].Kind == PgTokenKind.Word && (code[i].Is("FROM") || code[i].Is("JOIN")))) continue;
            var (c, s, t) = (code[i + 1], code[i + 3], code[i + 5]);
            if (!Name(c) || code[i + 2].Text != "." || !Name(s) || code[i + 4].Text != "." || !Name(t)) continue;
            if (i + 6 < code.Count && code[i + 6].Text == ".") continue; // a fourth part: not catalog.schema.table
            var catalog = DuckDbTokenizer.Unquote(c);
            if (string.Equals(catalog, snapshot.Database, StringComparison.OrdinalIgnoreCase)) continue;
            return $"{catalog}.{DuckDbTokenizer.Unquote(s)}.{DuckDbTokenizer.Unquote(t)} is in database {catalog}, not this tab's database ({snapshot.Database})";
        }
        return null;
    }

    static bool Name(PgToken t) => t.Kind == PgTokenKind.QuotedIdent || (t.Kind == PgTokenKind.Word && !t.Is("FROM") && !t.Is("AS") && !t.Is("SELECT"));
}
