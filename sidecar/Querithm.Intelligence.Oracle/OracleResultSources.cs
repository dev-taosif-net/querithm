using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.PgSql.Structure;

namespace Querithm.Intelligence.Oracle;

/// <summary>
/// The table column behind each result column of an Oracle query, predicted from the statement's tokens and the cached
/// catalog (D4 S10): ODP.NET reports a base table without its schema and the same table for both sides of a self-join, so
/// its schema table is not used. The statement is read by the shared <see cref="ResultTracer"/> (completion Phase 2 slice
/// 1c): one SELECT from tables, joined or listed, with WHERE, ORDER BY, OFFSET / FETCH and FOR UPDATE; this class adds
/// what is Oracle's: names in dictionary spelling, synonyms, the data dictionary, ROWID, and the shapes refused outright
/// (<see cref="EditRefusal"/>). DISTINCT, GROUP BY, CONNECT BY, set operators, MODEL, flashback <c>AS OF</c>, partition
/// extensions, SAMPLE and PIVOT predict nothing, and the result stays read-only with the reason. Measured on Oracle 26ai: ODP.NET
/// repeats equal column names of a join unchanged, and the server refuses a qualified name or star of a column that USING or
/// NATURAL merged (ORA-25154, ORA-25155).
/// </summary>
public static class OracleResultSources
{
    /// <summary>The address pseudo-column a result may read from its table (the grid's ROWID fallback key).</summary>
    public const string RowId = "ROWID";

    /// <summary>The completion engine's Oracle facts (MINUS, the words that end a FROM item); its schema is not read here.</summary>
    static readonly Querithm.Intelligence.PgSql.Completion.PgCompletionRules Facts = OracleCompletion.RulesFor("");

    /// <summary>The statement's code tokens without a trailing <c>;</c>; null when the text holds more than one statement.</summary>
    public static List<PgToken>? Code(string statement)
    {
        var code = OracleTokenizer.Tokenize(statement).Where(t => !t.IsTrivia).Select(OracleCompletion.ToPg).ToList();
        while (code.Count > 0 && code[^1].Text == ";") code.RemoveAt(code.Count - 1);
        return OracleSplitter.Split(statement).Count(st => st.Code.Any()) > 1 ? null : code;
    }

    /// <summary>The tables a statement names; null when it is not read (several statements, a PL/SQL block, a very long text).</summary>
    public static IReadOnlyList<(string? Schema, string Name)>? Tables(string statement) =>
        statement.Length > ResultProof.MaxText || Code(statement) is not { } code ? null : ResultProof.Tables(code, Facts);

    static readonly HashSet<string> Harmless = new("SET COMMENT LOCK AUDIT NOAUDIT PURGE".Split(' '), StringComparer.OrdinalIgnoreCase);

    /// <summary>Which table names the statement may give to another table (<see cref="IDbProvider.MovesTables"/>); DDL commits here, so a ROLLBACK undoes none.</summary>
    public static TableMoves MovesTables(string statement) => TableMovesReader.Read(statement, Code, Harmless, blocks: true);

