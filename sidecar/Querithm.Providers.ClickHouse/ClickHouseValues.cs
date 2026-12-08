using System.Collections;
using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.Unicode;
using ClickHouse.Driver.Numerics;
using ClickHouse.Driver.Types.Grammar;
using Querithm.Contract.Providers;

namespace Querithm.Providers.ClickHouse;

/// <summary>
/// ClickHouse values → Arrow (Phase D5, §5 type mapping). The driver reads RowBinary into CLR values; where those or the
/// default mapping would lose something, the column is described here (<see cref="IDbProvider.DescribeColumns"/>):
/// <list type="bullet">
/// <item>Int8–Int64, Float32 / Float64 / BFloat16, Bool, UInt8, UInt32 (as Int64): Arrow's own types. UInt16, UInt64, Int128 /
/// UInt128 / Int256 / UInt256: exact text marked numeric (<c>q:numeric</c>), as MySQL's unsigned BIGINT.</item>
/// <item>Decimal(P, S): Decimal128(P, S) up to 38 digits (read exactly through the driver's ClickHouseDecimal); beyond, exact
/// text marked numeric.</item>
/// <item>DateTime / DateTime64(0–6): the instant as Timestamp(µs, UTC) with the offset of the column's time zone at that instant
/// (a ClickHouse DateTime is an instant). DateTime64(7): exact text with the offset. DateTime64 / Time64 with 8–9 digits,
/// at any depth: the driver reads 100 ns ticks, so the statement runs again with such a column as ClickHouse's own text
/// (<see cref="ClickHouseQueryCommand"/>, §16 "ClickHouse DateTime64(8–9)").</item>
/// <item>Date / Date32: Date32. Time / Time64: text as ClickHouse prints it (hours past 24, a sign).</item>
/// <item>String, FixedString: a String is bytes. Results the user sees read them as bytes (<see cref="ClickHouseHttpConnection.Exact"/>)
/// into a dynamic column: text when they are UTF-8, a blob (hex, storage class 4) when not. Inside an array, map or tuple the
/// literal writes a byte that is not UTF-8 as <c>\xHH</c>, as ClickHouse does. Variant / Dynamic: a dynamic column too.</item>
/// <item>Enum, UUID, IPv4 / IPv6: text.</item>
/// <item>Array, Tuple, Map, Nested, Variant, Dynamic, JSON and the geo types: one text cell in ClickHouse's own literal syntax
/// (<c>[1, NULL, 3]</c>, <c>(1, 'a')</c>, <c>{'k': 1}</c>), every element as exact as a top-level value; Querithm's Arrow
/// frames have no nested types, so this is the lossless fallback.</item>
/// </list>
/// </summary>
internal static class ClickHouseValues
{
    /// <summary>The type without the wrappers that change nothing for the value (Nullable, LowCardinality).</summary>
    public static string Bare(string type)
    {
        var t = type.Trim();
        while (true)
        {
            if (Unwrap(t, "Nullable(") is { } a) { t = a; continue; }
            if (Unwrap(t, "LowCardinality(") is { } b) { t = b; continue; }
            // Review round 1: SimpleAggregateFunction(f, T) holds a T (AggregatingMergeTree columns).
            if (Unwrap(t, "SimpleAggregateFunction(") is { } c && LastArgument(c) is { } inner) { t = inner; continue; }
            return t;
        }
    }

    /// <summary>The text after the last top-level comma of an argument list (<c>groupArrayArray(10), Array(String)</c> → Array(String)).</summary>
    internal static string? LastArgument(string args)
    {
        var depth = 0;
        var quoted = false;
        var cut = -1;
        for (var i = 0; i < args.Length; i++)
        {
            var c = args[i];
            if (quoted) { if (c == '\\') i++; else if (c == '\'') quoted = false; continue; }
            if (c == '\'') quoted = true;
            else if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (c == ',' && depth == 0) cut = i;
        }
        return cut < 0 ? null : args[(cut + 1)..].Trim();
    }

    static string? Unwrap(string t, string prefix) =>
        t.StartsWith(prefix, StringComparison.Ordinal) && t.EndsWith(')') ? t[prefix.Length..^1].Trim() : null;

