using System.Buffers;
using System.Collections;
using System.Data.Common;
using System.Globalization;
using System.Text;
using Apache.Arrow;
using Apache.Arrow.Ipc;
using Apache.Arrow.Types;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Core.Execution;

/// <summary>
/// Reads one result set from a DbDataReader into Arrow record batches (§5 type mapping, §7 step 6).
/// Columns are read strictly in ordinal order so CommandBehavior.SequentialAccess works.
/// </summary>
public sealed class ResultSetEncoder
{
    public const int MaxBatchRows = 10_000;
    public const long MaxBatchBytes = 4L * 1024 * 1024;
    public const int TextLimitChars = 1024 * 1024;
    public const int BinaryLimitBytes = 64 * 1024;

    readonly ColumnEncoder[] _encoders;
    public Schema Schema { get; }
    public ResultColumn[] Columns { get; }
    /// <summary>The table column behind each reader ordinal, as the provider reported it (null = unknown).</summary>
    public ColumnOrigin?[]? Origins { get; }
    public int PendingRows { get; private set; }

    /// <param name="ct">Checked between the chunks of a large value, so a cancel stops a long LOB read part-way (§7 step 4).</param>
    public ResultSetEncoder(DbDataReader reader, IDbProvider provider, TruncatedCellStore cells, int resultIndex,
        Func<IReadOnlyList<DbColumn>, ColumnOrigin?[]?>? origins = null, SchemaSnapshot? snapshot = null, CancellationToken ct = default)
    {
        var dbColumns = provider.ColumnSchema(reader);
        var shapes = provider.DescribeColumns(reader);
        Origins = origins?.Invoke(dbColumns);
        var keys = Origins is { } o && snapshot != null ? new KeyLookup(snapshot, o) : null;
        var fields = new List<Field>();
        var columns = new List<ResultColumn>();
        var encoders = new List<ColumnEncoder>();
        var usedNames = new UniqueNames();
        for (var i = 0; i < reader.FieldCount; i++)
        {
            var dbCol = dbColumns.Count > i ? dbColumns[i] : null;
            var name = usedNames.Take(string.IsNullOrEmpty(reader.GetName(i)) ? $"(No column name)" : reader.GetName(i));
            var shape = shapes != null && i < shapes.Count ? shapes[i] : null;
            var typeName = shape?.TypeName ?? SafeTypeName(reader, i);
            var clr = shape?.Clr ?? reader.GetFieldType(i);
            var enc = shape != null
                ? ColumnEncoder.Create(i, shape, provider, cells, resultIndex, ct)
                : ColumnEncoder.Create(name, i, clr, typeName, dbCol, provider, cells, resultIndex, ct);
            encoders.Add(enc);
            var meta = new Dictionary<string, string> { ["q:typeName"] = typeName, ["q:ordinal"] = i.ToString(CultureInfo.InvariantCulture) };
            var key = keys?.At(i);
            // The driver's answer reflects outer joins; the table definition is the fallback (PostgreSQL reports none).
            var nullable = dbCol?.AllowDBNull ?? key?.Column.Nullable;
            if (nullable is { } n) meta["q:nullable"] = n ? "1" : "0";
            if (key != null)
            {
                meta["q:source"] = key.Source;
                if (key.Column.Pk) meta["q:pk"] = "1";
                if (key.Fk != null) meta["q:fk"] = key.Fk;
            }
            if (enc.HasClass) meta["q:dynamic"] = "1";
            // M11: a number sent as exact text (beyond Decimal128 or Int64: an unconstrained PostgreSQL numeric, DuckDB
            // HUGEINT / UBIGINT / DECIMAL, MySQL BIGINT UNSIGNED, precision > 38) is still a number: the webview aligns and
            // sorts it as one.
            if (enc.ArrowType is StringType && !enc.HasClass && ColumnEncoder.IsNumber(clr)) meta["q:numeric"] = "1";
            fields.Add(new Field(name, enc.ArrowType, nullable: true, meta));
            var col = new ResultColumn
            {
                Name = name, TypeName = typeName, ArrowType = Describe(enc.ArrowType), Nullable = nullable ?? true, NullableKnown = nullable != null, Ordinal = i,
                Source = key?.Source, Pk = key?.Column.Pk ?? false, Fk = key?.Fk,
            };
            // Hidden siblings, in the order the encoder builds its arrays: truncation flag, offset, storage class.
            var siblings = new List<ResultColumn>();
            if (enc.HasFlag)
            {
                var flag = usedNames.Take(name + "__truncated");
                fields.Add(new Field(flag, BooleanType.Default, true, new Dictionary<string, string> { ["q:hidden"] = "flag", ["q:of"] = name }));
                col = col with { TruncatedFlagColumn = flag };
                siblings.Add(new ResultColumn { Name = flag, TypeName = "bit", ArrowType = "bool", Nullable = true, Ordinal = -1, Hidden = true });
            }
            if (enc.HasOffset)
            {
                var off = usedNames.Take(name + "__offset");
                fields.Add(new Field(off, Int16Type.Default, true, new Dictionary<string, string> { ["q:hidden"] = "offset", ["q:of"] = name }));
                col = col with { OffsetColumn = off };
                siblings.Add(new ResultColumn { Name = off, TypeName = "smallint", ArrowType = "int16", Nullable = true, Ordinal = -1, Hidden = true });
            }
            if (enc.HasClass)
            {
                var cls = usedNames.Take(name + "__class");
                fields.Add(new Field(cls, UInt8Type.Default, false, new Dictionary<string, string> { ["q:hidden"] = "class", ["q:of"] = name }));
                col = col with { Dynamic = true, ClassColumn = cls };
                siblings.Add(new ResultColumn { Name = cls, TypeName = "tinyint", ArrowType = "uint8", Nullable = false, Ordinal = -1, Hidden = true });
            }
            columns.Add(col);
            columns.AddRange(siblings);
        }
        _encoders = encoders.ToArray();
        Schema = new Schema(fields, null);
        Columns = columns.ToArray();
    }

