using Microsoft.SqlServer.TransactSql.ScriptDom;
using Querithm.Contract;

namespace Querithm.Intelligence.TSql.Completion;

/// <summary>
/// Builds the <see cref="Env"/> for a cursor: module parameters, DECLAREd variables / table variables / cursors from the
/// current batch above the cursor, and temp tables (CREATE TABLE #t, SELECT ... INTO #t) from anywhere above it — temp
/// tables outlive their batch within a session, except a local #t a module creates, which ends with the module. Each declaration statement is parsed on its own (cached by text).
/// </summary>
static class Declarations
{
    /// <summary>Reads every statement above the cursor; <paramref name="ct"/> (a newer request, the deadline) is checked per statement.</summary>
    public static Env Build(DocModel doc, Batch batch, int stmtStart, SchemaScope schema, CancellationToken ct)
    {
        var env = new Env(schema);
        var resolver = new Resolver(env);
        // Batches that are a module (CREATE PROCEDURE … AS …): their statements run when the module runs, so a table they
        // create, alter or drop counts only inside that module (review 2026-12-02: a procedure's DROP TABLE hid the table
        // from the rest of the script). A temp table it creates is dropped when the module ends, so it counts only inside
        // that module too (completion audit, low item); a temp table created at the top level counts in later batches.
        var modules = new HashSet<int>();
        for (var s = 0; s < doc.Segs.Count; s++)
        {
            var seg = doc.Segs[s];
            if (seg.StartOffset >= stmtStart) break;
            ct.ThrowIfCancellationRequested();
            var sameBatch = seg.Batch == batch.Index;
            try
            {
                if (seg.Kind == SegKind.Header)
                {
                    modules.Add(seg.Batch);
                    if (sameBatch && ParseModule(doc, seg) is { } mod)
                    {
                        env.Module = mod.Info;
                        foreach (var p in mod.Info.Params)
                        {
                            env.Vars[p.Name] = new VarDecl(p.Name, p.Type, true, p.Output, p.HasDefault);
                            // A table-valued parameter (@rows dbo.OrderList READONLY): its type's columns (completion audit M5).
                            if (TableType(env, p.Type) is { } tt) env.Tables[p.Name] = new TableDecl(p.Name, true, () => Resolver.SnapCols(tt));
                        }
                        if (mod.ReturnTable is { } rt) env.Tables[rt.Name] = rt;
                    }
                    continue;
                }
                if (seg.Kind != SegKind.Statement) continue;
                if (seg.Kw == "DECLARE") { if (sameBatch) AddDeclare(doc, seg, env); }
                // A global ##table outlives the module that created it (only a local #table is dropped when it ends).
                else if (modules.Contains(seg.Batch) && !sameBatch && !CreatesGlobalTemp(doc, seg)) continue;
                else if (seg.Kw == "CREATE" && doc.Kw(seg.First + 1) == "TABLE" && seg.First + 2 <= seg.Last && doc.Text[doc.Toks[seg.First + 2].Start] == '#') AddCreateTemp(doc, seg, env);
                else if (seg.IntoTemp && seg.Kw is "SELECT" or "WITH") AddSelectInto(doc, seg, env, resolver);
                else if (seg.Kw == "CREATE" && doc.Kw(seg.First + 1) == "TABLE") AddCreateTable(doc, seg, env);
                else if (seg.IntoTable && seg.Kw is "SELECT" or "WITH") AddSelectIntoTable(doc, seg, env, resolver);
                else if (seg.Kw == "ALTER" && doc.Kw(seg.First + 1) == "TABLE") AddAlterTable(doc, seg, env);
                else if (seg.Kw == "DROP" && doc.Kw(seg.First + 1) == "TABLE") AddDropTable(doc, seg, env);
            }
            catch
            {
                // A declaration we cannot read is skipped; completion must never throw.
            }
        }
        return env;
    }

