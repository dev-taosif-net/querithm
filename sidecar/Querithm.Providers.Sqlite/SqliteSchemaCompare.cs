using System.Data.Common;
using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Sqlite;

namespace Querithm.Providers.Sqlite;

/// <summary>
/// SQLite schema compare (Phase D1). The model comes from the catalog pragmas (columns, keys, indexes, foreign keys) and,
/// for what they do not report (collations, generated expressions, CHECKs, constraint names, table options), from the
/// stored CREATE TABLE on tokens; each table also keeps that text (<see cref="ModelTable.Definition"/>), compared without
/// its name. One schema per file (<c>main</c>); the connection's <c>temp</c> objects and virtual tables (with their
/// shadow tables) are not compared. ALTER TABLE changes almost nothing in place, so every table change but its indexes is
/// a rebuild (<see cref="ISchemaCompareDialect.RebuildsTables"/>, sqlite.org/lang_altertable.html §7): the script runs
/// with foreign keys off, in one transaction, and checks the foreign keys it may have broken before it commits.
/// </summary>
public sealed class SqliteSchemaCompare : ISchemaCompareDialect
{
    readonly SqliteRenameScripts _rename = new();

    static string Q(string name) => SqliteTokenizer.Quote(name);

    /// <summary>A column's collation is written as a quoted name (<see cref="Q"/>), whatever it holds.</summary>
    public bool QuotesCollationName => true;
    static string N(string schema, string name) => string.IsNullOrEmpty(schema) ? Q(name) : $"{Q(schema)}.{Q(name)}";
    static string Lit(string text) => "'" + text.Replace("'", "''") + "'";

    public StringComparer Names => SqliteNames.Comparer;
    public bool TransactionalDdl => true;
    public bool RebuildsTables => true;

    // ------------------------------------------------------------------------------------------------ model

    sealed record Entry(string Type, string Name, string Table, string? Sql);

    public async Task<SchemaModel> ReadModelAsync(DbConnection connection, CancellationToken ct)
    {
        // One read transaction (unless the tab has one open): every catalog query sees the same schema.
        var began = false;
        if (connection is SqliteConnection sc && !SqliteHardening.InTransaction(sc))
        {
            await ExecAsync(connection, "BEGIN", ct).ConfigureAwait(false);
            began = true;
        }
        try
        {
            return await ReadAsync(connection, ct).ConfigureAwait(false);
        }
        finally
        {
            if (began)
                try { using var cleanup = Cleanup.Start(); await ExecAsync(connection, "ROLLBACK", cleanup.Token).ConfigureAwait(false); }
                catch (Exception ex) when (ex is SqliteException or OperationCanceledException) { /* the read wrote nothing; the tab's next statement finds no transaction of ours */ }
        }
    }