    sealed record KeyInfo(SnapColumn Column, string Source, string? Fk);

    /// <summary>Resolves origins against the snapshot: the source column, its primary-key flag and the first foreign key it belongs to.</summary>
    sealed class KeyLookup(SchemaSnapshot snapshot, ColumnOrigin?[] origins)
    {
        readonly Dictionary<long, SnapObject> _objects = snapshot.Objects.GroupBy(x => x.Id).ToDictionary(g => g.Key, g => g.First());

        public KeyInfo? At(int i)
        {
            if (i >= origins.Length || origins[i] is not { } o || !_objects.TryGetValue(o.ObjectId, out var obj) || obj.Columns == null) return null;
            var c = obj.Columns.FirstOrDefault(x => x.Name == o.Column) ?? obj.Columns.FirstOrDefault(x => string.Equals(x.Name, o.Column, StringComparison.OrdinalIgnoreCase));
            if (c == null) return null;
            string? fk = null;
            foreach (var f in snapshot.Fks)
            {
                if (f.Parent != obj.Id) continue;
                var pair = f.Columns.FirstOrDefault(x => string.Equals(x.Parent, c.Name, StringComparison.OrdinalIgnoreCase));
                if (pair == null) continue;
                fk = _objects.TryGetValue(f.Referenced, out var r) ? $"{r.Schema}.{r.Name}.{pair.Referenced}" : pair.Referenced;
                break;
            }
            return new KeyInfo(c, $"{obj.Schema}.{obj.Name}.{c.Name}", fk);
        }
    }

    /// <summary>
    /// Gives each column a name of its own: "x", "x_1", "x_2". It goes on from the last number a name was given, so 32,768 columns of
    /// one name (what Cassandra's client accepts) take one step each.
    /// </summary>
    internal sealed class UniqueNames
    {
        readonly HashSet<string> _used = new(StringComparer.Ordinal);
        readonly Dictionary<string, int> _last = new(StringComparer.Ordinal);

        /// <summary>How many names were looked up (tests).</summary>
        internal int Tried { get; private set; }

        public string Take(string name)
        {
            if (Free(name)) return name;
            var k = _last.GetValueOrDefault(name);
            string n;
            do n = $"{name}_{++k}"; while (!Free(n));
            _last[name] = k;
            return n;
        }

        bool Free(string name)
        {
            Tried++;
            return _used.Add(name);
        }
    }

    static string SafeTypeName(DbDataReader r, int i)
    {
        try { return r.GetDataTypeName(i); } catch { return "unknown"; }
    }

    public static string Describe(IArrowType t) => t switch
    {
        Decimal128Type d => $"decimal128({d.Precision},{d.Scale})",
        TimestampType ts => ts.Timezone is { } tz ? $"timestamp[us,{tz}]" : "timestamp[us]",
        Time64Type => "time64[us]",
        StringType => "utf8",
        BinaryType => "binary",
        BooleanType => "bool",
        _ => t.Name.ToLowerInvariant(),
    };

    public long EstimatedBytes => _encoders.Sum(e => e.Bytes);

    /// <summary>
    /// A row is whole before its batch goes out, so its size is this process's memory (Phase D8 S10): behind the first 64 MB each
    /// further text or binary value of the row is cut at <see cref="CutTextChars"/>, and behind 1 MB a Cancel is looked for between two cells.
    /// </summary>
    const long LongRowBytes = 1024 * 1024, MaxRowBytes = 64 * 1024 * 1024;
    const int CutTextChars = 1_000;
    bool _cut;

    /// <summary>A row so far held more than <see cref="MaxRowBytes"/>, and a value behind that was cut shorter than usual.</summary>
    public bool RowTooLarge { get; private set; }

    /// <summary>Appends the reader's current row. After an exception the encoder's columns differ in length: nothing of its batch may be sent.</summary>
    public void AppendRow(DbDataReader reader, long rowIndex, CancellationToken ct = default)
    {
        if (_cut)
        {
            foreach (var e in _encoders) e.TextLimit = TextLimitChars;
            _cut = false;
        }
        long row = 0;
        foreach (var e in _encoders)
        {
            if (row > LongRowBytes)
            {
                ct.ThrowIfCancellationRequested();
                if (row > MaxRowBytes) (e.TextLimit, e.Cut, _cut) = (CutTextChars, false, true);
            }
            var before = e.Bytes;
            e.Append(reader, rowIndex);
            row += e.Bytes - before;
            if (_cut && e.Cut && e.TextLimit == CutTextChars) RowTooLarge = true;
        }
        PendingRows++;
    }

    public bool ShouldFlush => PendingRows >= MaxBatchRows || EstimatedBytes >= MaxBatchBytes;

