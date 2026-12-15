using Microsoft.SqlServer.TransactSql.ScriptDom;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Intelligence.TSql;

/// <summary>
/// References to a schema object or column on the ScriptDom AST: table references, column references
/// with their aliases resolved per query scope, procedure and function calls, user types, sequences and module headers.
/// Strings and comments are never matched. An unqualified column is exact only when one table in scope has it.
/// </summary>
public sealed partial class TSqlReferenceFinder : IReferenceFinder
{
    static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;

    /// <summary>One parser per thread: building a parser costs more than parsing a small module.</summary>
    static readonly ThreadLocal<TSqlParser> Parsers = new(TSqlParsing.NewParser);

    static TSqlFragment? Parse(string text, out bool failed)
    {
        var fragment = TSqlParsing.ParseText(Parsers.Value!, text, out var errors);
        failed = errors.Count > 0;
        return fragment;
    }

    /// <summary>Parses and walks on a deep stack (<see cref="DeepStack"/>): a long chain in a module must not end the process.</summary>
    /// <remarks>A large text's chunks parse on their own deep stacks, so that path runs outside one (as the diagnostics do).</remarks>
    public RefScan Find(string text, RefTarget target, RefContext ctx)
    {
        if (text.Length >= ChunkedDiagnostics.MinLength && !(target.Column != null && DefinesTrigger(text)) && FindChunked(text, target, ctx) is { } chunked) return chunked;
        return DeepStack.Run(() => FindWhole(text, target, ctx));
    }

    static RefScan FindWhole(string text, RefTarget target, RefContext ctx)
    {
        ctx.Cancel.ThrowIfCancellationRequested();
        var fragment = Parse(text, out var failed);
        if (fragment == null) return new RefScan([], false, true);
        var v = new Finder(target, ctx);
        fragment.Accept(v);
        return new RefScan(v.Hits.Values.OrderBy(h => h.Offset).ToList(), v.Dynamic, failed);
    }

    /// <summary>
    /// CREATE / ALTER TRIGGER in the text, from its tokens. A column then cannot be found per chunk: the inserted /
    /// deleted pseudo-tables and UPDATE(col) refer to the trigger's table, which only the chunk holding the header names.
    /// </summary>
    static bool DefinesTrigger(string text)
    {
        if (!RefText.ContainsWord(text, "trigger", 0, text.Length)) return false;
        // Text too deep to lex is not cut into chunks: the whole-text parse then refuses it.
        if (TSqlParsing.Lex(Parsers.Value!, text, out _) is not { } tokens) return true;
        TSqlTokenType? last = null;
        foreach (var t in tokens)
        {
            if (t.TokenType is TSqlTokenType.WhiteSpace or TSqlTokenType.SingleLineComment or TSqlTokenType.MultilineComment) continue;
            if (t.TokenType == TSqlTokenType.Trigger && last is TSqlTokenType.Create or TSqlTokenType.Alter) return true;
            last = t.TokenType;
        }
        return false;
    }

    /// <summary>
    /// A large text (a 12k-line procedure costs 200–400 ms to parse whole) is cut at statement boundaries like the
    /// diagnostics do; only the chunks that mention the name — or might build dynamic SQL — are parsed, in parallel.
    /// </summary>
    static RefScan? FindChunked(string text, RefTarget target, RefContext ctx)
    {
        var chunks = ChunkedDiagnostics.Split(text);
        if (chunks.Count < 2) return null;
        var needle = target.Column ?? target.Name;
        var hits = new System.Collections.Concurrent.ConcurrentBag<RefHit>();
        var dynamic = 0;
        var failed = 0;
        // Each chunk runs on a thread-pool thread: parse and walk it on a deep stack too (about 130 µs a chunk, 2026-11-25),
        // but only a chunk that can hold a hit — the word check needs no deep stack, and skips the thread start (~90 µs).
        try
        {
            Parallel.ForEach(chunks, new ParallelOptions { MaxDegreeOfParallelism = Environment.ProcessorCount, CancellationToken = ctx.Cancel }, c =>
            {
                var length = c.End - c.Start;
                // Chunks end at statement boundaries, so a column of the target table is only in a chunk that names the table.
                var named = RefText.ContainsWord(text, needle, c.Start, length) && (target.Column == null || RefText.ContainsWord(text, target.Name, c.Start, length));
                if (!named && !RefText.ContainsWord(text, "exec", c.Start, length) && !RefText.ContainsWord(text, "execute", c.Start, length)) return;
                DeepStack.Run(() => FindInChunk(c, length));
            });
        }
        catch (AggregateException e) when (e.InnerExceptions.All(x => x is OperationCanceledException))
        {
            throw new OperationCanceledException(e.InnerExceptions[0].Message, e, ctx.Cancel);
        }
        return new RefScan(hits.OrderBy(h => h.Offset).ToList(), dynamic == 1, failed == 1);

        void FindInChunk(ChunkedDiagnostics.Chunk c, int length)
        {
            var wrapped = ChunkedDiagnostics.Wrap(text, c);
            var prefix = 6 * c.StartDepth;
            var fragment = Parse(wrapped, out var f);
            if (f) Interlocked.Exchange(ref failed, 1);
            if (fragment == null) return;
            var v = new Finder(target, ctx);
            fragment.Accept(v);
            if (v.Dynamic) Interlocked.Exchange(ref dynamic, 1);
            foreach (var h in v.Hits.Values)
                if (h.Offset >= prefix && h.Offset - prefix + h.Length <= length) hits.Add(h with { Offset = c.Start + h.Offset - prefix });
        }
    }

