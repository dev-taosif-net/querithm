using Microsoft.SqlServer.TransactSql.ScriptDom;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Checks;
using Querithm.Intelligence.TSql.Completion;

namespace Querithm.Intelligence.TSql.Checks;

/// <summary>
/// <c>lang.check</c> for SQL Server: each finished statement parsed by ScriptDom on its own (<see cref="DocModel"/> cuts the
/// script, <see cref="StatementParser"/> keeps the parses, so an edit parses one statement again), then read into the
/// shared rules' queries (<see cref="StatementReader"/>). A statement with a syntax error is the parser's business
/// (lang.diagnostics): nothing is said about its names.
/// </summary>
static class TSqlChecks
{
    static readonly CheckResult NotReady = new() { Ready = false, Diagnostics = [] };

    public static CheckResult Check(CheckParams p, ISchemaSource source, CancellationToken ct)
    {
        try { return Run(p, source, ct); }
        catch (Exception e) when (e is not OperationCanceledException and not OutOfMemoryException) { return NotReady; }
    }

    static readonly HashSet<string> Read = ["SELECT", "INSERT", "UPDATE", "DELETE", "MERGE", "WITH", "IF", "WHILE"];

    /// <summary>Statements that change no name's meaning; whatever is not listed here, above or below may.</summary>
    static readonly HashSet<string> Harmless =
    [
        "DECLARE", "SET", "PRINT", "RETURN", "BEGIN", "END", "ELSE", "COMMIT", "ROLLBACK", "SAVE", "OPEN", "FETCH", "CLOSE", "DEALLOCATE", "THROW", "RAISERROR", "BREAK", "CONTINUE",
        "GOTO", "WAITFOR", "GRANT", "REVOKE", "DENY", "DBCC", "CHECKPOINT", "TRUNCATE", "KILL", "BACKUP", "ENABLE", "DISABLE", "BULK",
    ];

    static CheckResult Run(CheckParams p, ISchemaSource source, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var (from, to) = CheckWindow.Of(p.Text.Length, p.From, p.To);
        var snapshot = source.Get(p.ProfileId, p.Database);
        if (snapshot is not { Status: SnapshotStatus.Fresh } || SchemaIndex.For(snapshot) is not { } index) return NotReady;
        var doc = DocModel.Get(p.Text, p.DocId);
        var touched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var modules = new HashSet<int>();
        // The segments after which nothing is certain: up to the end of their batch in a module's body, which runs later.
        var stops = new List<(int After, int Batch)>();
        for (var s = 0; s < doc.Segs.Count; s++)
        {
            var seg = doc.Segs[s];
            if (s % 256 == 0) ct.ThrowIfCancellationRequested();
            if (seg.Kind == SegKind.Marker) continue;
            if (seg.Kind == SegKind.Header) modules.Add(seg.Batch);
            var kw = First(doc, seg);
            var define = seg.Kind == SegKind.Header || seg.Kw is "CREATE" or "ALTER" or "DROP";
            var stop = seg.Kw == "USE" ? !Uses(doc, seg, snapshot.Database) : !define && (kw == null || !Read.Contains(kw) && !Harmless.Contains(kw));
            for (var i = seg.First; i <= seg.Last; i++)
            {
                var t = doc.Toks[i];
                if (define)
                {
                    if (doc.IsP(i, '(') && seg.Kw != "ALTER") break;
                    if (t.IsName() && !doc.IsP(i + 1, '.')) touched.Add(SqlLexer.Ident(p.Text, t));
                }
                else if (t.Kw is "EXEC" or "EXECUTE" && i > seg.First) stop = true; // INSERT … EXEC p
                else if (seg.Kw == "SET" && t.Kind == TK.Word && doc.TokText(i).Equals("QUOTED_IDENTIFIER", StringComparison.OrdinalIgnoreCase)) stop |= i < seg.Last && doc.Kw(seg.Last) == "OFF";
                else if (t.Kw == "INTO" && seg.Kw is not "INSERT" && doc.Kw(i - 1) is not ("INSERT" or "MERGE"))
                    // SELECT … INTO s.t
                    for (var j = i + 1; j <= seg.Last && (doc.Toks[j].IsName() || doc.IsP(j, '.')) && doc.Kw(j) != "FROM"; j++)
                    {
                        if (doc.Toks[j].IsName() && !doc.IsP(j + 1, '.')) touched.Add(SqlLexer.Ident(p.Text, doc.Toks[j]));
                    }
            }
            if (stop) stops.Add((s, modules.Contains(seg.Batch) ? seg.Batch : int.MaxValue));
        }

        var checks = new NameChecks(Facts(p.Text, index));
        var relations = new SqlRelations(index, touched, source, p.ProfileId);
        var cache = CheckCache.For(p.DocId, snapshot, $"tsql\0{source.SessionMayDiffer}\0{string.Join('\0', touched.Order(StringComparer.Ordinal))}");
        var next = 0;
        var (stopped, stoppedBatch) = (false, -1);
        try
        {
            for (var s = 0; s < doc.Segs.Count && !stopped && !checks.Full; s++)
            {
                var seg = doc.Segs[s];
                var skip = seg.Batch == stoppedBatch;
                for (; next < stops.Count && stops[next].After == s; next++)
                    if (stops[next].Batch == int.MaxValue) stopped = true; else stoppedBatch = stops[next].Batch;
                if (skip || seg.Kind != SegKind.Statement || First(doc, seg) is not { } kw || !Read.Contains(kw)) continue;
                if (seg.StartOffset >= to) break;
                if (seg.EndOffset <= from || seg.EndOffset - seg.StartOffset > CheckWindow.MaxStatement) continue;
                ct.ThrowIfCancellationRequested();
                var reach = seg.Terminated ? seg.EndOffset : s + 1 < doc.Segs.Count ? doc.Segs[s + 1].StartOffset - 1 : p.Text.Length;
                checks.Statement(cache, seg.StartOffset, seg.EndOffset, () =>
                {
                    var text = p.Text[seg.StartOffset..seg.EndOffset];
                    if (text.Contains("$(", StringComparison.Ordinal)) return seg.Terminated; // a sqlcmd variable
                    // IF and WHILE are cut after their condition: a statement to run makes them whole. MERGE must end in a ';'.
                    if (StatementParser.Parse(seg.Kw is "IF" or "WHILE" ? text + "\nPRINT 1" : seg.Terminated ? text + ";" : text, doc) is { Ok: true } parsed)
                        new StatementReader(p.Text, seg.StartOffset, relations, checks, ct).Run(parsed.Script!);
                    return seg.Terminated;
                }, _ => p.Offset is { } at && at >= seg.StartOffset && at <= reach);
            }
        }
        catch (OperationCanceledException)
        {
            cache.SavePartial();
            throw;
        }
        cache.Save();
        return new CheckResult { Ready = true, Diagnostics = checks.Result(), From = from, To = to };
    }