    /// <summary>CREATE TABLE ##g or SELECT … INTO ##g: a global temp table, which outlives the module that makes it.</summary>
    static bool CreatesGlobalTemp(DocModel doc, Segment seg)
    {
        bool Global(int k) => k <= seg.Last && doc.Toks[k].Start + 1 < doc.Text.Length && doc.Text[doc.Toks[k].Start] == '#' && doc.Text[doc.Toks[k].Start + 1] == '#';
        if (seg.Kw == "CREATE" && doc.Kw(seg.First + 1) == "TABLE") return Global(seg.First + 2);
        if (!seg.IntoTemp || seg.Kw is not ("SELECT" or "WITH")) return false;
        for (var k = seg.First; k < seg.Last; k++) if (doc.Kw(k) == "INTO") return Global(k + 1);
        return false;
    }

    public static string SegText(DocModel doc, Segment seg) => doc.Text.Substring(seg.StartOffset, seg.EndOffset - seg.StartOffset);

    public sealed record ModuleParse(ModuleInfo Info, TableDecl? ReturnTable);

    /// <summary>Parses a CREATE/ALTER PROCEDURE|FUNCTION|TRIGGER header by completing it with a trivial body.</summary>
    public static ModuleParse? ParseModule(DocModel doc, Segment seg)
    {
        var text = SegText(doc, seg);
        if (!seg.HeaderClosed) text += "\nAS";
        string[] suffixes = seg.ModuleKind switch
        {
            "FUNCTION" => ["\nBEGIN RETURN NULL END", "\nRETURN SELECT 1 AS x", "\nBEGIN RETURN END"],
            "TRIGGER" => ["\nBEGIN RETURN END", "\nRETURN"],
            "VIEW" => ["\nSELECT 1 AS x"],
            _ => ["\nRETURN"],
        };
        foreach (var suffix in suffixes)
        {
            var full = text + suffix;
            var parsed = StatementParser.Parse(full, doc);
            if (!parsed.Ok) continue;
            switch (parsed.First)
            {
                case ProcedureStatementBody p:
                {
                    var n = p.ProcedureReference.Name;
                    return new(new ModuleInfo { Kind = "PROCEDURE", Schema = n.SchemaIdentifier?.Value, Name = n.BaseIdentifier.Value, Params = Params(p.Parameters, full) }, null);
                }
                case FunctionStatementBody f:
                {
                    TableDecl? rt = null;
                    if (f.ReturnType is TableValuedFunctionReturnType tv && tv.DeclareTableVariableBody is { } body)
                    {
                        var cols = Columns(body.Definition);
                        rt = new TableDecl(body.VariableName.Value, true, () => cols);
                    }
                    return new(new ModuleInfo { Kind = "FUNCTION", Schema = f.Name.SchemaIdentifier?.Value, Name = f.Name.BaseIdentifier.Value, Params = Params(f.Parameters, full) }, rt);
                }
                case TriggerStatementBody t:
                    return new(new ModuleInfo { Kind = "TRIGGER", Schema = t.Name.SchemaIdentifier?.Value, Name = t.Name.BaseIdentifier.Value, Params = [], TriggerTarget = t.TriggerObject?.Name }, null);
                case ViewStatementBody v:
                    return new(new ModuleInfo { Kind = "VIEW", Schema = v.SchemaObjectName.SchemaIdentifier?.Value, Name = v.SchemaObjectName.BaseIdentifier.Value, Params = [] }, null);
            }
        }
        return TokenModule(doc, seg);
    }

    static List<ModuleParam> Params(IList<ProcedureParameter> ps, string text) =>
        ps.Select(p =>
        {
            var type = TypeNames.Of(p.DataType) ?? "?";
            if (p.Modifier == ParameterModifier.ReadOnly) type += " READONLY";
            string? def = null;
            if (p.Value != null && p.Value.StartOffset >= 0 && p.Value.StartOffset + p.Value.FragmentLength <= text.Length)
                def = text.Substring(p.Value.StartOffset, p.Value.FragmentLength);
            return new ModuleParam(p.VariableName.Value, type, p.Modifier == ParameterModifier.Output, p.Value != null, def);
        }).ToList();

