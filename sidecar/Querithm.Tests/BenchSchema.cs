using System.Text;
using Querithm.Contract;

namespace Querithm.Tests;

/// <summary>
/// The completion benchmark's schema files (scripts/bench/completion/schemas) read into snapshots, as
/// scripts/bench/completion/schemaFile.ts reads them: 78 tables every engine has and its own, with keys.
/// </summary>
static class BenchSchema
{
    public static string Folder { get; } = Path.Combine(RepoRoot(), "scripts", "bench", "completion");

    static string RepoRoot()
    {
        var dir = AppContext.BaseDirectory;
        while (dir != null && !File.Exists(Path.Combine(dir, "pnpm-lock.yaml"))) dir = Path.GetDirectoryName(dir);
        return dir ?? throw new InvalidOperationException("no repository root above the tests");
    }

    /// <param name="file">pg, mssql, mysql, oracle, sqlite, duckdb, clickhouse, cockroachdb, tidb, cassandra.</param>
    public static (SchemaSnapshot Snapshot, string? Login) Load(string file)
    {
        var d = new Directives();
        var own = new List<Table>();
        Read(File.ReadAllLines(Path.Combine(Folder, "schemas", file + ".txt")), d, own, false);
        var common = new List<Table>();
        if (d.UseCommon) Read(File.ReadAllLines(Path.Combine(Folder, "schemas", "common.txt")), d, common, true);
        List<Table> all = [.. common, .. own];
        var id = all.Select((t, i) => (t, i)).ToDictionary(x => x.t.Key, x => x.i);
        Column Target(Column c)
        {
            var to = all[id[c.Ref![0]]];
            return c.Ref.Length > 1 ? to.Columns.First(x => x.Name == (common.Contains(to) ? d.Names(c.Ref[1]) : c.Ref[1])) : to.Columns.First(x => x.Pk);
        }
        string TypeOf(Column c) => c.Type ?? TypeOf(Target(c));
        var fks = new List<SnapFk>();
        var objects = all.Select((t, i) =>
        {
            foreach (var c in t.Columns)
                if (c.Ref != null && !d.NoFks)
                    fks.Add(new SnapFk { Name = $"fk_{t.Name}_{c.Name}", Parent = i + 1, Referenced = id[c.Ref[0]] + 1, Columns = [new FkColumnPair { Parent = c.Name, Referenced = Target(c).Name }] });
            foreach (var (columns, table, refs) in t.Fks)
                if (!d.NoFks)
                    fks.Add(new SnapFk { Name = $"fk_{t.Name}_{columns[0]}", Parent = i + 1, Referenced = id[table] + 1, Columns = [.. columns.Select((c, k) => new FkColumnPair { Parent = c, Referenced = refs[k] })] });
            return new SnapObject
            {
                Id = i + 1, Schema = t.Schema, Name = t.Name, Kind = t.Kind,
                Columns = t.Columns.Count == 0 ? null : [.. t.Columns.Select((c, o) =>
                {
                    var column = new SnapColumn { Name = c.Name, Type = d.TypeText(TypeOf(c)), Nullable = c.Nullable, Identity = c.Identity, Pk = c.Pk, Ordinal = o + 1 };
                    // As its driver gives them: the place in the key, no identity, and only a key column is never null.
                    return !d.Cassandra ? column : column with
                    {
                        Identity = false, Nullable = c.Role == null, KeyRole = c.Role ?? (c.Static ? KeyRole.Static : null), KeyPosition = c.Role == null ? null : c.Position,
                        KeyDescending = c.Role == KeyRole.Clustering ? c.Descending : null,
                    };
                })],
                ReturnType = t.Returns,
            };
        }).ToArray();
        return (new SchemaSnapshot { ProfileId = "p", Database = d.Database, Status = SnapshotStatus.Fresh, RefreshedAt = 1, Objects = objects, Fks = [.. fks] }, d.Login);
    }

