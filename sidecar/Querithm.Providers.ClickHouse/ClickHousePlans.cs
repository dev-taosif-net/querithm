using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.ClickHouse;
using Querithm.Intelligence.PgSql;

namespace Querithm.Providers.ClickHouse;

/// <summary>
/// ClickHouse plans (Phase D5): <c>EXPLAIN json = 1, indexes = 1, description = 1</c> per statement — the query plan's steps
/// ({"Node Type", "Description", "Plans", "Indexes"}) with how many parts and granules each index kept — and
/// <c>EXPLAIN ESTIMATE</c>'s rows per table read, set on the matching read step. EXPLAIN never runs the statement in
/// ClickHouse, so there is no actual plan: <see cref="Refusal"/> says so. Raw is [{text, plan, estimate}] as JSON, format
/// "clickhouse-json", which plan.parse reads back.
/// </summary>
public sealed class ClickHousePlans : IPlanProvider
{
    public const string Format = "clickhouse-json";
    const int MaxDepth = 256;

    public const string NoActualPlan =
        "ClickHouse has no actual plan: EXPLAIN never runs the query, and the server does not report a plan with real row counts. The estimated plan shows each step and how many parts and granules the indexes select.";

    public string? Refusal(string sql, PlanMode mode) => mode == PlanMode.Actual ? NoActualPlan : null;