    public RecordBatch Flush()
    {
        var arrays = new List<IArrowArray>(Schema.FieldsList.Count);
        foreach (var e in _encoders) e.BuildInto(arrays);
        var batch = new RecordBatch(Schema, arrays, PendingRows);
        PendingRows = 0;
        return batch;
    }

    /// <summary>Self-contained Arrow IPC stream: schema + at most one batch (§5 data plane).</summary>
    public static byte[] ToIpc(Schema schema, RecordBatch? batch)
    {
        using var ms = new MemoryStream(batch == null ? 512 : 64 * 1024);
        Write(ms, schema, batch);
        return ms.ToArray();
    }

    MemoryStream? _ipc;

    /// <summary>
    /// This result set's schema + at most one batch as a self-contained Arrow IPC stream (§5), written into one stream the
    /// encoder reuses (memory audit 2026-11-27, C1): no per-batch stream regrowth and no final copy. The bytes stay valid
    /// only until the next call, so the frame sink must be done with them when its write returns (DataPlaneServer is; a
    /// sink that keeps them copies them).
    /// </summary>
    public ReadOnlyMemory<byte> ToIpc(RecordBatch? batch)
    {
        var ms = _ipc ??= new MemoryStream(batch == null ? 512 : 64 * 1024);
        ms.SetLength(0);
        Write(ms, Schema, batch);
        return ms.TryGetBuffer(out var bytes) ? bytes.AsMemory() : ms.ToArray();
    }

    static void Write(MemoryStream ms, Schema schema, RecordBatch? batch)
    {
        using var w = new ArrowStreamWriter(ms, schema, leaveOpen: true);
        if (batch == null) w.WriteStart(); else w.WriteRecordBatch(batch);
        w.WriteEnd();
    }
}

/// <summary>
/// One limit for the full values every run keeps for query.cell (memory audit 2026-11-27, global cap). A run that needs
/// room releases the full values of the run used least recently — never its own — until the value fits; a released run
/// answers query.cell with <c>unavailable</c>, as one the 10-minute idle sweep cleared. One lock guards the budget and
/// every store that shares it, so an eviction never waits on another store's lock (no lock order to get wrong); nothing
/// under it calls a driver or awaits.
/// </summary>
public sealed class TruncatedCellBudget(long limitBytes)
{
    /// <summary>Four runs at the per-run limit.</summary>
    public const long DefaultLimitBytes = 256L * 1024 * 1024;
    public static readonly TruncatedCellBudget Shared = new(DefaultLimitBytes);

    internal readonly object Gate = new();
    readonly List<TruncatedCellStore> _holders = [];
    long _bytes;
    long _released;
    long _clock;

    public long LimitBytes { get; } = limitBytes;
    public long Bytes { get { lock (Gate) return _bytes; } }

    /// <summary>All bytes given back so far (closed runs, evictions, the idle sweep): it only grows.</summary>
    public long ReleasedBytes { get { lock (Gate) return _released; } }

    internal long Tick() => ++_clock;

    /// <summary>Under <see cref="Gate"/>: makes room for <paramref name="bytes"/> for <paramref name="owner"/>, releasing others first.</summary>
    internal bool Reserve(TruncatedCellStore owner, long bytes)
    {
        if (bytes < 0 || owner.BytesLocked + bytes > LimitBytes) return false;
        while (_bytes + bytes > LimitBytes)
        {
            // Review 2026-12-07: a run that ended gives way before one still streaming, least recently used first in
            // each group, so several LOB-heavy runs streaming at once do not evict each other's values in turn.
            TruncatedCellStore? victim = null;
            foreach (var h in _holders)
                if (!ReferenceEquals(h, owner) && (victim == null || Before(h, victim))) victim = h;
            if (victim == null) return false;
            victim.ClearLocked();
        }
        _bytes += bytes;
        if (!_holders.Contains(owner)) _holders.Add(owner);
        return true;
    }

    static bool Before(TruncatedCellStore a, TruncatedCellStore b) =>
        a.Ended != b.Ended ? a.Ended : a.LastUsed < b.LastUsed;

    /// <summary>Under <see cref="Gate"/>: a store gave back everything it held.</summary>
    internal void Release(TruncatedCellStore owner, long bytes)
    {
        _bytes -= bytes;
        _released += bytes;
        _holders.Remove(owner);
    }
}

/// <summary>
/// Full values of truncated cells for query.cell, bounded per execution (§16 deviation) and, across executions, by a
/// shared <see cref="TruncatedCellBudget"/>.
/// </summary>
public sealed class TruncatedCellStore(TruncatedCellBudget budget)
{
    public const long BudgetBytes = 64L * 1024 * 1024;
    readonly Dictionary<(int, long, int), object> _cells = new();
    long _bytes;
    bool _closed;

    /// <summary>A store of its own (tests and one-off encoders): only the per-execution limit applies.</summary>
    public TruncatedCellStore() : this(new TruncatedCellBudget(BudgetBytes)) { }

    /// <summary>The budget this store counts against.</summary>
    internal TruncatedCellBudget Budget => budget;

    /// <summary>Bytes this store holds (read under <see cref="TruncatedCellBudget.Gate"/>).</summary>
    internal long BytesLocked => _bytes;

    /// <summary>The run stopped adding values (<see cref="MarkEnded"/>): its store is evicted before a streaming one.</summary>
    internal bool Ended { get; private set; }

