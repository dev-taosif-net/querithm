using System.Globalization;
using System.Text;
using Querithm.Intelligence.Cassandra;

namespace Querithm.Providers.Cassandra;

internal enum CqlKind
{
    Custom = 0x00, Ascii = 0x01, Bigint = 0x02, Blob = 0x03, Boolean = 0x04, Counter = 0x05, Decimal = 0x06, Double = 0x07, Float = 0x08, Int = 0x09,
    Timestamp = 0x0B, Uuid = 0x0C, Text = 0x0D, Varint = 0x0E, Timeuuid = 0x0F, Inet = 0x10, Date = 0x11, Time = 0x12, Smallint = 0x13, Tinyint = 0x14,
    List = 0x20, Map = 0x21, Set = 0x22, Udt = 0x30, Tuple = 0x31,
    // No v4 option id: these arrive as Custom with a class name.
    Duration = 0x100, Vector, Empty,
}

/// <summary>
/// A CQL type as the server described it. v4 has codes for the older types; duration, vector and custom types come as a
/// Java class name instead, at any depth (docs/plans/cassandra.md §10.2).
/// </summary>
internal sealed class CqlType
{
    CqlType(CqlKind kind, CqlType[]? args = null, string[]? fieldNames = null, string? name = null, string? className = null, int dimensions = 0)
    {
        Kind = kind;
        Args = args ?? [];
        FieldNames = fieldNames ?? [];
        FieldLabels = kind == CqlKind.Udt ? [.. FieldNames.Select(CassandraValues.Name)] : [];
        Name = name;
        ClassName = className;
        Dimensions = dimensions;
        FixedLength = LengthInVector();
    }

    public CqlKind Kind { get; }
    /// <summary>List, set and vector: one; map: key and value; tuple and UDT: one per field.</summary>
    public CqlType[] Args { get; }
    public string[] FieldNames { get; }
    /// <summary>A UDT's field names as CQL writes them, quoted where needed: made once, not for every value.</summary>
    public string[] FieldLabels { get; }
    /// <summary>A UDT's name.</summary>
    public string? Name { get; }
    public int Dimensions { get; }
    /// <summary>The class name of a custom type this client does not know: its values are shown as hex.</summary>
    public string? ClassName { get; }

    /// <summary>
    /// The bytes one element takes inside a vector, or -1 when each element carries its own length (measured type by type on
    /// 5.0: tinyint, smallint, date and time do carry one).
    /// </summary>
    public int FixedLength { get; }

    public bool IsNested => Kind is CqlKind.List or CqlKind.Set or CqlKind.Map or CqlKind.Tuple or CqlKind.Udt or CqlKind.Vector;

    public static CqlType Of(CqlKind kind) => new(kind);
    public static CqlType Custom(string className) => new(CqlKind.Custom, className: className);

    int LengthInVector()
    {
        switch (Kind)
        {
            case CqlKind.Boolean: return 1;
            case CqlKind.Int or CqlKind.Float: return 4;
            case CqlKind.Bigint or CqlKind.Double or CqlKind.Timestamp: return 8;
            case CqlKind.Uuid or CqlKind.Timeuuid: return 16;
            case CqlKind.Vector when Args[0].FixedLength > 0:
                var total = (long)Args[0].FixedLength * Dimensions;
                return total <= int.MaxValue ? (int)total : throw new CassandraProtocolException("a vector type larger than any value");
            default: return -1;
        }
    }

