using Querithm.Contract;

namespace Querithm.Core.Execution;

/// <summary>
/// A run's STATISTICS IO / TIME rows (§11 Query statistics): the first <see cref="MaxKept"/> are kept for the Messages
/// table, and the totals the summary lines show count every row. Performance stress 2026-11-30 P1: SQL Server sends a
/// parse-and-compile and an execution row per statement, so a loop of 100,000 iterations sent 300,004 rows in one
/// <c>query.done</c> — the webview built a table row for each (1.5 million elements, a 6.4 s frozen frame, ~2 GB).
/// Thread-safe: the driver's message callback adds rows while the run reads them at the end.
/// </summary>
public sealed class StatisticsCollector
{
    /// <summary>Rows kept for the table; the rest only count in the totals (as <see cref="MessageBatcher.MaxMessages"/> for messages).</summary>
    public const int MaxKept = 1_000;

    readonly object _gate = new();
    readonly List<StatementStats> _kept = [];
    int _omitted;
    int _ioRows;
    long _logicalReads;
    int _timeRows;
    double _cpuMs;
    // Execution rows only (not parse and compile): what QueryDoneEvent.ServerElapsedMs / ServerCpuMs report.
    int _execRows;
    double _execElapsedMs;
    double _execCpuMs;

    public void Add(StatementStats row)
    {
        lock (_gate)
        {
            if (_kept.Count < MaxKept) _kept.Add(row);
            else _omitted++;
            if (row.Kind == "io")
            {
                _ioRows++;
                _logicalReads += row.LogicalReads ?? 0;
                return;
            }
            _timeRows++;
            _cpuMs += row.CpuMs ?? 0;
            if (row.Kind != "time") return;
            _execRows++;
            _execElapsedMs += row.ElapsedMs ?? 0;
            _execCpuMs += row.CpuMs ?? 0;
        }
    }

    public Result Snapshot()
    {
        lock (_gate)
        {
            var any = _ioRows + _timeRows > 0;
            return new Result(
                any ? _kept.ToArray() : null,
                _omitted,
                any ? new StatisticsTotals { IoRows = _ioRows, LogicalReads = _logicalReads, TimeRows = _timeRows, CpuMs = _cpuMs } : null,
                _execRows > 0 ? _execElapsedMs : null,
                _execRows > 0 ? _execCpuMs : null);
        }
    }

    /// <param name="Kept">The rows for the table (null when the run sent none).</param>
    /// <param name="Omitted">Rows past <see cref="MaxKept"/>.</param>
    /// <param name="Totals">Over every row, the omitted ones too.</param>
    /// <param name="ServerElapsedMs">Sum of the execution rows' elapsed time; null without one.</param>
    /// <param name="ServerCpuMs">Sum of the execution rows' CPU time; null without one.</param>
    public readonly record struct Result(StatementStats[]? Kept, int Omitted, StatisticsTotals? Totals, double? ServerElapsedMs, double? ServerCpuMs);
}
