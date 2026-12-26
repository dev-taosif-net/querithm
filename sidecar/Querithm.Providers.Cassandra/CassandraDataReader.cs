using System.Collections;
using System.Collections.ObjectModel;
using System.Data;
using System.Data.Common;
using System.Diagnostics.CodeAnalysis;
using System.Numerics;
using Querithm.Contract;
using Querithm.Contract.Providers;

namespace Querithm.Providers.Cassandra;

/// <summary>
/// Asks for a statement's pages (§5.3 of the plan). The size is not fixed: 10 rows first, then as many as fit about 4 MiB by
/// the last page's rows, at most ten times more than before and never more than 5,000. A fixed page of 1,000 rows of 1 MB took a
/// server with 1 GB of heap out of memory (spike S0 row 6), and the size of the first rows cannot be known beforehand.
/// An aggregate has the size its table asks for (<see cref="CassandraCommand.AggregatePage"/>): what it reads cannot be seen here.
/// A read of Querithm's own starts with the largest page (<see cref="CassandraCommand.FullPages"/>).
/// Large rows may stand behind thousands of small ones, and then a page is more than the server can put together in its time: it is
/// asked for once more with a fiftieth of the rows, which is safe for a read (stress test of S10).
/// </summary>
internal sealed class CassandraPages(CassandraCommand command, CqlStatement statement)
{
    public const int FirstPage = 10, LargestPage = 5_000, PageBytes = 4 * 1024 * 1024;

    int _next = command.FullPages ? LargestPage : FirstPage;
    /// <summary>The most rows a page is asked for from here on: a fifth of a size the server could not read, so that happens four times at most.</summary>
    int _most = LargestPage;
    int _page = 1;
    long _rows;
    byte[]? _state;
    CqlColumn[]? _columns;
    bool _started;

    /// <summary>The server has more pages, and the row limit leaves room for them. A short or empty page is not the end.</summary>
    public bool More => _state != null && Room > 0;

    /// <summary>Rows that may still be asked for: the limit and one more.</summary>
    long Room => command.MaxRows > 0 ? command.MaxRows + 1L - _rows : long.MaxValue;

    /// <summary>The page size to ask for after one of <paramref name="rows"/> rows in <paramref name="bytes"/> bytes, when <paramref name="asked"/> were asked for.</summary>
    public static int NextSize(int asked, int rows, int bytes)
    {
        var fits = rows > 0 ? PageBytes / Math.Max(1L, bytes / rows) : asked * 10L;
        return (int)Math.Clamp(Math.Min(fits, asked * 10L), 1, LargestPage);
    }

    /// <summary>The first page or the next one. The caller disposes it before it asks for another.</summary>
    public async Task<CqlResult> NextAsync(CancellationToken ct)
    {
        // The row limit must not shrink an aggregate's steps either; the few rows too many are not read.
        var ask = command.AggregatePage > 0 ? command.AggregatePage : (int)Math.Min(_next, Room);
        CqlResult page;
        try { page = await SendAsync(ask, ct).ConfigureAwait(false); }
        catch (CassandraServerException ex) when (ex.Code is CqlError.ReadTimeout or CqlError.ReadFailure && ask > FirstPage && command.AggregatePage == 0
            && (_started || command.Writes == false) && !command.StopRequested && !ct.IsCancellationRequested)
        {
            var fewer = Math.Max(FirstPage, ask / 50);
            command.Owner.Warn(string.Create(System.Globalization.CultureInfo.InvariantCulture, $"The server could not read {ask:N0} rows at a time, so Querithm asked for {fewer:N0}. Rows of very different sizes, or many deleted ones, can cause this."));
            (_next, _most) = (fewer, Math.Max(FirstPage, ask / 5));
            return await NextAsync(ct).ConfigureAwait(false);
        }
        catch (CassandraServerException ex) when (ex.Code == CqlError.Unprepared && statement.PreparedId != null)
        {
            // The server forgot the statement (its cache is full, the schema changed), so it ran nothing: preparing it again and
            // sending it once more is no retry of a write.
            var (id, markers) = await command.PrepareAsync(statement.Text, ct).ConfigureAwait(false);
            if (!CqlResult.Same(markers, statement.Markers))
                throw new CassandraValueException("The table's columns changed while the statement ran. Run it again.", ex);
            statement.PreparedId = id;
            page = await SendAsync(ask, ct).ConfigureAwait(false);
        }
        command.Warn(page.Prefix);
        _started = true;
        _page++;
        _columns ??= page.Columns;
        _state = page.PagingState;
        _rows += page.RowCount;
        _next = Math.Min(_most, NextSize(ask, page.RowCount, page.Bytes));
        return page;
    }