    sealed class Directives
    {
        public string Database = "db";
        public string? Login;
        public Func<string, string> Names = s => s;
        public readonly Dictionary<string, string> SchemaOf = [];
        public readonly Dictionary<string, string> Types = [];
        public bool UseCommon, NoFks, Cassandra;

        public string TypeText(string type)
        {
            var open = type.IndexOf('(');
            return Types.TryGetValue(open < 0 ? type : type[..open], out var to) ? to.Replace("(N)", $"({(open < 0 ? "80" : type[(open + 1)..^1])})") : type;
        }
    }

    sealed class Column
    {
        public required string Name;
        public string? Type;
        public bool Pk, Identity, Nullable, Static, Descending;
        public string[]? Ref;
        public KeyRole? Role;
        public int Position;
    }

    sealed record Table(ObjectKind Kind, string Schema, string Name, string Key, List<Column> Columns, List<(string[] Columns, string Table, string[] Refs)> Fks, string? Returns);

    /// <summary>The parts between top-level separators; quotes and brackets keep theirs.</summary>
    static List<string> Split(string s, char at)
    {
        var parts = new List<string>();
        var cur = new StringBuilder();
        var (depth, angles, quote) = (0, 0, '\0');
        foreach (var c in s)
        {
            if (quote != '\0') { if (c == quote) quote = '\0'; }
            else if (c is '"' or '`') quote = c;
            else if (c == '(') depth++;
            else if (c == ')') depth--;
            else if (c == '<') { depth++; angles++; }
            else if (c == '>' && angles > 0) { depth--; angles--; } // else the end of an arrow
            else if (c == at && depth == 0) { parts.Add(cur.ToString().Trim()); cur.Clear(); continue; }
            cur.Append(c);
        }
        parts.Add(cur.ToString().Trim());
        return [.. parts.Where(p => p.Length > 0)];
    }

    static string Bare(string s) => s.Length > 1 && s[0] is '"' or '`' && s[^1] == s[0] ? s[1..^1] : s;
    static string[] PathOf(string s) => [.. Split(s, '.').Select(Bare)];
    static string Inside(string s) => s[(s.IndexOf('(') + 1)..s.LastIndexOf(')')];

    static string TypeByName(string name)
    {
        var n = name.ToLowerInvariant();
        if (n == "id" || n.EndsWith("_id")) return "bigint";
        if (n.EndsWith("_at")) return "timestamp";
        if (n.EndsWith("_date") || n.EndsWith("_on")) return "date";
        if (n.StartsWith("is_") || n.StartsWith("has_")) return "bool";
        if (n == "quantity" || n.EndsWith("_count")) return "int";
        return n == "total" || n.EndsWith("_amount") || n.EndsWith("_price") ? "money" : "text(80)";
    }