    public RefTarget? TargetAt(string text, int offset, RefContext ctx) => DeepStack.Run(() =>
    {
        var fragment = Parse(text, out _);
        if (fragment == null) return null;
        var v = new Locator(offset, ctx);
        fragment.Accept(v);
        return v.Found;
    });

    public IReadOnlyList<(int Offset, int Length)>? LocalOccurrences(string text, int offset) => DeepStack.Run(() =>
    {
        var fragment = Parse(text, out _);
        if (fragment == null) return null;
        var v = new Locals(offset);
        fragment.Accept(v);
        return v.Result();
    });

    static bool Regular(string s) => s.Length > 0 && (char.IsAsciiLetter(s[0]) || s[0] == '_') && s.All(ch => char.IsAsciiLetterOrDigit(ch) || ch == '_');

    /// <summary>
    /// A regular name that ScriptDom's lexer reads as one plain identifier. A reserved keyword (USER, ORDER, SELECT …)
    /// comes back as its own token type and needs brackets (L9); an unreserved one (NAME, PASSWORD) stays an identifier.
    /// </summary>
    static bool Bare(string s)
    {
        if (!Regular(s)) return false;
        var tokens = Parsers.Value!.GetTokenStream(new StringReader(s), out var errors);
        return errors.Count == 0 && tokens.Count(t => t.TokenType != TSqlTokenType.EndOfFile) == 1 && tokens[0].TokenType == TSqlTokenType.Identifier;
    }

    public string Rename(string original, string newName)
    {
        if (original.StartsWith('[')) return "[" + newName.Replace("]", "]]") + "]";
        if (original.StartsWith('"')) return "\"" + newName.Replace("\"", "\"\"") + "\"";
        return Bare(newName) ? newName : "[" + newName.Replace("]", "]]") + "]";
    }

    public bool ServerTracked(string definition, ObjectKind kind) => false;

    static bool Covers(TSqlFragment f, int offset) => f.StartOffset <= offset && offset <= f.StartOffset + f.FragmentLength;

    // ---------------------------------------------------------------------------------------------- scopes

    /// <summary>
    /// A table in a query's FROM (or a DML target): the alias it goes by, and the real table when it is one.
    /// <paramref name="Derived"/>: the derived table's query, whose output columns a column rename follows (OPEN-ITEMS 2026-12-07).
    /// </summary>
    sealed record ScopeTable(string? Alias, string? Schema, string? Name, Identifier? NameId, bool Unknown, QueryDerivedTable? Derived = null);

    /// <summary>
    /// One query's tables, with its alias and name lookups built on first use when it holds many (OPEN-ITEMS 2026-12-08: a
    /// qualifier was looked up by a walk over every table, so a long JOIN chain whose ON clauses name them went quadratic).
    /// </summary>
    sealed class QueryScope(List<ScopeTable> tables)
    {
        const int Indexed = 16;
        public readonly List<ScopeTable> Tables = tables;
        Dictionary<string, ScopeTable>? _byAlias;
        Dictionary<string, ScopeTable>? _byName;