    async Task<CqlResult> SendAsync(int pageSize, CancellationToken ct)
    {
        var connection = command.Owner;
        var w = connection.Request(statement.PreparedId != null ? CqlOpcode.Execute : CqlOpcode.Query,
            command.Tracing && connection.Traces.Ask(this, command.HoldsSecret) ? CqlFrameFlags.Tracing : CqlFrameFlags.None);
        if (statement.PreparedId is { } id) w.ShortBytes(id);
        else w.LongString(statement.Text);
        CassandraConnection.WriteParameters(w, command.Consistency, command.SerialConsistency, statement.Values, pageSize, _state);
        try
        {
            var page = connection.Take(await connection.ExchangeAsync(w, command, true, command.Clock, ct).ConfigureAwait(false), _columns);
            connection.Traces.Answered(page.Prefix.TraceId, _page);
            return page;
        }
        catch (CassandraStoppedException ex) when (ex.MayHaveRun)
        {
            // A later page belongs to a read, whatever the caller said.
            connection.Warn(_started || command.Writes == false ? CassandraErrors.Stopped : command.Writes == true ? CassandraErrors.StoppedWrite : CassandraErrors.StoppedMayWrite, outcome: true);
            throw;
        }
        catch (CassandraServerException ex)
        {
            if (ex.Code != CqlError.Unprepared) connection.Traces.Answered(ex.TraceId, _page); // the server ran nothing there
            ex.MayWrite = !_started && command.Writes != false;
            ex.Aggregates = command.AggregatePage > 0;
            // A Cancel at the same moment: the run then says "cancelled" and nothing of its error, so what the server said of the write is said here.
            if (ex.MayWrite && ex.Code != CqlError.Unprepared && (command.StopRequested || ct.IsCancellationRequested)) connection.Warn(CassandraErrors.Translate(ex)[0].Message, outcome: true);
            throw;
        }
        catch (CassandraConnectionLostException ex) when (_started)
        {
            throw new CassandraConnectionLostException("The connection to the server was lost while the rows were being read. The rows shown are the ones that came before; the rest was not read.", false, ex) { TunnelClosed = ex.TunnelClosed };
        }
        catch (CassandraConnectionLostException ex) when (command.Batch && ex.MayHaveRun)
        {
            throw new CassandraConnectionLostException($"{ex.Message} {CassandraErrors.PartOfBatch}", true, ex) { TunnelClosed = ex.TunnelClosed };
        }
        // A reply came, so the statement ran, whatever the reply says. A later page belongs to a read.
        catch (CassandraProtocolException ex) { (ex.MayHaveRun, ex.Batch) = (!_started, command.Batch && !_started); throw; }
    }
}

/// <summary>A result column, for callers that work with ADO.NET's own description.</summary>
internal sealed class CassandraDbColumn : DbColumn
{
    public CassandraDbColumn(CqlColumn column, int ordinal)
    {
        CqlType = column.Type;
        ColumnName = column.Name;
        ColumnOrdinal = ordinal;
        BaseCatalogName = column.Keyspace;
        BaseTableName = column.Table;
        DataTypeName = column.Type.ToString();
        DataType = CassandraDataReader.ClrOf(column.Type);
        AllowDBNull = true;
    }

    public CqlType CqlType { get; }
}

/// <summary>
/// The rows of one statement, page by page. A cell is decoded when it is read, straight from the page's buffer, which goes
/// back to the pool before the next page is asked for.
/// </summary>
internal sealed class CassandraDataReader : DbDataReader
{
    static readonly Task<bool> Yes = Task.FromResult(true), No = Task.FromResult(false);

    readonly CassandraCommand _command;
    readonly CassandraPages _pages;
    readonly CqlColumn[] _columns;
    /// <summary>The cells of the current row in the page's buffer: where each starts and its length, -1 for null.</summary>
    readonly int[] _at, _length;
    /// <summary>A lightweight transaction's answer: the one result that belongs to a write.</summary>
    readonly bool _conditional;
    /// <summary>The run's own token: a caller that was cancelled may stop reading without a word to this reader.</summary>
    readonly CancellationToken _run;
    /// <summary>The condition was met, so the write is applied.</summary>
    bool _applied;
    /// <summary>The caller took the whole answer: every row up to its limit, and then asked for the next result.</summary>
    bool _taken;
    CqlResult? _page;
    Exception? _failed;
    int _row = -1;
    int _next;
    long _read, _bytes;
    bool _closed;

