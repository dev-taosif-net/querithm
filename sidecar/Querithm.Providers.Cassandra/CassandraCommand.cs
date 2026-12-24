using System.Collections;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;

namespace Querithm.Providers.Cassandra;

/// <summary>
/// One statement. Without parameters or markers its text goes as it is (QUERY). With both it is prepared first, because only the
/// server knows the type of each bind marker, and each value is converted from its text to that type (EXECUTE).
/// Nothing is ever sent twice (D7), with one exception that ran nothing: a server that forgot a prepared statement.
/// </summary>
internal sealed class CassandraCommand(CassandraConnection connection) : DbCommand
{
    readonly CassandraParameters _parameters = [];
    readonly HashSet<string> _told = new(StringComparer.Ordinal);
    int _stop;

    [AllowNull]
    public override string CommandText { get => field; set => field = value ?? ""; } = "";
    /// <summary>Seconds of waiting for the server over all of the statement's requests; 0: no limit.</summary>
    public override int CommandTimeout { get; set; }
    public override CommandType CommandType
    {
        get => CommandType.Text;
        set { if (value != CommandType.Text) throw new NotSupportedException("Cassandra runs statements only."); }
    }
    public override bool DesignTimeVisible { get; set; }
    public override UpdateRowSource UpdatedRowSource { get; set; }
    protected override DbConnection? DbConnection
    {
        get => connection;
        set { if (value != connection) throw new NotSupportedException("A command stays with its connection."); }
    }
    protected override DbParameterCollection DbParameterCollection => _parameters;
    protected override DbTransaction? DbTransaction
    {
        get => null;
        set { if (value != null) throw new NotSupportedException("Cassandra has no transactions."); }
    }

    /// <summary>
    /// The rows the caller will read, 0 for all of them. One more is fetched, so that the caller can tell a result that ends
    /// there from one that goes on; the reader ends after it.
    /// </summary>
    public int MaxRows { get; set; }

    /// <summary>
    /// Whether the statement writes, told by the caller, who can read CQL; null when nobody has looked. The texts after a Cancel and
    /// after a refusal by the server depend on it, and so does whether a first column named <c>[applied]</c> is a lightweight
    /// transaction's answer: a SELECT can name one so too, and null counts as a write there.
    /// </summary>
    public bool? Writes { get; set; }

    /// <summary>The statement is a batch, told by the caller: when its connection is lost, part of it may stand, which is said.</summary>
    public bool Batch { get; set; }

    /// <summary>
    /// The table a statement whose select list calls an aggregate reads, told by the caller, who can read CQL; without a
    /// keyspace it is the connection's. Null for every other statement.
    /// </summary>
    public (string? Keyspace, string Table)? AggregateOf { get; set; }

    /// <summary>
    /// The page size of a running aggregate, 0 for every other statement. The server reads an aggregate's input in steps of it,
    /// all within one read timeout: too small a step ends in that timeout (COUNT(*) over a million rows: 1.5 s at 5,000, no end
    /// at 10 or 100 on 5.0.9), and too large a one can take a node out of memory where rows are large (1,000 rows of 1 MB, 1 GB
    /// of heap). So it comes from the table (<see cref="AggregatePageAsync"/>).
    /// </summary>
    internal int AggregatePage { get; private set; }

    /// <summary>
    /// The statement has a <c>?</c> marker, told by the caller, who can read CQL. The server names such a marker after its
    /// column, so its answer looks like a named one's, and a value named like the column would be sent for it. Named values are
    /// therefore refused while this is null (nobody has looked): a mistake of the caller, not of the user.
    /// </summary>
    public bool? HasQuestionMarks { get; set; }

    /// <summary>
    /// The statement has a bind marker of either kind, told by the caller, who can read CQL. False saves the round trip that asks
    /// the server: a run hands each of its statements all of its parameters, also the ones that use none. Null: nobody has looked.
    /// </summary>
    public bool? HasMarkers { get; set; }

    /// <summary>The server is asked to trace the statement's requests (<see cref="CassandraTraces"/>); never Querithm's own around them.</summary>
    public bool Tracing { get; set; }
    /// <summary>The statement's text or a parameter may be a password or another secret, told by the caller, who can read CQL: it is not traced.</summary>
    public bool HoldsSecret { get; set; }

    /// <summary>
    /// The first page asks for as many rows as a page may have, for a read of Querithm's own: rows of the catalog are small, so nothing
    /// is learned from the 10 rows a user's statement starts with.
    /// </summary>
    internal bool FullPages { get; init; }

