namespace Querithm.Contract.Providers;

// Find usages and safe rename: references to one schema object or column in a piece of SQL, found on the
// AST (T-SQL) or tokens (PostgreSQL), never by searching text.

/// <summary>What the cursor is on, resolved against the snapshot (a column: <see cref="Schema"/>.<see cref="Name"/> is its table).</summary>
public sealed record RefTarget(RefKind Kind, string Schema, string Name, string? Column = null);

public enum RefKind { Table, View, Procedure, Function, Column, Type, Sequence }

public enum RefConfidence { Exact, Possible }

/// <summary>
/// One reference: the identifier's span in the text (quotes included), and why it is only possible. <paramref name="NotRenamed"/>:
/// the hit is listed but never rewritten (ClickHouse: a dictionary's source query or condition, a text and not a name); a rename
/// that includes it is refused with its <paramref name="Reason"/>.
/// </summary>
public sealed record RefHit(int Offset, int Length, RefConfidence Confidence, string? Reason = null, bool Definition = false, bool NotRenamed = false);

public sealed record RefScan(IReadOnlyList<RefHit> Hits, bool DynamicSql = false, bool ParseFailed = false);

/// <summary>
/// What a column rename's review lines read about one view's text (OPEN-ITEMS 2026-12-07), for the given hit offsets.
/// </summary>
/// <param name="Items">The hits that are a whole item, with no alias, of any select list (the view's own, a derived table's, a CTE's; not a subquery's in an expression, which names no column): where an output column may take the column's name.</param>
/// <param name="Naming">The hits that are such an item of the first branch of the view's own select list: those name its output columns.</param>
/// <param name="ColumnList">The view's header lists its columns (<c>CREATE VIEW v (a, b) AS …</c>): they name its output, not the items.</param>
/// <param name="OrderByAlias">The hits in the ORDER BY of the view's set operation whose name an item of the first branch gives its output column with AS: they name that output column, which the rename leaves as it is.</param>
public sealed record SelectListFacts(IReadOnlySet<int> Items, IReadOnlySet<int> Naming, bool ColumnList, IReadOnlySet<int> OrderByAlias);

/// <summary>What the finder may ask about the database: an object's columns, and the schemas holding a name.</summary>
public sealed class RefContext
{
    /// <summary>The schema an unqualified name resolves to first (dbo, public, or the module's own).</summary>
    public required string DefaultSchema { get; init; }
    /// <summary>Columns of (schema, table), or null when the table is unknown (temp table, CTE, another database).</summary>
    public required Func<string, string, IReadOnlyCollection<string>?> Columns { get; init; }
    /// <summary>The schemas that have an object with this name (for unqualified references).</summary>
    public required Func<string, IReadOnlyCollection<string>> SchemasOf { get; init; }
    /// <summary>
    /// The database the text runs in, in the catalog's spelling, or null when unknown. The PostgreSQL family reads a
    /// three-part name (<c>db.schema.t</c>) as an object of the current database only when its first part is this one
    /// (OPEN-ITEMS 2026-12-09: CockroachDB writes every name in a definition that way, and another database's table of the
    /// same schema and name counted as a usage).
    /// </summary>
    public string? Database { get; init; }
    /// <summary>
    /// The request's token: a finder that walks a large text checks it as it goes (OPEN-ITEMS 2026-12-08: a T-SQL find over
    /// 50,000 JOINs ran 16 s with no way to stop it). Throws <see cref="OperationCanceledException"/> when it fires.
    /// </summary>
    public CancellationToken Cancel { get; init; }
}

public static class RefText
{
    static bool Part(char c) => char.IsLetterOrDigit(c) || c is '_' or '$' or '@' or '#';

    /// <summary>
    /// Whether <paramref name="name"/> occurs as a whole word (case-insensitive) in the range: a cheap pre-filter before
    /// a parse. It may pass on strings and comments (the parse decides); it never fails on a real reference.
    /// </summary>
    public static bool ContainsWord(string text, string name, int start, int length)
    {
        var end = start + length;
        for (var i = text.IndexOf(name, start, length, StringComparison.OrdinalIgnoreCase); i >= 0 && i + name.Length <= end;
             i = i + 1 < end ? text.IndexOf(name, i + 1, end - i - 1, StringComparison.OrdinalIgnoreCase) : -1)
        {
            var before = i == 0 ? ' ' : text[i - 1];
            var after = i + name.Length >= text.Length ? ' ' : text[i + name.Length];
            if (!Part(before) && !Part(after)) return true;
        }
        return false;
    }

    public static bool ContainsWord(string text, string name) => ContainsWord(text, name, 0, text.Length);