    /// <summary>The name before its arguments: "DateTime64" for "DateTime64(3, 'UTC')".</summary>
    public static string Head(string bare)
    {
        var p = bare.IndexOf('(');
        return (p < 0 ? bare : bare[..p]).Trim();
    }

    /// <summary>A DateTime64's precision (its first argument), or null.</summary>
    static int? Precision(string bare)
    {
        var open = bare.IndexOf('(');
        if (open < 0) return null;
        var end = bare.IndexOfAny([',', ')'], open);
        return end > open && int.TryParse(bare.AsSpan(open + 1, end - open - 1).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var p) ? p : null;
    }

    public static IReadOnlyList<ColumnShape?> Describe(DbDataReader reader)
    {
        IReadOnlyList<DbColumn>? schema = null;
        try { schema = reader.GetColumnSchema(); } catch (NotSupportedException) { /* no schema: names only */ }
        OriginalTypes.TryGetValue(reader, out var original);
        var shapes = new ColumnShape?[reader.FieldCount];
        for (var i = 0; i < reader.FieldCount; i++)
        {
            var type = reader.GetDataTypeName(i);
            var shape = Shape(type, schema != null && i < schema.Count ? schema[i] : null);
            // A column run again as text still says what it is: DateTime64(9, 'UTC'), not String.
            if (shape != null && original != null && i < original.Length && original[i] != type) shape = shape with { TypeName = original[i] };
            shapes[i] = shape;
        }
        return shapes;
    }

    /// <summary>The types the first response named, for a result that ran again with some columns as text.</summary>
    static readonly ConditionalWeakTable<DbDataReader, string[]> OriginalTypes = new();

    internal static void RememberTypes(DbDataReader reader, string[] types) => OriginalTypes.AddOrUpdate(reader, types);

    /// <summary>
    /// The ordinals a result must run again with as text: a DateTime64 / Time64 with more than 7 fraction digits at any depth,
    /// a Dynamic at any depth (it may hold one, and the header cannot say), and a JSON / Object at any depth unless JSON
    /// already travels as text (<paramref name="jsonAsText"/>). Lead review 2: measured cost in §16 "ClickHouse DateTime64(8–9)".
    /// </summary>
    internal static List<int> NeedsText(DbDataReader reader, bool jsonAsText)
    {
        var list = new List<int>();
        for (var i = 0; i < reader.FieldCount; i++)
            if (NeedsText(TypeNode(reader.GetDataTypeName(i)), jsonAsText)) list.Add(i);
        return list;
    }

    static bool NeedsText(SyntaxTreeNode node, bool jsonAsText)
    {
        var head = NodeHead(node);
        if (head == "Dynamic") return true;
        if (!jsonAsText && (head.Equals("JSON", StringComparison.OrdinalIgnoreCase) || head.Equals("Object", StringComparison.OrdinalIgnoreCase))) return true;
        if (BeyondTicks(node)) return true;
        if (head is not ("Nullable" or "LowCardinality" or "Array" or "Map" or "Tuple" or "Nested" or "Variant" or "SimpleAggregateFunction")) return false;
        foreach (var c in node.ChildNodes)
            if (NeedsText(c, jsonAsText)) return true;
        return false;
    }

    /// <summary>The ordinals whose type holds a DateTime64 or Time64 with more than 7 fraction digits, at any depth.</summary>
    internal static List<int> BeyondTicks(DbDataReader reader)
    {
        var list = new List<int>();
        for (var i = 0; i < reader.FieldCount; i++)
            if (BeyondTicks(TypeNode(reader.GetDataTypeName(i)))) list.Add(i);
        return list;
    }