    public CassandraDataReader(CassandraCommand command, CassandraPages pages, CqlResult first, CancellationToken run)
    {
        _command = command;
        _run = run;
        _pages = pages;
        _columns = first.Columns;
        _at = new int[_columns.Length];
        _length = new int[_columns.Length];
        HasRows = first.RowCount > 0 || pages.More;
        if (_columns.Length == 0) { first.Dispose(); return; }
        _page = first;
        _next = first.RowsAt;
        _conditional = command.Writes != false && _columns[0] is { Name: "[applied]", Type.Kind: CqlKind.Boolean }; // a SELECT can name a column so
        if (!_conditional) return;
        try { ReadApplied(first); }
        catch (CassandraProtocolException ex) { Release(); throw Unreadable(ex); }
    }

    /// <summary>A lightweight transaction answers with a row whose first column is <c>[applied]</c>: false is not an error, but nothing was written, which is said.</summary>
    void ReadApplied(CqlResult first)
    {
        if (first.RowCount == 0) return;
        var r = new CqlReader(first.Buffer.AsSpan(first.RowsAt, first.Bytes - first.RowsAt));
        // The row holds the current values only when there is one: a missing row answers with [applied] alone.
        if (!r.Bytes(out var applied)) return;
        _applied = applied is [1];
        if (applied is [0]) _command.Owner.Warn(_columns.Length > 1 ? CassandraErrors.NotAppliedShowsRow : CassandraErrors.NotApplied, outcome: true);
    }

    /// <summary>The characters of the texts read so far.</summary>
    long _chars;

    /// <summary>What the rows so far cost a caller that keeps them (<see cref="CassandraLimits.MaxCatalogBytes"/>), each row <paramref name="row"/> beside its cells.</summary>
    internal long Cost(int row) => Math.Max(_bytes, 2 * _chars) + _read * (row + _columns.Length * CassandraLimits.CellCost);

    public override int FieldCount => _columns.Length;
    public override bool HasRows { get; }
    public override bool IsClosed => _closed;
    /// <summary>Always -1: Cassandra does not say how many rows a write touched.</summary>
    public override int RecordsAffected => -1;
    public override int Depth => 0;

    // ---------------------------------------------------------------- moving on

    public override Task<bool> ReadAsync(CancellationToken ct)
    {
        if (_closed) throw new InvalidOperationException("The reader is closed.");
        if (_failed != null) return Task.FromException<bool>(_failed); // a result cut short never reads as one that ended
        if (_page == null) return No;
        // Cancelled between two rows: nothing is on its way, so the read just ends. Not on a lightweight transaction's answer:
        // the write is decided, and only this row tells how.
        if (!_conditional && (ct.IsCancellationRequested || _command.StopRequested)) return Task.FromException<bool>(new CassandraStoppedException("The statement was cancelled.", false, null, ct));
        if (_command.MaxRows > 0 && _read > _command.MaxRows) { Release(); return No; } // an aggregate's page may hold more
        if (_row + 1 < _page.RowCount)
        {
            NextRow(_page);
            return Yes;
        }
        return NextPageAsync(ct);
    }

    async Task<bool> NextPageAsync(CancellationToken ct)
    {
        try { return await MoreRowsAsync(ct).ConfigureAwait(false); }
        catch (Exception ex) { _failed = ex; throw; }
    }

    async Task<bool> MoreRowsAsync(CancellationToken ct)
    {
        while (true)
        {
            if (_next != _page!.Bytes) throw Unreadable(new CassandraProtocolException($"{_page.Bytes - _next} bytes left after the last row"));
            _page.Dispose(); // before the next page is asked for: two large pages never lie side by side
            _page = null;
            _row = -1;
            if (!_pages.More) return false;
            _page = await _pages.NextAsync(ct).ConfigureAwait(false);
            _next = _page.RowsAt;
            if (_page.Kind != CqlResultKind.Rows) throw Unreadable(new CassandraProtocolException("a page without rows' columns"));
            if (_page.RowCount == 0) continue;
            NextRow(_page);
            return true;
        }
    }

