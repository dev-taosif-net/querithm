using Apache.Arrow;
using Querithm.Contract;

namespace Querithm.Tests.Integration;

/// <summary>
/// The cell viewer tells an engine's own literal of an array, a range… from JSON by the column's type name
/// (NESTED_LITERAL in src/results/viewers/detect.ts, detect.test.ts holds the same names and texts). These are the names.
/// </summary>
public class NestedValueNamesIntegrationTests
{
    static void Check(RecordBatch batch, (string Expr, string Type, string Text)[] want)
    {
        var got = batch.Schema.FieldsList.Where(f => !f.Metadata.ContainsKey("q:hidden"))
            .Select((f, i) => (want[i].Expr, f.Metadata["q:typeName"], batch.Column(f.Name) is StringArray s ? s.GetString(0) : batch.Column(f.Name).GetType().Name)).ToArray();
        Assert.True(want.SequenceEqual(got), "Got:\n" + string.Join("\n", got.Select(g => g.ToString())));
    }

    static string Select((string Expr, string Type, string Text)[] want) => "SELECT " + string.Join(", ", want.Select((w, i) => $"{w.Expr} AS c{i}"));

    static readonly (string, string, string)[] Pg =
    [
        ("ARRAY[1,2,3]", "integer[]", "{1,2,3}"),
        ("ARRAY['a','b c']::text[]", "text[]", "{a,b c}"),
        ("ARRAY['{}'::jsonb]", "jsonb[]", "{{}}"),
        ("numrange(1, 5, '[]')", "numrange", "[1,5]"),
        ("'{[1,3),[5,8)}'::int4multirange", "int4multirange", "{[1,3),[5,8)}"),
        ("'[(0,0),(1,1)]'::path", "path", "{(0,0),(1,1)}"),
        ("'[(0,0),(1,1)]'::lseg", "lseg", "[(0,0),(1,1)]"),
        ("'{1,2,3}'::line", "line", "{1,2,3}"),
        ("'<(0,0),2>'::circle", "circle", "<(0,0),2>"),
        ("'{\"a\": 1}'::text", "text", "{\"a\": 1}"),
        ("'{\"a\": 1}'::varchar(20)", "character varying(20)", "{\"a\": 1}"),
        ("'[1]'::char(3)", "character(3)", "[1]"),
        ("'[1]'::name", "name", "[1]"),
    ];

    [IntegrationFact]
    public async Task PostgreSql_names_of_nested_values()
    {
        await using var h = new TestHost();
        var (_, sid) = await h.OpenPgAsync();
        var (done, batches, id) = await h.RunAsync(sid, Select(Pg));
        Assert.True(done.State == ExecState.Done, string.Join("\n", h.Messages(id)));
        Check(batches[0], Pg);
    }

    static readonly (string, string, string)[] Crdb =
    [
        ("ARRAY[1,2,3]", "bigint[]", "{1,2,3}"),
        ("ARRAY['a','b c']::STRING[]", "text[]", "{a,b c}"),
        ("'{\"a\": 1}'::STRING", "text", "{\"a\": 1}"),
    ];

    [IntegrationFact]
    public async Task CockroachDb_names_of_nested_values()
    {
        await using var h = TestCockroach.NewHost();
        var (_, sid) = await TestCockroach.OpenAsync(h);
        var (done, batches, id) = await h.RunAsync(sid, Select(Crdb));
        Assert.True(done.State == ExecState.Done, string.Join("\n", h.Messages(id)));
        Check(batches[0], Crdb);
    }

    static readonly (string, string, string)[] ClickHouse =
    [
        ("[1, 2, 3]", "Array(UInt8)", "[1, 2, 3]"),
        ("['a', 'b']", "Array(String)", "['a', 'b']"),
        ("map('k', 1)", "Map(String, UInt8)", "{'k': 1}"),
        ("(1, 'a')", "Tuple(UInt8,String)", "(1, 'a')"),
        ("CAST([(1, 'a')], 'Nested(x UInt8, y String)')", "Nested(UInt8,String)", "[(1, 'a')]"),
        ("CAST(CAST([1, 2], 'Array(UInt16)'), 'Variant(Array(UInt16), String)')", "Variant(Array(UInt16),String)", "[1, 2]"),
        ("CAST([1, 2], 'Dynamic')", "Dynamic", "[1,2]"),
        ("CAST('{\"a\": 1}', 'JSON')", "Json", "{\"a\":1}"),
        ("CAST([(0., 0.), (1., 1.)], 'Ring')", "Ring", "[(0, 0), (1, 1)]"),
        ("CAST([1, 2], 'SimpleAggregateFunction(groupArrayArray, Array(UInt8))')", "SimpleAggregateFunction(groupArrayArray, Array(UInt8))", "[1, 2]"),
        ("'{\"a\": 1}'", "String", "{\"a\": 1}"),
        ("toNullable('{\"a\": 1}')", "Nullable(String)", "{\"a\": 1}"),
        ("toLowCardinality('[1]')", "LowCardinality(String)", "[1]"),
        ("toFixedString('[1]', 3)", "FixedString(3)", "[1]"),
    ];

    [IntegrationFact]
    public async Task ClickHouse_names_of_nested_values()
    {
        await using var h = new TestClickHouse.Host();
        var sid = await h.OpenAsync(TestClickHouse.Http());
        var r = await h.RunAsync(sid, Select(ClickHouse));
        Assert.True(r.Done.State == ExecState.Done, r.Why);
        Check(r.Batches[0].Batch, ClickHouse);
    }
}
