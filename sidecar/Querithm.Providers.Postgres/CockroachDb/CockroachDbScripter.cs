using System.Data.Common;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql;

namespace Querithm.Providers.Postgres.CockroachDb;

/// <summary>
/// Object scripting on CockroachDB (Phase D6). Tables, views and sequences are scripted with the server's own
/// <c>SHOW CREATE</c> (columns, primary key, indexes, column families, comments as CockroachDB has them); a PostgreSQL
/// column list would lose the key and indexes. Routines, triggers and types (enum, composite) go through the PostgreSQL
/// scripter in its CockroachDB mode (routine arguments without <c>array_fill</c>, CREATE OR REPLACE TRIGGER), whose
/// catalog reads CockroachDB answers the same way (measured v26.2). The name in SHOW CREATE is always
/// quoted, so a reserved word or a mixed-case name stays one identifier.
/// </summary>
public sealed class CockroachDbScripter : IObjectScripter
{
    readonly PostgresScripter _pg = new(cockroach: true);
    readonly CockroachDbMetadata _meta = new();

    internal static string QuoteAlways(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

    public async Task<string> ScriptAsync(DbConnection c, ObjectRef o, ScriptKind kind, CancellationToken ct)
    {
        if (o.Kind is not (ObjectKind.Table or ObjectKind.View or ObjectKind.Sequence)
            || kind is ScriptKind.Drop or ScriptKind.SelectTop or ScriptKind.Execute or ScriptKind.Enable or ScriptKind.Disable)
            return await _pg.ScriptAsync(c, o, kind, ct).ConfigureAwait(false);
        var name = PostgresMetadata.Qualified(o);
        var keyword = o.Kind switch { ObjectKind.View => "VIEW", ObjectKind.Sequence => "SEQUENCE", _ => "TABLE" };
        var create = await CockroachDbErrors.ReadAsync(async t =>
        {
            await using var cmd = c.CreateCommand();
            cmd.CommandText = $"SELECT create_statement FROM [SHOW CREATE {QuoteAlways(o.Schema)}.{QuoteAlways(o.Name)}]";
            return await cmd.ExecuteScalarAsync(t).ConfigureAwait(false) as string;
        }, ct).ConfigureAwait(false) ?? throw new InvalidOperationException($"No definition for {name}.");
        create = create.TrimEnd();
        if (!create.EndsWith(';')) create += ";";
        // A materialized view is listed as a view: its DROP needs MATERIALIZED (read from SHOW CREATE's tokens).
        var lead = PgTokenizer.Tokenize(create).Where(t => !t.IsTrivia).Take(2).ToList();
        if (o.Kind == ObjectKind.View && lead.Count == 2 && lead[0].Is("CREATE") && lead[1].Is("MATERIALIZED")) keyword = "MATERIALIZED VIEW";
        return kind switch
        {
            ScriptKind.DropCreate => $"DROP {keyword} IF EXISTS {name};\n{create}\n",
            ScriptKind.Alter => _meta.ToEditableScript(create, new Capabilities
            {
                CompletionTier = "", Trace = new(), Debugger = new(), EstimatedPlan = new(), ActualPlan = new(),
            }) + "\n",
            _ => create + "\n",
        };
    }
}