    /// <summary>The run ended (done, failed or cancelled): its values give way first when the shared budget is full.</summary>
    public void MarkEnded()
    {
        lock (budget.Gate) Ended = true;
    }

    /// <summary>When the store last added or served a value, on the budget's clock (guarded by its gate).</summary>
    internal long LastUsed { get; private set; }

    /// <summary>
    /// Bytes still free in this execution's limit. An encoder reading a large value stops buffering it once it cannot fit
    /// (N-S8): such a value is never stored, exactly as when <see cref="TryAdd"/> refuses it, so buffering it only cost
    /// memory. The shared budget is not counted: other runs' values give way to this one.
    /// </summary>
    public long Remaining
    {
        get { lock (budget.Gate) return _closed ? 0 : BudgetBytes - _bytes; } // closed: a value still streaming is drained, not kept
    }

    public bool TryAdd(int resultIndex, long row, int col, object value, long bytes)
    {
        lock (budget.Gate)
        {
            if (_closed) return false;
            var key = (resultIndex, row, col);
            if (_cells.ContainsKey(key)) return true; // the same cell twice (re-read) keeps the first copy and its count
            if (_bytes + bytes > BudgetBytes || !budget.Reserve(this, bytes)) return false;
            _cells[key] = value;
            _bytes += bytes;
            LastUsed = budget.Tick();
            return true;
        }
    }

    public object? Get(int resultIndex, long row, int col)
    {
        lock (budget.Gate)
        {
            var v = _cells.GetValueOrDefault((resultIndex, row, col));
            if (v != null) LastUsed = budget.Tick();
            return v;
        }
    }

    public void Clear()
    {
        lock (budget.Gate) ClearLocked();
    }

    /// <summary>
    /// The execution is gone (closed, or its service disposed): lets go of everything and refuses what an encoder still
    /// streaming adds afterwards. Without this a late add would put the store back on the shared budget, where nothing
    /// would ever clear it again.
    /// </summary>
    public void Close()
    {
        lock (budget.Gate) { _closed = true; ClearLocked(); }
    }

    /// <summary>Under the budget's gate.</summary>
    internal void ClearLocked()
    {
        if (_cells.Count == 0 && _bytes == 0) return;
        _cells.Clear();
        budget.Release(this, _bytes);
        _bytes = 0;
    }
}

abstract class ColumnEncoder(int ordinal)
{
    protected readonly int Ordinal = ordinal;
    public abstract IArrowType ArrowType { get; }
    public virtual bool HasFlag => false;
    public virtual bool HasOffset => false;
    /// <summary>Phase D0f: builds a per-cell storage-class sibling (dynamically typed column).</summary>
    public virtual bool HasClass => false;
    public long Bytes { get; protected set; }
    /// <summary>The characters of a large text that are shown; the rest is for query.cell.</summary>
    public int TextLimit { get; set; } = ResultSetEncoder.TextLimitChars;
    /// <summary>Set when a value was cut at its limit.</summary>
    public bool Cut { get; set; }
    public abstract void Append(DbDataReader r, long rowIndex);
    public abstract void BuildInto(List<IArrowArray> arrays);

    /// <summary>
    /// Phase D4: a column the provider described. Dispatch is on the CLR type alone; precision and scale come from the
    /// shape; large text and binary stream through the shape's openers where it has them.
    /// </summary>
    public static ColumnEncoder Create(int ordinal, ColumnShape shape, IDbProvider provider, TruncatedCellStore cells, int resultIndex, CancellationToken ct)
    {
        var clr = shape.Clr;
        switch (shape.Hint)
        {
            case ColumnHint.ProviderString or ColumnHint.ProviderBytes: return new ProviderStringEncoder(ordinal, provider);
            case ColumnHint.Dynamic: return new DynamicEncoder(ordinal, cells, resultIndex, shape.ReadDynamic);
        }
        if (clr == typeof(decimal))
            return shape.Precision is > 0 and <= 38 && shape.Scale is >= 0 && shape.Scale <= shape.Precision
                ? new DecimalEncoder(ordinal, shape.Precision.Value, shape.Scale.Value, provider)
                : new ProviderStringEncoder(ordinal, provider);
        if (clr == typeof(DateTime) && shape.TimestampMicros is { } micros) return new MicrosTimestampEncoder(ordinal, micros);
        if (clr == typeof(DateTime)) return new TimestampEncoder(ordinal, null);
        if (clr == typeof(DateTimeOffset)) return new DateTimeOffsetEncoder(ordinal, shape.ReadOffset);
        if (clr == typeof(string))
            return new TextEncoder(ordinal, shape.Hint == ColumnHint.LargeText, cells, resultIndex, shape.OpenText == null ? r => r.GetString(ordinal) : null, ct, shape.OpenText);
        if (clr == typeof(byte[])) return new BinaryEncoder(ordinal, cells, resultIndex, ct, shape.OpenBinary);
        return Create("", ordinal, clr, "", null, provider, cells, resultIndex, ct);
    }

