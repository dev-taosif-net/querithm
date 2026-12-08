using System.Data.Common;
using System.Globalization;
using System.Text;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;

namespace Querithm.Providers.Postgres.CockroachDb;

/// <summary>
/// CockroachDB plans (Phase D6, §11). CockroachDB's EXPLAIN has text forms only (no JSON): <c>EXPLAIN (VERBOSE)</c> for
/// the estimated plan and <c>EXPLAIN ANALYZE (VERBOSE)</c> for the actual one, one <c>info</c> row per line. The tree is
/// drawn with a bullet (•) before each operator and its properties (<c>key: value</c>) indented under it; a child's bullet
/// sits four columns right of its parent's. Lines before the first operator are the statement's own (planning and
/// execution time). Core runs ANALYZE inside a transaction it always rolls back (a savepoint inside the user's open one),
/// so a write it plans is undone; the statement-level "auto commit" CockroachDB applies outside a transaction never
/// happens there. Each statement is sent alone, split by the PostgreSQL tokenizer.
/// </summary>
public sealed class CockroachDbPlans : IPlanProvider
{
    public const string Format = "crdb-text";

    /// <summary>Separates the plans of a multi-statement text in <see cref="PlanResult.Raw"/> (a line EXPLAIN never prints).</summary>
    internal const string StatementSeparator = "\n\u001e\n";

    /// <summary>Deepest operator nesting a plan may have (plan.parse reads untrusted text; the tree is built recursively).</summary>
    internal const int MaxDepth = 256;

    readonly PostgresPlans _pg = new();

    static readonly CockroachDbLanguageService Language = new();

    public const string DdlActualPlanRefusal =
        "An actual plan of DDL or TRUNCATE is refused on CockroachDB: it commits the open transaction before such a statement, so Querithm could not roll the statement back. Use the estimated plan.";

    /// <summary>
    /// PostgreSQL's check first (a text that splits differently with a backslash; CockroachDB keeps
    /// standard_conforming_strings on, but the tokenizer cannot know the server). An actual plan of DDL (TRUNCATE, IMPORT and
    /// RESTORE included) is refused: CockroachDB commits the plan's transaction before the statement runs (measured v26.2).
    /// </summary>
    public string? Refusal(string sql, PlanMode mode) =>
        _pg.Refusal(sql, mode) ?? (mode == PlanMode.Actual && Language.Classify(sql).HasDdl ? DdlActualPlanRefusal : null);