    /// <summary>Header that does not parse (being typed): pick parameters out of the tokens.</summary>
    static ModuleParse? TokenModule(DocModel doc, Segment seg)
    {
        var t = doc.Toks;
        var i = seg.First + 1;
        if (doc.Kw(i) == "OR") i += 2;
        i++; // PROCEDURE / FUNCTION / TRIGGER
        if (i > seg.Last || !t[i].IsName()) return null;
        string? schema = null;
        var name = SqlLexer.Ident(doc.Text, t[i]);
        if (i + 2 <= seg.Last && doc.IsP(i + 1, '.') && t[i + 2].IsName()) { schema = name; name = SqlLexer.Ident(doc.Text, t[i + 2]); i += 2; }
        var ps = new List<ModuleParam>();
        var depth = 0;
        for (var j = i + 1; j <= seg.Last; j++)
        {
            if (doc.IsP(j, '(')) { depth++; continue; }
            if (doc.IsP(j, ')')) { depth--; continue; }
            if (depth > 1 || t[j].Kind != TK.Variable) continue;
            if (!(doc.IsP(j - 1, ',') || doc.IsP(j - 1, '(') || j == i + 1)) continue;
            var pname = doc.TokText(j);
            var k = j + 1;
            if (doc.Kw(k) == "AS") k++;
            var typeStart = k;
            var d = 0;
            var output = false;
            var hasDefault = false;
            var typeEnd = k - 1;
            for (; k <= seg.Last; k++)
            {
                if (doc.IsP(k, '(')) { d++; typeEnd = k; continue; }
                if (doc.IsP(k, ')')) { if (d == 0) break; d--; typeEnd = k; continue; }
                if (d > 0) { typeEnd = k; continue; }
                if (doc.IsP(k, ',') || doc.Kw(k) == "AS") break;
                if (doc.IsP(k, '=')) { hasDefault = true; continue; }
                if (doc.Kw(k) is "OUTPUT" or "OUT") { output = true; continue; }
                if (!hasDefault && doc.Kw(k) != "READONLY") typeEnd = k;
            }
            var type = typeEnd >= typeStart ? doc.Text[t[typeStart].Start..t[typeEnd].End] : "?";
            ps.Add(new ModuleParam(pname, type, output, hasDefault, null));
            j = k - 1;
        }
        var kind = seg.ModuleKind ?? "PROCEDURE";
        return new(new ModuleInfo { Kind = kind, Schema = schema, Name = name, Params = ps }, null);
    }