    /// <summary>
    /// The statement may make, drop or rename a table whose name a listed PUBLIC synonym has too: what the bare name reads from then on is not
    /// what the metadata says (2026-12-25: rows of a table just made were editable as those of the synonym's). A null
    /// <paramref name="snapshot"/> does not say which names those are. A block counts when it speaks of a table it makes or drops.
    /// </summary>
    public static bool MovesPublicSynonym(string statement, SchemaSnapshot? snapshot)
    {
        var moves = MovesTables(statement);
        if (!moves.Any && moves.Names.Count == 0) return false;
        var synonyms = snapshot?.Objects.Where(o => o.Kind == ObjectKind.Synonym && o.Schema == "PUBLIC").Select(o => o.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (moves.Any) return synonyms is not { Count: 0 } && statement.Contains("TABLE", StringComparison.OrdinalIgnoreCase) && (statement.Contains("CREATE", StringComparison.OrdinalIgnoreCase) || statement.Contains("DROP", StringComparison.OrdinalIgnoreCase));
        return synonyms == null || moves.Names.Any(n => synonyms.Contains(n.Name));
    }

    /// <summary>In what the server said of a run's names (<see cref="IDbProvider.ReadNamesAsync"/>): the current schema has the name that follows itself. It may stand alone, so it is none of that method's own answers.</summary>
    public const char OwnMark = '\u0005';

    /// <summary>The names the current schema has itself, from the result's scope; null when the server was not asked.</summary>
    public static IReadOnlySet<string>? Own(string? scope) =>
        scope?.Split('\0')[1..].Where(n => n.Length > 0 && n[0] == OwnMark).Select(n => n[1..]).ToHashSet(StringComparer.Ordinal) is { Count: > 0 } own ? own : null;

    /// <summary>
    /// One origin per result column, or null when the statement's shape is not predicted, the current schema is unknown
    /// for an unqualified name, or no source is in the snapshot. A synonym is followed to the object it names; a view
    /// keeps its own id (the analyzer says why it is read-only).
    /// </summary>
    public static ColumnOrigin?[]? Predict(string statement, SchemaSnapshot snapshot, string? currentSchema, IReadOnlyList<string> resultNames) =>
        Trace(statement, snapshot, currentSchema, resultNames).Columns;

    /// <summary>What the user is told when the statement is not a shape the tracer reads.</summary>
    const string NotRead = "on Oracle only a plain SELECT from tables, joined or not, can be edited (no DISTINCT, GROUP BY, CONNECT BY, set operator, MODEL, PIVOT, SAMPLE, partition or flashback clause)";

    /// <summary>
    /// <see cref="Predict"/> with the reason when nothing is predicted, and whether newer metadata may change that: a
    /// table is not in the snapshot, or the result's columns are not the ones the snapshot lists.
    /// </summary>
    /// <param name="own">The names the current schema has itself, as the server said right before the run (<see cref="Own"/>); null when it was not asked.</param>
    public static TracedOrigins Trace(string statement, SchemaSnapshot snapshot, string? currentSchema, IReadOnlyList<string> resultNames, IReadOnlySet<string>? own = null)
    {
        if (Code(statement) is not { Count: > 0 } code) return new TracedOrigins(null, NotRead);
        Dictionary<long, (string? Schema, string Name)>? synonyms = null;
        return ResultTracer.Trace(StatementScope.Read(code, Facts), new TraceRules { NotRead = NotRead, RowAddress = RowId, Resolve = Resolved }, resultNames) with { Bare = synonyms };

        // A name the current schema does not have is a PUBLIC synonym's, until a procedure or another session makes a table of that name there.
        TraceSource Resolved(ScopeItem item)
        {
            var source = Source(snapshot, item, currentSchema, own);
            if (item.Schema == null && source.Object is { } table && !snapshot.Objects.Any(o => o.Kind is ObjectKind.Table or ObjectKind.View or ObjectKind.Synonym && o.Schema == currentSchema && o.Name == item.Name))
                (synonyms ??= [])[table.Id] = (currentSchema, item.Name!);
            return source;
        }
    }

    /// <summary>The table or view a FROM item names, or why there is none.</summary>
    static TraceSource Source(SchemaSnapshot snapshot, ScopeItem item, string? currentSchema, IReadOnlySet<string>? own)
    {
        var (schema, name) = (item.Schema, item.Name!);
        if (item.Chain.Count > 2) return new TraceSource(null, Why: $"{string.Join('.', schema, name)} is not a table of this database");
        if (schema == null && currentSchema == null)
            return new TraceSource(null, Why: $"the session's current schema is not known, so {name} cannot be looked up — write it with its schema (SCHEMA.{name})");
        // A table made or dropped since the metadata was read: the name is the schema's own there, or a PUBLIC synonym's, and the server knows which.
        if (schema == null && own != null && own.Contains(name) != snapshot.Objects.Any(o => o.Kind is ObjectKind.Table or ObjectKind.View or ObjectKind.Synonym && o.Schema == currentSchema && o.Name == name) && !Dictionary(schema, name))
            return new TraceSource(null, Why: own.Contains(name) ? $"{currentSchema}.{name} is not in this schema's cached metadata" : $"{name} is not {currentSchema}'s own table now, as the cached metadata has it", Stale: true);
        var obj = Resolve(snapshot, schema, name, currentSchema, out _);
        // DUAL and the data dictionary are Oracle's own: no snapshot lists them, and no refresh would add them.
        if (obj == null && Dictionary(schema, name)) return new TraceSource(null, Why: $"{name} is an Oracle system object, not a table of this schema");
        // Not in the snapshot (created since it was read), or listed without its columns: newer metadata may trace it.
        if (obj == null) return new TraceSource(null, Why: $"{schema ?? currentSchema}.{name} is not in this schema's cached metadata", Stale: true);
        // Tables, views and synonyms share one namespace: the metadata was read while the table gave its name away.
        if (snapshot.Objects.Count(o => o.Kind is ObjectKind.Table or ObjectKind.View or ObjectKind.Synonym && o.Schema == (schema ?? currentSchema) && o.Name == name) > 1)
            return new TraceSource(null, Why: $"{schema ?? currentSchema}.{name} is both a table and another object in this schema's cached metadata", Stale: true);
        if (obj.Columns == null) return new TraceSource(null, Why: $"the columns of {obj.Schema}.{obj.Name} are not in the cached metadata", Stale: true);
        var columns = obj.Columns.Where(c => c.Ordinal < InvisibleOrdinal).OrderBy(c => c.Ordinal).ToList();
        return new TraceSource(obj, columns, columns);
    }

    static readonly string[] DictionaryPrefixes = ["USER_", "ALL_", "DBA_", "CDB_", "V$", "GV$", "V_$", "GV_$", "NLS_", "SESSION_"];

    /// <summary>DUAL, a dictionary or dynamic performance view, or anything named in SYS / SYSTEM (identities are upper case).</summary>
    static bool Dictionary(string? schema, string name) =>
        schema is "SYS" or "SYSTEM" || (schema is null or "PUBLIC" && (name == "DUAL" || DictionaryPrefixes.Any(p => name.StartsWith(p, StringComparison.Ordinal))));

    /// <summary>Snapshot columns at or past this ordinal are invisible: never part of <c>*</c> (OracleMetadata.InvisibleOrdinalBase).</summary>
    const int InvisibleOrdinal = 100_000;

    /// <summary>
    /// Why a result of this statement cannot be edited whatever its origins say (without the "Read-only: " prefix), or null:
    /// a set operator (MINUS included), one table read twice, an object over a database link, a synonym naming a remote object.
    /// </summary>
    /// <remarks>Read again for each result's columns; a statement past <see cref="ResultProof.MaxText"/> is refused unread.</remarks>
    public static string? EditRefusal(string statement, SchemaSnapshot? snapshot)
    {
        if (statement.Length > ResultProof.MaxText) return ResultProof.TooLong;
        var all = OracleTokenizer.Tokenize(statement).Where(t => !t.IsTrivia).ToList();
        var link = all.FindIndex(t => t.Kind == OracleTokenKind.DbLink);
        if (link >= 0) return $"the query reads a remote object over a database link ({all[link].Text}): Querithm edits local tables only";
        if (all.Any(t => t.Is("MINUS"))) return "the query combines several queries (MINUS)";
        var code = all.Select(OracleCompletion.ToPg).ToList();
        if (ResultProof.Read(code, Facts, ResultProof.Tracing.Predicted).Refusal is { } shape) return shape;
        if (snapshot == null || code.Count < 4 || !(code[0].Is("SELECT") || code[0].Is("WITH"))) return null;
        // An unqualified name may be a synonym in any listed schema (the current one is not known here) or a PUBLIC one.
        var remotes = snapshot.Objects.Where(o => o.Kind == ObjectKind.Synonym && o.Note?.Contains(RemoteNote, StringComparison.Ordinal) == true).ToList();
        if (remotes.Count == 0) return null;
        foreach (var operand in StatementScope.Read(code, Facts).Structure.Levels[0].Operands)
            foreach (var item in operand.Items)
                if (item.Kind == ScopeItemKind.Table && remotes.Find(o => o.Name == item.Name && (item.Schema == null || o.Schema == item.Schema)) is { } remote)
                    return $"{remote.Schema}.{remote.Name} is a synonym for a remote object (a database link): Querithm edits local tables only";
        return null;
    }

    /// <summary>The explorer note on a synonym that names an object over a database link (OracleMetadata writes it).</summary>
    public const string RemoteNote = "remote (database link)";

    /// <summary>
    /// The object an unqualified or qualified name reaches: the current schema's table, view or synonym, else a PUBLIC
    /// synonym; synonyms followed to their listed target. Null when it is not in the snapshot, or the current schema is
    /// unknown for an unqualified name. <paramref name="viaSynonym"/>: a synonym was followed.
    /// </summary>
    public static SnapObject? Resolve(SchemaSnapshot snapshot, string? schema, string name, string? currentSchema, out bool viaSynonym)
    {
        viaSynonym = false;
        static bool Named(SnapObject o) => o.Kind is ObjectKind.Table or ObjectKind.View or ObjectKind.Synonym;
        SnapObject? obj;
        if (schema != null) obj = snapshot.Objects.FirstOrDefault(o => Named(o) && o.Schema == schema && o.Name == name);
        else
        {
            if (currentSchema == null) return null;
            obj = snapshot.Objects.FirstOrDefault(o => Named(o) && o.Schema == currentSchema && o.Name == name)
                  ?? snapshot.Objects.FirstOrDefault(o => o.Kind == ObjectKind.Synonym && o.Schema == "PUBLIC" && o.Name == name);
        }
        for (var hops = 0; obj is { Kind: ObjectKind.Synonym } && hops < 16; hops++)
        {
            viaSynonym = true;
            var target = obj.TargetObjectId;
            obj = target == null ? null : snapshot.Objects.FirstOrDefault(o => o.Id == target);
        }
        return obj is { Kind: ObjectKind.Table or ObjectKind.View } ? obj : null;
    }
}
