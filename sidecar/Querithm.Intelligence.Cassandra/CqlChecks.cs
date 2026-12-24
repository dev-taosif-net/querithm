using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Checks;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.PgSql.Completion;

namespace Querithm.Intelligence.Cassandra;

/// <summary>
/// <c>lang.check</c> for CQL (plan §6): a table or column the cached schema does not have, a WHERE that leaves out part of the
/// partition key where nothing else can find the rows, an ORDER BY on a column the rows are not kept in order of, and a SET of
/// a key column. The names go through the rules every engine shares (<see cref="NameChecks"/>); what a key is for is CQL's own.
/// <para>
/// A warning is only given for what the snapshot proves. Nothing is said about a table the script itself makes or changes,
/// about a keyspace whose schema is not in memory, about a statement the server's lexer refuses or that runs into the next
/// one, and nothing about the key when it is not known, when the table belongs to the node itself (5.0 filters a virtual
/// table without being asked), or when an index, <c>token()</c> or <c>ALLOW FILTERING</c> may answer the question.
/// </para>
/// <para>
/// <see cref="ISchemaSource.SessionMayDiffer"/> does not count here: a CQL session has no temporary tables, search path or
/// block of code that could give it names of its own.
/// </para>
/// </summary>
internal static class CqlChecks
{
    /// <summary>The codes only CQL has, beside <see cref="CheckCodes"/>.</summary>
    public const string PartialPartitionKey = "partial-partition-key", OrderByColumn = "order-by-column", KeyColumnSet = "key-column-set";

    static readonly CheckResult NotReady = new() { Ready = false, Diagnostics = [] };

    public static CheckResult Check(CheckParams p, ISchemaSource source, CancellationToken ct)
    {
        using var cancel = Tier2Cancellation.Use(ct);
        try { return Run(p, source, ct); }
        catch (Exception e) when (e is not OperationCanceledException) { CqlCompletion.Report(e); return NotReady; }
    }

    /// <summary><see cref="Check"/> without its net, so a test sees what throws.</summary>
    internal static CheckResult Run(CheckParams p, ISchemaSource source, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (p.Database is not { Length: > 0 } database || source.Get(p.ProfileId, database) is not { Status: SnapshotStatus.Fresh } snapshot) return NotReady;
        var (from, to) = CheckWindow.Of(p.Text.Length, p.From, p.To);
        var errors = new List<CqlLexError>();
        var statements = Statements(CqlTokenizer.Tokenize(p.Text, errors), database, out var touched, out var qualifiers);

        // Another keyspace's schema is read only when it is in memory already.
        var schemas = new Dictionary<string, SchemaSnapshot?>(StringComparer.Ordinal) { [database] = snapshot };
        foreach (var other in qualifiers)
            if (!schemas.ContainsKey(other)) schemas[other] = source.Get(p.ProfileId, other) is { Status: SnapshotStatus.Fresh } there && there.Database == other ? there : null;

        var checks = new NameChecks(new CheckFacts
        {
            Text = p.Text, Snapshot = snapshot, Names = StringComparer.Ordinal, Labels = StringComparer.Ordinal, Quote = CqlKeywords.Name, GroupBy = GroupByRule.None,
            FindTable = (_, _) => null, Written = o => CqlKeywords.Name(o.Name), TableNames = () => CqlTables.Of(snapshot).Names,
        });
        // A kept answer holds for these schemas and these names only.
        var cache = CheckCache.For(p.DocId, snapshot, $"cql\0{string.Join('\0', touched.Order(StringComparer.Ordinal))}\0\0"
            + string.Join('\0', schemas.Where(s => s.Key != database).OrderBy(s => s.Key, StringComparer.Ordinal).Select(s => $"{s.Key}\0{(s.Value == null ? 0 : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(s.Value))}")));
        // The one statement that holds the cursor has no end yet.
        var typing = false;
        try
        {
            var error = 0;
            for (var k = 0; k < statements.Count && statements[k].Start < to && !checks.Full; k++)
            {
                Tier2Cancellation.Check(k);
                var s = statements[k];
                var next = k + 1 < statements.Count ? statements[k + 1].Start : p.Text.Length;
                while (error < errors.Count && errors[error].Offset < s.Start) error++;
                if (error < errors.Count && errors[error].Offset < next || errors.Count >= CqlTokenizer.MaxErrors && s.Start > errors[^1].Offset) continue;
                if (s.End <= from || s.End - s.Start > CheckWindow.MaxStatement || !IsChecked(s.Code)) continue;
                ct.ThrowIfCancellationRequested();
                checks.Statement(cache, s.Start, s.End, () =>
                {
                    // One statement the reader stumbles over is not checked; the others still are.
                    try { Statement(s, checks, p.Text, schemas, touched); }
                    catch (Exception e) when (e is not OperationCanceledException) { CqlCompletion.Report(e); }
                    return true;
                }, _ =>
                {
                    var here = p.Offset is { } at && at >= s.Start && at <= (s.Closed ? s.End : next == p.Text.Length ? next : next - 1);
                    typing |= here && !s.Closed;
                    return here;
                }, s.Keyspace);
            }
        }
        catch (OperationCanceledException)
        {
            cache.SavePartial();
            throw;
        }
        cache.Save();
        // `… WHERE sensor = 1` with the cursor behind it: the rest of the key may be what is typed next.
        var found = checks.Result();
        return new CheckResult { Ready = true, Diagnostics = typing ? [.. found.Where(d => d.AtCursor != true || d.Code != PartialPartitionKey)] : found, From = from, To = to };
    }