    /// <summary>Reads a v4 [option]. <paramref name="nodes"/> counts the types of the whole result (<see cref="CassandraLimits.MaxTypeNodes"/>).</summary>
    public static CqlType Read(ref CqlReader r, ref int nodes, int depth = 0)
    {
        Count(depth, ref nodes);
        var id = r.Short();
        switch (id)
        {
            case 0x00: return FromClassName(Named(r.String(), ref nodes), ref nodes, depth);
            case 0x0A: return new(CqlKind.Text); // v2's id of text; harmless to accept
            case >= 0x01 and <= 0x14: return new((CqlKind)id);
            case 0x20: return new(CqlKind.List, [Read(ref r, ref nodes, depth + 1)]);
            case 0x22: return new(CqlKind.Set, [Read(ref r, ref nodes, depth + 1)]);
            case 0x21:
                var key = Read(ref r, ref nodes, depth + 1);
                return new(CqlKind.Map, [key, Read(ref r, ref nodes, depth + 1)]);
            case 0x30:
            {
                r.String(); // the keyspace: types are shown without it, as in a table's own text
                var name = Named(r.String(), ref nodes);
                var n = r.Short();
                var names = new List<string>();
                var types = new List<CqlType>();
                for (var i = 0; i < n; i++) { names.Add(Named(r.String(), ref nodes)); types.Add(Read(ref r, ref nodes, depth + 1)); }
                return new(CqlKind.Udt, [.. types], [.. names], name);
            }
            case 0x31:
            {
                var n = r.Short();
                var types = new List<CqlType>();
                for (var i = 0; i < n; i++) types.Add(Read(ref r, ref nodes, depth + 1));
                return new(CqlKind.Tuple, [.. types]);
            }
            default: throw new CassandraProtocolException($"unknown type id 0x{id:X4}");
        }
    }

    static void Count(int depth, ref int nodes)
    {
        if (depth > CassandraLimits.MaxTypeDepth) throw new CassandraProtocolException("a column type nested too deeply");
        if (++nodes > CassandraLimits.MaxTypeNodes) throw new CassandraProtocolException("too many types in one result");
    }

    /// <summary>Names count too, so a result's type names stay within about 13 MB.</summary>
    static string Named(string name, ref int nodes)
    {
        nodes += name.Length / 64;
        return name;
    }

    const string Marshal = "org.apache.cassandra.db.marshal.";

    static readonly Dictionary<string, CqlKind> ByClass = new(StringComparer.Ordinal)
    {
        ["AsciiType"] = CqlKind.Ascii, ["LongType"] = CqlKind.Bigint, ["BytesType"] = CqlKind.Blob, ["BooleanType"] = CqlKind.Boolean,
        ["CounterColumnType"] = CqlKind.Counter, ["DecimalType"] = CqlKind.Decimal, ["DoubleType"] = CqlKind.Double, ["FloatType"] = CqlKind.Float,
        ["Int32Type"] = CqlKind.Int, ["TimestampType"] = CqlKind.Timestamp, ["DateType"] = CqlKind.Timestamp, ["UUIDType"] = CqlKind.Uuid,
        ["LexicalUUIDType"] = CqlKind.Uuid, ["UTF8Type"] = CqlKind.Text, ["IntegerType"] = CqlKind.Varint, ["TimeUUIDType"] = CqlKind.Timeuuid,
        ["InetAddressType"] = CqlKind.Inet, ["SimpleDateType"] = CqlKind.Date, ["TimeType"] = CqlKind.Time, ["ShortType"] = CqlKind.Smallint,
        ["ByteType"] = CqlKind.Tinyint, ["DurationType"] = CqlKind.Duration, ["EmptyType"] = CqlKind.Empty,
    };

    /// <summary>
    /// Parses a class name such as <c>…DurationType</c> or <c>…VectorType(…FloatType , 3)</c>. A name that does not parse stays
    /// <see cref="CqlKind.Custom"/>, so its values are shown as hex and never guessed at.
    /// </summary>
    public static CqlType FromClassName(string name, ref int nodes, int depth = 0)
    {
        try
        {
            var parser = new ClassNameParser(name, nodes);
            var t = parser.Whole(depth);
            nodes = parser.Nodes;
            return t;
        }
        catch (FormatException) { return Custom(name); }
    }

    sealed class ClassNameParser(string s, int nodes)
    {
        int _at;
        int _nodes = nodes;
        public int Nodes => _nodes;

