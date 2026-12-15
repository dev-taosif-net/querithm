using System.Diagnostics;
using System.Text;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Providers.Postgres.CockroachDb;
using Xunit.Abstractions;

namespace Querithm.Tests;

/// <summary>
/// OPEN-ITEMS 2026-12-09 (CockroachDB): schema compare reads which views and routines use which objects from their text
/// (pg_depend is empty), checking every module against every table, view, routine and sequence name. Measured on a
/// many-routines, short-names schema: 1,000 tables t0…t999, 400 PL/pgSQL functions f0…f399 of about 1.5 KB each. The
/// timing is printed (noisy on a shared machine); the test asserts the references found, and a loose bound.
/// </summary>
public class CockroachDbReferenceTimingTests(ITestOutputHelper output)
{
    static SchemaModel ManyRoutines(int tables, int routines)
    {
        var columns = new[] { new ModelColumn { Name = "id", Type = "bigint" }, new ModelColumn { Name = "name", Type = "text", Nullable = true }, new ModelColumn { Name = "qty", Type = "bigint", Nullable = true } };
        var filler = string.Concat(Enumerable.Range(0, 20).Select(k => $"    -- step {k}: keep the count of the batch in qty and the label in name\n"));
        var modules = Enumerable.Range(0, routines).Select(i =>
        {
            var body = new StringBuilder();
            body.Append("CREATE OR REPLACE FUNCTION public.f").Append(i).Append("(p bigint) RETURNS bigint LANGUAGE plpgsql AS $$\nDECLARE x bigint;\nBEGIN\n");
            body.Append(filler);
            body.Append("    SELECT qty INTO x FROM public.t").Append(i % tables).Append(" WHERE id = p;\n");
            body.Append("    UPDATE public.t").Append((i + 1) % tables).Append(" SET name = 'n' WHERE id = p;\n");
            body.Append("    RETURN x + public.f").Append((i + 1) % routines).Append("(p - 1);\nEND\n$$");
            return new ModelModule { Schema = "public", Name = $"f{i}", Kind = ModuleKind.Function, Signature = "p bigint", Returns = "bigint", Definition = body.ToString() };
        }).ToArray();
        return new SchemaModel
        {
            Engine = Engine.CockroachDb, ServerVersion = "13.0.0", MajorVersion = 13, Database = "querithm", CapturedAt = 0, Schemas = ["public"], Extensions = [],
            Tables = Enumerable.Range(0, tables).Select(i => new ModelTable { Schema = "public", Name = $"t{i}", Columns = columns }).ToArray(),
            Modules = modules, Sequences = [], Types = [],
        };
    }

    [Fact]
    public void References_of_many_routines_with_short_names_are_read_once_per_definition()
    {
        var model = ManyRoutines(1_000, 400);
        CockroachDbSchemaCompare.Adapt(ManyRoutines(20, 10), []); // JIT
        var sw = Stopwatch.StartNew();
        var adapted = CockroachDbSchemaCompare.Adapt(model, []);
        sw.Stop();
        output.WriteLine($"#21.crdb-refs: Adapt of 1,000 tables and 400 routines took {sw.Elapsed.TotalMilliseconds:0} ms");
        var f0 = adapted.Modules.Single(m => m.Name == "f0");
        Assert.Equal(["f1", "t0", "t1"], f0.References.Select(r => r.Name).Order(StringComparer.Ordinal));
        var last = adapted.Modules.Single(m => m.Name == "f399");
        Assert.Equal(["f0", "t399", "t400"], last.References.Select(r => r.Name).Order(StringComparer.Ordinal));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(60), $"took {sw.Elapsed}");
    }
}