    static (List<Column>, List<(string[], string, string[])>) Columns(string list, Func<string, string> spell)
    {
        var columns = new List<Column>();
        var fks = new List<(string[], string, string[])>();
        string[] key = [];
        List<string> keyed = [];
        string[] Names(string s) => [.. Split(Inside(s), ',').Select(n => spell(Bare(n)))];
        foreach (var part in Split(list, ','))
        {
            var w = Split(part, ' ');
            // key(a, b), and Cassandra's key((a, b), c desc): the parts of a composite partition key first.
            if (w[0].StartsWith("key(")) { keyed = Split(Inside(w[0]), ','); key = [.. keyed.SelectMany(k => k[0] == '(' ? Names(k) : [spell(Bare(Split(k, ' ')[0]))])]; continue; }
            if (w[0].StartsWith("fk(")) { fks.Add((Names(w[0]), PathOf(w[2][..w[2].IndexOf('(')])[^1], Names(w[2]))); continue; }
            var c = new Column { Name = spell(Bare(w[0])) };
            for (var i = 1; i < w.Count; i++)
                switch (w[i])
                {
                    case "pk": c.Pk = true; break;
                    case "identity": c.Identity = true; break;
                    case "null": c.Nullable = true; break;
                    case "static": c.Static = true; break;
                    case "->": c.Ref = PathOf(w[++i]); break;
                    default: c.Type = w[i]; break;
                }
            if (c.Type == null && c.Ref == null) c.Type = TypeByName(Bare(w[0]));
            columns.Add(c);
        }
        var partition = keyed.Count > 0 && keyed[0][0] == '(' ? Names(keyed[0]).Length : 1;
        for (var i = 0; i < key.Length; i++)
        {
            var c = columns.First(c => c.Name == key[i]);
            (c.Pk, c.Role, c.Position) = (true, i < partition ? KeyRole.Partition : KeyRole.Clustering, i < partition ? i + 1 : i - partition + 1);
            c.Descending = i >= partition && keyed[i - partition + 1].EndsWith(" desc");
        }
        foreach (var c in columns.Where(c => c.Pk && c.Role == null)) (c.Role, c.Position) = (KeyRole.Partition, 1);
        return (columns, fks);
    }

    static void Read(string[] lines, Directives d, List<Table> tables, bool common)
    {
        var spell = common ? d.Names : s => s;
        foreach (var raw in lines)
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var word = line.Split(' ')[0];
            var rest = line[word.Length..].Trim();
            if (!common)
                switch (word)
                {
                    case "engine": d.Cassandra = rest == "cassandra"; continue;
                    case "database": d.Database = rest; continue;
                    case "login": d.Login = rest; continue;
                    case "names": d.Names = rest == "pascal" ? s => string.Concat(s.Split('_').Select(w => w.Length == 0 ? w : char.ToUpperInvariant(w[0]) + w[1..])) : rest == "upper" ? s => s.ToUpperInvariant() : s => s; continue;
                    case "use": d.UseCommon = true; continue;
                    case "nofk": d.NoFks = true; continue;
                    case "schema":
                        var to = rest.Split("->");
                        foreach (var g in to[0].Split(',')) d.SchemaOf[g.Trim()] = to[1].Trim();
                        continue;
                    case "type":
                        foreach (var t in Split(rest, ',')) { var p = t.Split("->"); d.Types[p[0].Trim()] = p[1].Trim(); }
                        continue;
                }
            if (word is "func" or "tvf" or "proc" or "sequence")
            {
                var open = rest.IndexOf('(');
                var path = PathOf(open < 0 ? rest : rest[..open]);
                var kind = word switch { "func" => ObjectKind.Func, "tvf" => ObjectKind.Tvf, "proc" => ObjectKind.Proc, _ => ObjectKind.Sequence };
                var depth = 0;
                var close = open;
                for (; open >= 0 && close < rest.Length; close++) { if (rest[close] == '(') depth++; else if (rest[close] == ')' && --depth == 0) break; }
                var after = open < 0 ? "" : rest[(close + 1)..].Trim();
                tables.Add(new Table(kind, path[0], path[1], path[1], word == "tvf" ? Columns(after[(after.IndexOf(':') + 1)..], spell).Item1 : [], [], after.StartsWith("->") ? after[2..].Trim() : null));
                continue;
            }
            var parts = Split(line, ':');
            var kindOf = word switch { "view" => ObjectKind.View, "udt" => ObjectKind.Type, _ => ObjectKind.Table };
            var name = PathOf(kindOf == ObjectKind.Table ? parts[0] : parts[0][word.Length..].Trim());
            var (columns, fks) = Columns(line[(line.IndexOf(parts[0], StringComparison.Ordinal) + parts[0].Length + 1)..], spell);
            tables.Add(new Table(kindOf, common ? d.SchemaOf.GetValueOrDefault(name[0]) ?? d.SchemaOf["*"] : name[0], spell(name[1]), name[1], columns, fks, null));
        }
    }
}