    // ------------------------------------------------------------------------------------------------ the script

    /// <summary>One statement of the script, a batch's included, and the keyspace a name without one is looked up in.</summary>
    /// <param name="Closed">Something ends it: its ';', the next statement or the batch.</param>
    readonly record struct Piece(IReadOnlyList<PgToken> Code, bool Closed, string Keyspace)
    {
        public int Start => Code[0].Offset;
        public int End => Code[^1].Offset + Code[^1].Length;
    }

    /// <param name="touched">Every name the script's own DDL mentions, also further down: a script is often run in parts, and again. A keyspace's too.</param>
    /// <param name="keyspaces">The keyspaces its statements may read from: those a USE or a qualified name gives.</param>
    static List<Piece> Statements(List<PgToken> tokens, string database, out HashSet<string> touched, out HashSet<string> keyspaces)
    {
        var pieces = new List<Piece>();
        touched = new HashSet<string>(StringComparer.Ordinal);
        keyspaces = new HashSet<string>(StringComparer.Ordinal);
        var keyspace = database;
        foreach (var part in CqlScript.Split(tokens))
        {
            var cut = CqlScript.Statements(part).SelectMany(CqlScript.AtLineStarts).ToList();
            for (var i = 0; i < cut.Count; i++)
            {
                var code = cut[i];
                pieces.Add(new Piece(code, part.Closed || i < cut.Count - 1, keyspace));
                if (code[0].Is("USE") && CqlStatement.Read(code).Object is { } used) keyspaces.Add(keyspace = used.Name.Name);
                else if (code[0].Is("CREATE") || code[0].Is("ALTER") || code[0].Is("DROP"))
                {
                    var made = CqlStatement.Read(code);
                    foreach (var name in new[] { made.Object?.Name, made.Table?.Name })
                        if (name is { } n) touched.Add(n.Name);
                }
                else
                    for (var k = 1; k + 1 < code.Count; k++)
                        if (code[k + 1].Text == "." && CqlKeywords.IsName(code[k]) && (code[k - 1].Is("FROM") || code[k - 1].Is("INTO") || code[k - 1].Is("UPDATE") || code[k - 1].Is("TRUNCATE") || code[k - 1].Is("TABLE")))
                            keyspaces.Add(CqlTokenizer.NameOf(code[k]));
            }
        }
        return pieces;
    }

    /// <summary>A statement about the rows of one table, with no other statement run into it.</summary>
    static bool IsChecked(IReadOnlyList<PgToken> code)
    {
        if (!(code[0].Is("SELECT") || code[0].Is("INSERT") || code[0].Is("UPDATE") || code[0].Is("DELETE") || code[0].Is("TRUNCATE"))) return false;
        for (var i = 1; i < code.Count; i++)
            if (CqlScript.StartsStatement(code[i])) return false;
        return true;
    }

    // ------------------------------------------------------------------------------------------------ one statement

    static void Statement(Piece piece, NameChecks checks, string text, Dictionary<string, SchemaSnapshot?> schemas, HashSet<string> touched)
    {
        var s = CqlStatement.Read(piece.Code);
        if (s.Table is not { } name) return;
        var code = s.Code;
        var keyspace = name.Keyspace?.Name ?? piece.Keyspace;
        // `FROM shop.`: the table is still to come.
        var at = 0;
        while (code[at].Offset != name.Name.Offset) at++;
        if (at + 1 < code.Count && code[at + 1].Text == ".") return;
        if (touched.Contains(name.Name.Name) || touched.Contains(keyspace) || schemas.GetValueOrDefault(keyspace) is not { } schema) return;
        var tables = CqlTables.Of(schema);
        if (tables.Find(keyspace, name.Name.Name) is not { } table)
        {
            // A refresh that could not read everything says so in its notes; and a keyspace with nothing in it was hardly read.
            if (tables.Names.Count > 0 && schema.Notes is not { Length: > 0 })
                checks.Check(new MissingTable(text[(name.Keyspace ?? name.Name).Offset..(name.Name.Offset + name.Name.Length)], name.Name.Name, Span(name.Name), schema, () => tables.Names));
            return;
        }
        if (table.Columns is not { Length: > 0 } columns) return;

        var source = new CheckSource { Label = table.Name, LabelText = CqlKeywords.Name(table.Name), TableName = table.Name, Table = table, Columns = columns.Select(c => c.Name).ToHashSet(StringComparer.Ordinal) };
        var braces = InBraces(code);
        checks.Check(new CheckQuery
        {
            Scope = new CheckScope { Sources = [source] }, Targets = [source], Writes = s.Verb != "SELECT",
            Refs =
            [
                .. s.Columns.Select(c => new CheckRef
                {
                    Parts = [c.Name.Name], Spans = [Span(c.Name)], Target = c.Clause is CqlClause.InsertColumns or CqlClause.Set,
                    // {street: 'x', city: 'y'}: a field of a user type, not a column.
                    Doubtful = braces.Any(b => b.From < c.Name.Offset && c.Name.Offset < b.To),
                    Clause = c.Clause switch
                    {
                        CqlClause.Where => CheckClause.Where, CqlClause.GroupBy => CheckClause.GroupBy, CqlClause.OrderBy => CheckClause.OrderBy, CqlClause.Set => CheckClause.Set,
                        CqlClause.InsertColumns => CheckClause.Insert, CqlClause.Selection => CheckClause.Select, _ => CheckClause.Other,
                    },
                }),
            ],
        });

        var key = CqlKey.Of(table);
        SnapColumn? Column(CqlName n) => columns.FirstOrDefault(c => c.Name == n.Name);
        foreach (var c in s.Columns)
            if (c.Clause == CqlClause.Set && Column(c.Name) is { Pk: true })
                checks.Say(KeyColumnSet, Span(c.Name), $"{CqlKeywords.Name(c.Name.Name)} is part of the primary key of {source.LabelText}, which no UPDATE can change.");
        if (!key.Known || table.Note == CqlTables.VirtualNote || CqlTables.IsVirtualKeyspace(keyspace)) return;
        Order(s, checks, key, source.LabelText, Column);
        Filter(s, checks, key, source, Column);
    }