    static bool BeyondTicks(SyntaxTreeNode node)
    {
        var head = NodeHead(node);
        if (head is "DateTime64" or "Time64" && node.ChildNodes.Count > 0
            && int.TryParse(node.ChildNodes[0].Value.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p > 7)
            return true;
        // Enum labels and time zones are arguments, not types: only these heads have type children.
        if (head is not ("Nullable" or "LowCardinality" or "Array" or "Map" or "Tuple" or "Nested" or "Variant" or "SimpleAggregateFunction")) return false;
        foreach (var c in node.ChildNodes)
            if (BeyondTicks(c)) return true;
        return false;
    }

    // ---- type trees (the driver's own type grammar), cached per type text ----

    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SyntaxTreeNode> Trees = new(StringComparer.Ordinal);

    internal static SyntaxTreeNode TypeNode(string type)
    {
        if (Trees.TryGetValue(type, out var node)) return node;
        try { node = Parser.Parse(type); }
        catch (Exception) { node = new SyntaxTreeNode { Value = type }; } // an unparsable type: read without a type
        if (Trees.Count > 4096) Trees.Clear();
        return Trees[type] = node;
    }

    /// <summary>"Array" for <c>Array(…)</c>; the type of a named tuple element (<c>a String</c> → String).</summary>
    static string NodeHead(SyntaxTreeNode node)
    {
        var v = node.Value.Trim();
        var space = v.LastIndexOf(' ');
        return space < 0 ? v : v[(space + 1)..];
    }

    static SyntaxTreeNode Plain(SyntaxTreeNode node)
    {
        while (true)
        {
            var head = NodeHead(node);
            if (head is "Nullable" or "LowCardinality" && node.ChildNodes.Count == 1) node = node.ChildNodes[0];
            else if (head == "SimpleAggregateFunction" && node.ChildNodes.Count >= 2) node = node.ChildNodes[^1];
            else return node;
        }
    }

    static bool IsStringType(SyntaxTreeNode node) => NodeHead(Plain(node)) is "String" or "FixedString";

    static bool IsByteArray(SyntaxTreeNode node)
    {
        var p = Plain(node);
        return NodeHead(p) == "Array" && p.ChildNodes.Count == 1 && NodeHead(Plain(p.ChildNodes[0])) == "UInt8";
    }

    /// <summary>A String cell: text when its bytes are UTF-8, the bytes themselves (a blob) when not.</summary>
    internal static object? StringValue(DbDataReader reader, int ordinal) => Bytes(reader.GetValue(ordinal));

    static object? Bytes(object? value) => value switch
    {
        byte[] b => Utf8.IsValid(b) ? Encoding.UTF8.GetString(b) : b,
        DBNull => null,
        _ => value,
    };

    /// <summary>
    /// A Variant / Dynamic cell: numbers keep their storage class, a String's bytes are text or a blob, anything else is its
    /// literal. The driver returns both a String and an Array(UInt8) as bytes: a Variant says which it can be; in a Dynamic,
    /// bytes are read as a String (§16).
    /// </summary>
    internal static object? DynamicValue(object? value, SyntaxTreeNode node) => value switch
    {
        null or DBNull => null,
        byte[] b when Plain(node) is var p && NodeHead(p) == "Variant" && IsByteArrayText(p) => Literal(b, ByteArrayNode, 0),
        byte[] b => Bytes(b),
        long or int or short or sbyte or byte or ulong or uint or ushort or double or float or decimal or string => value,
        _ => Top(value, node),
    };

    static readonly SyntaxTreeNode ByteArrayNode = Parser.Parse("Array(UInt8)");

    internal static ColumnShape? Shape(string type, DbColumn? column)
    {
        var bare = Bare(type);
        var head = Head(bare);
        switch (head)
        {
            case "Int8" or "Int16" or "Int32" or "Int64" or "UInt8" or "UInt32" or "Float32" or "Float64" or "BFloat16" or "Bool" or "UUID"
                or "Enum8" or "Enum16" or "IPv4" or "IPv6" or "UInt64" or "Int128" or "UInt128" or "Int256" or "UInt256":
                return null; // the default mapping is exact (wide integers: exact text marked numeric)
            case "String" or "FixedString":
                return new ColumnShape(typeof(string), type, ColumnHint.Dynamic) { ReadDynamic = StringValue };
            case "Variant" or "Dynamic":
                {
                    var node = TypeNode(bare);
                    return new ColumnShape(typeof(string), type, ColumnHint.Dynamic) { ReadDynamic = (r, i) => DynamicValue(r.GetValue(i), node) };
                }
            case "UInt16":
                return new ColumnShape(typeof(ushort), type, ColumnHint.ProviderString);
            case "Date" or "Date32":
                return new ColumnShape(typeof(DateOnly), type);
            case "DateTime" or "DateTime32":
                return new ColumnShape(typeof(DateTimeOffset), type) { ReadOffset = Offset };
            case "DateTime64":
                return Precision(bare) is <= 6 ? new ColumnShape(typeof(DateTimeOffset), type) { ReadOffset = Offset } : new ColumnShape(typeof(string), type, ColumnHint.ProviderString);
            case "Decimal" or "Decimal32" or "Decimal64" or "Decimal128" or "Decimal256":
                {
                    var p = column?.NumericPrecision;
                    var s = column?.NumericScale;
                    return p is > 0 and <= 38 && s is >= 0 && s <= p
                        ? new ColumnShape(typeof(decimal), type, Precision: p, Scale: s)
                        : new ColumnShape(typeof(decimal), type, ColumnHint.ProviderString);
                }
            default:
                // Nested, semi-structured, geo, Time, Nothing and anything newer: ClickHouse literal text.
                return new ColumnShape(typeof(string), type, ColumnHint.ProviderString);
        }
    }

    /// <summary>The instant and its zone's offset, through the driver's own accessor (its GetFieldValue&lt;DateTimeOffset&gt; casts and fails).</summary>
    static DateTimeOffset Offset(DbDataReader reader, int ordinal) =>
        reader is global::ClickHouse.Driver.ADO.Readers.ClickHouseDataReader ch ? ch.GetDateTimeOffset(ordinal) : reader.GetFieldValue<DateTimeOffset>(ordinal);

    /// <summary>The value of a column <see cref="Shape"/> sent as text (or a decimal beyond System.Decimal), exact.</summary>
    public static string? Text(DbDataReader reader, int ordinal)
    {
        if (reader.IsDBNull(ordinal)) return null;
        var bare = Bare(reader.GetDataTypeName(ordinal));
        if (Head(bare) == "DateTime64")
        {
            var v = Offset(reader, ordinal);
            return DateTimeText(v, Math.Min(Precision(bare) ?? 7, 7));
        }
        return Top(reader.GetValue(ordinal), TypeNode(bare));
    }

    /// <summary>A top-level cell: a string as itself (not quoted), anything else as its literal, read by its type.</summary>
    internal static string Top(object? value, SyntaxTreeNode? type = null) => value switch
    {
        null or DBNull => "",
        string s => s,
        // JSON read as text (lead review 2) arrives as bytes on the exact connection; the server writes valid UTF-8.
        byte[] b when type != null && NodeHead(Plain(type)) is var h && (h.Equals("JSON", StringComparison.OrdinalIgnoreCase) || h.Equals("Object", StringComparison.OrdinalIgnoreCase)) =>
            Utf8.IsValid(b) ? Encoding.UTF8.GetString(b) : QuoteBytes(b),
        JsonNode j => j.ToJsonString(),
        TimeSpan t => TimeText(t),
        IPAddress ip => ip.ToString(),
        Guid g => g.ToString("D"),
        _ => type != null ? Literal(value, type, 0) : Literal(value, 0),
    };

    /// <summary>
    /// The literal of a value read by its ClickHouse type: a String read as bytes is quoted with <c>\xHH</c> for every byte
    /// that is not UTF-8 (never as the numbers of an Array(UInt8), which the driver also returns as bytes).
    /// </summary>
    internal static string Literal(object? value, SyntaxTreeNode type, int depth)
    {
        if (depth > MaxDepth) return "…";
        var node = Plain(type);
        var head = NodeHead(node);
        switch (head)
        {
            case "String" or "FixedString" when value is byte[] b:
                return QuoteBytes(b);
            case "Array" when node.ChildNodes.Count == 1 && value is IEnumerable list and not string:
                return Join("[", list, _ => node.ChildNodes[0], "]", depth);
            case "Nested" when value is IEnumerable rows and not string:
                {
                    var row = new SyntaxTreeNode { Value = "Tuple" };
                    foreach (var c in node.ChildNodes) row.ChildNodes.Add(c);
                    return Join("[", rows, _ => row, "]", depth);
                }
            case "Map" when node.ChildNodes.Count == 2 && value is IDictionary map:
                {
                    var sb = new StringBuilder("{");
                    var first = true;
                    foreach (DictionaryEntry e in map)
                    {
                        if (!first) sb.Append(", ");
                        first = false;
                        sb.Append(Literal(e.Key, node.ChildNodes[0], depth + 1)).Append(": ").Append(Literal(e.Value, node.ChildNodes[1], depth + 1));
                    }
                    return sb.Append('}').ToString();
                }
            case "Tuple" when value is ITuple tuple:
                {
                    var items = new string[tuple.Length];
                    for (var i = 0; i < tuple.Length; i++)
                        items[i] = i < node.ChildNodes.Count ? Literal(tuple[i], node.ChildNodes[i], depth + 1) : Literal(tuple[i], depth + 1);
                    return "(" + string.Join(", ", items) + ")";
                }
            case "Variant" or "Dynamic" when value is byte[] b:
                return head == "Variant" && IsByteArrayText(node) ? Literal(b, ByteArrayNode, depth) : QuoteBytes(b);
            default:
                return Literal(value, depth);
        }
    }

    /// <summary>A Variant that can hold only Array(UInt8), not a String: its bytes were written as the array's literal.</summary>
    static bool IsByteArrayText(SyntaxTreeNode variant) => variant.ChildNodes.Any(IsByteArray) && !variant.ChildNodes.Any(IsStringType);

    static string Join(string open, IEnumerable items, Func<object?, SyntaxTreeNode> typeOf, string close, int depth)
    {
        var sb = new StringBuilder(open);
        var first = true;
        foreach (var item in items)
        {
            if (!first) sb.Append(", ");
            first = false;
            sb.Append(Literal(item, typeOf(item), depth + 1));
        }
        return sb.Append(close).ToString();
    }

    const int MaxDepth = 64;

    /// <summary>ClickHouse's literal for a value at any depth, exact: strings quoted and escaped, numbers in invariant round-trip form.</summary>
    internal static string Literal(object? value, int depth)
    {
        if (depth > MaxDepth) return "…";
        switch (value)
        {
            case null or DBNull: return "NULL";
            case string s: return Quote(s);
            case bool b: return b ? "true" : "false";
            case float f: return Real(f);
            case double d: return Real(d);
            case ClickHouseDecimal cd: return cd.ToString(CultureInfo.InvariantCulture);
            case decimal m: return m.ToString(CultureInfo.InvariantCulture);
            case BigInteger bi: return bi.ToString(CultureInfo.InvariantCulture);
            case DateTimeOffset dto: return "'" + DateTimeText(dto, 7) + "'";
            case DateTime dt: return "'" + dt.ToString("yyyy-MM-dd HH:mm:ss.FFFFFFF", CultureInfo.InvariantCulture).TrimEnd('.') + "'";
            case DateOnly d: return "'" + d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + "'";
            case TimeSpan ts: return "'" + TimeText(ts) + "'";
            case Guid g: return "'" + g.ToString("D") + "'";
            case IPAddress ip: return "'" + ip + "'";
            case JsonNode j: return j.ToJsonString();
            case byte[] bytes: return "[" + string.Join(", ", bytes.Select(b => b.ToString(CultureInfo.InvariantCulture))) + "]"; // Array(UInt8)
            case IDictionary map:
                {
                    var sb = new StringBuilder("{");
                    var first = true;
                    foreach (DictionaryEntry e in map)
                    {
                        if (!first) sb.Append(", ");
                        first = false;
                        sb.Append(Literal(e.Key, depth + 1)).Append(": ").Append(Literal(e.Value, depth + 1));
                    }
                    return sb.Append('}').ToString();
                }
            case ITuple tuple:
                {
                    var items = new string[tuple.Length];
                    for (var i = 0; i < tuple.Length; i++) items[i] = Literal(tuple[i], depth + 1);
                    return "(" + string.Join(", ", items) + ")";
                }
            case IEnumerable list:
                {
                    var sb = new StringBuilder("[");
                    var first = true;
                    foreach (var item in list)
                    {
                        if (!first) sb.Append(", ");
                        first = false;
                        sb.Append(Literal(item, depth + 1));
                    }
                    return sb.Append(']').ToString();
                }
            case IFormattable f: return f.ToString(null, CultureInfo.InvariantCulture);
            default: return Quote(value.ToString() ?? "");
        }
    }

    static string Real(double d) =>
        double.IsNaN(d) ? "nan" : double.IsPositiveInfinity(d) ? "inf" : double.IsNegativeInfinity(d) ? "-inf" : d.ToString("R", CultureInfo.InvariantCulture);

    static string Real(float f) =>
        float.IsNaN(f) ? "nan" : float.IsPositiveInfinity(f) ? "inf" : float.IsNegativeInfinity(f) ? "-inf" : f.ToString("R", CultureInfo.InvariantCulture);

    /// <summary>A string literal: quotes and backslashes escaped, control characters as ClickHouse writes them.</summary>
    internal static string Quote(string s)
    {
        var sb = new StringBuilder(s.Length + 2).Append('\'');
        foreach (var c in s) Escape(sb, c);
        return sb.Append('\'').ToString();
    }

    /// <summary>A String's bytes as a literal: UTF-8 sequences as their characters, every other byte as <c>\xHH</c> (lossless).</summary>
    internal static string QuoteBytes(byte[] bytes)
    {
        var sb = new StringBuilder(bytes.Length + 2).Append('\'');
        var span = bytes.AsSpan();
        Span<char> pair = stackalloc char[2];
        while (!span.IsEmpty)
        {
            if (Rune.DecodeFromUtf8(span, out var rune, out var used) == System.Buffers.OperationStatus.Done)
            {
                if (rune.IsBmp) Escape(sb, (char)rune.Value);
                else sb.Append(pair[..rune.EncodeToUtf16(pair)]);
                span = span[used..];
            }
            else
            {
                sb.Append(@"\x").Append(span[0].ToString("X2", CultureInfo.InvariantCulture));
                span = span[1..];
            }
        }
        return sb.Append('\'').ToString();
    }

    static void Escape(StringBuilder sb, char c)
    {
        switch (c)
        {
            case '\\': sb.Append(@"\\"); break;
            case '\'': sb.Append(@"\'"); break;
            case '\n': sb.Append(@"\n"); break;
            case '\r': sb.Append(@"\r"); break;
            case '\t': sb.Append(@"\t"); break;
            case '\0': sb.Append(@"\0"); break;
            default:
                if (c < ' ') sb.Append(@"\x").Append(((int)c).ToString("X2", CultureInfo.InvariantCulture));
                else sb.Append(c);
                break;
        }
    }

    /// <summary>"2026-12-08 01:02:03.1234567 +06:00": <paramref name="digits"/> fraction digits (0–7) and the zone's offset.</summary>
    internal static string DateTimeText(DateTimeOffset v, int digits)
    {
        var fraction = digits <= 0 ? "" : "." + new string('f', Math.Min(digits, 7));
        return v.ToString("yyyy-MM-dd HH:mm:ss" + fraction, CultureInfo.InvariantCulture) + " " + v.ToString("zzz", CultureInfo.InvariantCulture);
    }

    /// <summary>A Time / Time64 as ClickHouse prints it: [-]H:MM:SS[.fffffff], hours not wrapped at 24.</summary>
    internal static string TimeText(TimeSpan t)
    {
        var neg = t < TimeSpan.Zero;
        var a = neg ? t.Negate() : t;
        var text = $"{(long)a.TotalHours:00}:{a.Minutes:00}:{a.Seconds:00}";
        var ticks = a.Ticks % TimeSpan.TicksPerSecond;
        if (ticks != 0) text += "." + ticks.ToString("0000000", CultureInfo.InvariantCulture).TrimEnd('0');
        return (neg ? "-" : "") + text;
    }
}
