using Querithm.Intelligence.PgSql;

namespace Querithm.Intelligence.Cassandra;

/// <summary>
/// The words of CQL that change how a name is written (plan §10.4, tried one by one on 4.1 and 5.0). Most keywords are
/// plain names too (<c>key</c>, <c>type</c>, <c>values</c>), so a list of all keywords would quote far more than needed.
/// </summary>
public static class CqlKeywords
{
    static HashSet<string> Set(string words) => new(words.Split(' '), StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The 59 words no keyspace, table, column or alias can have without quotes, the same on 4.1 and 5.0. <c>true</c> and
    /// <c>false</c> are missing in the server's own list of reserved words.
    /// </summary>
    static readonly HashSet<string> Reserved = Set(
        "add allow alter and apply asc authorize batch begin by columnfamily create delete desc describe drop entries execute false " +
        "from full grant if in index infinity insert into is keyspace limit materialized modify nan norecursive not null of on or order " +
        "primary rename revoke schema select set table to token true truncate unlogged update use using view where with");

    /// <summary>
    /// Words a user type cannot have without quotes either: the native types, a few functions (<c>maxwritetime</c> from 5.0), and names the
    /// server keeps for types it may have one day (<c>complex</c>), which are no keywords.
    /// </summary>
    static readonly HashSet<string> NotTypeNames = Set(
        "ascii bigint bitstring blob boolean byte cast complex count counter date decimal distinct double duration enum float inet int interval json macaddr " +
        "maxwritetime smallint text time timestamp timeuuid tinyint ttl uuid varchar varint writetime");

    /// <summary>Words a function or an aggregate cannot have without quotes either.</summary>
    static readonly HashSet<string> NotRoutineNames = Set("cast distinct json key maxwritetime ttl writetime");

    /// <summary>The native types, and the collections and tuples that hold others. <c>vector</c> is from 5.0.</summary>
    public static readonly IReadOnlyList<string> Types =
    [
        "ascii", "bigint", "blob", "boolean", "counter", "date", "decimal", "double", "duration", "float", "inet", "int", "smallint", "text",
        "time", "timestamp", "timeuuid", "tinyint", "uuid", "varchar", "varint", "frozen", "list", "map", "set", "tuple", "vector",
    ];

    static readonly HashSet<string> TypeWords = new(Types, StringComparer.OrdinalIgnoreCase);

    /// <summary>Whether a bare word in a type is one of <see cref="Types"/>, not a user type's name.</summary>
    public static bool IsType(string word) => TypeWords.Contains(word);

    public static bool IsReserved(string word) => Reserved.Contains(word);

    /// <summary>A name CQL reads bare as itself: lower case, since an unquoted name is folded.</summary>
    public static bool IsPlainName(string name)
    {
        if (name.Length == 0 || name[0] is not (>= 'a' and <= 'z')) return false;
        foreach (var c in name)
            if (c is not ((>= 'a' and <= 'z') or (>= '0' and <= '9') or '_')) return false;
        return !Reserved.Contains(name);
    }

    /// <summary>A keyspace, table, column, index or role name as generated CQL writes it: bare when it can be, else in double quotes.</summary>
    public static string Name(string name) => IsPlainName(name) ? name : CqlTokenizer.Quote(name);

    /// <summary>A user type's name as generated CQL writes it: more words need quotes there.</summary>
    public static string TypeName(string name) => IsPlainName(name) && !NotTypeNames.Contains(name) ? name : CqlTokenizer.Quote(name);

    /// <summary>A function's or an aggregate's name as generated CQL writes it: some words need quotes there that a table's name does not.</summary>
    public static string RoutineName(string name) => IsPlainName(name) && !NotRoutineNames.Contains(name) ? name : CqlTokenizer.Quote(name);

    /// <summary>A token that can stand for a name: quoted, or a word that is not reserved.</summary>
    internal static bool IsName(PgToken t) => t.Kind == PgTokenKind.QuotedIdent || (t.Kind == PgTokenKind.Word && !Reserved.Contains(t.Text));
}