    public static ColumnEncoder Create(string name, int ordinal, Type? clr, string typeName, DbColumn? col, IDbProvider provider,
        TruncatedCellStore cells, int resultIndex, CancellationToken ct = default)
    {
        var hint = col == null ? ColumnHint.Default : provider.GetColumnHint(col);
        var tn = typeName.ToLowerInvariant();
        if (hint is ColumnHint.ProviderString or ColumnHint.ProviderBytes) return new ProviderStringEncoder(ordinal, provider);
        if (hint == ColumnHint.Dynamic) return new DynamicEncoder(ordinal, cells, resultIndex);
        if (clr == typeof(bool)) return new BoolEncoder(ordinal);
        if (clr == typeof(byte)) return new Prim<byte, UInt8Array, UInt8Array.Builder>(ordinal, UInt8Type.Default, (r, i) => r.GetByte(i), 1);
        if (clr == typeof(sbyte)) return new Prim<sbyte, Int8Array, Int8Array.Builder>(ordinal, Int8Type.Default, (r, i) => (sbyte)r.GetValue(i), 1);
        if (clr == typeof(short)) return new Prim<short, Int16Array, Int16Array.Builder>(ordinal, Int16Type.Default, (r, i) => r.GetInt16(i), 2);
        if (clr == typeof(int)) return new Prim<int, Int32Array, Int32Array.Builder>(ordinal, Int32Type.Default, (r, i) => r.GetInt32(i), 4);
        if (clr == typeof(long)) return new Prim<long, Int64Array, Int64Array.Builder>(ordinal, Int64Type.Default, (r, i) => r.GetInt64(i), 8);
        if (clr == typeof(uint)) return new Prim<long, Int64Array, Int64Array.Builder>(ordinal, Int64Type.Default, (r, i) => Convert.ToInt64(r.GetValue(i)), 8);
        if (clr == typeof(float)) return new Prim<float, FloatArray, FloatArray.Builder>(ordinal, FloatType.Default, (r, i) => r.GetFloat(i), 4);
        if (clr == typeof(double)) return new Prim<double, DoubleArray, DoubleArray.Builder>(ordinal, DoubleType.Default, (r, i) => r.GetDouble(i), 8);
        if (clr == typeof(decimal))
        {
            var (p, s) = DecimalShape(tn, col);
            if (p is > 0 and <= 38 && s is >= 0 && s <= p) return new DecimalEncoder(ordinal, p.Value, s.Value, provider);
            return new ProviderStringEncoder(ordinal, provider);
        }
        if (clr == typeof(DateTimeOffset)) return new DateTimeOffsetEncoder(ordinal);
        if (clr == typeof(DateTime))
        {
            if (tn == "date") return new DateEncoder(ordinal);
            var utc = tn.Contains("with time zone") || tn == "timestamptz";
            return new TimestampEncoder(ordinal, utc ? "UTC" : null);
        }
        if (clr == typeof(DateOnly)) return new DateEncoder(ordinal);
        if (clr == typeof(TimeSpan) && (tn == "time" || tn.StartsWith("time without"))) return new TimeEncoder(ordinal);
        if (clr == typeof(TimeOnly)) return new TimeEncoder(ordinal);
        if (clr == typeof(Guid)) return new TextEncoder(ordinal, false, cells, resultIndex, r => r.GetGuid(ordinal).ToString("D"));
        if (clr == typeof(string))
        {
            var size = col?.ColumnSize;
            var large = hint == ColumnHint.LargeText || tn is "xml" or "text" or "ntext" or "json" or "jsonb" || size is null or <= 0 or >= 8000;
            // Stream only genuine character types; drivers refuse GetTextReader on xml/json and friends.
            var streamable = tn is "nvarchar" or "varchar" or "nchar" or "char" or "text" or "ntext" or "character varying" or "character" or "bpchar";
            return new TextEncoder(ordinal, large, cells, resultIndex, streamable ? null : r => r.GetString(ordinal), ct);
        }
        // A driver that reads binary values as streams (DuckDB.NET reports BLOB as Stream) goes through GetStream as well.
        if (clr == typeof(byte[]) || (clr != null && typeof(Stream).IsAssignableFrom(clr))) return new BinaryEncoder(ordinal, cells, resultIndex, ct);
        if (clr == typeof(char[]) || clr == typeof(char)) return new TextEncoder(ordinal, false, cells, resultIndex, r => Convert.ToString(r.GetValue(ordinal), CultureInfo.InvariantCulture) ?? "");
        return new TextEncoder(ordinal, true, cells, resultIndex, r => FormatValue(r.GetValue(ordinal)));
    }

    /// <summary>CLR types whose values are numbers even when they travel as text (M11: <c>q:numeric</c>).</summary>
    public static bool IsNumber(Type? clr) =>
        clr == typeof(decimal) || clr == typeof(ulong) || clr == typeof(ushort) || clr == typeof(System.Numerics.BigInteger)
        || clr == typeof(Int128) || clr == typeof(UInt128);

    static (int? P, int? S) DecimalShape(string tn, DbColumn? col)
    {
        if (tn == "money") return (19, 4);
        if (tn == "smallmoney") return (10, 4);
        var p = col?.NumericPrecision;
        var s = col?.NumericScale;
        if (p is null or 0 or 255) return (null, null);
        return (p, s is null or 255 ? 0 : s);
    }

    public static string FormatValue(object? v) => v switch
    {
        null or DBNull => "",
        string s => s,
        byte[] b => "0x" + Convert.ToHexString(b),
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        IEnumerable e => "{" + string.Join(",", e.Cast<object?>().Select(FormatValue)) + "}",
        _ => v.ToString() ?? "",
    };
}

