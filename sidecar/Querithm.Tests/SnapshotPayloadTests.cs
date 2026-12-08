using System.Diagnostics;
using System.Text.Json;
using Querithm.Contract;
using Querithm.Core;
using Xunit.Abstractions;

namespace Querithm.Tests;

/// <summary>
/// Completion audit M24: the whole schema snapshot crosses IPC as JSON (meta.snapshot), and the audit's size (about
/// 30 MB at 10,000 tables × 30 columns) was an estimate. This measures it with the RPC's own serializer options, so the
/// §14 row (#9c) carries a number. A guard only: the redesign it would justify (columns on demand, a binary snapshot)
/// is completion Phase 2 item 7.
/// </summary>
[Collection("timing")]
public class SnapshotPayloadTests(ITestOutputHelper output)
{
    static readonly string[] Types = ["int", "bigint", "nvarchar(50)", "nvarchar(max)", "decimal(18,2)", "datetime2(7)", "bit", "uniqueidentifier"];

    /// <summary>A realistic catalog: 10,000 tables of 30 columns with typical names and types, 3,000 foreign keys.</summary>
    internal static SchemaSnapshot Large(int tables = 10_000, int columns = 30)
    {
        var objects = new SnapObject[tables];
        for (var t = 0; t < tables; t++)
        {
            var cols = new SnapColumn[columns];
            for (var c = 0; c < columns; c++)
                cols[c] = new SnapColumn
                {
                    Name = c == 0 ? "Id" : $"Column{c:D2}Name", Type = Types[c % Types.Length], Nullable = c % 3 != 0, Pk = c == 0, Identity = c == 0, Ordinal = c + 1,
                };
            objects[t] = new SnapObject { Id = t + 1, Schema = t % 10 == 0 ? "sales" : "dbo", Name = $"Table{t:D5}", Kind = ObjectKind.Table, Columns = cols };
        }
        var fks = Enumerable.Range(0, 3_000).Select(i => new SnapFk
        {
            Name = $"FK_Table{i:D5}_Table{(i + 1) % tables:D5}", Parent = i + 1, Referenced = (i + 1) % tables + 1,
            Columns = [new FkColumnPair { Parent = "Column01Name", Referenced = "Id" }],
        }).ToArray();
        return new SchemaSnapshot { ProfileId = "p", Database = "Big", Status = SnapshotStatus.Fresh, Objects = objects, Fks = fks };
    }

    [Fact]
    [Trait("Category", "Measure")]
    public void A_10000_table_snapshot_as_json_is_measured()
    {
        var options = Json.CreateRpc();
        var snap = Large();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(snap, options);
        var times = new List<double>();
        for (var i = 0; i < 3; i++)
        {
            var sw = Stopwatch.StartNew();
            JsonSerializer.SerializeToUtf8Bytes(snap, options);
            times.Add(sw.Elapsed.TotalMilliseconds);
        }
        times.Sort();
        output.WriteLine($"10,000 tables x 30 columns, 3,000 FKs: {bytes.Length} bytes ({bytes.Length / 1024.0 / 1024.0:F1} MiB) of JSON; serialize median {times[times.Count / 2]:F0} ms, max {times[^1]:F0} ms");
        // A guard against a gross change, not a target: the target belongs to Phase 2 item 7.
        Assert.InRange(bytes.Length, 1, 256 * 1024 * 1024);
    }
}