        /// <summary>The first table with this alias, else the first unaliased table with this name (as a walk in order finds them).</summary>
        public ScopeTable? Find(string q)
        {
            if (Tables.Count < Indexed)
                return Tables.FirstOrDefault(t => t.Alias != null && Names.Equals(t.Alias, q))
                       ?? Tables.FirstOrDefault(t => t.Alias == null && t.Name != null && Names.Equals(t.Name, q));
            if (_byAlias == null)
            {
                _byAlias = new(Names);
                _byName = new(Names);
                foreach (var t in Tables)
                {
                    if (t.Alias != null) _byAlias.TryAdd(t.Alias, t);
                    else if (t.Name != null) _byName.TryAdd(t.Name, t);
                }
            }
            return _byAlias.GetValueOrDefault(q) ?? _byName!.GetValueOrDefault(q);
        }
    }

    /// <summary>Shared walk: query scopes (FROM, DML targets) pushed before their children are visited; CTE names per statement.</summary>
    abstract class ScopedVisitor(RefContext ctx) : TSqlFragmentVisitor
    {
        protected readonly RefContext Ctx = ctx;
        protected readonly List<QueryScope> Scopes = [];
        int _visited;

        /// <summary>The request's token, checked every few thousand nodes of the walk.</summary>
        public override void Visit(TSqlFragment node)
        {
            if ((++_visited & 4095) == 0) Ctx.Cancel.ThrowIfCancellationRequested();
            base.Visit(node);
        }
        protected readonly HashSet<string> Ctes = new(Names);
        /// <summary>Inside a DML trigger: its table, which the inserted / deleted pseudo-tables stand for.</summary>
        protected (string Schema, string Name)? TriggerTable;

        public override void Visit(TriggerStatementBody node)
        {
            if (node.TriggerObject is { TriggerScope: TriggerScope.Normal, Name.BaseIdentifier.Value: { } table } t)
                TriggerTable = (SchemaOf(t.Name).Schema, table);
            base.Visit(node);
        }

        protected (string Schema, bool Qualified) SchemaOf(SchemaObjectName n)
        {
            if (n.SchemaIdentifier is { } s) return (s.Value, true);
            var name = n.BaseIdentifier?.Value ?? "";
            var schemas = Ctx.SchemasOf(name);
            if (schemas.Contains(Ctx.DefaultSchema, Names)) return (Ctx.DefaultSchema, false);
            if (schemas.Contains("dbo", Names)) return ("dbo", false);
            return (schemas.Count == 1 ? schemas.First() : Ctx.DefaultSchema, false);
        }

        ScopeTable Table(NamedTableReference n)
        {
            var o = n.SchemaObject;
            var name = o.BaseIdentifier?.Value;
            if (TriggerTable is { } tt && name != null && o.SchemaIdentifier == null && (Names.Equals(name, "inserted") || Names.Equals(name, "deleted")))
                return new ScopeTable(n.Alias?.Value ?? name, tt.Schema, tt.Name, null, false);
            if (name == null || o.DatabaseIdentifier != null || name.StartsWith('#') || (o.SchemaIdentifier == null && Ctes.Contains(name)))
                return new ScopeTable(n.Alias?.Value ?? name, null, null, null, true);
            var (schema, _) = SchemaOf(o);
            return new ScopeTable(n.Alias?.Value, schema, name, o.BaseIdentifier, false);
        }

        /// <summary>
        /// The tables of a FROM item, in order, into <paramref name="into"/>: iterative (OPEN-ITEMS 2026-12-08: nested Concats
        /// over a left-deep JOIN chain cost a step per level for every table, 50,000 JOINs took 16 s).
        /// </summary>
        protected List<ScopeTable> Collect(TableReference? root, List<ScopeTable>? into = null)
        {
            into ??= [];
            var stack = new Stack<TableReference?>();
            stack.Push(root);
            while (stack.Count > 0)
            {
                switch (stack.Pop())
                {
                    case NamedTableReference n: into.Add(Table(n)); break;
                    case JoinTableReference j:
                        stack.Push(j.SecondTableReference);
                        stack.Push(j.FirstTableReference);
                        break;
                    case JoinParenthesisTableReference p: stack.Push(p.Join); break;
                    case QueryDerivedTable d: into.Add(new ScopeTable(d.Alias?.Value, null, null, null, true, d)); break;
                    case TableReferenceWithAlias a: into.Add(new ScopeTable(a.Alias?.Value, null, null, null, true)); break;
                }
            }
            return into;
        }

