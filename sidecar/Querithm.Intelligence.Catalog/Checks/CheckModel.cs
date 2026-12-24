using System.Runtime.CompilerServices;
using Querithm.Contract;

namespace Querithm.Intelligence.Checks;

/// <summary>When an engine refuses a column that a grouped query neither groups by nor aggregates.</summary>
public enum GroupByRule
{
    /// <summary>Never (SQLite; MySQL / MariaDB / TiDB without ONLY_FULL_GROUP_BY).</summary>
    None,
    /// <summary>Always: what GROUP BY names is all a query may read (SQL Server, Oracle, DuckDB, ClickHouse, MariaDB).</summary>
    Strict,
    /// <summary>Unless GROUP BY holds the primary key of the column's table (PostgreSQL, CockroachDB).</summary>
    PrimaryKey,
    /// <summary>Unless the column depends on what GROUP BY names: through a key, an equality or a constant (MySQL, TiDB).</summary>
    Dependent,
}

/// <summary>The clause a <see cref="CheckRef"/> stands in, as far as the rules tell them apart.</summary>
public enum CheckClause { Select, On, Where, GroupBy, Having, OrderBy, Set, Insert, Other }

/// <summary>
/// One row source of a query as its front end resolved it (the statement reader of the token engines, ScriptDom for T-SQL).
/// </summary>
public sealed class CheckSource
{
    /// <summary>What qualifies its columns: the alias, else the table's name. Null: nothing does.</summary>
    public string? Label { get; init; }
    /// <summary>The label as the statement writes it (quotes and all), for a quick fix.</summary>
    public string LabelText { get; init; } = "";
    public bool Aliased { get; init; }
    /// <summary>A named table's last name part and the qualifier before it, as the engine reads them.</summary>
    public string? TableName { get; init; }
    public string? TableSchema { get; init; }
    /// <summary>The snapshot's table or view behind it (a synonym's target), when it is one.</summary>
    public SnapObject? Table { get; init; }
    /// <summary>Every column it has; null when that is not known for certain (then nothing is said about names it may hold).</summary>
    public IReadOnlyCollection<string>? Columns { get; init; }
    /// <summary>
    /// Tables of this name stand in several schemas, and the session's search path decides: <see cref="Columns"/> is what any
    /// of them has, so a column that is not there is missing whichever it is, and nothing else is certain.
    /// </summary>
    public bool Several { get; init; }
    /// <summary>Where it stands in the text: a join's ON sees the sources before it.</summary>
    public int Offset { get; init; }
    /// <summary>Which element of a comma-separated FROM list it is in: a join's ON sees its own element only.</summary>
    public int Element { get; init; }

    internal bool Has(string column, StringComparer names) => Columns is { } c && (c is HashSet<string> set && ReferenceEquals(set.Comparer, names) ? set.Contains(column) : c.Contains(column, names));
}

/// <summary>The sources a name may reach at one query level, and the level around it.</summary>
public sealed class CheckScope
{
    public CheckScope? Outer { get; init; }
    public required IReadOnlyList<CheckSource> Sources { get; init; }
    /// <summary>The level is not fully understood: a name it does not have may still be one.</summary>
    public bool Open { get; init; }
}

/// <summary>One column reference: its dotted name's parts as the engine reads them and where each stands.</summary>
public sealed class CheckRef
{
    public required string[] Parts { get; init; }
    public required (int Start, int End)[] Spans { get; init; }
    public required CheckClause Clause { get; init; }
    /// <summary><c>q.*</c>: every part is the qualifier.</summary>
    public bool Star { get; init; }
    /// <summary>The left side of an assignment, or a name of an INSERT's column list.</summary>
    public bool Target { get; init; }
    /// <summary>An argument of an aggregate of its own query.</summary>
    public bool InAggregate { get; init; }
    /// <summary>Inside a window, or a call that could be a user-defined aggregate: GROUP BY says nothing about it.</summary>
    public bool Shielded { get; init; }
    /// <summary>It may be something else than a column (a whole row, a system column, a text): never called unknown.</summary>
    public bool Doubtful { get; init; }
    /// <summary>The clause may name a select-list alias here, and one of that name exists: it is that.</summary>
    public bool NamesOutput { get; init; }
    /// <summary>The select item it is in (-1: none).</summary>
    public int Item { get; init; } = -1;
    /// <summary>In a join's ON: the offset of the ON, and its element of the FROM list.</summary>
    public int OnOffset { get; init; } = -1;
    public int OnElement { get; init; }