    public CqlConsistency Consistency { get; set; } = CqlConsistency.LocalOne;
    /// <summary>For the condition of a lightweight transaction: SERIAL (the server's default) or LOCAL_SERIAL.</summary>
    public CqlConsistency? SerialConsistency { get; set; }

    internal CassandraConnection Owner => connection;
    internal CommandClock Clock { get; private set; } = new(0);
    internal bool StopRequested => Volatile.Read(ref _stop) != 0;

    /// <summary>From any thread, any number of times (§5.3): between two pages the read just ends, in the middle of one the connection closes. The answer to a lightweight transaction can still be read.</summary>
    public override void Cancel()
    {
        Volatile.Write(ref _stop, 1);
        connection.Cancel(this);
    }

    protected override DbParameter CreateDbParameter() => new CassandraParameter();

    /// <summary>A warning of the server's, once per statement: it repeats the same one with every page.</summary>
    internal void Warn(CqlPrefix prefix)
    {
        foreach (var warning in prefix.Warnings)
        {
            if (_told.Count >= CassandraLimits.MaxWarnings) return;
            // Querithm prepares, not the user, so this advice is not for them.
            if (warning.StartsWith("`USE <keyspace>` with prepared statements is considered to be an anti-pattern", StringComparison.Ordinal)) continue;
            var text = CassandraErrors.Shorten(warning);
            if (_told.Add(text)) connection.Warn(text);
        }
    }