    static async Task ExecAsync(DbConnection c, string sql, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        await cmd.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    static async Task<List<object?[]>> RowsAsync(DbConnection c, string sql, CancellationToken ct)
    {
        await using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
        var rows = new List<object?[]>();
        while (await r.ReadAsync(ct).ConfigureAwait(false))
        {
            var row = new object?[r.FieldCount];
            for (var i = 0; i < row.Length; i++) row[i] = r.IsDBNull(i) ? null : r.GetValue(i);
            rows.Add(row);
        }
        return rows;
    }

    static string S(object? v) => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "";
    static long L(object? v) => Convert.ToInt64(v, CultureInfo.InvariantCulture);

    async Task<SchemaModel> ReadAsync(DbConnection c, CancellationToken ct)
    {
        var entries = (await RowsAsync(c, "SELECT type, name, tbl_name, sql FROM main.sqlite_schema", ct).ConfigureAwait(false))
            .Select(r => new Entry(S(r[0]), S(r[1]), S(r[2]), r[3] as string)).ToList();
        // pragma_table_list (3.37+) tells ordinary tables from virtual and shadow ones.
        var kinds = (await RowsAsync(c, "SELECT name, type FROM pragma_table_list WHERE schema = 'main'", ct).ConfigureAwait(false))
            .ToDictionary(r => S(r[0]), r => S(r[1]), SqliteNames.Comparer);
        bool Ordinary(Entry e) => e.Type == "table" && !e.Name.StartsWith("sqlite_", StringComparison.OrdinalIgnoreCase) && kinds.GetValueOrDefault(e.Name) == "table";
        var tables = entries.Where(Ordinary).ToList();
        var names = tables.Select(t => t.Name).ToHashSet(SqliteNames.Comparer);
        var notCompared = new List<string>();
        var virtualCount = kinds.Count(k => k.Value == "virtual");
        if (virtualCount > 0) notCompared.Add($"{virtualCount} virtual table{(virtualCount == 1 ? " is" : "s are")} not compared (nor the tables that store them)");

        // Catalog pragmas for every ordinary table, one query each (§14 #21: no query per table).
        const string Own = "FROM main.sqlite_schema m JOIN pragma_table_list l ON l.schema = 'main' AND l.name = m.name AND l.type = 'table' " +
                           "WHERE m.type = 'table' AND m.name NOT LIKE 'sqlite\\_%' ESCAPE '\\'";
        var columns = await RowsAsync(c, $"SELECT m.name, p.cid, p.name, p.type, p.\"notnull\", p.dflt_value, p.pk, p.hidden {Own.Replace("WHERE", "JOIN pragma_table_xinfo(m.name, 'main') p WHERE")} ORDER BY m.name, p.cid", ct).ConfigureAwait(false);
        var indexList = await RowsAsync(c, $"SELECT m.name, il.name, il.\"unique\", il.origin, il.partial {Own.Replace("WHERE", "JOIN pragma_index_list(m.name, 'main') il WHERE")}", ct).ConfigureAwait(false);
        var indexCols = await RowsAsync(c,
            $"SELECT m.name, il.name, ix.seqno, ix.cid, ix.name, ix.\"desc\" {Own.Replace("WHERE", "JOIN pragma_index_list(m.name, 'main') il JOIN pragma_index_xinfo(il.name, 'main') ix WHERE")} AND ix.key = 1 ORDER BY m.name, il.name, ix.seqno", ct).ConfigureAwait(false);
        var fkRows = await RowsAsync(c,
            $"SELECT m.name, f.id, f.seq, f.\"table\", f.\"from\", f.\"to\", f.on_update, f.on_delete {Own.Replace("WHERE", "JOIN pragma_foreign_key_list(m.name, 'main') f WHERE")} ORDER BY m.name, f.id, f.seq", ct).ConfigureAwait(false);
        var indexSql = entries.Where(e => e.Type == "index" && e.Sql != null).ToDictionary(e => e.Name, e => e.Sql!, SqliteNames.Comparer);

        var colsByTable = columns.GroupBy(r => S(r[0]), SqliteNames.Comparer).ToDictionary(g => g.Key, g => g.ToList(), SqliteNames.Comparer);
        var idxByTable = indexList.GroupBy(r => S(r[0]), SqliteNames.Comparer).ToDictionary(g => g.Key, g => g.ToList(), SqliteNames.Comparer);
        var idxCols = indexCols.GroupBy(r => S(r[1]), SqliteNames.Comparer).ToDictionary(g => g.Key, g => g.ToList(), SqliteNames.Comparer);
        var fksByTable = fkRows.GroupBy(r => S(r[0]), SqliteNames.Comparer).ToDictionary(g => g.Key, g => g.ToList(), SqliteNames.Comparer);
        // A parent's primary key, for REFERENCES parent without a column list.
        string[] PkOf(string table) => colsByTable.TryGetValue(table, out var rows)
            ? rows.Where(r => L(r[6]) > 0).OrderBy(r => L(r[6])).Select(r => S(r[2])).ToArray() : [];

        var relations = names.Concat(entries.Where(e => e.Type == "view").Select(e => e.Name)).ToList();
        var model = new List<ModelTable>();
        foreach (var e in tables)
        {
            ct.ThrowIfCancellationRequested();
            var rows = colsByTable.GetValueOrDefault(e.Name) ?? [];
            var indexes = idxByTable.GetValueOrDefault(e.Name) ?? [];
            var colNames = rows.Select(r => S(r[2])).ToArray();
            // Double-quoted literals in single quotes, so a compare folds the case of names only (never of literals).
            var known = colNames.Concat(relations).ToList();
            var sql = e.Sql != null ? SqliteTableShape.Literalize(e.Sql, known) : null;
            var shape = sql != null ? SqliteTableShape.Parse(sql) : null;
            var pkRows = rows.Where(r => L(r[6]) > 0).OrderBy(r => L(r[6])).ToList();
            // A rowid alias: one INTEGER key column of a rowid table with no index of its own (INTEGER PRIMARY KEY DESC has one).
            var alias = pkRows.Count == 1 && string.Equals(S(pkRows[0][3]), "INTEGER", StringComparison.OrdinalIgnoreCase) && shape?.WithoutRowid != true
                        && indexes.All(i => S(i[3]) != "pk") ? S(pkRows[0][2]) : null;
            var cols = rows.Select(r =>
            {
                var name = S(r[2]);
                var hidden = L(r[7]);
                var part = shape?.Find(name);
                var collation = part?.Collation is { } coll && !string.Equals(coll, "BINARY", StringComparison.OrdinalIgnoreCase) ? coll : null;
                var computed = hidden is 2 or 3 ? part?.Generated ?? "" : null;
                return new ModelColumn
                {
                    Name = name, Type = CanonicalType(S(r[3])), Nullable = L(r[4]) == 0,
                    Default = r[5] is string dflt ? SqliteTableShape.Literalize(dflt, known, expression: true) : null, Collation = collation,
                    Computed = computed, Persisted = hidden == 3, Uses = computed != null ? SqliteTableShape.Names(computed, colNames) : null,
                    Identity = SqliteNames.Comparer.Equals(name, alias) ? shape?.AutoIncrement == true ? "rowid alias, autoincrement" : "rowid alias" : null,
                };
            }).ToArray();
            var pk = pkRows.Count == 0 ? null : new ModelKey
            {
                Name = shape?.PrimaryKeyName ?? "PRIMARY KEY", SystemNamed = shape?.PrimaryKeyName == null, Columns = pkRows.Select(r => S(r[2])).ToArray(),
            };
            var uniques = new List<ModelKey>();
            var modelIndexes = new List<ModelIndex>();
            foreach (var ix in indexes)
            {
                var ixName = S(ix[1]);
                var keyCols = idxCols.GetValueOrDefault(ixName) ?? [];
                var colList = keyCols.Select(k => L(k[3]) < 0 ? "(expression)" : S(k[4])).ToArray();
                var desc = keyCols.Select(k => L(k[5]) == 1).ToArray();
                switch (S(ix[3]))
                {
                    case "u":
                        // Named as written (CONSTRAINT name), else by its columns: the autoindex name says nothing.
                        var written = shape?.Uniques.FirstOrDefault(u => u.Columns.Length == colList.Length && u.Columns.All(x => colList.Contains(x, SqliteNames.Comparer)));
                        uniques.Add(new ModelKey
                        {
                            Name = written?.Name ?? $"UNIQUE ({string.Join(", ", colList)})", SystemNamed = written?.Name == null, Columns = colList,
                            Descending = desc.Any(x => x) ? desc : null,
                        });
                        break;
                    case "c" when indexSql.TryGetValue(ixName, out var ixSql):
                        modelIndexes.Add(new ModelIndex
                        {
                            Name = ixName, Unique = L(ix[2]) == 1, Columns = colList, Descending = desc.Any(x => x) ? desc : null,
                            Filter = L(ix[4]) == 1 ? IndexWhere(ixSql) : null, Definition = IndexDefinition(ixSql, ixName, e.Name, L(ix[2]) == 1),
                        });
                        break;
                }
            }
            var fks = (fksByTable.GetValueOrDefault(e.Name) ?? []).GroupBy(r => L(r[1])).Select(g =>
            {
                var list = g.OrderBy(r => L(r[2])).ToList();
                var parent = S(list[0][3]);
                var to = list.Select(r => r[5] as string).ToArray();
                var refCols = to.All(x => x != null) ? to.Select(x => x!).ToArray() : PkOf(parent);
                var fkCols = list.Select(r => S(r[4])).ToArray();
                // Named as written (CONSTRAINT name), else by its columns and parent (pragma ids shift as keys are added).
                var written = shape?.ForeignKeys.FirstOrDefault(f => SqliteNames.Comparer.Equals(f.Parent, parent)
                    && f.Columns.Length == fkCols.Length && f.Columns.Zip(fkCols).All(p => SqliteNames.Comparer.Equals(p.First, p.Second)));
                return new ModelFk
                {
                    Name = written?.Name ?? $"({string.Join(", ", fkCols)}) → {parent}", SystemNamed = written?.Name == null, Columns = fkCols,
                    RefSchema = "main", RefTable = parent, RefColumns = refCols, OnUpdate = S(list[0][6]), OnDelete = S(list[0][7]),
                    Deferrable = written?.Deferrable == true,
                };
            }).ToArray();
            var checks = (shape?.Checks ?? []).Select((x, i) => new ModelCheck
            {
                Name = x.Name ?? $"check {i + 1}", SystemNamed = x.Name == null, Expression = x.Expression, Columns = SqliteTableShape.Names(x.Expression, colNames),
            }).ToArray();
            model.Add(new ModelTable
            {
                Schema = "main", Name = e.Name, Columns = cols, PrimaryKey = pk, Uniques = uniques.ToArray(), Checks = checks,
                Indexes = modelIndexes.ToArray(), Fks = fks, Definition = sql,
            });
        }

        var modules = entries.Where(e => e.Type is "view" or "trigger" && e.Sql != null).Select(e => new ModelModule
        {
            Schema = "main", Name = e.Name, Kind = e.Type == "view" ? ModuleKind.View : ModuleKind.Trigger, Definition = e.Sql,
            Table = e.Type == "trigger" ? e.Table : null, References = References(e, relations),
        }).ToArray();
        var major = int.TryParse(c.ServerVersion.Split('.')[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m) ? m : 3;
        return new SchemaModel
        {
            Engine = Engine.Sqlite, ServerVersion = $"SQLite {c.ServerVersion}", MajorVersion = major, Database = "main",
            CapturedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Schemas = ["main"], Tables = model.ToArray(), Modules = modules,
            NotCompared = notCompared.ToArray(),
        };
    }

    /// <summary>
    /// SQLite keeps no dependency catalog: a view or trigger depends on every table and view whose name appears among its
    /// identifiers (a trigger also on its table). Wider than exact (a column named like a table counts), which only means
    /// that one more module is dropped and created again around a rebuild — never one too few, as a rename of the rebuilt
    /// table would fail on a view or trigger left naming it.
    /// </summary>
    static ModelRef[] References(Entry module, List<string> relations)
    {
        var found = SqliteTableShape.Names(module.Sql ?? "", relations).Where(n => !SqliteNames.Comparer.Equals(n, module.Name)).ToList();
        if (module.Type == "trigger" && !found.Contains(module.Table, SqliteNames.Comparer)) found.Add(module.Table);
        return found.Select(n => new ModelRef("main", n)).ToArray();
    }

    /// <summary>CREATE [UNIQUE] INDEX "name" ON "table" (…) [WHERE …]: the stored text with its header written one way (no IF NOT EXISTS, no schema).</summary>
    static string IndexDefinition(string sql, string name, string table, bool unique)
    {
        var code = SqliteTokenizer.Tokenize(sql).Where(t => !t.IsTrivia).ToList();
        var on = code.FindIndex(t => t.Is("ON"));
        var open = on < 0 ? -1 : code.FindIndex(on, t => t.IsP("("));
        var last = code.FindLastIndex(t => !t.IsP(";"));
        var rest = open < 0 || last < open ? "" : " " + sql[code[open].Offset..(code[last].Offset + code[last].Length)];
        return $"CREATE {(unique ? "UNIQUE " : "")}INDEX {Q(name)} ON {Q(table)}{rest}";
    }

    /// <summary>The WHERE of a partial index, as typed.</summary>
    static string? IndexWhere(string sql)
    {
        var code = SqliteTokenizer.Tokenize(sql).Where(t => !t.IsTrivia).ToList();
        var depth = 0;
        for (var i = 0; i < code.Count; i++)
        {
            if (code[i].IsP("(")) depth++;
            else if (code[i].IsP(")")) depth--;
            else if (depth == 0 && code[i].Is("WHERE") && i + 1 < code.Count)
            {
                var last = code.FindLastIndex(t => !t.IsP(";"));
                return last > i ? sql[code[i + 1].Offset..(code[last].Offset + code[last].Length)] : null;
            }
        }
        return null;
    }

    /// <summary>
    /// What differs in two CREATE TABLEs that the parts compared do not show: table options, column order, a column's
    /// clauses (conflict clauses, DEFAULT forms, …) and table constraints as written. Empty when nothing is named.
    /// </summary>
    public IReadOnlyList<string> DescribeDefinitionChange(ModelTable from, ModelTable to)
    {
        if (from.Definition == null || to.Definition == null) return [];
        var a = SqliteTableShape.Parse(from.Definition);
        var b = SqliteTableShape.Parse(to.Definition);
        if (a == null || b == null) return [];
        var lines = new List<string>();
        static string Options(SqliteTableShape s) =>
            string.Join(", ", new[] { s.WithoutRowid ? "WITHOUT ROWID" : null, s.Strict ? "STRICT" : null, s.AutoIncrement ? "AUTOINCREMENT" : null }.Where(x => x != null)) is { Length: > 0 } o ? o : "none";
        if (Options(a) != Options(b)) lines.Add($"options: {Options(a)} → {Options(b)}");
        var orderA = a.Columns.Select(c => c.Name).ToList();
        var orderB = b.Columns.Select(c => c.Name).ToList();
        if (orderA.Count == orderB.Count && orderA.All(n => orderB.Contains(n, SqliteNames.Comparer)) && !orderA.SequenceEqual(orderB, SqliteNames.Comparer))
            lines.Add($"column order: {string.Join(", ", orderA)} → {string.Join(", ", orderB)}");
        foreach (var cb in b.Columns)
            if (a.Find(cb.Name) is { } ca && Clauses(ca.Text) != Clauses(cb.Text))
                lines.Add($"column {cb.Name}: {ca.Text.Trim()} → {cb.Text.Trim()}");
        var ka = a.TableConstraints.Select(NormalizeBody).ToList();
        var kb = b.TableConstraints.Select(NormalizeBody).ToList();
        lines.AddRange(a.TableConstraints.Where((_, i) => !kb.Contains(ka[i])).Select(x => $"− constraint {x.Trim()}"));
        lines.AddRange(b.TableConstraints.Where((_, i) => !ka.Contains(kb[i])).Select(x => $"+ constraint {x.Trim()}"));
        return lines;

        // A column's definition without its name, on tokens.
        string Clauses(string text) => string.Join(' ', Canonical(text).Skip(1));
    }

    // ------------------------------------------------------------------------------------------------ text

    /// <summary>
    /// One token stream for every comparison: no whitespace or comments, keywords and plain names upper-cased (SQLite
    /// names are case-insensitive, quoted or not), a quoted name written bare when it is a plain one, literals as typed.
    /// </summary>
    static List<string> Canonical(string sql) =>
        SqliteTokenizer.Tokenize(sql).Where(t => !t.IsTrivia).Select(t => t.Kind switch
        {
            SqliteTokenKind.Word => Upper(t.Text),
            SqliteTokenKind.QuotedIdent => Plain(SqliteTokenizer.Unquote(t)) ? Upper(SqliteTokenizer.Unquote(t)) : "\"" + Upper(SqliteTokenizer.Unquote(t)).Replace("\"", "\"\"") + "\"",
            _ => t.Text,
        }).ToList();

    /// <summary>ASCII letters only, as SQLite folds names ("été" and "Été" are two columns).</summary>
    static string Upper(string text) => string.Create(text.Length, text, static (span, s) =>
    {
        for (var i = 0; i < s.Length; i++) span[i] = s[i] is >= 'a' and <= 'z' ? (char)(s[i] - 32) : s[i];
    });

    /// <summary>A name SQLite reads bare: letters, digits, _ and $, and any character above U+007F (not a digit first).</summary>
    static bool Plain(string name) => name.Length > 0 && !char.IsAsciiDigit(name[0]) && name[0] != '$'
                                      && name.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '$' || ch > '\u007f');

    /// <summary>A declared type written one way: words upper-cased (ASCII) and one space apart, no space around ( , ).</summary>
    internal static string CanonicalType(string type)
    {
        var sb = new StringBuilder(type.Length);
        foreach (var t in SqliteTokenizer.Tokenize(type).Where(x => !x.IsTrivia))
        {
            var text = t.Kind is SqliteTokenKind.Word or SqliteTokenKind.QuotedIdent ? Upper(t.Text) : t.Text;
            var word = t.Kind is SqliteTokenKind.Word or SqliteTokenKind.QuotedIdent or SqliteTokenKind.Number;
            if (sb.Length > 0 && word && sb[^1] is not ('(' or ',' or ' ')) sb.Append(' ');
            sb.Append(text);
        }
        return sb.ToString();
    }

    public string NormalizeBody(string definition) => string.Join(' ', Canonical(definition));

    public IReadOnlyList<string> CodeTokens(string text) => SqliteTokenizer.Tokenize(text).Where(t => !t.IsTrivia).Select(t => t.Text).ToList();

    public string NormalizeExpression(string expression)
    {
        var t = Canonical(expression);
        while (t.Count >= 2 && t[0] == "(" && t[^1] == ")" && Closes(t) == t.Count - 1) t = t[1..^1];
        return string.Join(" ", t);
    }

    static int Closes(List<string> t)
    {
        var depth = 0;
        for (var i = 0; i < t.Count; i++)
        {
            if (t[i] == "(") depth++;
            else if (t[i] == ")" && --depth == 0) return i;
        }
        return -1;
    }

    /// <summary>The text after CREATE [TEMP] [UNIQUE] TABLE | VIEW | TRIGGER | INDEX [IF NOT EXISTS] [schema.]name.</summary>
    public string WithoutHeader(string definition)
    {
        var code = SqliteTokenizer.Tokenize(definition).Where(t => !t.IsTrivia).ToList();
        if (code.Count == 0 || !code[0].Is("CREATE")) return definition;
        var i = 1;
        while (i < code.Count && (code[i].Is("TEMP") || code[i].Is("TEMPORARY") || code[i].Is("UNIQUE") || code[i].Is("VIRTUAL"))) i++;
        if (i >= code.Count || !(code[i].Is("TABLE") || code[i].Is("VIEW") || code[i].Is("TRIGGER") || code[i].Is("INDEX"))) return definition;
        i++;
        if (i + 2 < code.Count && code[i].Is("IF") && code[i + 1].Is("NOT") && code[i + 2].Is("EXISTS")) i += 3;
        i++; // the name
        if (i + 1 < code.Count && code[i].IsP(".")) i += 2;
        return i < code.Count ? definition[code[i].Offset..] : "";
    }

    public string RenameSchema(string sql, string from, string to)
    {
        var tokens = SqliteTokenizer.Tokenize(sql);
        var sb = new StringBuilder(sql.Length + 8);
        for (var i = 0; i < tokens.Count; i++)
        {
            var t = tokens[i];
            var next = tokens.Skip(i + 1).FirstOrDefault(x => !x.IsTrivia);
            var prev = tokens.Take(i).LastOrDefault(x => !x.IsTrivia);
            var qualifier = t.Kind is SqliteTokenKind.Word or SqliteTokenKind.QuotedIdent && next.IsP(".") && !prev.IsP(".");
            sb.Append(qualifier && SqliteNames.Comparer.Equals(SqliteTokenizer.Unquote(t), from) ? Q(to) : t.Text);
        }
        return sb.ToString();
    }

    public string RenameIdentifier(string expression, string from, string to)
    {
        var sb = new StringBuilder(expression.Length + 8);
        foreach (var t in SqliteTokenizer.Tokenize(expression))
        {
            var name = t.Kind is SqliteTokenKind.Word or SqliteTokenKind.QuotedIdent ? SqliteTokenizer.Unquote(t) : null;
            sb.Append(name != null && SqliteNames.Comparer.Equals(name, from) ? Q(to) : t.Text);
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------------------------------------ DDL

    const string OneSchema = "A SQLite database file has one schema (main): there is nothing of this kind to compare.";
    const string Rebuilt = "SQLite keeps constraints in the CREATE TABLE: the table is rebuilt instead.";

    public string CreateSchema(string schema) => throw new NotSupportedException(OneSchema);
    public string DropSchema(string schema) => throw new NotSupportedException(OneSchema);
    public string CreateExtension(string name) => throw new NotSupportedException(OneSchema);
    public string DropExtension(string name) => throw new NotSupportedException(OneSchema);
    public string CreateType(ModelType type) => throw new NotSupportedException(OneSchema);
    public string DropType(ModelType type) => throw new NotSupportedException(OneSchema);
    public string? AddEnumValue(ModelType type, string value, string? after) => throw new NotSupportedException(OneSchema);
    public string CreateSequence(ModelSequence s) => throw new NotSupportedException(OneSchema);
    public string AlterSequence(ModelSequence from, ModelSequence to) => throw new NotSupportedException(OneSchema);
    public string DropSequence(ModelSequence s) => throw new NotSupportedException(OneSchema);

    /// <summary>The stored CREATE TABLE under its own name (a model without it is refused).</summary>
    public string CreateTable(ModelTable t) => CreateTableAs(t, N(t.Schema, t.Name));

    string CreateTableAs(ModelTable t, string qualifiedName)
    {
        // A SQLite model always carries the stored CREATE TABLE; one without it (a hand-made schema file) is refused
        // rather than written from parts that are not checked.
        if (t.Definition == null) throw new InvalidOperationException($"Table {t.Name} has no CREATE TABLE in the schema model, so it is not put in a script.");
        Checked(t.Definition, "TABLE", t.Name);
        var body = WithoutHeader(t.Definition).Trim().TrimEnd(';').TrimEnd();
        // SQLite keeps a comment after the table's options (… STRICT -- note): the ';' goes on a line of its own, or the
        // comment would take it in and the next step would run on in this statement (D1 review round 9).
        var last = SqliteTokenizer.Tokenize(body).LastOrDefault();
        var lineComment = last.Kind == SqliteTokenKind.Comment && last.Text.StartsWith("--", StringComparison.Ordinal);
        return $"CREATE TABLE {qualifiedName} {body}{(lineComment ? "\n" : "")};";
    }

    static string ColumnDef(ModelColumn c)
    {
        var sb = new StringBuilder(Q(c.Name));
        if (c.Type.Length > 0) sb.Append(' ').Append(c.Type);
        if (c.Identity != null) sb.Append(" PRIMARY KEY").Append(c.Identity.Contains("autoincrement", StringComparison.Ordinal) ? " AUTOINCREMENT" : "");
        if (!c.Nullable && c.Identity == null) sb.Append(" NOT NULL");
        if (c.Collation != null) sb.Append(" COLLATE ").Append(Q(c.Collation));
        if (c.Computed != null) sb.Append(" AS (").Append(c.Computed).Append(c.Persisted ? ") STORED" : ") VIRTUAL");
        else if (c.Default != null) sb.Append(" DEFAULT ").Append(c.Default);
        return sb.ToString();
    }

    public string DropTable(ModelTable t) => $"DROP TABLE {N(t.Schema, t.Name)};";
    public string AddColumn(ModelTable t, ModelColumn c) => $"ALTER TABLE {N(t.Schema, t.Name)} ADD COLUMN {ColumnDef(c)};";
    public string DropColumn(ModelTable t, ModelColumn c) => $"ALTER TABLE {N(t.Schema, t.Name)} DROP COLUMN {Q(c.Name)};";
    public string[] AlterColumn(ModelTable t, ModelColumn from, ModelColumn to) => throw new NotSupportedException(Rebuilt);
    public string? AlterColumnRefusal(ModelColumn from, ModelColumn to) => null;
    public string? DropDefault(ModelTable t, ModelColumn c) => throw new NotSupportedException(Rebuilt);
    public string? AddDefault(ModelTable t, ModelColumn c) => throw new NotSupportedException(Rebuilt);
    public bool AlterTypeNeedsDependentsDropped => false;
    public bool RenameColumnNeedsDependentsDropped => false;
    public string AddKey(ModelTable t, ModelKey k, bool primary) => throw new NotSupportedException(Rebuilt);
    public string DropConstraint(ModelTable t, string name) => throw new NotSupportedException(Rebuilt);
    public string AddCheck(ModelTable t, ModelCheck c) => throw new NotSupportedException(Rebuilt);
    public string AddFk(ModelTable t, ModelFk f) => throw new NotSupportedException(Rebuilt);

    public string CreateIndex(ModelTable t, ModelIndex i)
    {
        if (i.Definition == null) throw new InvalidOperationException($"Index {i.Name} has no definition.");
        Checked(i.Definition, "INDEX", i.Name);
        // The definition names the index bare; the script puts it in the table's schema.
        var code = SqliteTokenizer.Tokenize(i.Definition).Where(x => !x.IsTrivia).ToList();
        var at = code.FindIndex(x => x.Is("INDEX"));
        // A saved file may keep IF NOT EXISTS: the name follows it.
        if (at >= 0 && at + 3 < code.Count && code[at + 1].Is("IF") && code[at + 2].Is("NOT") && code[at + 3].Is("EXISTS")) at += 3;
        if (at < 0 || at + 1 >= code.Count) return Terminated(i.Definition.Trim().TrimEnd(';').TrimEnd());
        var name = code[at + 1];
        // schema.name: the whole qualified name is replaced.
        if (at + 3 < code.Count && code[at + 2].IsP(".")) name = code[at + 3] with { Offset = name.Offset, Length = code[at + 3].Offset + code[at + 3].Length - name.Offset };
        return Terminated(i.Definition[..name.Offset] + N(t.Schema, i.Name) + i.Definition[(name.Offset + name.Length)..].TrimEnd().TrimEnd(';').TrimEnd());
    }

    /// <summary>The statement's ';', on a line of its own after a trailing line comment (D1 review round 11).</summary>
    static string Terminated(string sql)
    {
        var tokens = SqliteTokenizer.Tokenize(sql);
        if (tokens.LastOrDefault(t => !t.IsTrivia).IsP(";")) return sql; // '…; -- c': already ended
        var last = tokens.LastOrDefault();
        return sql + (last.Kind == SqliteTokenKind.Comment && last.Text.StartsWith("--", StringComparison.Ordinal) ? "\n;" : ";");
    }

    public string DropIndex(ModelTable t, ModelIndex i) => $"DROP INDEX {N(t.Schema, i.Name)};";

    /// <summary>
    /// Every view and trigger that names a changed table goes before the change and comes back after it: SQLite checks the
    /// whole schema when a table is renamed, so one left naming a dropped table would fail the rebuild.
    /// </summary>
    public bool DependencyBlocks(ModelModule dependent) => true;
    public string? RefreshModule(ModelModule m) => null;

    // ------------------------------------------------------------------------------------------------ rebuild

    /// <summary>
    /// ALTER TABLE … ADD COLUMN, as written in the source, for columns the source has after all of the target's, in order,
    /// when SQLite allows it (sqlite.org/lang_altertable.html §5: no PRIMARY KEY, UNIQUE or REFERENCES, not a stored
    /// generated column, a NOT NULL column needs a constant non-NULL default, no CURRENT_* or parenthesized default) and
    /// when the result is the source's CREATE TABLE: the target's text with those definitions appended compares equal to
    /// it on tokens (options and every other clause included). Else null: the table is rebuilt.
    /// </summary>
    public IReadOnlyList<string>? AddColumnsInPlace(ModelTable from, ModelTable to, IReadOnlyList<ModelColumn> added)
    {
        if (from.Definition == null || to.Definition == null) return null;
        // The column text goes into the script as written: both definitions must be one CREATE TABLE, as for a rebuild.
        Checked(from.Definition, "TABLE", from.Name);
        Checked(to.Definition, "TABLE", to.Name);
        var a = SqliteTableShape.Parse(from.Definition);
        var b = SqliteTableShape.Parse(to.Definition);
        if (a == null || b == null || a.ColumnListEnd < 0 || b.Columns.Count != a.Columns.Count + added.Count) return null;
        for (var i = 0; i < a.Columns.Count; i++)
            if (!SqliteNames.Comparer.Equals(a.Columns[i].Name, b.Columns[i].Name)) return null;
        var appended = b.Columns.Skip(a.Columns.Count).ToList();
        if (!appended.Select(c => c.Name).SequenceEqual(added.Select(c => c.Name), SqliteNames.Comparer)) return null;
        foreach (var c in appended)
        {
            var code = SqliteTokenizer.Tokenize(c.Text).Where(t => !t.IsTrivia).ToList();
            if (code.Any(t => t.Is("PRIMARY") || t.Is("UNIQUE") || t.Is("REFERENCES") || t.Is("CHECK")) || (c.Generated != null && c.Stored)) return null;
            var dflt = code.FindIndex(t => t.Is("DEFAULT"));
            if (dflt >= 0 && dflt + 1 < code.Count && (code[dflt + 1].IsP("(") || code[dflt + 1].Is("CURRENT_TIME") || code[dflt + 1].Is("CURRENT_DATE") || code[dflt + 1].Is("CURRENT_TIMESTAMP"))) return null;
            var notNull = code.Where((t, i) => t.Is("NOT") && i + 1 < code.Count && code[i + 1].Is("NULL")).Any();
            if (notNull && c.Generated == null && (dflt < 0 || (dflt + 1 < code.Count && code[dflt + 1].Is("NULL")))) return null;
        }
        var expected = from.Definition[..a.ColumnListEnd] + string.Concat(appended.Select(c => ", " + c.Text)) + from.Definition[a.ColumnListEnd..];
        if (NormalizeBody(WithoutHeader(expected)) != NormalizeBody(WithoutHeader(to.Definition))) return null;
        return appended.Select(c => $"ALTER TABLE {N(from.Schema, from.Name)} ADD COLUMN {c.Text.Trim()};").ToList();
    }

    public IReadOnlyList<string> RebuildTable(ModelTable from, ModelTable to, IReadOnlyList<(string From, string To)> copy, ISet<string> takenNames)
    {
        var temp = $"_querithm_new_{to.Name}";
        for (var n = 2; takenNames.Contains(temp); n++) temp = $"_querithm_new_{to.Name}_{n.ToString(CultureInfo.InvariantCulture)}";
        takenNames.Add(temp);
        var newTable = N(from.Schema, temp);
        var oldTable = N(from.Schema, from.Name);
        var steps = new List<string> { CreateTableAs(to, newTable) };
        var into = copy.Select(c => Q(c.To)).ToList();
        var select = copy.Select(c => Q(c.From)).ToList();
        // A rowid table keeps its rows' rowids unless the new table's rowid alias is copied from a column already.
        if (RowidTable(from) && RowidTable(to) && !copy.Any(c => to.Columns.Any(x => x.Identity != null && SqliteNames.Comparer.Equals(x.Name, c.To)))
            && RowidName(from) is { } fromRowid && RowidName(to) is { } toRowid)
        {
            into.Insert(0, toRowid);
            select.Insert(0, fromRowid);
        }
        if (into.Count > 0) steps.Add($"INSERT INTO {newTable} ({string.Join(", ", into)}) SELECT {string.Join(", ", select)} FROM {oldTable};");
        // AUTOINCREMENT's high-water mark goes with the table (deleted ids are never handed out again).
        if (AutoIncrement(from) && AutoIncrement(to))
        {
            var seq = $"{Q(from.Schema)}.sqlite_sequence";
            steps.Add($"INSERT INTO {seq} (name, seq) SELECT {Lit(temp)}, seq FROM {seq} WHERE name = {Lit(from.Name)} " +
                      $"AND NOT EXISTS (SELECT 1 FROM {seq} WHERE name = {Lit(temp)});");
            steps.Add($"UPDATE {seq} SET seq = max(seq, (SELECT seq FROM {seq} WHERE name = {Lit(from.Name)})) " +
                      $"WHERE name = {Lit(temp)} AND EXISTS (SELECT 1 FROM {seq} WHERE name = {Lit(from.Name)});");
        }
        steps.Add($"DROP TABLE {oldTable};");
        steps.Add($"ALTER TABLE {newTable} RENAME TO {Q(to.Name)};");
        return steps;
    }

    static bool RowidTable(ModelTable t) => t.Definition == null || SqliteTableShape.Parse(t.Definition)?.WithoutRowid != true;
    static bool AutoIncrement(ModelTable t) => t.Definition != null && SqliteTableShape.Parse(t.Definition)?.AutoIncrement == true;

    /// <summary>A name that reaches the rowid (one no column of the table took), or null.</summary>
    static string? RowidName(ModelTable t) =>
        new[] { "rowid", "_rowid_", "oid" }.FirstOrDefault(n => !t.Columns.Any(c => SqliteNames.Comparer.Equals(c.Name, n)));

    /// <summary>
    /// The temporary table that marks a connection whose foreign keys a migration turned off: while it exists and no
    /// transaction is open, <see cref="SqliteTransactions"/> turns them on again (a cancelled or failed script, a typed
    /// ROLLBACK). A user's own PRAGMA foreign_keys = OFF leaves no mark and is left alone.
    /// </summary>
    public const string GuardTable = "_querithm_fk_guard";

    /// <summary>
    /// First BEGIN / ROLLBACK, which fails at once ("cannot start a transaction within a transaction") when the tab has
    /// a transaction open — where the PRAGMA would do nothing and the mark would outlive the script — so nothing of the
    /// script runs there; then the mark and foreign keys off.
    /// </summary>
    public string? RebuildGuard => $"BEGIN;\nROLLBACK;\nCREATE TEMP TABLE IF NOT EXISTS {Q(GuardTable)} (x);\nPRAGMA foreign_keys = OFF;";

    /// <summary>
    /// One temporary row per table with its count of foreign keys that do not match, taken when the transaction starts
    /// (0 for a table the script creates); at its end the count is taken again and a CHECK fails the statement when one
    /// went up. Rows a file already had that do not match never fail a migration that leaves them as they were.
    /// </summary>
    public (string Before, string After)? ForeignKeyCheck(IReadOnlyList<string> tables, ISet<string> existing)
    {
        if (tables.Count == 0) return null;
        var rows = string.Join(", ", tables.Select(t => existing.Contains(t)
            ? $"({Lit(t)}, (SELECT count(*) FROM pragma_foreign_key_check({Lit(t)}, 'main')))"
            : $"({Lit(t)}, 0)"));
        var before = "DROP TABLE IF EXISTS temp.\"_querithm_fk_check\";\n" +
                     "CREATE TEMP TABLE \"_querithm_fk_check\" (name TEXT PRIMARY KEY, before INTEGER NOT NULL, after INTEGER,\n" +
                     "    CONSTRAINT \"this migration leaves a foreign key that no longer matches: roll back to undo it\" CHECK (after IS NULL OR after <= before));\n" +
                     $"INSERT INTO temp.\"_querithm_fk_check\" (name, before) VALUES {rows};";
        var after = "UPDATE temp.\"_querithm_fk_check\" SET after = (SELECT count(*) FROM pragma_foreign_key_check(name, 'main'));\n" +
                    "DROP TABLE temp.\"_querithm_fk_check\";";
        return (before, after);
    }

    /// <summary>
    /// A definition from a saved model file is untrusted: it must be one CREATE TABLE / INDEX statement (no second one
    /// after a ';'), or the script is refused.
    /// </summary>
    static void Checked(string definition, string kind, string name)
    {
        var code = SqliteTokenizer.Tokenize(definition).Where(x => !x.IsTrivia).ToList();
        while (code.Count > 0 && code[^1].IsP(";")) code.RemoveAt(code.Count - 1);
        var at = code.FindIndex(x => x.Is(kind));
        if (code.Count == 0 || !code[0].Is("CREATE") || at is < 1 or > 3 || code.Any(x => x.IsP(";")))
            throw new InvalidOperationException($"The definition of {name} is not one CREATE {kind} statement, so it is not put in a script.");
    }

    // ------------------------------------------------------------------------------------------------ rename scripts

    public string RenameColumn(ModelTable t, string from, string to) => _rename.RenameColumn(t, from, to);
    public string CreateModule(ModelModule m, int targetMajor) => _rename.CreateModule(m, targetMajor);
    public bool NeedsDropBeforeCreate(ModelModule? existing, ModelModule wanted, int targetMajor) => _rename.NeedsDropBeforeCreate(existing, wanted, targetMajor);
    public string DropModule(ModelModule m) => _rename.DropModule(m);
    public string RenameObject(RefKind kind, string schema, string name, string newName) => _rename.RenameObject(kind, schema, name, newName);

    /// <summary>
    /// BEGIN IMMEDIATE (the write lock is taken first, so another writer fails it before anything ran) … COMMIT. When the
    /// script rebuilds or drops tables, foreign keys go off before it (a no-op inside a transaction, so it must come first)
    /// and back on after it.
    /// </summary>
    public string Wrap(IReadOnlyList<MigrationStep> steps, string header)
    {
        var before = steps.Where(s => s.Phase == MigrationPhase.BeforeTransaction).ToList();
        var sb = new StringBuilder(header.TrimEnd()).Append('\n');
        if (before.Count > 0)
            sb.Append("-- Foreign keys are off while it runs and checked before it commits. If a statement fails, nothing is committed:\n")
              .Append("-- roll back the transaction it leaves open; Querithm turns foreign keys back on once no transaction is open.\n")
              .Append("-- Run it with no transaction open in this tab: its first statement stops it otherwise.\n");
        sb.Append('\n');
        foreach (var s in before) sb.Append("-- ").Append(CommentText.Safe(s.Comment)).Append('\n').Append(s.Sql.TrimEnd()).Append("\n\n");
        sb.Append("BEGIN IMMEDIATE;\n\n");
        // The script is only safe whole: run from BEGIN on, without the guard, a rebuild's DROP TABLE would cascade into the
        // tables that reference it. So its first statement fails unless foreign keys really are off.
        if (before.Count > 0)
            sb.Append("-- stop unless foreign keys are off (the lines before BEGIN turn them off: run the script from its first line)\n")
              .Append("CREATE TEMP TABLE \"_querithm_fk_off\" (enforced INTEGER CONSTRAINT \"foreign keys are on: run the whole migration from its first line\" CHECK (enforced = 0));\n")
              .Append("INSERT INTO temp.\"_querithm_fk_off\" SELECT foreign_keys FROM pragma_foreign_keys;\n")
              .Append("DROP TABLE temp.\"_querithm_fk_off\";\n\n");
        foreach (var s in steps.Where(s => s.Phase != MigrationPhase.BeforeTransaction))
            sb.Append("-- ").Append(CommentText.Safe(s.Comment)).Append('\n').Append(s.Sql.TrimEnd()).Append("\n\n");
        sb.Append("COMMIT;\n");
        if (before.Count > 0) sb.Append($"\nPRAGMA foreign_keys = ON;\nDROP TABLE IF EXISTS temp.{Q(GuardTable)};\n");
        return sb.ToString();
    }
}
