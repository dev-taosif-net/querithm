using System.Collections.Frozen;

namespace Querithm.Providers.Cassandra;

internal enum CqlConsistency : ushort { Any = 0, One = 1, Two = 2, Three = 3, Quorum = 4, All = 5, LocalQuorum = 6, EachQuorum = 7, Serial = 8, LocalSerial = 9, LocalOne = 10 }

/// <summary>Consistency levels by the names CQL's own tools use.</summary>
internal static class CqlConsistencies
{
    static readonly FrozenDictionary<string, CqlConsistency> ByName = new Dictionary<string, CqlConsistency>(StringComparer.OrdinalIgnoreCase)
    {
        ["ANY"] = CqlConsistency.Any, ["ONE"] = CqlConsistency.One, ["TWO"] = CqlConsistency.Two, ["THREE"] = CqlConsistency.Three,
        ["QUORUM"] = CqlConsistency.Quorum, ["ALL"] = CqlConsistency.All, ["LOCAL_QUORUM"] = CqlConsistency.LocalQuorum, ["EACH_QUORUM"] = CqlConsistency.EachQuorum,
        ["SERIAL"] = CqlConsistency.Serial, ["LOCAL_SERIAL"] = CqlConsistency.LocalSerial, ["LOCAL_ONE"] = CqlConsistency.LocalOne,
    }.ToFrozenDictionary(StringComparer.OrdinalIgnoreCase);

    /// <summary>The level of that name, or null when there is none.</summary>
    public static CqlConsistency? Parse(string? name) => name != null && ByName.TryGetValue(name.Trim(), out var c) ? c : null;

    public static string NameOf(CqlConsistency level)
    {
        foreach (var (name, value) in ByName) if (value == level) return name;
        return $"0x{(ushort)level:X4}";
    }
}

/// <summary>A result's column or a statement's bind marker.</summary>
internal sealed record CqlColumn(string Keyspace, string Table, string Name, CqlType Type);

internal enum CqlResultKind { Void = 1, Rows = 2, SetKeyspace = 3, Prepared = 4, SchemaChange = 5 }

/// <summary>The parts a frame's flags put before its body.</summary>
internal readonly record struct CqlPrefix(Guid? TraceId, string[] Warnings)
{
    /// <summary>The order is the protocol's: tracing id, warnings, custom payload.</summary>
    public static CqlPrefix Read(ref CqlReader r, CqlFrameFlags flags)
    {
        Guid? trace = (flags & CqlFrameFlags.Tracing) != 0 ? r.Uuid() : null;
        var warnings = (flags & CqlFrameFlags.Warning) != 0 ? r.StringList() : [];
        if ((flags & CqlFrameFlags.CustomPayload) != 0) r.SkipBytesMap();
        return new(trace, warnings);
    }
}

/// <summary>
/// One RESULT reply. For rows it keeps the frame, whose buffer holds the cells: <see cref="Dispose"/> gives it back. Every
/// other kind is copied out, and its frame is given back at once.
/// </summary>
internal sealed class CqlResult : IDisposable
{
    readonly CqlFrame? _frame;

    CqlResult(CqlFrame frame, CqlPrefix prefix, CqlResultKind kind)
    {
        Kind = kind;
        Prefix = prefix;
        Bytes = frame.Length;
        if (kind == CqlResultKind.Rows) _frame = frame;
    }

    public CqlResultKind Kind { get; }
    public CqlPrefix Prefix { get; }
    /// <summary>The reply's whole size, by which the next page is sized.</summary>
    public int Bytes { get; }

    public CqlColumn[] Columns { get; private set; } = [];
    public int RowCount { get; private set; }
    /// <summary>Where the first row starts in <see cref="Buffer"/>, and where the reply ends.</summary>
    public int RowsAt { get; private set; }
    public byte[] Buffer => _frame!.Buffer;
    /// <summary>Opaque: sent back for the next page, never shown, logged or kept longer. Null on the last page.</summary>
    public byte[]? PagingState { get; private set; }

    /// <summary>SetKeyspace: the keyspace now in use, spelled as the server has it.</summary>
    public string? Keyspace { get; private set; }

    /// <summary>Prepared: the statement's id and its bind markers.</summary>
    public byte[] PreparedId { get; private set; } = [];
    public CqlColumn[] Markers { get; private set; } = [];

    public void Dispose() => _frame?.Dispose();