    protected override async Task<DbDataReader> ExecuteDbDataReaderAsync(CommandBehavior behavior, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(CommandText)) throw new CassandraValueException("There is no statement to run.");
        _told.Clear();
        Clock = new CommandClock(CommandTimeout);
        var statement = await PrepareIfNeededAsync(ct).ConfigureAwait(false);
        AggregatePage = AggregateOf is { } table ? await AggregatePageAsync(table, ct).ConfigureAwait(false) : 0;
        var pages = new CassandraPages(this, statement);
        var first = await pages.NextAsync(ct).ConfigureAwait(false);
        if (first.Kind == CqlResultKind.SchemaChange) await connection.WaitForSchemaAsync(this, ct).ConfigureAwait(false);
        return new CassandraDataReader(this, pages, first, ct);
    }

    /// <summary>The least an aggregate's step has, also when nothing is known of the table; and the bytes one step should stay under.</summary>
    internal const int SmallestAggregatePage = 100;
    const double AggregatePageBytes = 32 * 1024 * 1024;

    /// <summary>
    /// An aggregate's step, so that it reads about 32 MiB: a row is never larger than its partition, whose mean size the server
    /// estimates (<c>system.size_estimates</c>, renewed every five minutes; a new or virtual table has none). The read is
    /// Querithm's own, but the statement's Cancel and its timeout end it too.
    /// </summary>
    async Task<int> AggregatePageAsync((string? Keyspace, string Table) of, CancellationToken ct)
    {
        var keyspace = of.Keyspace ?? connection.Database;
        if (keyspace.Length == 0) return SmallestAggregatePage; // the server will refuse the statement
        var w = connection.Request(CqlOpcode.Query);
        w.LongString("SELECT mean_partition_size, partitions_count FROM system.size_estimates WHERE keyspace_name = ? AND table_name = ?\n");
        CassandraConnection.WriteParameters(w, CqlConsistency.LocalOne, null, [Encoding.UTF8.GetBytes(keyspace), Encoding.UTF8.GetBytes(of.Table)], CassandraPages.LargestPage, null);
        try
        {
            using var estimates = connection.Take(await connection.ExchangeAsync(w, this, false, Clock, ct).ConfigureAwait(false));
            return AggregatePageOf(estimates);
        }
        catch (CassandraServerException ex) when (ex.Code != CqlError.Protocol) { return SmallestAggregatePage; } // no right to read it, or no such table
        catch (CassandraProtocolException) { connection.Break(); throw; } // rows that make no sense: as after any other reply of that kind
    }

    /// <summary>The estimates come per token range; only a page of them is read, and a server's numbers are not trusted to be sizes.</summary>
    static int AggregatePageOf(CqlResult estimates)
    {
        if (estimates is not { Kind: CqlResultKind.Rows, Columns: [{ Type.Kind: CqlKind.Bigint }, { Type.Kind: CqlKind.Bigint }] }) return SmallestAggregatePage;
        double bytes = 0, partitions = 0;
        var r = new CqlReader(estimates.Buffer.AsSpan(estimates.RowsAt, estimates.Bytes - estimates.RowsAt));
        for (var i = 0; i < estimates.RowCount; i++)
        {
            long? mean = r.Bytes(out var cell) && cell.Length == 8 ? CassandraValues.Bigint(estimates.Columns[0].Type, cell) : null;
            long? count = r.Bytes(out cell) && cell.Length == 8 ? CassandraValues.Bigint(estimates.Columns[1].Type, cell) : null;
            if (mean is not > 0 || count is not > 0) continue;
            bytes += (double)mean.Value * count.Value;
            partitions += count.Value;
        }
        return partitions > 0 ? (int)Math.Clamp(AggregatePageBytes / (bytes / partitions), SmallestAggregatePage, CassandraPages.LargestPage) : SmallestAggregatePage;
    }

    async Task<CqlStatement> PrepareIfNeededAsync(CancellationToken ct)
    {
        // A comment at the very end would swallow the end of the text (measured: a syntax error), so every text ends its line.
        var text = CommandText + "\n";
        if (_parameters.Count == 0 || HasMarkers == false) return new(text, null, [], null);
        var (id, markers) = await PrepareAsync(text, ct).ConfigureAwait(false);
        // Nobody had looked, and the server found no marker: it runs as plain text.
        return markers.Length == 0 ? new(text, null, [], null) : new(text, id, markers, _parameters.Bind(markers, HasQuestionMarks));
    }

    internal async Task<(byte[] Id, CqlColumn[] Markers)> PrepareAsync(string text, CancellationToken ct)
    {
        var w = connection.Request(CqlOpcode.Prepare);
        w.LongString(text);
        using var result = connection.Take(await connection.ExchangeAsync(w, this, false, Clock, ct).ConfigureAwait(false));
        if (result.Kind != CqlResultKind.Prepared) { connection.Break(); throw new CassandraProtocolException("no answer to PREPARE"); }
        Warn(result.Prefix);
        return (result.PreparedId, result.Markers);
    }

    public override async Task<int> ExecuteNonQueryAsync(CancellationToken ct)
    {
        await using var reader = await ExecuteReaderAsync(CommandBehavior.Default, ct).ConfigureAwait(false);
        return reader.RecordsAffected;
    }

    public override async Task<object?> ExecuteScalarAsync(CancellationToken ct)
    {
        await using var reader = await ExecuteReaderAsync(CommandBehavior.Default, ct).ConfigureAwait(false);
        return reader.FieldCount > 0 && await reader.ReadAsync(ct).ConfigureAwait(false) ? reader.GetValue(0) : null;
    }

    static NotSupportedException OnlyAsync() => new("A Cassandra statement runs with the async methods.");
    protected override DbDataReader ExecuteDbDataReader(CommandBehavior behavior) => throw OnlyAsync();
    public override int ExecuteNonQuery() => throw OnlyAsync();
    public override object? ExecuteScalar() => throw OnlyAsync();
    /// <summary>Nothing to do ahead of a run: a statement with parameters is prepared when it runs.</summary>
    public override void Prepare() { }
}

/// <summary>What to send: a text, or a prepared statement's id with its values.</summary>
internal sealed record CqlStatement(string Text, byte[]? PreparedId, CqlColumn[] Markers, byte[]?[]? Values)
{
    public byte[]? PreparedId { get; set; } = PreparedId;
    public override string ToString() => "a statement"; // never its text or values
}

/// <summary>A parameter as the user gave it: a text, or null. Its type is the marker's, which the server names.</summary>
internal sealed class CassandraParameter : DbParameter
{
    [AllowNull]
    public override string ParameterName { get => field; set => field = value ?? ""; } = "";
    public override object? Value { get; set; }
    public override DbType DbType { get; set; } = DbType.String;
    public override ParameterDirection Direction { get => ParameterDirection.Input; set { } }
    public override bool IsNullable { get; set; } = true;
    public override int Size { get; set; }
    [AllowNull]
    public override string SourceColumn { get => ""; set { } }
    public override bool SourceColumnNullMapping { get; set; }
    public override void ResetDbType() { }
}

internal sealed class CassandraParameters : DbParameterCollection
{
    readonly List<CassandraParameter> _list = [];