    void NextRow(CqlResult page)
    {
        var r = new CqlReader(page.Buffer.AsSpan(_next, page.Bytes - _next));
        try
        {
            for (var i = 0; i < _columns.Length; i++)
            {
                var n = r.Int();
                if (n > CassandraLimits.MaxCellBytes) throw new CassandraProtocolException($"a value of {n:N0} bytes, more than Querithm reads");
                _at[i] = _next + r.Position;
                _length[i] = Math.Max(n, -1);
                if (n > 0) r.Skip(n);
            }
        }
        catch (CassandraProtocolException ex) { throw Unreadable(ex); }
        _next += r.Position;
        _bytes += r.Position;
        _row++;
        _read++;
    }

    /// <summary>The page is not what it said it is: nothing more is read from this server on this connection.</summary>
    CassandraProtocolException Unreadable(CassandraProtocolException ex)
    {
        _command.Owner.Break();
        ex.MayHaveRun |= _conditional;
        return ex;
    }

    /// <summary>One statement, one result: whatever pages are left are not asked for.</summary>
    public override Task<bool> NextResultAsync(CancellationToken ct)
    {
        _taken = true;
        Release();
        return No;
    }

    void Release()
    {
        _page?.Dispose();
        _page = null;
        _row = -1;
    }

    public override void Close()
    {
        // A cancelled run shows no rows, so the user would never learn that the write had been applied before the Cancel. Nor would they
        // when the row could not be sent to the window, and that error asks for the statement to be run again.
        if (!_closed && _applied)
        {
            if (_run.IsCancellationRequested || _command.StopRequested) _command.Owner.Warn(CassandraErrors.AppliedAnyway, outcome: true);
            else if (!_taken) _command.Owner.Warn(CassandraErrors.AppliedNotShown, outcome: true);
        }
        _closed = true;
        Release();
    }