    /// <summary>
    /// Reads a RESULT frame and takes it over: it is given back here on an error, else by <see cref="Dispose"/>.
    /// <paramref name="known"/> are the columns of the pages before: the server repeats them on each, and other ones end the read.
    /// </summary>
    public static CqlResult Read(CqlFrame frame, CqlColumn[]? known = null)
    {
        CqlResult? result = null;
        try
        {
            if (frame.Opcode != CqlOpcode.Result) throw new CassandraProtocolException($"reply kind 0x{(byte)frame.Opcode:X2}, a result was expected");
            var r = new CqlReader(frame.Body);
            var prefix = CqlPrefix.Read(ref r, frame.Flags);
            var kind = (CqlResultKind)r.Int();
            result = new CqlResult(frame, prefix, kind);
            switch (kind)
            {
                case CqlResultKind.Void: break;
                case CqlResultKind.SetKeyspace: result.Keyspace = r.String(); break;
                // What changed is not used: the caller only checks that the nodes agree.
                case CqlResultKind.SchemaChange: r.String(); r.String(); break;
                case CqlResultKind.Rows: result.ReadRows(ref r, known); break;
                case CqlResultKind.Prepared: result.ReadPrepared(ref r); break;
                default: throw new CassandraProtocolException($"unknown result kind {(int)kind}");
            }
            return result;
        }
        catch
        {
            result = null;
            throw;
        }
        finally
        {
            if (result?._frame == null) frame.Dispose();
        }
    }

    const int GlobalTable = 1, MorePages = 2, NoMetadata = 4;

    void ReadRows(ref CqlReader r, CqlColumn[]? known)
    {
        var flags = r.Int();
        var n = ColumnCount(r.Int());
        if ((flags & MorePages) != 0)
        {
            if (!r.Bytes(out var state)) throw new CassandraProtocolException("more pages without a paging state");
            if (state.Length > CassandraLimits.MaxPagingStateBytes) throw new CassandraProtocolException($"a paging state of {state.Length:N0} bytes");
            PagingState = state.ToArray();
        }
        if ((flags & NoMetadata) != 0) throw new CassandraProtocolException("rows without their columns");
        Columns = Specs(ref r, (flags & GlobalTable) != 0, n);
        if (known != null && !Same(known, Columns)) throw new CassandraValueException("The table's columns changed while its rows were being read, so the rest was not read. Run it again.");
        RowCount = r.Int();
        RowsAt = r.Position;
        // Each cell costs at least its four length bytes: a count that cannot fit is refused before anything counts on it.
        if (RowCount < 0 || (n == 0 ? RowCount > 0 : RowCount > r.Left / 4 / n)) throw new CassandraProtocolException($"{RowCount} rows of {n} columns in {r.Left} bytes");
    }

    void ReadPrepared(ref CqlReader r)
    {
        PreparedId = r.ShortBytes().ToArray();
        var flags = r.Int();
        var n = ColumnCount(r.Int());
        var keys = r.Int();
        if (keys < 0 || keys > n) throw new CassandraProtocolException($"{keys} key markers of {n}");
        for (var i = 0; i < keys; i++) r.Short();
        Markers = Specs(ref r, (flags & GlobalTable) != 0, n);
        // The result's columns follow; the reply to EXECUTE carries them again.
    }

    static int ColumnCount(int n) => n is >= 0 and <= CassandraLimits.MaxColumns ? n : throw new CassandraProtocolException($"{n} columns");

    static CqlColumn[] Specs(ref CqlReader r, bool global, int n)
    {
        var from = r.Position;
        var nodes = 0;
        string keyspace = "", table = "";
        if (global && n > 0) { keyspace = r.String(); table = r.String(); }
        var columns = new List<CqlColumn>(Math.Min(n, 64));
        for (var i = 0; i < n; i++)
        {
            if (!global) { keyspace = r.String(); table = r.String(); }
            var name = r.String();
            columns.Add(new(keyspace, table, name, CqlType.Read(ref r, ref nodes)));
            if (r.Position - from > CassandraLimits.MaxMetadataBytes) throw new CassandraProtocolException("column descriptions of more than 16 MB");
        }
        return [.. columns];
    }

    /// <summary>The same names with the same types, field by field: a type recreated under its old name is another one.</summary>
    internal static bool Same(CqlColumn[] a, CqlColumn[] b)
    {
        if (a.Length != b.Length) return false;
        for (var i = 0; i < a.Length; i++)
            if (a[i].Name != b[i].Name || !Same(a[i].Type, b[i].Type)) return false;
        return true;
    }

    static bool Same(CqlType a, CqlType b)
    {
        if (a.Kind != b.Kind || a.Dimensions != b.Dimensions || a.Name != b.Name || a.ClassName != b.ClassName || a.Args.Length != b.Args.Length) return false;
        for (var i = 0; i < a.Args.Length; i++)
            if (!Same(a.Args[i], b.Args[i]) || (a.FieldNames.Length > 0 && a.FieldNames[i] != b.FieldNames[i])) return false;
        return true;
    }
}
