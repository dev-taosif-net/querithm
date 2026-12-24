using System.Data.Common;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.Cassandra;

namespace Querithm.Providers.Cassandra;

/// <summary>Script as CREATE (the server's own text), DROP and SELECT, and CREATE OR REPLACE of a routine. The rest is refused with a reason.</summary>
internal sealed class CassandraScripter(CassandraMetadata metadata) : IObjectScripter
{
    public const string VirtualTable = "A virtual table belongs to the node itself: no statement can drop or create it.";
    public const string NoAlterTable = "Script as ALTER is not available for a Cassandra table: change it with ALTER TABLE … ADD, DROP, RENAME or WITH.";
    public const string NoAlterView =
        "Script as ALTER is not available for a materialized view: CQL can change only its options, with ALTER MATERIALIZED VIEW … WITH. Use DROP and CREATE for its columns, its key and its WHERE.";
    public const string NoAlterType = "Script as ALTER is not available for a Cassandra type: change it with ALTER TYPE … ADD or ALTER TYPE … RENAME.";
    public const string NoAlterTrigger = "Cassandra has no ALTER TRIGGER: drop the trigger and create it again.";
    public const string NoToggle = "Cassandra cannot disable a trigger; drop and create it instead.";
    public const string NoExecute = "Cassandra has no stored procedures to execute. A function or an aggregate is called in a SELECT: SELECT name(column) FROM table.";

    public async Task<string> ScriptAsync(DbConnection connection, ObjectRef obj, ScriptKind kind, CancellationToken ct)
    {
        switch (kind)
        {
            case ScriptKind.SelectTop when obj.Kind is ObjectKind.Table or ObjectKind.View: return $"SELECT *\nFROM {CassandraMetadata.NameOf(obj)}\nLIMIT 100;";
            case ScriptKind.Create: return await CreateAsync(connection, obj, ct).ConfigureAwait(false);
            case ScriptKind.Drop: return await DropAsync(connection, obj, "", ct).ConfigureAwait(false);
            case ScriptKind.DropCreate:
                var drop = await DropAsync(connection, obj, "IF EXISTS ", ct).ConfigureAwait(false);
                return $"{drop}\n{await CreateAsync(connection, obj, ct).ConfigureAwait(false)}";
            case ScriptKind.Alter:
                return obj.Kind switch
                {
                    ObjectKind.Func => CassandraMetadata.Editable(await CreateAsync(connection, obj, ct).ConfigureAwait(false)),
                    ObjectKind.View => throw new NotSupportedException(NoAlterView),
                    ObjectKind.Type => throw new NotSupportedException(NoAlterType),
                    ObjectKind.Trigger => throw new NotSupportedException(NoAlterTrigger),
                    _ => throw new NotSupportedException(NoAlterTable),
                };
            case ScriptKind.Enable or ScriptKind.Disable: throw new NotSupportedException(NoToggle);
            case ScriptKind.Execute: throw new NotSupportedException(NoExecute);
            default: throw new NotSupportedException($"Script as {kind} is not available for this kind of Cassandra object.");
        }
    }

    async Task<string> CreateAsync(DbConnection connection, ObjectRef obj, CancellationToken ct) =>
        await metadata.GetDefinitionAsync(connection, obj, ct).ConfigureAwait(false) ?? throw Gone(obj);

    /// <summary>A routine is dropped by its argument types: its name alone is refused by the server when two share it.</summary>
    static async Task<string> DropAsync(DbConnection connection, ObjectRef obj, string condition, CancellationToken ct)
    {
        var name = CassandraMetadata.NameOf(obj);
        switch (obj.Kind)
        {
            case ObjectKind.Table:
                await RefuseVirtualAsync(connection, obj, ct).ConfigureAwait(false);
                return $"DROP TABLE {condition}{name};";
            case ObjectKind.View: return $"DROP MATERIALIZED VIEW {condition}{name};";
            case ObjectKind.Type: return $"DROP TYPE {condition}{name};";
            case ObjectKind.Func:
                var routines = await CassandraMetadata.RoutinesAsync(connection, obj, ct).ConfigureAwait(false);
                return routines.Count > 0 ? string.Join("\n", routines.Select(r => $"DROP {CassandraMetadata.Noun(r.Kind)} {condition}{name}{r.Signature};")) : throw Gone(obj);
            case ObjectKind.Trigger:
                var trigger = await CassandraMetadata.TriggerAsync(connection, obj, ct).ConfigureAwait(false) ?? throw Gone(obj);
                return $"DROP TRIGGER {condition}{CqlKeywords.Name(obj.Name)} ON {CqlKeywords.Name(obj.Schema)}.{CqlKeywords.Name(trigger.Of)};";
            default: throw new NotSupportedException("Scripts of this kind of object are not available for Cassandra.");
        }
    }

    static async Task RefuseVirtualAsync(DbConnection connection, ObjectRef obj, CancellationToken ct)
    {
        var found = false;
        await CassandraCatalog.ReadOptionalAsync(connection, "SELECT table_name FROM system_virtual_schema.tables WHERE keyspace_name = ? AND table_name = ?", [obj.Schema, obj.Name], _ => found = true, ct).ConfigureAwait(false);
        if (found) throw new NotSupportedException(VirtualTable);
    }

    static InvalidOperationException Gone(ObjectRef obj) => new($"{obj.Schema}.{obj.Name} is not in the catalog any more.");
}