    /// <summary>A statement's first word, through the brackets of <c>(SELECT …) UNION (SELECT …)</c>.</summary>
    static string? First(DocModel doc, Segment seg)
    {
        if (seg.Kw != null) return seg.Kw;
        var i = seg.First;
        while (i <= seg.Last && doc.IsP(i, '(')) i++;
        return i > seg.First && i <= seg.Last ? doc.Kw(i) : null;
    }

    static bool Uses(DocModel doc, Segment seg, string database)
    {
        var last = doc.IsP(seg.Last, ';') ? seg.Last - 1 : seg.Last;
        return last == seg.First + 1 && doc.Toks[last].IsName() && SqlLexer.Ident(doc.Text, doc.Toks[last]).Equals(database, StringComparison.OrdinalIgnoreCase);
    }

    static CheckFacts Facts(string text, SchemaIndex index)
    {
        var names = StringComparer.OrdinalIgnoreCase;
        return new CheckFacts
        {
            Text = text, Snapshot = index.Snapshot, Names = names, Labels = names, Quote = ItemBuilder.Quote, GroupBy = GroupByRule.Strict,
            // A column of a CLR type (geography) has properties: loc.Lat.
            DottedColumns = true,
            FindTable = (s, n) => SqlRelations.Reach(index, s, n) is { Kind: ObjectKind.Table or ObjectKind.View } o ? o : null,
            Written = o => index.ReachedUnqualified(o) ? ItemBuilder.Quote(o.Name) : ItemBuilder.Quote(o.Schema) + "." + ItemBuilder.Quote(o.Name),
            TableNames = () => index.Snapshot.Objects.Where(o => SchemaIndex.IsRowset(o) && index.ReachedUnqualified(o)).Select(o => o.Name),
        };
    }
}

/// <summary>What the table names of a script reach, from the snapshot.</summary>
sealed class SqlRelations(SchemaIndex index, HashSet<string> touched, ISchemaSource source, string? profileId)
{
    public readonly record struct Answer(SnapObject? Table, IReadOnlyList<string>? Columns, bool Missing, bool Several);
    static readonly Answer Unknown = default;

    /// <summary>A refresh that could not read a kind of object says so in its notes: then a missing name proves nothing.</summary>
    readonly bool _complete = index.Snapshot.Notes is not { Length: > 0 };
    readonly SchemaScope _databases = new(source, profileId, index.Snapshot.Database);