        /// <summary>The tables of a FROM clause's items, in order.</summary>
        protected List<ScopeTable> Collect(IList<TableReference>? items, List<ScopeTable>? into = null)
        {
            into ??= [];
            foreach (var t in items ?? []) Collect(t, into);
            return into;
        }

        protected void Push(List<ScopeTable> tables) => Scopes.Add(new QueryScope(tables));
        protected void Pop() => Scopes.RemoveAt(Scopes.Count - 1);

        /// <summary>CTE names hold for one statement; ScriptDom visits the query before its WITH clause, so they are taken here.</summary>
        public override void Visit(TSqlStatement node)
        {
            if (Scopes.Count == 0) Ctes.Clear();
            if (node is StatementWithCtesAndXmlNamespaces { WithCtesAndXmlNamespaces: { } with })
                foreach (var c in with.CommonTableExpressions) Ctes.Add(c.ExpressionName.Value);
            base.Visit(node);
        }

        public override void ExplicitVisit(QuerySpecification node)
        {
            Push(Collect(node.FromClause?.TableReferences));
            base.ExplicitVisit(node);
            Pop();
        }

        public override void ExplicitVisit(UpdateSpecification node)
        {
            Push(Collect(node.FromClause?.TableReferences, Collect(node.Target)));
            base.ExplicitVisit(node);
            Pop();
        }

        public override void ExplicitVisit(DeleteSpecification node)
        {
            Push(Collect(node.FromClause?.TableReferences, Collect(node.Target)));
            base.ExplicitVisit(node);
            Pop();
        }

        public override void ExplicitVisit(MergeSpecification node)
        {
            // The MERGE target's alias hangs off the merge itself, not off the table reference.
            var target = Collect(node.Target).Select(t => node.TableAlias != null ? t with { Alias = node.TableAlias.Value } : t).ToList();
            Push(Collect(node.TableReference, target));
            base.ExplicitVisit(node);
            Pop();
        }

        /// <summary>The insert's column list belongs to its target only; its SELECT has scopes of its own.</summary>
        public override void ExplicitVisit(InsertSpecification node)
        {
            node.Target?.Accept(this);
            Push(Collect(node.Target));
            foreach (var c in node.Columns) c.Accept(this);
            Pop();
            node.InsertSource?.Accept(this);
            node.OutputClause?.Accept(this);
            node.OutputIntoClause?.Accept(this);
        }

        /// <summary>The table an identifier qualifier names in scope (alias first, then an unaliased table's own name).</summary>
        protected ScopeTable? Qualifier(string q)
        {
            for (var i = Scopes.Count - 1; i >= 0; i--)
                if (Scopes[i].Find(q) is { } found) return found;
            return null;
        }

        /// <summary>
        /// The tables that may own an unqualified column: the innermost scope with a candidate decides. Unknown tables
        /// (derived, temp, CTE) may have any column, so they make the answer ambiguous.
        /// </summary>
        protected List<ScopeTable>? Owners(string column)
        {
            for (var i = Scopes.Count - 1; i >= 0; i--)
            {
                var owners = Scopes[i].Tables.Where(t => t.Unknown || (t.Schema != null && (Ctx.Columns(t.Schema, t.Name!)?.Contains(column, Names) ?? true))).ToList();
                if (owners.Count > 0) return owners;
            }
            return null;
        }
    }

    // ---------------------------------------------------------------------------------------------- find

    sealed class Finder(RefTarget target, RefContext ctx) : ScopedVisitor(ctx)
    {
        public readonly Dictionary<int, RefHit> Hits = [];
        public bool Dynamic;

        void Hit(Identifier? id, RefConfidence c, string? reason = null, bool definition = false)
        {
            if (id == null) return;
            if (c == RefConfidence.Possible && reason == null) reason = "through a derived table: more than one table may have the column";
            Hits.TryAdd(id.StartOffset, new RefHit(id.StartOffset, id.FragmentLength, c, reason, definition));
        }

        bool IsObject => target.Kind is not RefKind.Column;