sealed class Prim<T, TArray, TBuilder>(int ordinal, IArrowType type, Func<DbDataReader, int, T> read, int width) : ColumnEncoder(ordinal)
    where T : struct
    where TArray : IArrowArray
    where TBuilder : PrimitiveArrayBuilder<T, TArray, TBuilder>, new()
{
    TBuilder _b = new();
    public override IArrowType ArrowType => type;

    public override void Append(DbDataReader r, long rowIndex)
    {
        if (r.IsDBNull(Ordinal)) _b.AppendNull(); else _b.Append(read(r, Ordinal));
        Bytes += width;
    }

    public override void BuildInto(List<IArrowArray> arrays)
    {
        arrays.Add(_b.Build());
        _b = new TBuilder();
        Bytes = 0;
    }
}

sealed class BoolEncoder(int ordinal) : ColumnEncoder(ordinal)
{
    BooleanArray.Builder _b = new();
    public override IArrowType ArrowType => BooleanType.Default;

    public override void Append(DbDataReader r, long rowIndex)
    {
        if (r.IsDBNull(Ordinal)) _b.AppendNull(); else _b.Append(r.GetBoolean(Ordinal));
        Bytes += 1;
    }

    public override void BuildInto(List<IArrowArray> arrays) { arrays.Add(_b.Build()); _b = new(); Bytes = 0; }
}

sealed class DecimalEncoder(int ordinal, int precision, int scale, IDbProvider provider) : ColumnEncoder(ordinal)
{
    readonly Decimal128Type _type = new(precision, scale);
    Decimal128Array.Builder? _b;
    public override IArrowType ArrowType => _type;

    public override void Append(DbDataReader r, long rowIndex)
    {
        _b ??= new Decimal128Array.Builder(_type);
        if (r.IsDBNull(Ordinal)) _b.AppendNull();
        else if (precision > 28) _b.Append(provider.ReadAsString(r, Ordinal) ?? "0"); // beyond System.Decimal: exact via string
        else _b.Append(r.GetDecimal(Ordinal));
        Bytes += 16;
    }

    public override void BuildInto(List<IArrowArray> arrays)
    {
        arrays.Add((_b ??= new Decimal128Array.Builder(_type)).Build());
        _b = null;
        Bytes = 0;
    }
}

sealed class TimestampEncoder(int ordinal, string? tz) : ColumnEncoder(ordinal)
{
    readonly TimestampType _type = new(TimeUnit.Microsecond, tz);
    TimestampArray.Builder? _b;
    public override IArrowType ArrowType => _type;

    public override void Append(DbDataReader r, long rowIndex)
    {
        _b ??= new TimestampArray.Builder(_type);
        if (r.IsDBNull(Ordinal)) _b.AppendNull();
        else
        {
            var dt = r.GetDateTime(Ordinal);
            // Naive types keep wall-clock ticks; timestamptz arrives as UTC.
            _b.Append(new DateTimeOffset(DateTime.SpecifyKind(dt.Kind == DateTimeKind.Local ? dt.ToUniversalTime() : dt, DateTimeKind.Unspecified), TimeSpan.Zero));
        }
        Bytes += 8;
    }

    public override void BuildInto(List<IArrowArray> arrays) { arrays.Add((_b ??= new(_type)).Build()); _b = null; Bytes = 0; }
}

/// <summary>Phase D4: a naive timestamp read as microseconds since 1970 by the provider (dates DateTime cannot hold, such as BC ones).</summary>
sealed class MicrosTimestampEncoder(int ordinal, Func<DbDataReader, int, long> read) : ColumnEncoder(ordinal)
{
    static readonly TimestampType Type = new(TimeUnit.Microsecond, (string?)null);
    Int64Array.Builder _b = new();
    public override IArrowType ArrowType => Type;

    public override void Append(DbDataReader r, long rowIndex)
    {
        if (r.IsDBNull(Ordinal)) _b.AppendNull(); else _b.Append(read(r, Ordinal));
        Bytes += 8;
    }

    public override void BuildInto(List<IArrowArray> arrays)
    {
        var a = _b.Build();
        arrays.Add(new TimestampArray(Type, a.ValueBuffer, a.NullBitmapBuffer, a.Length, a.NullCount, a.Offset));
        _b = new();
        Bytes = 0;
    }
}

sealed class DateTimeOffsetEncoder(int ordinal, Func<DbDataReader, int, DateTimeOffset>? read = null) : ColumnEncoder(ordinal)
{
    readonly TimestampType _type = new(TimeUnit.Microsecond, "UTC");
    TimestampArray.Builder? _b;
    Int16Array.Builder _off = new();
    public override IArrowType ArrowType => _type;
    public override bool HasOffset => true;

    public override void Append(DbDataReader r, long rowIndex)
    {
        _b ??= new TimestampArray.Builder(_type);
        if (r.IsDBNull(Ordinal)) { _b.AppendNull(); _off.AppendNull(); }
        else
        {
            var v = read?.Invoke(r, Ordinal) ?? r.GetFieldValue<DateTimeOffset>(Ordinal);
            _b.Append(v.ToUniversalTime());
            _off.Append((short)v.Offset.TotalMinutes);
        }
        Bytes += 10;
    }

    public override void BuildInto(List<IArrowArray> arrays)
    {
        arrays.Add((_b ??= new(_type)).Build());
        arrays.Add(_off.Build());
        _b = null; _off = new(); Bytes = 0;
    }
}

sealed class DateEncoder(int ordinal) : ColumnEncoder(ordinal)
{
    Date32Array.Builder _b = new();
    public override IArrowType ArrowType => Date32Type.Default;