    /// <summary>
    /// The value of each marker. <c>:name</c> markers are matched by name — folded to lower case unless quoted, as the server
    /// folds them — and names the statement does not use are left alone. <c>?</c> markers are matched by position, and only when
    /// there are as many values as markers: with a script of several statements nobody could tell whose values they are.
    /// Both kinds together are refused, since the server does not say which kind a marker is.
    /// </summary>
    public byte[]?[] Bind(CqlColumn[] markers, bool? hasQuestionMarks)
    {
        var values = new byte[]?[markers.Length];
        if (_list.TrueForAll(p => IsPosition(p.ParameterName)))
        {
            if (_list.Count != markers.Length)
                throw new CassandraValueException($"The statement has {markers.Length} markers and {_list.Count} values were given. Run a statement with ? markers on its own, or name the markers (:name).");
            for (var i = 0; i < markers.Length; i++) values[i] = Encode(_list[i], markers[i], $"marker {i + 1}");
            return values;
        }
        if (hasQuestionMarks == true || _list.Exists(p => IsPosition(p.ParameterName)))
            throw new CassandraValueException("Named values (:name) and ? markers cannot be used together. Name every marker, or give every value by its position.");
        if (hasQuestionMarks == null) throw new InvalidOperationException("Set HasQuestionMarks before a statement with named values runs.");
        var byName = new Dictionary<string, CassandraParameter>(StringComparer.Ordinal);
        foreach (var p in _list) byName[Folded(p.ParameterName)] = p;
        for (var i = 0; i < markers.Length; i++)
        {
            var name = ":" + CassandraErrors.Shorten(CassandraValues.Name(markers[i].Name), 100);
            values[i] = byName.TryGetValue(markers[i].Name, out var p) ? Encode(p, markers[i], name)
                : throw new CassandraValueException($"No value was given for {name}.");
        }
        return values;
    }

    static byte[]? Encode(CassandraParameter p, CqlColumn marker, string name) => p.Value switch
    {
        null or DBNull => null,
        var v => CassandraValues.Encode(marker.Type, v as string ?? Convert.ToString(v, CultureInfo.InvariantCulture) ?? "", name),
    };

    /// <summary>"", "?", "?1" or "1".</summary>
    static bool IsPosition(string name)
    {
        var rest = name.AsSpan(name.StartsWith('?') ? 1 : 0);
        return rest.IndexOfAnyExceptInRange('0', '9') < 0;
    }

    static string Folded(string name)
    {
        if (name.StartsWith(':')) name = name[1..];
        return name.Length >= 2 && name[0] == '"' && name[^1] == '"' ? name[1..^1].Replace("\"\"", "\"", StringComparison.Ordinal) : name.ToLowerInvariant();
    }

    static CassandraParameter Of(object value) => value as CassandraParameter ?? throw new InvalidCastException("Not a Cassandra parameter.");
    int At(string name) => _list.FindIndex(p => p.ParameterName == name);
    public override int Count => _list.Count;
    public override object SyncRoot => _list;
    public override int Add(object value) { _list.Add(Of(value)); return _list.Count - 1; }
    public override void AddRange(Array values) { foreach (var v in values) Add(v!); }
    public override void Clear() => _list.Clear();
    public override bool Contains(object value) => IndexOf(value) >= 0;
    public override bool Contains(string value) => At(value) >= 0;
    public override void CopyTo(Array array, int index) => ((ICollection)_list).CopyTo(array, index);
    public override IEnumerator GetEnumerator() => _list.GetEnumerator();
    public override int IndexOf(object value) => value is CassandraParameter p ? _list.IndexOf(p) : -1;
    public override int IndexOf(string parameterName) => At(parameterName);
    public override void Insert(int index, object value) => _list.Insert(index, Of(value));
    public override void Remove(object value) { if (value is CassandraParameter p) _list.Remove(p); }
    public override void RemoveAt(int index) => _list.RemoveAt(index);
    public override void RemoveAt(string parameterName) { if (At(parameterName) is >= 0 and var i) _list.RemoveAt(i); }
    protected override DbParameter GetParameter(int index) => _list[index];
    protected override DbParameter GetParameter(string parameterName) => _list[At(parameterName) is >= 0 and var i ? i : throw new ArgumentException("There is no such parameter.")];
    protected override void SetParameter(int index, DbParameter value) => _list[index] = Of(value);
    protected override void SetParameter(string parameterName, DbParameter value) { if (At(parameterName) is >= 0 and var i) _list[i] = Of(value); else _list.Add(Of(value)); }
}
