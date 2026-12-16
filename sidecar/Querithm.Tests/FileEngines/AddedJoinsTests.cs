using System.Data.Common;
using System.Globalization;
using System.Text;
using System.Text.Json;
using DuckDB.NET.Data;
using Microsoft.Data.Sqlite;
using Xunit.Abstractions;

namespace Querithm.Tests.FileEngines;

/// <summary>
/// Column-first completion adds a table to a query that is already there (completion Phase 2 slice 4): nothing of what the query
/// said may change. The webview's test (src/editor/completion/__tests__/addedJoins.test.ts) writes every row it offers for some
/// 250 shapes of a query into added-joins.json; here each query runs before and after on SQLite and DuckDB, over seeded rows
/// full of equal names, NULLs and, where the engine allows them, keys that point at nothing. The new column is a constant in
/// both, so that the rest must be the same: values, rows and, under an ORDER BY, their order. A join that says "several rows"
/// may repeat rows, but must lose and add none.
/// </summary>
public sealed class AddedJoinsTests(ITestOutputHelper output)
{
    sealed record Case(string Engine, string Query, string[] After);
    internal record Corpus(Dictionary<string, string> Tables, string[][] Keys);
    sealed record Queries(Dictionary<string, string> Tables, string[][] Keys, Case[] Cases) : Corpus(Tables, Keys);

    internal const int Seed = 20261216;