    public override Task CloseAsync()
    {
        Close();
        return Task.CompletedTask;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) Close();
        base.Dispose(disposing);
    }

    public override ValueTask DisposeAsync()
    {
        Dispose(true);
        return ValueTask.CompletedTask;
    }

    public override bool Read() => throw new NotSupportedException("A Cassandra result is read with ReadAsync.");
    public override bool NextResult() => throw new NotSupportedException("A Cassandra result is read with NextResultAsync.");
    public override IEnumerator GetEnumerator() => throw new NotSupportedException("A Cassandra result is read with ReadAsync.");

    // ---------------------------------------------------------------- columns

    public override string GetName(int ordinal) => _columns[ordinal].Name;
    public override string GetDataTypeName(int ordinal) => _columns[ordinal].Type.ToString();
    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)]
    public override Type GetFieldType(int ordinal) => ClrOf(_columns[ordinal].Type);
    public override int GetOrdinal(string name)
    {
        var i = Array.FindIndex(_columns, c => c.Name == name);
        return i >= 0 ? i : throw new IndexOutOfRangeException("There is no such column.");
    }

    /// <summary>What <see cref="GetValue"/> returns for a type.</summary>
    [return: DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicFields | DynamicallyAccessedMemberTypes.PublicProperties)]
    internal static Type ClrOf(CqlType t) => t.Kind switch
    {
        CqlKind.Boolean => typeof(bool), CqlKind.Tinyint => typeof(sbyte), CqlKind.Smallint => typeof(short), CqlKind.Int => typeof(int),
        CqlKind.Bigint or CqlKind.Counter => typeof(long), CqlKind.Float => typeof(float), CqlKind.Double => typeof(double),
        CqlKind.Blob => typeof(byte[]), CqlKind.Uuid or CqlKind.Timeuuid => typeof(Guid), CqlKind.Timestamp => typeof(DateTimeOffset), CqlKind.Date => typeof(DateOnly),
        _ => typeof(string),
    };

    ReadOnlyCollection<DbColumn>? _schema;
    /// <summary>For <c>IDbProvider.ColumnSchema</c>. No column names its origin's column: the server sends the name shown.</summary>
    public ReadOnlyCollection<DbColumn> Schema => _schema ??= new([.. _columns.Select((c, i) => (DbColumn)new CassandraDbColumn(c, i))]);
    public override Task<ReadOnlyCollection<DbColumn>> GetColumnSchemaAsync(CancellationToken cancellationToken = default) => Task.FromResult(Schema);

    /// <summary>For <c>IDbProvider.DescribeColumns</c>: how each column goes to Arrow (§5.4).</summary>
    public IReadOnlyList<ColumnShape?> Shapes() => [.. _columns.Select(c => ShapeOf(c.Type))];

    static ColumnShape ShapeOf(CqlType t)
    {
        var name = t.ToString();
        return t.Kind switch
        {
            // Exact text marked as a number: ReadAsString gives it.
            CqlKind.Decimal or CqlKind.Varint => new(typeof(decimal), name),
            CqlKind.Timestamp => new(typeof(DateTimeOffset), name) { ReadOffset = static (r, i) => ((CassandraDataReader)r).GetDateTimeOffset(i) },
            CqlKind.Inet or CqlKind.Time or CqlKind.Duration => new(typeof(string), name),
            _ when ClrOf(t) == typeof(string) => new(typeof(string), name, ColumnHint.LargeText),
            _ => new(ClrOf(t), name),
        };
    }

    // ---------------------------------------------------------------- cells

    ReadOnlySpan<byte> Cell(int ordinal)
    {
        if (_page == null || _row < 0) throw new InvalidOperationException("There is no current row.");
        return _length[ordinal] >= 0 ? _page.Buffer.AsSpan(_at[ordinal], _length[ordinal]) : throw new InvalidCastException("The value is null.");
    }

    public override bool IsDBNull(int ordinal) => _page != null && _row >= 0 ? _length[ordinal] < 0 : throw new InvalidOperationException("There is no current row.");
    public override Task<bool> IsDBNullAsync(int ordinal, CancellationToken cancellationToken) => IsDBNull(ordinal) ? Yes : No;

    delegate T Decoder<out T>(CqlType type, ReadOnlySpan<byte> cell);

    /// <summary>
    /// A cell of a column that travels as its own type. An empty value (no bytes, and not null: old tables hold them) has no
    /// place in such a column, and is never shown as 0 or as null instead.
    /// </summary>
    T Typed<T>(int ordinal, Decoder<T> decode, CqlKind kind, CqlKind orKind)
    {
        var c = _columns[ordinal];
        if (c.Type.Kind != kind && c.Type.Kind != orKind) throw new InvalidCastException($"A {Shown(c.Type)} column does not hold {typeof(T).Name}.");
        var cell = Cell(ordinal);
        if (cell.IsEmpty)
            throw new CassandraValueException($"The column {Shown(c)} holds an empty value (no bytes, but not null), which a column of type {c.Type} cannot show. Select it as {c.Type}AsBlob({Shown(c)}) to see it.");
        try { return decode(c.Type, cell); }
        catch (CassandraProtocolException ex) { throw Unreadable(ex); }
    }

    static string Shown(CqlType t) => CassandraErrors.Shorten(t.ToString(), 200);
    static string Shown(CqlColumn c) => CassandraErrors.Shorten(CassandraValues.Name(c.Name), 100);

    public override bool GetBoolean(int ordinal) => Typed(ordinal, CassandraValues.Boolean, CqlKind.Boolean, CqlKind.Boolean);
    public sbyte GetSByte(int ordinal) => Typed(ordinal, CassandraValues.Tinyint, CqlKind.Tinyint, CqlKind.Tinyint);
    public override short GetInt16(int ordinal) => Typed(ordinal, CassandraValues.Smallint, CqlKind.Smallint, CqlKind.Smallint);
    public override int GetInt32(int ordinal) => Typed(ordinal, CassandraValues.Int, CqlKind.Int, CqlKind.Int);
    public override long GetInt64(int ordinal) => Typed(ordinal, CassandraValues.Bigint, CqlKind.Bigint, CqlKind.Counter);
    public override float GetFloat(int ordinal) => Typed(ordinal, CassandraValues.Float, CqlKind.Float, CqlKind.Float);
    public override double GetDouble(int ordinal) => Typed(ordinal, CassandraValues.Double, CqlKind.Double, CqlKind.Double);
    public override Guid GetGuid(int ordinal) => Typed(ordinal, CassandraValues.Uuid, CqlKind.Uuid, CqlKind.Timeuuid);

    public DateTimeOffset GetDateTimeOffset(int ordinal)
    {
        var t = Typed(ordinal, CassandraValues.Timestamp, CqlKind.Timestamp, CqlKind.Timestamp);
        return t.InClrRange ? t.ToOffset() : throw OutOfRange(ordinal, "toUnixTimestamp({0})");
    }

    public DateOnly GetDate(int ordinal)
    {
        var d = Typed(ordinal, CassandraValues.Date, CqlKind.Date, CqlKind.Date);
        return d.InClrRange ? d.ToDate() : throw OutOfRange(ordinal, "CAST({0} AS text)");
    }

    /// <summary>An Arrow column has one type, sent before its rows, so one cell cannot turn into text: the result ends here.</summary>
    CassandraValueException OutOfRange(int ordinal, string instead)
    {
        var name = Shown(_columns[ordinal]);
        return new($"The column {name} holds a {_columns[ordinal].Type} outside the years 1 to 9999, which Querithm cannot show as one. Select it as {string.Format(System.Globalization.CultureInfo.InvariantCulture, instead, name)} to see it.");
    }

    public override DateTime GetDateTime(int ordinal) => GetDateTimeOffset(ordinal).UtcDateTime;

    /// <summary>The cell's text, for every type: exact numbers, CQL literals for nested values, hex for blobs and unknown types.</summary>
    public override string GetString(int ordinal)
    {
        var c = _columns[ordinal];
        try
        {
            var text = CassandraValues.Show(c.Type, Cell(ordinal));
            _chars += text.Length;
            return text;
        }
        catch (CassandraProtocolException ex) { throw Unreadable(ex); }
        catch (CassandraValueException ex)
        {
            throw new CassandraValueException($"The column {Shown(c)} cannot be shown: {ex.Message}.{(c.Type.IsNested || c.Type.Kind == CqlKind.Custom ? "" : $" Select it as {c.Type}AsBlob({Shown(c)}) to see it.")}", ex);
        }
    }

    /// <summary>For <c>IDbProvider.ReadAsString</c>.</summary>
    public string? Text(int ordinal) => IsDBNull(ordinal) ? null : GetString(ordinal);

    /// <summary>A blob, read where it lies in the page. Valid until the next row.</summary>
    public override Stream GetStream(int ordinal)
    {
        var length = Cell(ordinal).Length;
        return _columns[ordinal].Type.Kind == CqlKind.Blob ? new MemoryStream(_page!.Buffer, _at[ordinal], length, writable: false)
            : throw new InvalidCastException($"A {Shown(_columns[ordinal].Type)} column holds no bytes.");
    }

    public override object GetValue(int ordinal)
    {
        if (IsDBNull(ordinal)) return DBNull.Value;
        return _columns[ordinal].Type.Kind switch
        {
            CqlKind.Boolean => GetBoolean(ordinal), CqlKind.Tinyint => GetSByte(ordinal), CqlKind.Smallint => GetInt16(ordinal), CqlKind.Int => GetInt32(ordinal),
            CqlKind.Bigint or CqlKind.Counter => GetInt64(ordinal), CqlKind.Float => GetFloat(ordinal), CqlKind.Double => GetDouble(ordinal),
            CqlKind.Uuid or CqlKind.Timeuuid => GetGuid(ordinal), CqlKind.Timestamp => GetDateTimeOffset(ordinal), CqlKind.Date => GetDate(ordinal),
            CqlKind.Blob => Cell(ordinal).ToArray(),
            _ => GetString(ordinal),
        };
    }

    public override T GetFieldValue<T>(int ordinal) => typeof(T) == typeof(string) ? (T)(object)GetString(ordinal) : (T)GetValue(ordinal);

    public override int GetValues(object[] values)
    {
        var n = Math.Min(values.Length, _columns.Length);
        for (var i = 0; i < n; i++) values[i] = GetValue(i);
        return n;
    }

    public override object this[int ordinal] => GetValue(ordinal);
    public override object this[string name] => GetValue(GetOrdinal(name));
    public override decimal GetDecimal(int ordinal) => throw new InvalidCastException("CQL's decimal has no limit: read it as text.");
    public override byte GetByte(int ordinal) => throw new InvalidCastException("CQL has no unsigned byte.");
    public override char GetChar(int ordinal) => throw new InvalidCastException("CQL has no single character.");
    public override long GetBytes(int ordinal, long dataOffset, byte[]? buffer, int bufferOffset, int length)
    {
        var cell = _columns[ordinal].Type.Kind == CqlKind.Blob ? Cell(ordinal) : throw new InvalidCastException("Not a blob.");
        if (buffer == null) return cell.Length;
        var from = (int)Math.Min(dataOffset, cell.Length);
        var n = Math.Min(length, cell.Length - from);
        cell.Slice(from, n).CopyTo(buffer.AsSpan(bufferOffset));
        return n;
    }
    public override long GetChars(int ordinal, long dataOffset, char[]? buffer, int bufferOffset, int length)
    {
        var text = GetString(ordinal);
        if (buffer == null) return text.Length;
        var from = (int)Math.Min(dataOffset, text.Length);
        var n = Math.Min(length, text.Length - from);
        text.CopyTo(from, buffer, bufferOffset, n);
        return n;
    }
}
