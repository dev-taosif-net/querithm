using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.MySql;

namespace Querithm.Providers.MySql;

/// <summary>
/// Plans on TiDB (Phase D7, §11). TiDB has no <c>EXPLAIN FORMAT=JSON</c> ("explain format 'json' is not supported now",
/// 8.5.8); its own table format is read instead: <c>EXPLAIN FORMAT='verbose'</c> (estimated: id, estRows, estCost, task,
/// access object, operator info) and <c>EXPLAIN ANALYZE FORMAT='verbose'</c> (actual: plus actRows, execution info, memory,
/// disk). The operator tree is the id column's drawing (<c>├─</c>, <c>└─</c>, <c>│ </c>: two characters a level). EXPLAIN
/// ANALYZE runs the statement and TiDB commits DDL, BATCH and IMPORT INTO as they go, so only SELECT and TABLE statements
/// get an actual plan (MySQL's token rules, <see cref="MySqlPlans.Refusal"/>), and Core runs them in a transaction it rolls
/// back. A text with an executable comment gets no plan: TiDB runs what is inside whatever MySQL's reading says. The raw
/// form is a JSON array of {text, columns, rows} (format "tidb-table"); <see cref="Parse"/> also reads the table as a
/// client prints it (boxed with |, or tab-separated), and TiDB's own <c>FORMAT='tidb_json'</c>.
/// </summary>
public sealed class TiDbPlans : IPlanProvider
{
    public const string WriteRefusal = "An actual plan runs the statement (EXPLAIN ANALYZE), and TiDB cannot always undo it (DDL commits, BATCH and IMPORT INTO commit as they go): only SELECT and TABLE statements get one. Use the estimated plan.";

    public const string CommentRefusal = "This text holds an executable comment (/*T! … */ or /*! … */). TiDB runs what is inside it, and a plan sends the text to the server, so Querithm plans only text without one. Remove the comment and plan again.";

    readonly MySqlPlans _mysql = new();

    public string? Refusal(string sql, PlanMode mode)
    {
        // In every reading, of the whole text and of each statement as it is sent: another sql_mode, or a string that ends with a
        // client's line only in the script, hides one (review 2026-12-26).
        foreach (var reading in MySqlLanguageService.ModesToRead(sql, TiDbLanguageService.TiDbMode))
            if (TiDbLanguageService.HasExecutableComment(MySqlTokenizer.Tokenize(sql, reading))
                || MySqlPlans.Statements(sql, reading).Exists(st => TiDbLanguageService.HasExecutableComment(st.Tokens))) return CommentRefusal;
        var refusal = _mysql.Refusal(sql, mode);
        return refusal == MySqlPlans.WriteRefusal ? WriteRefusal : refusal;
    }