    static Queries Read([System.Runtime.CompilerServices.CallerFilePath] string here = "") =>
        JsonSerializer.Deserialize<Queries>(File.ReadAllText(Path.Combine(Path.GetDirectoryName(here)!, "added-joins.json")), new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

    static string Literal(string? s) => s == null ? "NULL" : $"'{s}'";

    /// <summary>How an engine writes the tables: its types, a name with a blank, a date, what stands after the columns.</summary>
    internal sealed record Ddl(string Number = "BIGINT", string Text = "VARCHAR(40)", string Date = "DATE", char Open = '"', char Close = '"', string DatePrefix = "", bool Keys = true, bool NullableWord = false, string After = "");

    /// <summary>The tables with their keys and rows. <paramref name="loose"/>: the engine keeps rows whose key points at nothing.</summary>
    internal static IEnumerable<string> Setup(Corpus q, bool loose, int seed, Ddl? ddl = null)
    {
        var d = ddl ?? new Ddl();
        string Name(string n) => n.All(c => c is >= 'a' and <= 'z' or '_') ? n : $"{d.Open}{n.Replace('~', ' ')}{d.Close}";
        string Type(string? t) => t switch { "t" => d.Text, "d" => d.Date, _ => d.Number };
        var random = new Random(seed);
        var done = new HashSet<string>();
        var left = q.Tables.Keys.ToList();
        while (left.Count > 0)
        {
            var table = left.First(t => q.Keys.Where(k => k[0] == t).All(k => done.Contains(k[2])));
            left.Remove(table);
            done.Add(table);
            var columns = q.Tables[table].Split(' ').Select(c => { var p = c.Split(':'); return (Name: p[0].TrimEnd('*', '?'), Key: p[0].EndsWith('*'), Null: p[0].EndsWith('?'), Type: p.ElementAtOrDefault(1)); }).ToArray();
            var keys = q.Keys.Where(k => k[0] == table).ToDictionary(k => k[1], k => k[2]);
            var parts = columns.Select(c => $"{Name(c.Name)} {(d.NullableWord && c.Null ? $"Nullable({Type(c.Type)})" : Type(c.Type) + (d.NullableWord || c.Null ? "" : " NOT NULL"))}");
            if (d.Keys) parts = parts.Append($"PRIMARY KEY ({columns.Single(c => c.Key).Name})").Concat(keys.Select(k => $"FOREIGN KEY ({k.Key}) REFERENCES {k.Value}(id)"));
            yield return $"CREATE TABLE {Name(table)} ({string.Join(", ", parts)}){d.After}";
            // One receipt is for an order only: no second row of one, and orders without any.
            var count = table switch { "cities" or "tags" => 3, "order_lines" => 9, "receipts" => 3, "odd table" => 4, _ => 6 };
            var rows = new List<string>();
            for (var i = 1; i <= count; i++)
            {
                var values = columns.Select(c =>
                    c.Key ? i.ToString(CultureInfo.InvariantCulture)
                    : c.Type == "d" ? d.DatePrefix + Literal($"202{random.Next(2)}-0{random.Next(1, 4)}-0{i}")
                    : c.Type == "t" ? Literal($"{table[0]}{c.Name[0]}{random.Next(3)}")
                    : c.Null && random.Next(3) == 0 ? "NULL"
                    : c.Name.EndsWith("_id", StringComparison.Ordinal) ? random.Next(1, (keys.GetValueOrDefault(c.Name) == "cities" ? 4 : 5) + (loose || !keys.ContainsKey(c.Name) ? 4 : 0)).ToString(CultureInfo.InvariantCulture)
                    : (random.Next(1, 5) * 10).ToString(CultureInfo.InvariantCulture));
                rows.Add($"({string.Join(", ", values)})");
            }
            yield return $"INSERT INTO {Name(table)} VALUES {string.Join(", ", rows)}";
        }
    }

    static List<string> Rows(DbConnection c, string sql)
    {
        using var cmd = c.CreateCommand();
        cmd.CommandText = sql;
        using var r = cmd.ExecuteReader();
        var rows = new List<string>();
        while (r.Read())
        {
            var row = new StringBuilder();
            for (var i = 0; i < r.FieldCount; i++) row.Append(r.IsDBNull(i) ? "∅" : Text(r.GetValue(i))).Append('|');
            rows.Add(row.ToString());
        }
        return rows;
    }
    static string Text(object v) => v is System.Collections.IEnumerable list and not string ? $"[{string.Join(",", list.Cast<object?>().Select(x => x == null ? "∅" : Text(x)))}]" : Convert.ToString(v, CultureInfo.InvariantCulture)!;

    /// <summary>What the new column's place holds in both texts: a constant, the marks and all.</summary>
    internal static string Constant(string marked) => marked[..marked.IndexOf('\u0001')] + "'X'" + marked[(marked.IndexOf('\u0002') + 1)..];

    internal static string Real(string marked) => marked.Replace("\u0001", "", StringComparison.Ordinal).Replace("\u0002", "", StringComparison.Ordinal);

    /// <summary>The query says the same: its rows, in its order; with <paramref name="several"/> each of them once or more, and no other.</summary>
    internal static bool Same(string query, bool several, List<string> before, List<string> after) =>
        several ? before.ToHashSet().SetEquals(after)
        : Ordered(query) ? before.SequenceEqual(after)
        : before.Order(StringComparer.Ordinal).SequenceEqual(after.Order(StringComparer.Ordinal));

    /// <summary>The query itself has an ORDER BY, not only one inside it.</summary>
    internal static bool Ordered(string query)
    {
        var depth = 0;
        for (var i = 0; i < query.Length; i++)
        {
            if (query[i] == '(') depth++;
            else if (query[i] == ')') depth--;
            else if (depth == 0 && string.CompareOrdinal(query, i, "ORDER BY", 0, 8) == 0) return true;
        }
        return false;
    }

    [Theory]
    [InlineData("sqlite")]
    [InlineData("duckDb")]
    public void A_query_says_what_it_said_before_a_table_was_added(string engine)
    {
        var q = Read();
        var cases = q.Cases.Where(c => c.Engine == engine).ToArray();
        var bad = new List<string>();
        var ran = 0;
        for (var seed = Seed; seed < Seed + 3; seed++)
        {
            using DbConnection c = engine == "sqlite" ? new SqliteConnection("Data Source=:memory:;Foreign Keys=False") : new DuckDBConnection("Data Source=:memory:");
            c.Open();
            foreach (var sql in Setup(q, engine == "sqlite", seed)) Rows(c, sql);
            if (engine == "duckDb") Rows(c, "SET threads = 1");
            foreach (var x in cases)
            {
                List<string> before;
                try { before = Rows(c, x.Query.Replace("#", "'X'", StringComparison.Ordinal)); }
                catch (DbException e) { bad.Add($"does not run as it stands: {x.Query}\n    {e.Message}"); continue; }
                foreach (var marked in x.After)
                {
                    ran++;
                    var several = marked.StartsWith("several ", StringComparison.Ordinal);
                    var text = several ? marked["several ".Length..] : marked;
                    try
                    {
                        Rows(c, Real(text));
                        var after = Rows(c, Constant(text));
                        if (!Same(x.Query, several, before, after)) bad.Add($"{x.Query}\n    {text}\n    before {string.Join(" ", before)}\n    after  {string.Join(" ", after)}");
                    }
                    catch (DbException e) { bad.Add($"{x.Query}\n    {text}\n    {e.Message}"); }
                }
            }
        }
        output.WriteLine($"{engine}: {cases.Length} queries, {ran} rows run before and after, {bad.Count} bad");
        Assert.True(ran > 1000, $"{ran} rows only");
        Assert.True(bad.Count == 0, $"{bad.Count} bad of {ran}:\n{string.Join("\n", bad.Distinct().Take(60))}");
    }
}