    public async Task<PlanResult> GetPlanAsync(DbConnection c, string sql, PlanMode mode, CancellationToken ct)
    {
        if (mode == PlanMode.Actual) throw new NotSupportedException(NoActualPlan);
        await using var cut = ClickHouseHttpConnection.CutOnCancel(c, ct);
        var statements = new JsonArray();
        foreach (var st in ClickHouseTokenizer.Split(ClickHouseTokenizer.Tokenize(sql)))
        {
            var code = st.Where(t => !t.IsTrivia).ToList();
            if (code.Count > 0 && code[^1].Text == ";") code.RemoveAt(code.Count - 1);
            if (code.Count == 0) continue;
            var text = sql[code[0].Offset..(code[^1].Offset + code[^1].Length)];
            string? json = null;
            await using (var cmd = c.CreateCommand())
            {
                cmd.CommandText = "EXPLAIN json = 1, indexes = 1, description = 1, header = 0, actions = 0\n" + text;
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                var sb = new System.Text.StringBuilder();
                while (await r.ReadAsync(ct).ConfigureAwait(false)) sb.Append(r.GetString(0)).Append('\n');
                json = sb.ToString();
            }
            var estimate = new JsonArray();
            try
            {
                await using var cmd = c.CreateCommand();
                cmd.CommandText = "EXPLAIN ESTIMATE\n" + text;
                await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                    estimate.Add((JsonNode)new JsonObject
                    {
                        ["database"] = r.GetString(0), ["table"] = r.GetString(1), ["rows"] = Convert.ToInt64(r.GetValue(3), CultureInfo.InvariantCulture),
                    });
            }
            // A cancel cuts the sockets, so it can surface as an I/O error: only a statement without an estimate is skipped.
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // Some statements have a plan but no estimate (no table read, a table function): the plan stands without it.
            }
            statements.Add((JsonNode)new JsonObject
            {
                ["text"] = text, ["plan"] = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { MaxDepth = MaxDepth }), ["estimate"] = estimate,
            });
        }
        var raw = statements.ToJsonString();
        return new PlanResult { Plan = Parse(raw), Raw = raw, Format = Format };
    }

    /// <summary>Reads the raw JSON back (also what plan.parse gets for ClickHouse); untrusted: shape-checked, nothing runs.</summary>
    public PlanTree Parse(string raw)
    {
        using var doc = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = MaxDepth });
        if (doc.RootElement.ValueKind != JsonValueKind.Array) throw new InvalidOperationException("Not a ClickHouse plan.");
        var list = new List<PlanStatement>();
        foreach (var st in doc.RootElement.EnumerateArray())
        {
            if (st.ValueKind != JsonValueKind.Object || !st.TryGetProperty("plan", out var plan)) throw new InvalidOperationException("Not a ClickHouse plan.");
            var rows = new Dictionary<string, long>(StringComparer.Ordinal);
            if (st.TryGetProperty("estimate", out var est) && est.ValueKind == JsonValueKind.Array)
                foreach (var e in est.EnumerateArray())
                    if (e.ValueKind == JsonValueKind.Object && Text(e, "database") is { } db && Text(e, "table") is { } table && e.TryGetProperty("rows", out var n) && n.TryGetInt64(out var count))
                        rows[db + "." + table] = count;
            var next = 0;
            // EXPLAIN json = 1: an array of {"Plan": node}; a bare node or object is read the same way.
            var roots = plan.ValueKind == JsonValueKind.Array
                ? plan.EnumerateArray().Select(p => p.ValueKind == JsonValueKind.Object && p.TryGetProperty("Plan", out var inner) ? inner : p).ToList()
                : plan.ValueKind == JsonValueKind.Object ? [plan.TryGetProperty("Plan", out var single) ? single : plan] : [];
            var nodes = roots.Select(n => Node(n, rows, ref next)).ToArray();
            var root = nodes.Length == 1 ? nodes[0] : new PlanNode { Id = "root", Operator = "QUERY", PhysicalOp = "QUERY", Warnings = [], Properties = [], Children = nodes };
            list.Add(new PlanStatement { Text = Text(st, "text"), Root = root, MissingIndexes = [], Warnings = [] });
        }
        return new PlanTree { Statements = list.ToArray() };
    }

    static string? Text(JsonElement e, string property) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(property, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    static string Plain(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => v.GetString() ?? "",
        JsonValueKind.Array => string.Join(", ", v.EnumerateArray().Select(Plain)),
        _ => v.GetRawText(),
    };

    static PlanNode Node(JsonElement n, Dictionary<string, long> rows, ref int next)
    {
        if (n.ValueKind != JsonValueKind.Object) throw new InvalidOperationException("Not a ClickHouse plan.");
        var id = (next++).ToString(CultureInfo.InvariantCulture);
        var name = Text(n, "Node Type") ?? "?";
        var description = Text(n, "Description");
        var props = new Dictionary<string, string>();
        if (description != null) props["Description"] = description;
        var warnings = new List<PlanWarning>();
        if (n.TryGetProperty("Indexes", out var indexes) && indexes.ValueKind == JsonValueKind.Array)
        {
            var k = 0;
            foreach (var ix in indexes.EnumerateArray())
            {
                if (ix.ValueKind != JsonValueKind.Object) continue;
                var label = $"Index {++k}: {Text(ix, "Type") ?? "?"}" + (Text(ix, "Name") is { } nm ? " " + nm : "");
                var parts = new List<string>();
                foreach (var p in ix.EnumerateObject())
                    if (p.Name is not ("Type" or "Name")) parts.Add($"{p.Name}: {Plain(p.Value)}");
                props[label] = string.Join("; ", parts);
                // An index that keeps every granule it starts with did not narrow the read.
                if (ix.TryGetProperty("Initial Granules", out var ig) && ix.TryGetProperty("Selected Granules", out var sg)
                    && ig.TryGetInt64(out var initial) && sg.TryGetInt64(out var selected) && initial > 0 && selected == initial && Text(ix, "Type") == "PrimaryKey")
                    warnings.Add(new PlanWarning { Kind = "fullScan", Message = "The primary key does not narrow this read: every granule is read." });
            }
        }
        foreach (var p in n.EnumerateObject())
            if (p.Name is not ("Node Type" or "Node Id" or "Description" or "Plans" or "Indexes")) props[p.Name] = Plain(p.Value);
        var isRead = name.StartsWith("ReadFrom", StringComparison.Ordinal);
        double estRows = isRead && description != null && rows.TryGetValue(description, out var count) ? count : 0;
        var children = new List<PlanNode>();
        if (n.TryGetProperty("Plans", out var plans) && plans.ValueKind == JsonValueKind.Array)
            foreach (var c in plans.EnumerateArray()) children.Add(Node(c, rows, ref next));
        return new PlanNode
        {
            Id = id, Operator = name, PhysicalOp = name, LogicalOp = description, ObjectName = isRead ? description : null, EstRows = estRows,
            Warnings = warnings.ToArray(), Properties = props, Children = children.ToArray(),
        };
    }
}