    public async Task<PlanResult> GetPlanAsync(DbConnection c, string sql, PlanMode mode, CancellationToken ct)
    {
        // Core asks Refusal first; checked again here so no caller reaches the server with text Querithm did not check.
        if (Refusal(sql, mode) is { } refusal) throw new NotSupportedException(refusal);
        var prefix = mode == PlanMode.Actual ? "EXPLAIN ANALYZE FORMAT='verbose' " : "EXPLAIN FORMAT='verbose' ";
        var statements = new JsonArray();
        foreach (var st in MySqlSplitter.Split(sql, TiDbLanguageService.TiDbMode).Where(st => st.Tokens.Any(t => !t.IsTrivia)))
        {
            // A cancel between two statements: the provider's KILL found nothing running (CallerCancel says why).
            CallerCancel.ThrowIfRequested();
            var text = sql[st.Start..st.End];
            await using var cmd = c.CreateCommand();
            cmd.CommandText = prefix + text;
            await using var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false);
            var columns = new JsonArray();
            for (var i = 0; i < r.FieldCount; i++) columns.Add((JsonNode)r.GetName(i));
            var rows = new JsonArray();
            while (await r.ReadAsync(ct).ConfigureAwait(false))
            {
                var row = new JsonArray();
                for (var i = 0; i < r.FieldCount; i++) row.Add((JsonNode?)(r.IsDBNull(i) ? "" : Convert.ToString(r.GetValue(i), CultureInfo.InvariantCulture)));
                rows.Add((JsonNode)row);
            }
            // Built as nodes, not serialized by reflection: the trimmed sidecar keeps no metadata for these shapes.
            statements.Add((JsonNode)new JsonObject { ["text"] = text, ["columns"] = columns, ["rows"] = rows });
        }
        var raw = statements.ToJsonString();
        return new PlanResult { Plan = Parse(raw), Raw = raw, Format = "tidb-table" };
    }

    /// <summary>A plan as the server's table: <see cref="GetPlanAsync"/>'s raw form, a pasted table, or TiDB's tidb_json.</summary>
    public PlanTree Parse(string raw)
    {
        var trimmed = raw.TrimStart();
        if (trimmed.StartsWith('['))
        {
            using var doc = JsonDocument.Parse(raw, new JsonDocumentOptions { MaxDepth = 256 });
            var list = new List<PlanStatement>();
            foreach (var e in doc.RootElement.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object) throw new FormatException("A plan entry is not an object.");
                if (e.TryGetProperty("rows", out var rows))
                {
                    var columns = e.GetProperty("columns").EnumerateArray().Select(x => x.GetString() ?? "").ToArray();
                    var table = rows.EnumerateArray().Select(row => row.EnumerateArray().Select(x => x.ValueKind == JsonValueKind.String ? x.GetString() ?? "" : x.ToString()).ToArray()).ToList();
                    list.Add(Statement(e.TryGetProperty("text", out var t) ? t.GetString() : null, columns, table));
                }
                else if (e.TryGetProperty("id", out _))
                {
                    // TiDB's FORMAT='tidb_json', pasted: one array of root operators.
                    var n = 0;
                    var root = Json(e, ref n);
                    list.Add(new PlanStatement { Text = null, Root = root, SubtreeCost = root.SubtreeCost, MissingIndexes = [], Warnings = [] });
                }
                else throw new FormatException("A plan entry has neither rows nor an operator id.");
            }
            if (list.Count == 0) throw new FormatException("The plan holds no statement.");
            return new PlanTree { Statements = list.ToArray() };
        }
        var (cols, data) = ReadTableText(raw);
        return new PlanTree { Statements = [Statement(null, cols, data)] };
    }

    /// <summary>
    /// A table as a client prints it: boxed (<c>| id | estRows | … |</c> between <c>+---+</c> rules) or tab-separated, with
    /// a header row naming <c>id</c> and <c>estRows</c>.
    /// </summary>
    static (string[] Columns, List<string[]> Rows) ReadTableText(string text)
    {
        string[]? columns = null;
        var rows = new List<string[]>();
        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            if (line.Trim().Length == 0 || line.TrimStart().StartsWith('+')) continue;
            string[] cells;
            if (line.TrimStart().StartsWith('|'))
            {
                var inner = line.Trim();
                inner = inner[1..];
                if (inner.EndsWith('|')) inner = inner[..^1];
                cells = inner.Split('|').Select(x => x.Trim()).ToArray();
            }
            else cells = line.Split('\t');
            if (columns == null)
            {
                if (cells.Any(x => x.Trim() == "id") && cells.Any(x => x.Trim() == "estRows")) columns = cells.Select(x => x.Trim()).ToArray();
                continue;
            }
            // The id column keeps its tree drawing: only the trailing spaces of the box are dropped.
            rows.Add(cells);
        }
        if (columns == null || rows.Count == 0) throw new FormatException("This text is not a TiDB plan table (no header with id and estRows).");
        return (columns, rows);
    }

    sealed class Row
    {
        public required string[] Cells;
        public int Depth;
        public readonly List<Row> Children = [];
    }

    static PlanStatement Statement(string? text, string[] columns, List<string[]> table)
    {
        int Col(string name) => Array.FindIndex(columns, c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase));
        var id = Col("id");
        if (id < 0 || Col("estRows") < 0) throw new FormatException("The plan table has no id or estRows column.");
        var roots = new List<Row>();
        var stack = new List<Row>();
        foreach (var cells in table)
        {
            if (cells.Length <= id) throw new FormatException("A plan row is shorter than its header.");
            var (depth, _) = TreePrefix(cells[id]);
            var row = new Row { Cells = cells, Depth = depth };
            while (stack.Count > 0 && stack[^1].Depth >= depth) stack.RemoveAt(stack.Count - 1);
            if (stack.Count == 0) roots.Add(row); else stack[^1].Children.Add(row);
            stack.Add(row);
        }
        if (roots.Count == 0) throw new FormatException("The plan table has no rows.");
        var n = 0;
        PlanNode root;
        if (roots.Count == 1) root = Build(roots[0], columns, ref n);
        else
        {
            var kids = new List<PlanNode>();
            var topId = (n++).ToString(CultureInfo.InvariantCulture);
            foreach (var r in roots) kids.Add(Build(r, columns, ref n));
            root = new PlanNode
            {
                Id = topId, Operator = "plan", PhysicalOp = "plan", EstRows = 0, SubtreeCost = kids.Sum(k => k.SubtreeCost), Warnings = [], Properties = [], Children = kids.ToArray(),
            };
        }
        return new PlanStatement { Text = text, Root = root, SubtreeCost = root.SubtreeCost, MissingIndexes = [], Warnings = PseudoStats(root) };
    }

    /// <summary>The drawing before an operator's name: its depth (two characters a level) and the name after it.</summary>
    internal static (int Depth, string Name) TreePrefix(string id)
    {
        var i = 0;
        while (i < id.Length && id[i] is ' ' or '│' or '├' or '└' or '─') i++;
        return (i / 2, id[i..].Trim());
    }

    static PlanNode Build(Row row, string[] columns, ref int n)
    {
        string Cell(string name)
        {
            var i = Array.FindIndex(columns, c => string.Equals(c, name, StringComparison.OrdinalIgnoreCase));
            return i >= 0 && i < row.Cells.Length ? row.Cells[i].Trim() : "";
        }
        var nodeId = (n++).ToString(CultureInfo.InvariantCulture);
        var children = new List<PlanNode>();
        foreach (var c in row.Children) children.Add(Build(c, columns, ref n));
        var (_, name) = TreePrefix(Cell("id"));
        var props = new Dictionary<string, string>();
        foreach (var col in columns)
        {
            if (col.Equals("id", StringComparison.OrdinalIgnoreCase)) continue;
            var v = Cell(col);
            if (v.Length > 0 && v != "N/A") props[col] = v;
        }
        props["id"] = name;
        return Node(nodeId, name, Number(Cell("estRows")), Number(Cell("estCost")), Cell("actRows") is { Length: > 0 } act ? Number(act) : null,
            Cell("execution info"), Cell("access object"), props, children);
    }

    static PlanNode Node(string nodeId, string name, double? estRows, double? estCost, double? actRows, string executionInfo, string accessObject,
        Dictionary<string, string> props, List<PlanNode> children)
    {
        // "IndexReader_46(Build)": the operator, its plan id and its side of a join.
        var side = name.EndsWith("(Build)", StringComparison.Ordinal) ? "Build" : name.EndsWith("(Probe)", StringComparison.Ordinal) ? "Probe" : null;
        var bare = side == null ? name : name[..name.LastIndexOf('(')];
        var underscore = bare.LastIndexOf('_');
        var op = underscore > 0 && bare[(underscore + 1)..].All(char.IsAsciiDigit) ? bare[..underscore] : bare;
        if (side != null) props["side"] = side;
        var subtree = estCost ?? children.Sum(c => c.SubtreeCost);
        return new PlanNode
        {
            Id = nodeId, Operator = side == null ? op : $"{op} ({side})", PhysicalOp = op, ObjectName = ObjectOf(accessObject),
            EstRows = estRows ?? 0, EstCost = Math.Max(0, subtree - children.Sum(c => c.SubtreeCost)), SubtreeCost = subtree,
            ActualRows = actRows, ActualExecutions = Info(executionInfo, "loops") is { } loops ? Number(loops) : null, ElapsedMs = Duration(Info(executionInfo, "time")),
            Warnings = [], Properties = props, Children = children.ToArray(),
        };
    }

    /// <summary>tidb_json: id, estRows, actRows, taskType, accessObject, executeInfo, operatorInfo, memoryInfo, diskInfo, subOperators.</summary>
    static PlanNode Json(JsonElement e, ref int n)
    {
        var nodeId = (n++).ToString(CultureInfo.InvariantCulture);
        var children = new List<PlanNode>();
        if (e.TryGetProperty("subOperators", out var subs) && subs.ValueKind == JsonValueKind.Array)
            foreach (var s in subs.EnumerateArray()) if (s.ValueKind == JsonValueKind.Object) children.Add(Json(s, ref n));
        string Str(string name) => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
        var props = new Dictionary<string, string>();
        foreach (var p in e.EnumerateObject())
            if (p.Name != "subOperators" && p.Value.ValueKind == JsonValueKind.String && p.Value.GetString() is { Length: > 0 } v && v != "N/A") props[p.Name] = v;
        return Node(nodeId, Str("id"), Number(Str("estRows")), Number(Str("estCost")), Str("actRows") is { Length: > 0 } a ? Number(a) : null,
            Str("executeInfo"), Str("accessObject"), props, children);
    }

    static double? Number(string s) =>
        double.TryParse(s.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var d) ? d : null;

    /// <summary>"table:t1, index:ix_v(v)" → "t1"; partitions and CTEs as they are written.</summary>
    static string? ObjectOf(string accessObject)
    {
        if (accessObject.Length == 0) return null;
        foreach (var part in accessObject.Split(','))
        {
            var p = part.Trim();
            if (p.StartsWith("table:", StringComparison.Ordinal)) return p[6..];
        }
        return accessObject;
    }

    /// <summary>The value of <c>key:value</c> at the top level of TiDB's execution info ("time:880.5µs, loops:2, …").</summary>
    static string? Info(string info, string key)
    {
        var depth = 0;
        var start = 0;
        for (var i = 0; i <= info.Length; i++)
        {
            if (i < info.Length && info[i] is '{' or '[') depth++;
            else if (i < info.Length && info[i] is '}' or ']') depth = Math.Max(0, depth - 1);
            else if (i == info.Length || (info[i] == ',' && depth == 0))
            {
                var part = info[start..i].Trim();
                var colon = part.IndexOf(':');
                if (colon > 0 && part[..colon].Trim() == key) return part[(colon + 1)..].Trim();
                start = i + 1;
            }
        }
        return null;
    }

    /// <summary>TiDB's durations: "880.5µs", "12.3ms", "1.5s", "1m2.5s", "2h1m0s", "35ns".</summary>
    internal static double? Duration(string? text)
    {
        if (string.IsNullOrEmpty(text)) return null;
        double total = 0;
        var i = 0;
        var any = false;
        while (i < text.Length)
        {
            var from = i;
            while (i < text.Length && (char.IsAsciiDigit(text[i]) || text[i] == '.')) i++;
            if (i == from || !double.TryParse(text[from..i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v)) return any ? total : null;
            var unitFrom = i;
            while (i < text.Length && !char.IsAsciiDigit(text[i]) && text[i] != '.') i++;
            double? ms = text[unitFrom..i] switch
            {
                "ns" => v / 1e6, "µs" or "us" => v / 1e3, "ms" => v, "s" => v * 1e3, "m" => v * 60e3, "h" => v * 3600e3, _ => null,
            };
            if (ms == null) return any ? total : null;
            total += ms.Value;
            any = true;
        }
        return any ? total : null;
    }

    /// <summary>Operators that read a table without statistics (operator info "stats:pseudo"): their row estimates are guesses.</summary>
    static string[] PseudoStats(PlanNode root)
    {
        var tables = new SortedSet<string>(StringComparer.Ordinal);
        void Walk(PlanNode n)
        {
            if (n.Properties.TryGetValue("operator info", out var info) && info.Contains("stats:pseudo", StringComparison.Ordinal) && n.ObjectName is { } t) tables.Add(t);
            else if (n.Properties.TryGetValue("operatorInfo", out var j) && j.Contains("stats:pseudo", StringComparison.Ordinal) && n.ObjectName is { } u) tables.Add(u);
            foreach (var c in n.Children) Walk(c);
        }
        Walk(root);
        return tables.Count == 0 ? [] :
            [$"No statistics for {string.Join(", ", tables)} (stats:pseudo): row estimates are guesses until ANALYZE TABLE runs."];
    }
}