    public async Task<PlanResult> GetPlanAsync(DbConnection c, string sql, PlanMode mode, CancellationToken ct)
    {
        if (Refusal(sql, mode) is { } refusal) throw new NotSupportedException(refusal);
        var statements = PgTokenizer.Statements(PgTokenizer.Tokenize(sql), cockroach: true)
            .Select(st => st.Where(t => !t.IsTrivia).ToList())
            .Where(st => st.Count > 0)
            .Select(st => sql[st[0].Offset..(st[^1].Offset + st[^1].Length)])
            .ToList();
        var prefix = mode == PlanMode.Actual ? "EXPLAIN ANALYZE (VERBOSE) " : "EXPLAIN (VERBOSE) ";
        var raws = new List<string>();
        foreach (var stmt in statements)
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = prefix + stmt;
            var lines = new StringBuilder();
            await using (var r = await cmd.ExecuteReaderAsync(ct).ConfigureAwait(false))
                while (await r.ReadAsync(ct).ConfigureAwait(false))
                    lines.Append(r.IsDBNull(0) ? "" : r.GetString(0)).Append('\n');
            raws.Add(lines.ToString().TrimEnd('\n'));
        }
        var parsed = raws.Select((raw, i) => ParseOne(raw, statements[i])).ToArray();
        return new PlanResult { Plan = new PlanTree { Statements = parsed }, Raw = string.Join(StatementSeparator, raws), Format = Format };
    }

    public PlanTree Parse(string raw)
    {
        var parts = raw.Replace("\r\n", "\n").Split(StatementSeparator, StringSplitOptions.RemoveEmptyEntries);
        var statements = parts.Where(p => p.Trim().Length > 0).Select(p => ParseOne(p, null)).ToArray();
        if (statements.Length == 0 || statements.All(s => s.Root == null)) throw new FormatException("No CockroachDB plan operator (•) in the text.");
        return new PlanTree { Statements = statements };
    }

    sealed class Builder(int column, string op)
    {
        public readonly int Column = column;
        public readonly string Op = op;
        public readonly Dictionary<string, string> Props = new(StringComparer.Ordinal);
        public readonly List<string> Flags = [];
        public readonly List<Builder> Children = [];
    }

    internal static PlanStatement ParseOne(string raw, string? text)
    {
        var header = new Dictionary<string, string>(StringComparer.Ordinal);
        var stack = new List<Builder>();
        Builder? root = null;
        foreach (var rawLine in raw.Split('\n'))
        {
            var line = rawLine.TrimEnd('\r');
            var bullet = line.IndexOf('•');
            if (bullet >= 0 && IsTreeOnly(line, bullet))
            {
                var node = new Builder(bullet, line[(bullet + 1)..].Trim());
                while (stack.Count > 0 && stack[^1].Column >= bullet) stack.RemoveAt(stack.Count - 1);
                if (stack.Count == 0)
                {
                    if (root != null) throw new FormatException("A CockroachDB plan has one root operator.");
                    root = node;
                }
                else stack[^1].Children.Add(node);
                if (stack.Count >= MaxDepth) throw new FormatException($"The plan nests deeper than {MaxDepth} operators.");
                stack.Add(node);
                continue;
            }
            var content = StripTree(line);
            if (content.Length == 0) continue;
            var (key, value) = Split(content);
            if (stack.Count == 0)
            {
                if (key != null && root == null) header[key] = value;
                continue;
            }
            if (key != null) stack[^1].Props.TryAdd(key, value);
            else stack[^1].Flags.Add(content);
        }
        var counter = 0;
        var tree = root == null ? null : Build(root, ref counter);
        var warnings = new List<string>();
        foreach (var k in new[] { "distribution", "vectorized", "plan type", "isolation level", "maximum memory usage" })
            if (header.TryGetValue(k, out var v)) warnings.Add($"{k}: {v}");
        return new PlanStatement
        {
            Text = text,
            Root = tree,
            MissingIndexes = [],
            Warnings = [.. warnings],
            ElapsedMs = header.TryGetValue("execution time", out var et) ? Duration(et) : null,
            CpuMs = Sum(Duration(header.GetValueOrDefault("sql cpu time")), Duration(header.GetValueOrDefault("kv cpu time"))),
        };
    }

    static double? Sum(double? a, double? b) => a == null && b == null ? null : (a ?? 0) + (b ?? 0);

    /// <summary>Everything before the bullet is tree drawing (│ ├ └ ─ and spaces): a bullet inside a value is not an operator.</summary>
    static bool IsTreeOnly(string line, int upTo)
    {
        for (var i = 0; i < upTo; i++)
            if (line[i] is not (' ' or '│' or '├' or '└' or '─')) return false;
        return true;
    }

    static string StripTree(string line)
    {
        var i = 0;
        while (i < line.Length && line[i] is ' ' or '│' or '├' or '└' or '─') i++;
        return line[i..].Trim();
    }

    static (string? Key, string Value) Split(string content)
    {
        var colon = content.IndexOf(": ", StringComparison.Ordinal);
        return colon > 0 ? (content[..colon], content[(colon + 2)..]) : (content.EndsWith(':') ? content[..^1] : null, "");
    }

    static PlanNode Build(Builder b, ref int counter)
    {
        var id = (counter++).ToString(CultureInfo.InvariantCulture);
        var children = new List<PlanNode>();
        foreach (var c in b.Children) children.Add(Build(c, ref counter));
        var est = Rows(b.Props.GetValueOrDefault("estimated row count"));
        var actual = Rows(b.Props.GetValueOrDefault("actual row count"));
        var props = new Dictionary<string, string>(b.Props);
        if (b.Flags.Count > 0) props["flags"] = string.Join(", ", b.Flags);
        var warnings = new List<PlanWarning>();
        if (b.Props.TryGetValue("spans", out var spans) && spans.StartsWith("FULL SCAN", StringComparison.Ordinal))
            warnings.Add(new PlanWarning { Kind = "fullScan", Message = "Full table scan" });
        if (b.Props.GetValueOrDefault("estimated row count")?.Contains("missing stats", StringComparison.Ordinal) == true)
            warnings.Add(new PlanWarning { Kind = "missingStats", Message = "The table has no statistics: estimates are guesses" });
        if (actual is { } a && est is { } e && e > 0 && (a / e > 10 || (a > 0 && e / a > 10)))
            warnings.Add(new PlanWarning { Kind = "cardinality", Message = $"Actual rows {a:N0} vs estimated {e:N0}" });
        var physical = b.Op.Length == 0 ? "operator" : b.Op;
        return new PlanNode
        {
            Id = id,
            Operator = physical,
            PhysicalOp = physical,
            ObjectName = b.Props.GetValueOrDefault("table") ?? b.Props.GetValueOrDefault("into") ?? b.Props.GetValueOrDefault("from"),
            EstRows = est ?? 0,
            ActualRows = actual,
            ElapsedMs = Duration(b.Props.GetValueOrDefault("execution time")),
            Warnings = [.. warnings],
            Properties = props,
            Children = [.. children],
        };
    }

    /// <summary>"1,234 (100% of the table; …)" → 1234; null when the value does not start with a number.</summary>
    internal static double? Rows(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        var end = 0;
        while (end < value.Length && (char.IsAsciiDigit(value[end]) || value[end] is ',' or '.')) end++;
        return end > 0 && double.TryParse(value[..end].Replace(",", ""), NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : null;
    }

    /// <summary>"146µs", "2ms", "1.5s", "1m2s" → milliseconds; null for anything else.</summary>
    internal static double? Duration(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var s = value.Trim();
        double total = 0;
        var any = false;
        var i = 0;
        while (i < s.Length)
        {
            var start = i;
            while (i < s.Length && (char.IsAsciiDigit(s[i]) || s[i] == '.')) i++;
            if (i == start || !double.TryParse(s[start..i], NumberStyles.Float, CultureInfo.InvariantCulture, out var n)) return null;
            var unitStart = i;
            while (i < s.Length && !char.IsAsciiDigit(s[i]) && s[i] != '.') i++;
            var factor = s[unitStart..i] switch { "ns" => 1e-6, "µs" or "us" => 1e-3, "ms" => 1, "s" => 1e3, "m" => 6e4, "h" => 3.6e6, _ => double.NaN };
            if (double.IsNaN(factor)) return null;
            total += n * factor;
            any = true;
        }
        return any ? total : null;
    }
}