    public override void Append(DbDataReader r, long rowIndex)
    {
        if (r.IsDBNull(Ordinal)) _b.AppendNull();
        else
        {
            var v = r.GetValue(Ordinal);
            if (v is DateOnly d) _b.Append(d); else _b.Append(Convert.ToDateTime(v, CultureInfo.InvariantCulture).Date);
        }
        Bytes += 4;
    }

    public override void BuildInto(List<IArrowArray> arrays) { arrays.Add(_b.Build()); _b = new(); Bytes = 0; }
}

sealed class TimeEncoder(int ordinal) : ColumnEncoder(ordinal)
{
    static readonly Time64Type Type = new(TimeUnit.Microsecond);
    Time64Array.Builder _b = new(Type);
    public override IArrowType ArrowType => Type;

    public override void Append(DbDataReader r, long rowIndex)
    {
        if (r.IsDBNull(Ordinal)) _b.AppendNull();
        else
        {
            var v = r.GetValue(Ordinal);
            var ticks = v switch { TimeSpan ts => ts.Ticks, TimeOnly t => t.Ticks, _ => 0L };
            _b.Append(ticks / 10);
        }
        Bytes += 8;
    }

    public override void BuildInto(List<IArrowArray> arrays) { arrays.Add(_b.Build()); _b = new(Type); Bytes = 0; }
}

/// <summary>Utf8; unbounded types are truncated at 1 MB with a sibling flag column (§5).</summary>
sealed class TextEncoder(int ordinal, bool large, TruncatedCellStore cells, int resultIndex, Func<DbDataReader, string>? read,
    CancellationToken ct = default, Func<DbDataReader, int, TextReader>? open = null) : ColumnEncoder(ordinal)
{
    const int ChunkChars = 64 * 1024;
    StringArray.Builder _b = new();
    BooleanArray.Builder _flag = new();
    public override IArrowType ArrowType => StringType.Default;
    public override bool HasFlag => large;

    public override void Append(DbDataReader r, long rowIndex)
    {
        if (r.IsDBNull(Ordinal))
        {
            _b.AppendNull();
            if (large) _flag.Append(false);
            return;
        }
        if (!large)
        {
            var s = read != null ? read(r) : r.GetString(Ordinal);
            _b.Append(s);
            Bytes += s.Length * 2 + 4;
            return;
        }
        string value;
        bool truncated;
        if (read != null)
        {
            var full = read(r);
            truncated = full.Length > TextLimit;
            value = truncated ? full[..TextLimit] : full;
            if (truncated) cells.TryAdd(resultIndex, rowIndex, Ordinal, full, full.Length * 2L);
        }
        else
        {
            // C1: the chunk buffer (128 KB, an LOH size) is pooled and taken only while a large value streams, never per column.
            var buf = ArrayPool<char>.Shared.Rent(ChunkChars);
            try
            {
                using var tr = open != null ? open(r, Ordinal) : r.GetTextReader(Ordinal);
                var sb = new StringBuilder();
                int n;
                while (sb.Length <= TextLimit && (n = tr.Read(buf, 0, ChunkChars)) > 0)
                {
                    sb.Append(buf, 0, n);
                    ct.ThrowIfCancellationRequested();
                }
                truncated = sb.Length > TextLimit;
                if (truncated)
                {
                    // Keep reading for query.cell while the per-execution budget has room for the whole value. Past that it
                    // could never be stored (N-S8), so the rest is drained without buffering it.
                    var room = cells.Remaining / 2;
                    var keep = sb.Length <= room;
                    while ((n = tr.Read(buf, 0, ChunkChars)) > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        if (keep && sb.Length + n > room) keep = false;
                        if (keep) sb.Append(buf, 0, n);
                    }
                    if (keep)
                    {
                        var full = sb.ToString();
                        cells.TryAdd(resultIndex, rowIndex, Ordinal, full, full.Length * 2L);
                        value = full[..TextLimit];
                    }
                    else value = sb.ToString(0, TextLimit);
                }
                else value = sb.ToString();
            }
            finally { ArrayPool<char>.Shared.Return(buf, clearArray: true); }
        }
        _b.Append(value);
        _flag.Append(truncated);
        Cut |= truncated;
        Bytes += value.Length * 2 + 5;
    }

    public override void BuildInto(List<IArrowArray> arrays)
    {
        arrays.Add(_b.Build());
        if (large) arrays.Add(_flag.Build());
        _b = new(); _flag = new(); Bytes = 0;
    }
}