        /// <summary>A schema-object name that may be the target: exact when qualified (or resolving) to its schema.</summary>
        void Name(SchemaObjectName? n, bool definition = false)
        {
            if (n?.BaseIdentifier == null || !IsObject || n.DatabaseIdentifier != null && n.ServerIdentifier != null) return;
            if (!Names.Equals(n.BaseIdentifier.Value, target.Name)) return;
            var (schema, qualified) = SchemaOf(n);
            if (!Names.Equals(schema, target.Schema)) return;
            if (!qualified && Ctx.SchemasOf(target.Name).Count > 1)
                Hit(n.BaseIdentifier, RefConfidence.Possible, $"unqualified: resolves to {schema}.{target.Name} only for callers whose default schema has no {target.Name}", definition);
            else Hit(n.BaseIdentifier, RefConfidence.Exact, null, definition);
        }

        public override void ExplicitVisit(NamedTableReference node)
        {
            if (target.Kind is RefKind.Table or RefKind.View && !(node.SchemaObject.SchemaIdentifier == null && Ctes.Contains(node.SchemaObject.BaseIdentifier?.Value ?? "")))
                Name(node.SchemaObject);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(SchemaObjectFunctionTableReference node)
        {
            if (target.Kind == RefKind.Function) Name(node.SchemaObject);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(ExecutableProcedureReference node)
        {
            var name = node.ProcedureReference?.ProcedureReference?.Name;
            if (target.Kind == RefKind.Procedure) Name(name);
            if (name?.BaseIdentifier?.Value is { } n && Names.Equals(n, "sp_executesql")) Dynamic = true;
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(ExecutableStringList node)
        {
            Dynamic = true;
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(FunctionCall node)
        {
            if (target.Kind == RefKind.Function && node.CallTarget is MultiPartIdentifierCallTarget { MultiPartIdentifier.Identifiers: { Count: > 0 } ids } &&
                Names.Equals(node.FunctionName.Value, target.Name) && Names.Equals(ids[^1].Value, target.Schema))
                Hit(node.FunctionName, RefConfidence.Exact);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(UserDataTypeReference node)
        {
            if (target.Kind == RefKind.Type) Name(node.Name);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(NextValueForExpression node)
        {
            if (target.Kind == RefKind.Sequence) Name(node.SequenceName);
            base.ExplicitVisit(node);
        }

        public override void Visit(ProcedureStatementBody node)
        {
            if (target.Kind == RefKind.Procedure) Name(node.ProcedureReference?.Name, definition: true);
            base.Visit(node);
        }

        public override void Visit(FunctionStatementBody node)
        {
            if (target.Kind == RefKind.Function) Name(node.Name, definition: true);
            base.Visit(node);
        }

        public override void Visit(ViewStatementBody node)
        {
            if (target.Kind is RefKind.View or RefKind.Table) Name(node.SchemaObjectName, definition: true);
            base.Visit(node);
        }

        /// <summary>CREATE TRIGGER … ON table: the table (or view) the trigger is on.</summary>
        public override void Visit(TriggerStatementBody node)
        {
            base.Visit(node);
            if (target.Kind is RefKind.View or RefKind.Table && node.TriggerObject?.TriggerScope == TriggerScope.Normal) Name(node.TriggerObject.Name);
        }

        /// <summary>IF UPDATE(col) inside a trigger names a column of the trigger's table.</summary>
        public override void ExplicitVisit(UpdateCall node)
        {
            if (target.Kind == RefKind.Column && TriggerTable is { } tt && Names.Equals(node.Identifier?.Value, target.Column) &&
                Names.Equals(tt.Schema, target.Schema) && Names.Equals(tt.Name, target.Name))
                Hit(node.Identifier, RefConfidence.Exact);
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(ColumnReferenceExpression node)
        {
            var ids = node.MultiPartIdentifier?.Identifiers;
            if (ids is { Count: > 0 })
            {
                if (target.Kind == RefKind.Column) Column(ids);
                else if (target.Kind is RefKind.Table or RefKind.View && ids.Count >= 2) TableQualifier(ids);
            }
            base.ExplicitVisit(node);
        }

        bool IsTarget(ScopeTable t) => !t.Unknown && Names.Equals(t.Schema, target.Schema) && Names.Equals(t.Name, target.Name);

        void Column(IList<Identifier> ids)
        {
            var col = ids[^1];
            if (!Names.Equals(col.Value, target.Column)) return;
            if (ids.Count == 1)
            {
                var owners = Owners(col.Value);
                if (owners == null) return;
                // A derived table whose output column is the target's (its unaliased item): d's Total is the table's.
                if (owners is [{ Derived: { } only }] && FromTarget(only, col.Value, 0) is { } through)
                {
                    Hit(col, through);
                    return;
                }
                if (!owners.Any(IsTarget)) return;
                if (owners.Count == 1) Hit(col, RefConfidence.Exact);
                else Hit(col, RefConfidence.Possible, $"{owners.Count} tables in scope may have a column {col.Value}");
                return;
            }
            if (ids.Count == 2)
            {
                if (Qualifier(ids[0].Value) is { } t)
                {
                    if (IsTarget(t)) Hit(col, RefConfidence.Exact);
                    else if (t.Derived is { } d && FromTarget(d, col.Value, 0) is { } c) Hit(col, c);
                }
                return;
            }
            // schema.table.column (or db.schema.table.column in the current database)
            if (Names.Equals(ids[^2].Value, target.Name) && Names.Equals(ids[^3].Value, target.Schema)) Hit(col, RefConfidence.Exact);
        }

        /// <summary>
        /// Whether the derived table's output column <paramref name="column"/> is the target column: the item of its first
        /// branch's select list named so is the target's column with no alias (a rename then renames that output too, so
        /// a reader of <c>d.column</c> must change with it; OPEN-ITEMS 2026-12-07, as the MySQL finder does). Null when it is
        /// not, or the table names its columns itself (<c>AS d (x, y)</c>); nested derived tables are followed a few levels.
        /// </summary>
        RefConfidence? FromTarget(QueryDerivedTable d, string column, int depth)
        {
            if (depth > 8 || d.Columns.Count > 0) return null;
            var first = d.QueryExpression;
            while (first is BinaryQueryExpression b) first = b.FirstQueryExpression;
            while (first is QueryParenthesisExpression p) first = p.QueryExpression;
            while (first is BinaryQueryExpression b2) first = b2.FirstQueryExpression;
            if (first is not QuerySpecification q) return null;
            ColumnReferenceExpression? item = null;
            foreach (var e in q.SelectElements)
                if (e is SelectScalarExpression { ColumnName: null, Expression: ColumnReferenceExpression { MultiPartIdentifier.Identifiers: { Count: > 0 } ids } r }
                    && Names.Equals(ids[^1].Value, column))
                {
                    item = r;
                    break;
                }
            if (item == null) return null;
            var parts = item.MultiPartIdentifier.Identifiers;
            var tables = Collect(q.FromClause?.TableReferences);
            if (parts.Count >= 3) return Names.Equals(parts[^2].Value, target.Name) && Names.Equals(parts[^3].Value, target.Schema) ? RefConfidence.Exact : null;
            if (parts.Count == 2)
            {
                var owner = tables.FirstOrDefault(t => t.Alias != null && Names.Equals(t.Alias, parts[0].Value))
                            ?? tables.FirstOrDefault(t => t.Alias == null && t.Name != null && Names.Equals(t.Name, parts[0].Value));
                return owner == null ? null : IsTarget(owner) ? RefConfidence.Exact : owner.Derived is { } inner ? FromTarget(inner, column, depth + 1) : null;
            }
            var owners = tables.Where(t => t.Unknown || (t.Schema != null && (Ctx.Columns(t.Schema, t.Name!)?.Contains(column, Names) ?? true))).ToList();
            if (owners is [{ Derived: { } nested }]) return FromTarget(nested, column, depth + 1);
            if (!owners.Any(IsTarget)) return null;
            return owners.Count == 1 ? RefConfidence.Exact : RefConfidence.Possible;
        }

        void TableQualifier(IList<Identifier> ids)
        {
            var table = ids[^2];
            if (!Names.Equals(table.Value, target.Name)) return;
            if (ids.Count >= 3)
            {
                if (Names.Equals(ids[^3].Value, target.Schema)) Hit(table, RefConfidence.Exact);
                return;
            }
            if (Qualifier(table.Value) is { Alias: null } t && IsTarget(t)) Hit(table, RefConfidence.Exact);
        }
    }

    // ---------------------------------------------------------------------------------------------- target at cursor

    sealed class Locator(int offset, RefContext ctx) : ScopedVisitor(ctx)
    {
        public RefTarget? Found;

        RefTarget? Object(SchemaObjectName n, RefKind kind)
        {
            var (schema, _) = SchemaOf(n);
            return new RefTarget(kind, schema, n.BaseIdentifier.Value);
        }

        void Take(RefTarget? t) => Found ??= t;

        public override void ExplicitVisit(NamedTableReference node)
        {
            var o = node.SchemaObject;
            if (o.BaseIdentifier != null && Covers(o.BaseIdentifier, offset) && o.DatabaseIdentifier == null &&
                !(o.SchemaIdentifier == null && Ctes.Contains(o.BaseIdentifier.Value)) && !o.BaseIdentifier.Value.StartsWith('#'))
                Take(Object(o, RefKind.Table));
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(ExecutableProcedureReference node)
        {
            if (node.ProcedureReference?.ProcedureReference?.Name is { BaseIdentifier: { } b } n && Covers(b, offset)) Take(Object(n, RefKind.Procedure));
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(FunctionCall node)
        {
            if (node.CallTarget is MultiPartIdentifierCallTarget { MultiPartIdentifier.Identifiers: { Count: > 0 } ids } && Covers(node.FunctionName, offset))
                Take(new RefTarget(RefKind.Function, ids[^1].Value, node.FunctionName.Value));
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(SchemaObjectFunctionTableReference node)
        {
            if (node.SchemaObject.BaseIdentifier is { } b && Covers(b, offset)) Take(Object(node.SchemaObject, RefKind.Function));
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(UserDataTypeReference node)
        {
            if (node.Name.BaseIdentifier is { } b && Covers(b, offset)) Take(Object(node.Name, RefKind.Type));
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(ColumnReferenceExpression node)
        {
            var ids = node.MultiPartIdentifier?.Identifiers;
            if (ids is { Count: > 0 } && Found == null)
            {
                var col = ids[^1];
                if (Covers(col, offset))
                {
                    ScopeTable? owner = null;
                    if (ids.Count == 1) owner = Owners(col.Value) is [{ Unknown: false } only] ? only : null;
                    else if (ids.Count == 2) owner = Qualifier(ids[0].Value);
                    else owner = new ScopeTable(null, ids[^3].Value, ids[^2].Value, null, false);
                    if (owner is { Unknown: false, Schema: { } s, Name: { } t }) Take(new RefTarget(RefKind.Column, s, t, col.Value));
                }
                else if (ids.Count >= 2 && Covers(ids[^2], offset))
                {
                    var q = ids.Count >= 3 ? new ScopeTable(null, ids[^3].Value, ids[^2].Value, null, false) : Qualifier(ids[^2].Value);
                    if (q is { Unknown: false, Schema: { } s, Name: { } t } && (ids.Count >= 3 || q.Alias == null)) Take(new RefTarget(RefKind.Table, s, t));
                }
            }
            base.ExplicitVisit(node);
        }

        public override void Visit(ProcedureStatementBody node)
        {
            if (node.ProcedureReference?.Name is { BaseIdentifier: { } b } n && Covers(b, offset)) Take(Object(n, RefKind.Procedure));
            base.Visit(node);
        }

        public override void Visit(ViewStatementBody node)
        {
            if (node.SchemaObjectName?.BaseIdentifier is { } b && Covers(b, offset)) Take(Object(node.SchemaObjectName, RefKind.View));
            base.Visit(node);
        }

        public override void Visit(FunctionStatementBody node)
        {
            if (node.Name?.BaseIdentifier is { } b && Covers(b, offset)) Take(Object(node.Name, RefKind.Function));
            base.Visit(node);
        }
    }

    // ---------------------------------------------------------------------------------------------- local symbols

    /// <summary>Variables and parameters (per batch), CTE names (per statement) and table aliases (per query).</summary>
    sealed class Locals(int offset) : TSqlFragmentVisitor
    {
        readonly List<(string Name, int Offset, int Length, TSqlBatch? Batch)> _variables = [];
        readonly List<(string Name, Identifier Id, TSqlStatement Statement)> _cteNames = [];
        readonly List<(string Name, Identifier Id, TSqlStatement Statement)> _cteUses = [];
        readonly List<(string Name, Identifier Id, QuerySpecification Query)> _aliases = [];
        readonly List<(string Name, Identifier Id, QuerySpecification? Query, TSqlStatement Statement)> _qualifiers = [];
        TSqlBatch? _batch;
        TSqlStatement? _statement;
        readonly Stack<QuerySpecification> _queries = new();

        public override void ExplicitVisit(TSqlBatch node) { _batch = node; base.ExplicitVisit(node); }

        public override void Visit(TSqlStatement node)
        {
            if (_queries.Count == 0) _statement = node;
            base.Visit(node);
        }

        public override void ExplicitVisit(VariableReference node) { _variables.Add((node.Name, node.StartOffset, node.FragmentLength, _batch)); base.ExplicitVisit(node); }
        public override void ExplicitVisit(DeclareVariableElement node) { _variables.Add((node.VariableName.Value, node.VariableName.StartOffset, node.VariableName.FragmentLength, _batch)); base.ExplicitVisit(node); }
        public override void ExplicitVisit(ProcedureParameter node) { _variables.Add((node.VariableName.Value, node.VariableName.StartOffset, node.VariableName.FragmentLength, _batch)); base.ExplicitVisit(node); }

        public override void ExplicitVisit(CommonTableExpression node)
        {
            if (_statement != null) _cteNames.Add((node.ExpressionName.Value, node.ExpressionName, _statement));
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(NamedTableReference node)
        {
            var o = node.SchemaObject;
            if (o.SchemaIdentifier == null && o.BaseIdentifier != null && _statement != null) _cteUses.Add((o.BaseIdentifier.Value, o.BaseIdentifier, _statement));
            if (node.Alias != null && _queries.Count > 0) _aliases.Add((node.Alias.Value, node.Alias, _queries.Peek()));
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(QueryDerivedTable node)
        {
            if (node.Alias != null && _queries.Count > 0) _aliases.Add((node.Alias.Value, node.Alias, _queries.Peek()));
            base.ExplicitVisit(node);
        }

        public override void ExplicitVisit(QuerySpecification node)
        {
            _queries.Push(node);
            base.ExplicitVisit(node);
            _queries.Pop();
        }

        public override void ExplicitVisit(ColumnReferenceExpression node)
        {
            if (node.MultiPartIdentifier?.Identifiers is { Count: >= 2 } ids && _statement != null)
                _qualifiers.Add((ids[0].Value, ids[0], _queries.Count > 0 ? _queries.Peek() : null, _statement));
            base.ExplicitVisit(node);
        }

        public IReadOnlyList<(int Offset, int Length)>? Result()
        {
            var v = _variables.FirstOrDefault(x => x.Offset <= offset && offset <= x.Offset + x.Length);
            if (v.Name != null)
                return _variables.Where(x => x.Batch == v.Batch && Names.Equals(x.Name, v.Name)).Select(x => (x.Offset, x.Length)).Distinct().OrderBy(x => x.Offset).ToList();

            var cte = _cteNames.FirstOrDefault(x => Covers(x.Id, offset));
            if (cte.Name == null)
            {
                var use = _cteUses.FirstOrDefault(x => Covers(x.Id, offset));
                if (use.Name != null) cte = _cteNames.FirstOrDefault(x => x.Statement == use.Statement && Names.Equals(x.Name, use.Name));
            }
            if (cte.Name != null)
                return new[] { (cte.Id.StartOffset, cte.Id.FragmentLength) }
                    .Concat(_cteUses.Where(x => x.Statement == cte.Statement && Names.Equals(x.Name, cte.Name)).Select(x => (x.Id.StartOffset, x.Id.FragmentLength)))
                    .Concat(_qualifiers.Where(x => x.Statement == cte.Statement && Names.Equals(x.Name, cte.Name)).Select(x => (x.Id.StartOffset, x.Id.FragmentLength)))
                    .Distinct().OrderBy(x => x.Item1).ToList();

            var alias = _aliases.FirstOrDefault(x => Covers(x.Id, offset));
            if (alias.Name == null)
            {
                var q = _qualifiers.FirstOrDefault(x => Covers(x.Id, offset));
                if (q.Name != null) alias = _aliases.FirstOrDefault(x => Names.Equals(x.Name, q.Name) && q.Query != null && Contains(x.Query, q.Query));
            }
            if (alias.Name != null)
                return new[] { (alias.Id.StartOffset, alias.Id.FragmentLength) }
                    .Concat(_qualifiers.Where(x => Names.Equals(x.Name, alias.Name) && x.Query != null && Contains(alias.Query, x.Query)).Select(x => (x.Id.StartOffset, x.Id.FragmentLength)))
                    .Distinct().OrderBy(x => x.Item1).ToList();
            return null;
        }

        static bool Contains(TSqlFragment outer, TSqlFragment inner) =>
            outer.StartOffset <= inner.StartOffset && inner.StartOffset + inner.FragmentLength <= outer.StartOffset + outer.FragmentLength;
    }
}