    static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    /// <summary>The object [s.]name reaches here: with no schema, the login's default schema's, then dbo's.</summary>
    public static SnapObject? Reach(SchemaIndex index, string? s, string name)
    {
        if (!index.ByName.TryGetValue(name, out var list)) return null;
        SnapObject? In(string schema) => list.FirstOrDefault(o => SchemaIndex.IsRowset(o) && !SchemaIndex.IsSystem(o) && Same(o.Schema, schema));
        return s != null ? In(s) : In(index.DefaultSchema) ?? In("dbo");
    }

    public Answer Find(SchemaObjectName n)
    {
        var name = n.BaseIdentifier?.Value ?? "";
        var s = n.SchemaIdentifier?.Value is { Length: > 0 } written ? written : null;
        if (n.ServerIdentifier != null || name.Length == 0 || name[0] is '#' or '@' || touched.Contains(name) || s != null && touched.Contains(s)) return Unknown;
        if (n.DatabaseIdentifier?.Value is { Length: > 0 } db && !Same(db, index.Snapshot.Database))
        {
            // Another database whose snapshot is here: its columns, never that it lacks a table.
            if (s == null || _databases.ForDatabase(db) is not { Snapshot.Status: SnapshotStatus.Fresh } far || Reach(far, s, name) is not { } there) return Unknown;
            return new Answer(null, Columns(far, there).Columns, false, false);
        }
        // A trigger's own tables, and what SQL Server ships in the database, which the snapshot leaves out.
        if (s == null && (Same(name, "inserted") || Same(name, "deleted")) || Shipped(name)) return Unknown;
        var all = index.ByName.TryGetValue(name, out var list) ? list : [];
        if (s != null)
        {
            if (Reach(index, s, name) is { } o) return Columns(index, o);
            return !_complete || source.SessionMayDiffer || all.Any(x => Same(x.Schema, s)) || !index.Snapshot.Objects.Any(x => Same(x.Schema, s)) ? Unknown : new Answer(null, null, Missing: true, false);
        }
        var users = all.Where(x => !SchemaIndex.IsSystem(x)).ToList();
        if (users.Count == 0) return !_complete || source.SessionMayDiffer ? Unknown : new Answer(null, null, Missing: true, false);
        var rowsets = users.Where(SchemaIndex.IsRowset).ToList();
        if (Reach(index, null, name) is not { } found || rowsets.Count < users.Count) return Unknown;
        if (rowsets.Count == 1) return Columns(index, found);
        // In several schemas: a module's own schema comes before the login's, so only what none of them has is missing.
        var union = new List<string>();
        foreach (var o in rowsets)
        {
            if (Columns(index, o).Columns is not { } columns) return Unknown;
            union.AddRange(columns);
        }
        return new Answer(null, union, false, Several: true);
    }

    /// <summary>
    /// The old catalog views every version still answers to, in sys and in dbo (sysobjects), replication's tables (MSreplication_options) and
    /// the diagrams'; in a system database anything may be the server's own (msdb's backupset and sysjobs).
    /// </summary>
    bool Shipped(string name) =>
        index.Snapshot.Database.ToLowerInvariant() is "master" or "msdb" or "model" or "tempdb" or "distribution"
        || name.StartsWith("sys", StringComparison.OrdinalIgnoreCase) || name.StartsWith("spt_", StringComparison.OrdinalIgnoreCase) || name.StartsWith("dt_", StringComparison.OrdinalIgnoreCase)
        || name.Length > 2 && name.StartsWith("MS", StringComparison.OrdinalIgnoreCase) && (char.IsAsciiLetterLower(name[2]) || name[2] == '_');

    static Answer Columns(SchemaIndex index, SnapObject o)
    {
        var t = index.Resolve(o);
        return t.Kind == ObjectKind.Synonym || t.Columns is not { Length: > 0 } columns ? Unknown : new Answer(t, [.. columns.Select(c => c.Name)], false, false);
    }

    /// <summary>A table-valued function's columns.</summary>
    public IReadOnlyList<string>? Function(SchemaObjectName n)
    {
        if (n.ServerIdentifier != null || n.DatabaseIdentifier != null || n.BaseIdentifier?.Value is not { } name || touched.Contains(name)) return null;
        var s = n.SchemaIdentifier?.Value ?? index.DefaultSchema;
        return index.ByName.TryGetValue(name, out var list) && list.FirstOrDefault(o => o.Kind == ObjectKind.Tvf && !SchemaIndex.IsSystem(o) && Same(o.Schema, s)) is { Columns: { Length: > 0 } columns } ? [.. columns.Select(c => c.Name)] : null;
    }
}