/// <summary>Binary truncated at 64 KB with a sibling flag column (§5).</summary>
sealed class BinaryEncoder(int ordinal, TruncatedCellStore cells, int resultIndex, CancellationToken ct = default,
    Func<DbDataReader, int, Stream>? open = null) : ColumnEncoder(ordinal)
{
    const int ChunkBytes = 81920;
    const int ReuseCapacity = 1024 * 1024;
    BinaryArray.Builder _b = new();
    BooleanArray.Builder _flag = new();
    MemoryStream? _ms;
    public override IArrowType ArrowType => BinaryType.Default;
    public override bool HasFlag => true;

    public override void Append(DbDataReader r, long rowIndex)
    {
        if (r.IsDBNull(Ordinal)) { _b.AppendNull(); _flag.Append(false); return; }
        var buf = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        try
        {
            using var s = open != null ? open(r, Ordinal) : r.GetStream(Ordinal);
            var ms = _ms ??= new MemoryStream();
            ms.SetLength(0);
            // The whole value is buffered for query.cell only while the per-execution budget has room for it. Past that it
            // could never be stored (N-S8), so only the shown prefix is kept and the rest is drained.
            var limit = Math.Min(TextLimit, ResultSetEncoder.BinaryLimitBytes);
            var room = Math.Max(cells.Remaining, limit + 1);
            var keep = true;
            long total = 0;
            int n;
            while ((n = s.Read(buf, 0, ChunkBytes)) > 0)
            {
                ct.ThrowIfCancellationRequested();
                total += n;
                if (keep && ms.Length + n > room) keep = false;
                if (keep) ms.Write(buf, 0, n);
                else if (ms.Length <= limit)
                    ms.Write(buf, 0, (int)Math.Min(n, limit + 1 - ms.Length));
            }
            var truncated = total > limit;
            if (truncated && keep) cells.TryAdd(resultIndex, rowIndex, Ordinal, ms.ToArray(), total);
            var value = ms.GetBuffer().AsSpan(0, (int)Math.Min(ms.Length, limit));
            _b.Append(value);
            _flag.Append(truncated);
            Cut |= truncated;
            Bytes += value.Length + 5;
            if (ms.Capacity > ReuseCapacity) _ms = null; // a large value's buffer is not kept for the rest of the result set
        }
        finally { ArrayPool<byte>.Shared.Return(buf, clearArray: true); }
    }

    public override void BuildInto(List<IArrowArray> arrays)
    {
        arrays.Add(_b.Build());
        arrays.Add(_flag.Build());
        _b = new(); _flag = new(); Bytes = 0;
    }
}

sealed class ProviderStringEncoder(int ordinal, IDbProvider provider) : ColumnEncoder(ordinal)
{
    StringArray.Builder _b = new();
    public override IArrowType ArrowType => StringType.Default;

    public override void Append(DbDataReader r, long rowIndex)
    {
        if (r.IsDBNull(Ordinal)) { _b.AppendNull(); return; }
        var s = provider.ReadAsString(r, Ordinal) ?? "";
        if (s.Length > TextLimit) (s, Cut) = (string.Concat(s.AsSpan(0, TextLimit), "…"), true); // no flag column: the text itself says it
        _b.Append(s);
        Bytes += s.Length * 2 + 4;
    }

    public override void BuildInto(List<IArrowArray> arrays) { arrays.Add(_b.Build()); _b = new(); Bytes = 0; }
}

/// <summary>
/// Phase D0f: a column whose values may be of any storage class (SQLite). One Utf8 array with lossless text — integers in
/// invariant decimal, reals in round-trip form ("NaN", "Infinity", "-Infinity" included), text as is, blobs in lowercase hex
/// — plus the class of each cell. Text and hex over the 1 MB limit are truncated, flagged, and kept for query.cell. The
/// schema never changes after the first row, whatever later rows hold.
/// </summary>
sealed class DynamicEncoder(int ordinal, TruncatedCellStore cells, int resultIndex, Func<DbDataReader, int, object?>? read = null) : ColumnEncoder(ordinal)
{
    StringArray.Builder _b = new();
    UInt8Array.Builder _c = new();
    BooleanArray.Builder _f = new();
    public override IArrowType ArrowType => StringType.Default;
    public override bool HasFlag => true;
    public override bool HasClass => true;

    public static (StorageClass Class, string? Text) Encode(object? v) => v switch
    {
        null or DBNull => (StorageClass.Null, null),
        long or int or short or sbyte or byte or ulong or uint or ushort => (StorageClass.Integer, Convert.ToString(v, CultureInfo.InvariantCulture)),
        double d => (StorageClass.Real, Real(d)),
        float f => (StorageClass.Real, Real(f)),
        decimal m => (StorageClass.Real, m.ToString(CultureInfo.InvariantCulture)),
        string s => (StorageClass.Text, s),
        byte[] b => (StorageClass.Blob, Convert.ToHexStringLower(b)),
        _ => (StorageClass.Text, ColumnEncoder.FormatValue(v)),
    };

    static string Real(double d) =>
        double.IsNaN(d) ? "NaN" : double.IsPositiveInfinity(d) ? "Infinity" : double.IsNegativeInfinity(d) ? "-Infinity" : d.ToString("R", CultureInfo.InvariantCulture);

    public override void Append(DbDataReader r, long rowIndex)
    {
        var (cls, text) = Encode(r.IsDBNull(Ordinal) ? null : read != null ? read(r, Ordinal) : r.GetValue(Ordinal));
        _c.Append((byte)cls);
        if (text == null) { _b.AppendNull(); _f.Append(false); Bytes += 2; return; }
        if (text.Length > TextLimit)
        {
            cells.TryAdd(resultIndex, rowIndex, Ordinal, text, text.Length * 2L);
            text = text[..TextLimit];
            _f.Append(true);
            Cut = true;
        }
        else _f.Append(false);
        _b.Append(text);
        Bytes += text.Length + 2;
    }

    public override void BuildInto(List<IArrowArray> arrays)
    {
        arrays.Add(_b.Build());
        arrays.Add(_f.Build());
        arrays.Add(_c.Build());
        _b = new(); _f = new(); _c = new();
        Bytes = 0;
    }
}