    public string Name => Parts[^1];
    public (int Start, int End) NameSpan => Spans[^1];
    public (int Start, int End) Span => (Spans[0].Start, Spans[^1].End);
}

/// <summary>How a query groups its rows.</summary>
public sealed class CheckGrouping
{
    /// <summary>It has a GROUP BY; false: aggregates alone make it one group.</summary>
    public bool Written { get; init; }
    /// <summary>Select items GROUP BY names by position or alias.</summary>
    public IReadOnlySet<int> Items { get; init; } = new HashSet<int>();
    /// <summary>Where a missing column is added: after the last GROUP BY item, or where a new GROUP BY goes (-1: no fix).</summary>
    public int InsertAt { get; init; } = -1;
    /// <summary>
    /// What a fix groups by for a column of each select item: the item's whole expression, so that there are no more groups than the
    /// list shows; null where the column alone can be grouped (the item holds an aggregate, a window or a query).
    /// </summary>
    public IReadOnlyList<string?> Expressions { get; init; } = [];
    /// <summary>The text before a new GROUP BY: a space, or a line break and the statement's indentation.</summary>
    public string Lead { get; init; } = " ";
    /// <summary>What the conditions that hold for every row say (MySQL's dependences): a column has one value where those beside it have; none beside it: a constant.</summary>
    public IReadOnlyList<(CheckRef Column, IReadOnlyList<CheckRef> On)> Follows { get; init; } = [];
}

/// <summary>One query or DML statement of the text with everything the rules need.</summary>
public sealed class CheckQuery
{
    public required CheckScope Scope { get; init; }
    public required IReadOnlyList<CheckRef> Refs { get; init; }
    /// <summary>A USING or NATURAL join merges columns: a bare name in two sources may be one column.</summary>
    public bool Merges { get; init; }
    /// <summary>The select list's aliases.</summary>
    public IReadOnlySet<string> Aliases { get; init; } = new HashSet<string>();
    /// <summary>Its aliases and column names: what ORDER BY takes before a table's column.</summary>
    public IReadOnlySet<string> Outputs { get; init; } = new HashSet<string>();
    /// <summary>The tables a <see cref="CheckRef.Target"/> may belong to (null: not known).</summary>
    public IReadOnlyList<CheckSource>? Targets { get; init; }
    public CheckGrouping? Grouping { get; init; }
    /// <summary>A query a table could be joined to: never part of an UPDATE, a DELETE or an upsert, where a join would change what is written.</summary>
    public bool TakesJoins { get; init; }
    /// <summary>It is, or is part of, a statement that changes rows: what a fix gets wrong there is written.</summary>
    public bool Writes { get; init; }
}

/// <summary>A table or view the statement names that the schema does not have.</summary>
/// <param name="Written">As the statement writes it, its schema included.</param>
/// <param name="Name">Its last part, as the engine reads it.</param>
/// <param name="Span">Where the last part stands.</param>
/// <param name="In">The schema it was looked for in, when that is not the request's own (a CQL name of another keyspace).</param>
/// <param name="Names">The names of <paramref name="In"/> it may be a slip of.</param>
public sealed record MissingTable(string Written, string Name, (int Start, int End) Span, SchemaSnapshot? In = null, Func<IEnumerable<string>>? Names = null);