    /// <summary>
    /// The whole words of <paramref name="text"/> (runs of the characters <see cref="ContainsWord(string, string)"/> counts
    /// as part of a word), case-insensitive: read once, a name made only of word characters is then looked up instead of
    /// scanned for (<see cref="MayContain"/>), with the same answer.
    /// </summary>
    public static HashSet<string> Words(string text)
    {
        var words = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < text.Length;)
        {
            if (!Part(text[i])) { i++; continue; }
            var start = i;
            while (i < text.Length && Part(text[i])) i++;
            words.Add(text[start..i]);
        }
        return words;
    }

    /// <summary>
    /// <see cref="ContainsWord(string, string)"/> through <paramref name="words"/> (<see cref="Words"/> of the same text) for a
    /// name made only of word characters; any other name is scanned for as before.
    /// </summary>
    public static bool MayContain(string text, HashSet<string> words, string name) =>
        name.Length > 0 && name.All(Part) ? words.Contains(name) : ContainsWord(text, name);
}

public interface IReferenceFinder
{
    /// <summary>Every reference to <paramref name="target"/> in <paramref name="text"/> (a module definition or a tab).</summary>
    RefScan Find(string text, RefTarget target, RefContext ctx);

    /// <summary>The schema object or column at <paramref name="offset"/>, or null when it is not one (keyword, local symbol, literal).</summary>
    RefTarget? TargetAt(string text, int offset, RefContext ctx);

    /// <summary>Spans of the local symbol at <paramref name="offset"/> (variable, parameter, CTE, alias) in its scope, or null.</summary>
    IReadOnlyList<(int Offset, int Length)>? LocalOccurrences(string text, int offset);

    /// <summary>The new name written the way <paramref name="original"/> was (bracketed, quoted or bare when it can be).</summary>
    string Rename(string original, string newName);

    /// <summary>The definition is stored parsed by the server (PostgreSQL views, BEGIN ATOMIC functions): it follows a rename by itself.</summary>
    bool ServerTracked(string definition, ObjectKind kind);

    /// <summary>
    /// Phase D6 (CockroachDB, measured v26.2): the server refuses to rename what this definition reads (a view or routine
    /// keeps a dependency on it and will not follow the rename), so a rename it reads is refused with its name rather than
    /// scripted. Default: never.
    /// </summary>
    bool BlocksRename(string definition, ObjectKind kind) => false;

    /// <summary>
    /// Phase D4 S11: the rename dialog's new name in the catalog's spelling, as the engine reads it typed (Oracle folds
    /// <c>emp2</c> to EMP2 and keeps <c>"emp2"</c> exact). Default: as typed.
    /// </summary>
    string CatalogName(string typed) => typed;

    /// <summary>
    /// Of <paramref name="offsets"/> (hits: each the last part of a column reference), those that are a whole item of the statement's
    /// own select list (a view's output columns; not a derived table's, a CTE's or a subquery's) with no alias, so the item's
    /// output column takes the column's name: a column rename writes <c>new AS old</c> there in a view it
    /// creates again, and the view keeps its output column (review of completion Phase 2 slice 1b). Default: none.
    /// One call per text: it is read once for all its hits.
    /// </summary>
    IReadOnlySet<int> UnaliasedSelectItems(string text, IReadOnlyCollection<int> offsets) => new HashSet<int>();

    /// <summary>
    /// Of <paramref name="offsets"/>, those in the ORDER BY of the statement's own set operation (<c>SELECT … UNION SELECT …
    /// ORDER BY col</c>, parenthesised or not), which can name only output columns: where there is one, the rename writes no
    /// <c>new AS old</c> in that text (which output names stay would depend on every branch). Default: none.
    /// </summary>
    IReadOnlySet<int> SetOperationOrderItems(string text, IReadOnlyCollection<int> offsets) => new HashSet<int>();

    /// <summary>
    /// The select-list facts of <paramref name="text"/> for <paramref name="offsets"/> (see <see cref="SelectListFacts"/>), or
    /// null when the finder cannot tell: the rename's review lines then count every hit. Default: null.
    /// </summary>
    SelectListFacts? SelectList(string text, IReadOnlyCollection<int> offsets) => null;

    /// <summary>
    /// Phase D5 (ClickHouse): why renaming <paramref name="target"/> cannot be scripted safely because of this module
    /// (<paramref name="label"/>, schema.name), which references it with <paramref name="hits"/> — a materialized view that
    /// writes into the renamed table, a live view whose query cannot be changed in place — or null. The rename is then refused
    /// with the reason before any script is made; find usages still lists the hits. Default: none.
    /// </summary>
    string? RenameRefusal(string definition, string label, RefTarget target, IReadOnlyList<RefHit> hits) => null;
}