    static List<Col> Columns(TableDefinition? def)
    {
        var list = new List<Col>();
        if (def?.ColumnDefinitions == null) return list;
        var pk = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var c in def.TableConstraints ?? [])
            if (c is UniqueConstraintDefinition { IsPrimaryKey: true } u)
                foreach (var col in u.Columns) pk.Add(col.Column.MultiPartIdentifier.Identifiers[^1].Value);
        foreach (var c in def.ColumnDefinitions)
        {
            var notes = new List<string>();
            var name = c.ColumnIdentifier.Value;
            if (pk.Contains(name) || c.Constraints.Any(x => x is UniqueConstraintDefinition { IsPrimaryKey: true })) notes.Add("PK");
            if (c.IdentityOptions != null) notes.Add("identity");
            if (c.ComputedColumnExpression != null) notes.Add("computed");
            list.Add(new Col(name, TypeNames.Of(c.DataType) ?? (c.ComputedColumnExpression != null ? "computed" : null), notes.Count > 0 ? string.Join(", ", notes) : null));
        }
        return list;
    }

    static void AddDeclare(DocModel doc, Segment seg, Env env)
    {
        var parsed = StatementParser.Parse(SegText(doc, seg), doc);
        if (parsed.Ok)
        {
            switch (parsed.First)
            {
                case DeclareVariableStatement d:
                    foreach (var el in d.Declarations)
                    {
                        var type = TypeNames.Of(el.DataType);
                        env.Vars[el.VariableName.Value] = new VarDecl(el.VariableName.Value, type ?? "cursor", false);
                        // DECLARE @t dbo.OrderList: a variable of a user table type has its columns (completion audit M5).
                        if (TableType(env, type) is { } tt) env.Tables[el.VariableName.Value] = new TableDecl(el.VariableName.Value, true, () => Resolver.SnapCols(tt));
                    }
                    return;
                case DeclareTableVariableStatement tv:
                {
                    var cols = Columns(tv.Body.Definition);
                    env.Tables[tv.Body.VariableName.Value] = new TableDecl(tv.Body.VariableName.Value, true, () => cols);
                    return;
                }
                case DeclareCursorStatement c:
                    if (!env.Cursors.Contains(c.Name.Value, StringComparer.OrdinalIgnoreCase)) env.Cursors.Add(c.Name.Value);
                    return;
            }
        }
        TokenDeclare(doc, seg, env);
    }

    /// <summary>DECLARE that does not parse: @name [AS] type[, ...] / @t TABLE (...) / name CURSOR.</summary>
    static void TokenDeclare(DocModel doc, Segment seg, Env env)
    {
        var t = doc.Toks;
        var i = seg.First + 1;
        if (i <= seg.Last && t[i].Kind == TK.Word && doc.Kw(i + 1) is "CURSOR" or "INSENSITIVE" or "SCROLL")
        {
            var cname = SqlLexer.Ident(doc.Text, t[i]);
            if (!env.Cursors.Contains(cname, StringComparer.OrdinalIgnoreCase)) env.Cursors.Add(cname);
            return;
        }
        while (i <= seg.Last)
        {
            if (t[i].Kind != TK.Variable) { i++; continue; }
            var name = doc.TokText(i);
            var k = i + 1;
            if (doc.Kw(k) == "AS") k++;
            if (doc.Kw(k) == "TABLE")
            {
                if (doc.IsP(k + 1, '(')) env.Tables[name] = new TableDecl(name, true, () => TokenColumnDefs(doc, k + 1, seg.Last));
                return;
            }
            var typeStart = k;
            var typeEnd = k - 1;
            var d = 0;
            for (; k <= seg.Last; k++)
            {
                if (doc.IsP(k, '(')) d++;
                else if (doc.IsP(k, ')')) d--;
                else if (d == 0 && (doc.IsP(k, ',') || doc.IsP(k, '='))) break;
                if (d >= 0) typeEnd = k;
            }
            env.Vars[name] = new VarDecl(name, typeEnd >= typeStart ? doc.Text[t[typeStart].Start..t[typeEnd].End] : null, false);
            // skip a default value up to the next top-level comma
            for (d = 0; k <= seg.Last; k++)
            {
                if (doc.IsP(k, '(')) d++;
                else if (doc.IsP(k, ')')) d--;
                else if (d == 0 && doc.IsP(k, ',')) break;
            }
            i = k + 1;
        }
    }

    /// <summary>Column definitions "(name type, ...)" read from tokens (for definitions that do not parse).</summary>
    internal static List<Col> TokenColumnDefs(DocModel doc, int openParen, int last)
    {
        var cols = new List<Col>();
        var t = doc.Toks;
        var d = 0;
        var elementStart = true;
        for (var k = openParen; k <= last; k++)
        {
            if (doc.IsP(k, '(')) { d++; if (d == 1) elementStart = true; continue; }
            if (doc.IsP(k, ')')) { d--; if (d == 0) break; continue; }
            if (d != 1) continue;
            if (doc.IsP(k, ',')) { elementStart = true; continue; }
            if (!elementStart) continue;
            elementStart = false;
            if (!t[k].IsName() || doc.Kw(k) is "CONSTRAINT" or "PRIMARY" or "UNIQUE" or "INDEX" or "CHECK" or "FOREIGN" or "PERIOD") continue;
            var name = SqlLexer.Ident(doc.Text, t[k]);
            string? type = null;
            if (k + 1 <= last && t[k + 1].IsName() && doc.Kw(k + 1) != "AS")
            {
                var end = k + 1;
                if (doc.IsP(k + 2, '('))
                {
                    var dd = 0;
                    for (var j = k + 2; j <= last; j++)
                    {
                        if (doc.IsP(j, '(')) dd++;
                        else if (doc.IsP(j, ')') && --dd == 0) { end = j; break; }
                    }
                }
                type = doc.Text[t[k + 1].Start..t[end].End].ToLowerInvariant();
            }
            cols.Add(new Col(name, type));
        }
        return cols;
    }

    static void AddCreateTemp(DocModel doc, Segment seg, Env env)
    {
        var name = SqlLexer.Ident(doc.Text, doc.Toks[seg.First + 2]);
        var parsed = StatementParser.Parse(SegText(doc, seg), doc);
        if (parsed.Ok && parsed.First is CreateTableStatement ct)
        {
            var cols = Columns(ct.Definition);
            env.Tables[name] = new TableDecl(name, false, () => cols);
            return;
        }
        var open = seg.First + 3;
        if (open <= seg.Last && doc.IsP(open, '(')) env.Tables[name] = new TableDecl(name, false, () => TokenColumnDefs(doc, open, seg.Last));
    }

    /// <summary>A user table type the type text names (<c>dbo.OrderList READONLY</c>, <c>[OrderList]</c>); null for any other type.</summary>
    static SnapObject? TableType(Env env, string? type)
    {
        if (string.IsNullOrWhiteSpace(type)) return null;
        var text = type.Trim();
        if (text.EndsWith(" READONLY", StringComparison.OrdinalIgnoreCase)) text = text[..^9].TrimEnd();
        if (text.Contains('(')) return null; // varchar(10), decimal(9, 2): a scalar type
        var parts = text.Split('.').Select(p => p.Trim().Trim('[', ']')).ToArray();
        if (parts.Length is 0 or > 2 || parts[^1].Length == 0) return null;
        return env.Schema.Find(null, parts.Length == 2 ? parts[0] : null, parts[^1], o => o.Kind == ObjectKind.Type && o.Columns is { Length: > 0 });
    }

    /// <summary>
    /// [schema.]name at token <paramref name="i"/> (brackets and quotes removed); null for a three-part name (another
    /// database) or no name. Read from tokens, never parsed: the script's DDL above the cursor is read on every keystroke,
    /// and parsing each statement with ScriptDom went past the parse cache in a schema script (review 2026-12-02).
    /// </summary>
    static (string? Schema, string Name, int After)? TableNameAt(DocModel doc, int i, int last)
    {
        var t = doc.Toks;
        if (i > last || !t[i].IsName()) return null;
        var parts = new List<string> { SqlLexer.Ident(doc.Text, t[i]) };
        var k = i + 1;
        while (k + 1 <= last && doc.IsP(k, '.') && t[k + 1].IsName()) { parts.Add(SqlLexer.Ident(doc.Text, t[k + 1])); k += 2; }
        if (parts.Count > 2) return null;
        return (parts.Count == 2 ? parts[0] : null, parts[^1], k);
    }

    /// <summary>
    /// CREATE TABLE [schema.]name (…) (completion audit M6); a quoted temp name (<c>[#t]</c>) is a temp table. Its columns are
    /// parsed when a completion first reads them.
    /// </summary>
    static void AddCreateTable(DocModel doc, Segment seg, Env env)
    {
        if (TableNameAt(doc, seg.First + 2, seg.Last) is not { } n) return;
        var open = n.After;
        IReadOnlyList<Col> Load()
        {
            var parsed = StatementParser.Parse(SegText(doc, seg), doc);
            if (parsed.Ok && parsed.First is CreateTableStatement ct) return Columns(ct.Definition);
            return open <= seg.Last && doc.IsP(open, '(') ? TokenColumnDefs(doc, open, seg.Last) : [];
        }
        if (n.Name.StartsWith('#')) { env.Tables[n.Name] = new TableDecl(n.Name, false, Load); return; }
        var key = env.CreateKey(n.Schema, n.Name);
        env.ScriptTables[key] = new TableDecl(n.Name, false, Load);
        env.Altered.Remove(key);
    }

    static readonly HashSet<string> NotSelectInto = new(["INSERT", "UPDATE", "DELETE", "MERGE"], StringComparer.OrdinalIgnoreCase);

    /// <summary>SELECT … INTO [schema.]table: a new table with the select list's columns (completion audit M6).</summary>
    static void AddSelectIntoTable(DocModel doc, Segment seg, Env env, Resolver resolver)
    {
        // The INTO at the top level of a SELECT (WITH … INSERT INTO is no SELECT INTO).
        var depth = 0;
        for (var k = seg.First; k <= seg.Last; k++)
        {
            if (doc.IsP(k, '(')) { depth++; continue; }
            if (doc.IsP(k, ')')) { depth--; continue; }
            if (depth != 0) continue;
            if (doc.Kw(k) is { } kw && NotSelectInto.Contains(kw)) return;
            if (doc.Kw(k) != "INTO") continue;
            if (TableNameAt(doc, k + 1, seg.Last) is not { } n || n.Name.StartsWith('#')) return;
            var key = env.CreateKey(n.Schema, n.Name);
            env.ScriptTables[key] = new TableDecl(n.Name, false, () =>
            {
                var parsed = StatementParser.Parse(SegText(doc, seg), doc);
                return parsed.Ok && parsed.First is SelectStatement { Into: not null } sel ? resolver.Projection(sel.QueryExpression, CteScope.Of(sel)) : [];
            });
            env.Altered.Remove(key);
            return;
        }
    }

    /// <summary>ALTER TABLE t ADD c type, … / DROP COLUMN c, …: the columns the script changes, parsed when first read (completion audit M6).</summary>
    static void AddAlterTable(DocModel doc, Segment seg, Env env)
    {
        if (TableNameAt(doc, seg.First + 2, seg.Last) is not { } n) return;
        var key = env.ScriptKey(n.Schema, n.Name);
        if (!env.Altered.TryGetValue(key, out var changes)) env.Altered[key] = changes = [];
        changes.Add(() =>
        {
            var parsed = StatementParser.Parse(SegText(doc, seg), doc);
            return parsed.Ok ? parsed.First switch
            {
                AlterTableAddTableElementStatement add => Columns(add.Definition).Select(c => (true, c)).ToList(),
                AlterTableDropTableElementStatement drop => drop.AlterTableDropTableElements
                    .Where(e => e.TableElementType == TableElementType.Column && e.Name != null).Select(e => (false, new Col(e.Name.Value, null))).ToList(),
                _ => [],
            } : [];
        });
    }

    /// <summary>DROP TABLE [IF EXISTS] a, b: gone for the rest of the script (a temp table too) until created again.</summary>
    static void AddDropTable(DocModel doc, Segment seg, Env env)
    {
        var k = seg.First + 2;
        if (doc.Kw(k) == "IF" && doc.Kw(k + 1) == "EXISTS") k += 2;
        while (TableNameAt(doc, k, seg.Last) is { } n)
        {
            var key = env.ScriptKey(n.Schema, n.Name);
            env.Altered.Remove(key);
            if (n.Name.StartsWith('#')) env.Tables.Remove(n.Name);
            else env.ScriptTables[key] = null;
            if (!doc.IsP(n.After, ',')) break;
            k = n.After + 1;
        }
    }

    static void AddSelectInto(DocModel doc, Segment seg, Env env, Resolver resolver)
    {
        var parsed = StatementParser.Parse(SegText(doc, seg), doc);
        if (!parsed.Ok || parsed.First is not SelectStatement { Into: { } into } sel) return;
        var name = into.BaseIdentifier.Value;
        var ctes = CteScope.Of(sel);
        env.Tables[name] = new TableDecl(name, false, () => resolver.Projection(sel.QueryExpression, ctes));
    }
}