        public CqlType Whole(int depth)
        {
            var t = Next(depth);
            Blank();
            return _at == s.Length ? t : throw new FormatException();
        }

        void Blank() { while (_at < s.Length && s[_at] == ' ') _at++; }

        bool Try(char c)
        {
            Blank();
            if (_at >= s.Length || s[_at] != c) return false;
            _at++;
            return true;
        }

        void Need(char c) { if (!Try(c)) throw new FormatException(); }

        string Until(params ReadOnlySpan<char> ends)
        {
            Blank();
            var from = _at;
            while (_at < s.Length && ends.IndexOf(s[_at]) < 0) _at++;
            return _at < s.Length ? s[from.._at].Trim() : throw new FormatException();
        }

        static string Unhex(string hex) => Encoding.UTF8.GetString(Convert.FromHexString(hex));

        CqlType Next(int depth)
        {
            if (depth > CassandraLimits.MaxTypeDepth) throw new FormatException(); // stays a custom type, shown as hex
            Count(depth, ref _nodes);
            Blank();
            var from = _at;
            while (_at < s.Length && (char.IsAsciiLetterOrDigit(s[_at]) || s[_at] is '.' or '_' or '$')) _at++;
            var full = s[from.._at];
            var name = full.StartsWith(Marshal, StringComparison.Ordinal) ? full[Marshal.Length..] : full;
            if (!Try('('))
                return ByClass.TryGetValue(name, out var kind) ? new(kind) : full.Length > 0 ? Custom(full) : throw new FormatException();
            CqlType t;
            switch (name)
            {
                case "FrozenType" or "ReversedType": t = Next(depth + 1); break;
                case "ListType": t = new(CqlKind.List, [Next(depth + 1)]); break;
                case "SetType": t = new(CqlKind.Set, [Next(depth + 1)]); break;
                case "MapType":
                {
                    var key = Next(depth + 1);
                    Need(',');
                    t = new(CqlKind.Map, [key, Next(depth + 1)]);
                    break;
                }
                case "VectorType":
                {
                    var element = Next(depth + 1);
                    Need(',');
                    var size = Until(')');
                    if (!int.TryParse(size, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n < 1) throw new FormatException();
                    t = new(CqlKind.Vector, [element], dimensions: n);
                    break;
                }
                case "TupleType":
                {
                    var parts = new List<CqlType>();
                    do parts.Add(Next(depth + 1)); while (Try(','));
                    t = new(CqlKind.Tuple, [.. parts]);
                    break;
                }
                case "UserType": // UserType(keyspace,hexname,hexfield:type,hexfield:type)
                {
                    Until(',');
                    Need(',');
                    var type = Unhex(Until(',', ')'));
                    var names = new List<string>();
                    var types = new List<CqlType>();
                    while (Try(',')) { names.Add(Unhex(Until(':'))); Need(':'); types.Add(Next(depth + 1)); }
                    t = new(CqlKind.Udt, [.. types], [.. names], type);
                    break;
                }
                default: throw new FormatException(); // CompositeType, DynamicCompositeType, a class of someone's own: hex
            }
            Need(')');
            return t;
        }
    }

    /// <summary>The type as CQL writes it. "frozen" is not in what the server sends, so it is not shown.</summary>
    public override string ToString() => Kind switch
    {
        CqlKind.Custom => $"'{ClassName}'",
        CqlKind.List => $"list<{Args[0]}>",
        CqlKind.Set => $"set<{Args[0]}>",
        CqlKind.Map => $"map<{Args[0]}, {Args[1]}>",
        CqlKind.Tuple => $"tuple<{string.Join(", ", (object[])Args)}>",
        CqlKind.Vector => $"vector<{Args[0]}, {Dimensions}>",
        CqlKind.Udt => CqlKeywords.TypeName(Name!), // a type of the user's own may be called "text"
        _ => Kind.ToString().ToLowerInvariant(),
    };
}