/// <summary>What the rules know about the engine and the schema of one request.</summary>
public sealed class CheckFacts
{
    public required string Text { get; init; }
    public required SchemaSnapshot Snapshot { get; init; }
    /// <summary>How column names and labels compare.</summary>
    public required StringComparer Names { get; init; }
    public required StringComparer Labels { get; init; }
    /// <summary>A name as the statement must write it.</summary>
    public required Func<string, string> Quote { get; init; }
    /// <summary>The base table or view [schema.]name reaches here, or null when it reaches none for certain.</summary>
    public required Func<string?, string, SnapObject?> FindTable { get; init; }
    /// <summary>A table as a statement here must write it: with its schema where its name alone does not reach it.</summary>
    public required Func<SnapObject, string> Written { get; init; }
    /// <summary>Tables and views a bare name can reach, for the nearest name.</summary>
    public required Func<IEnumerable<string>> TableNames { get; init; }
    public GroupByRule GroupBy { get; init; }
    /// <summary>A bare name two sources have is refused (ClickHouse picks one).</summary>
    public bool RefusesAmbiguous { get; init; } = true;
    /// <summary>Only between tables: from an APPLY, or a query whose * repeats a name, Oracle picks a column by itself (measured on 26ai).</summary>
    public bool AmbiguousAmongTablesOnly { get; init; }
    /// <summary>A bare name inside OVER ( … ) is first a column the select list has (MySQL) or a function's argument there (MariaDB), whatever the tables have: never called ambiguous.</summary>
    public bool WindowsReadSelectList { get; init; }
    /// <summary>The engine refuses a qualified SET column; the name it goes by in the message.</summary>
    public string? BareSetTarget { get; init; }
    /// <summary><c>a.b</c> may be a field b of a column a.</summary>
    public bool DottedColumns { get; init; }
    /// <summary>Two columns of a subquery that show one column of a table are one for GROUP BY (CockroachDB, measured on 26.2).</summary>
    public bool SeesThroughSubqueries { get; init; }
    /// <summary><c>a.b</c> may be a package's function or constant (Oracle), and packages are not all known.</summary>
    public bool PackagesQualify { get; init; }
    /// <summary>A FROM item's table name qualifies its columns although it has an alias (ClickHouse).</summary>
    public bool TableNameBesideAlias { get; init; }
    /// <summary>A name that is no column but may be read as a call (PostgreSQL <c>t.fn</c>, Oracle <c>fn</c>).</summary>
    public Func<string, bool> IsRoutine { get; init; } = static _ => false;

    internal SnapshotKeys Keys => _keys ??= SnapshotKeys.Of(Snapshot);
    SnapshotKeys? _keys;
}

/// <summary>A snapshot's foreign keys by table, built once per snapshot and only when a join is looked for.</summary>
sealed class SnapshotKeys
{
    static readonly ConditionalWeakTable<SchemaSnapshot, SnapshotKeys> Cache = new();

    public static SnapshotKeys Of(SchemaSnapshot snapshot) => Cache.GetValue(snapshot, static s => new SnapshotKeys(s));

    SnapshotKeys(SchemaSnapshot s)
    {
        ByTable = s.Fks.SelectMany(f => f.Parent == f.Referenced ? new[] { (f.Parent, f) } : [(f.Parent, f), (f.Referenced, f)]).ToLookup(x => x.Item1, x => x.Item2);
        foreach (var o in s.Objects) ById.TryAdd(o.Id, o);
    }

    /// <summary>The foreign keys a table is part of, either side.</summary>
    public ILookup<long, SnapFk> ByTable { get; }
    public Dictionary<long, SnapObject> ById { get; } = [];
}

/// <summary>How much of a document one lang.check request reads for mistakes, on every engine.</summary>
public static class CheckWindow
{
    /// <summary>Characters of a document one request checks: a longer one around the text in view.</summary>
    public const int MaxChecked = 200_000;
    /// <summary>A statement longer than this is data (an INSERT of many rows), not checked.</summary>
    public const int MaxStatement = 60_000;

    /// <summary>
    /// The part of the text one request checks: the range asked for (a notebook cell after the cells above it), all of it
    /// when none is; of a long text the part in view, with as much before and after it as fits.
    /// </summary>
    public static (int From, int To) Of(int length, int? from, int? to)
    {
        if (length <= MaxChecked) return (Math.Clamp(from ?? 0, 0, length), Math.Clamp(to ?? length, 0, length));
        var start = Math.Clamp(from ?? 0, 0, length);
        var end = Math.Clamp(to ?? start, start, Math.Min(length, start + MaxChecked));
        start = Math.Max(0, Math.Min(start - (MaxChecked - (end - start)) / 2, length - MaxChecked));
        return (start, start + MaxChecked);
    }
}