    /// <summary>The rows of a partition are kept in the order of its clustering columns; no other order can be asked for.</summary>
    static void Order(CqlStatement s, NameChecks checks, CqlKey key, string table, Func<CqlName, SnapColumn?> column)
    {
        foreach (var c in s.Columns)
        {
            if (c.Clause != CqlClause.OrderBy || column(c.Name) is not { } of || of.KeyRole == KeyRole.Clustering) continue;
            // ORDER BY embedding ANN OF [ … ] (5.0), and whatever else an index may order by one day.
            if (key.Indexed.Contains(of.Name) || CqlKey.TypeWord(of.Type) == "vector") continue;
            checks.Say(OrderByColumn, Span(c.Name), key.Clustering.Count > 0
                ? $"ORDER BY takes the clustering columns of {table}, which its rows are kept in order of: {string.Join(", ", key.Clustering.Select(k => CqlKeywords.Name(k.Name)))}."
                : $"ORDER BY takes clustering columns, and {table} has none.");
        }
    }

    /// <summary>Without its whole partition key a row can only be looked for in every partition, which the server refuses unless it is told to.</summary>
    static void Filter(CqlStatement s, NameChecks checks, CqlKey key, CheckSource table, Func<CqlName, SnapColumn?> column)
    {
        var where = s.Clauses.FirstOrDefault(c => c.Clause == CqlClause.Where);
        if (where.Clause != CqlClause.Where || s.Clauses.Any(c => c.Clause == CqlClause.Filtering)) return;
        var select = s.Verb == "SELECT";
        if (select && key.HasIndex) return;
        var named = s.Columns.Where(c => c.Clause == CqlClause.Where).ToList();
        // A name the table does not have may be the key column, misspelt: that is said already.
        if (named.Count == 0 || named.Any(c => column(c.Name) == null)) return;
        // Half a condition, BETWEEN (two of them), token(…): what it finds is not known here.
        foreach (var r in CqlStatement.Relations(s.Code, where.From + 1, where.To))
            if (r.Operator == null || r.Token || r.OperatorAt == r.To - 1) return;
        var missing = key.Partition.Where(k => !named.Exists(c => c.Name.Name == k.Name)).Select(k => CqlKeywords.Name(k.Name)).ToList();
        if (missing.Count == 0) return;
        var word = s.Code[where.From];
        checks.Say(PartialPartitionKey, (word.Offset, word.Offset + word.Length), select
            ? $"This WHERE leaves out {string.Join(" and ", missing)} of the partition key of {table.LabelText}, and the table has no index. The server refuses it, because it would have to read every partition."
            : $"{(s.Verb == "UPDATE" ? "An UPDATE" : "A DELETE")} needs the whole partition key of {table.LabelText}: {string.Join(" and ", missing)} is missing.");
    }

    static (int Start, int End) Span(CqlName n) => (n.Offset, n.Offset + n.Length);

    /// <summary>The offsets each outermost <c>{ … }</c> covers.</summary>
    static List<(int From, int To)> InBraces(IReadOnlyList<PgToken> code)
    {
        var found = new List<(int, int)>();
        var (depth, from) = (0, 0);
        foreach (var t in code)
        {
            if (t.Kind != PgTokenKind.Punct) continue;
            if (t.Text == "{" && depth++ == 0) from = t.Offset;
            else if (t.Text == "}" && depth > 0 && --depth == 0) found.Add((from, t.Offset));
        }
        if (depth > 0) found.Add((from, int.MaxValue));
        return found;
    }
}
