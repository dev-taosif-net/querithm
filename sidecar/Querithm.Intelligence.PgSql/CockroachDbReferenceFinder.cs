using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.PgSql.Completion;

namespace Querithm.Intelligence.PgSql;

/// <summary>
/// Find usages and rename for CockroachDB (Phase D6): PostgreSQL's token finder over the definitions CockroachDB gives
/// (<c>pg_views</c>, <c>pg_get_functiondef</c>, <c>pg_get_triggerdef</c>; names there are written database.schema.name).
/// What the server does on a rename differs from PostgreSQL's, measured on v26.2.13:
/// <list type="bullet">
/// <item>A trigger keeps its table, columns and function by id: it follows every rename (<see cref="ServerTracked"/>).</item>
/// <item>A view (materialized or not) and a routine (SQL or PL/pgSQL) keep what they read by id too, but CockroachDB
/// refuses to rename a table, view or column one of them reads (SQLSTATE 2BP01, "because view … depends on it") and a
/// routine one of them calls (0A000). So no view or routine is rewritten: each one that reads the target blocks the rename
/// (<see cref="BlocksRename"/>), and Querithm refuses it up front with their names.</item>
/// </list>
/// </summary>
public sealed class CockroachDbReferenceFinder : IReferenceFinder
{
    readonly PgReferenceFinder _pg = new(PgCompletionRules.Cockroach);

    public RefScan Find(string text, RefTarget target, RefContext ctx) => _pg.Find(text, target, ctx);
    public RefTarget? TargetAt(string text, int offset, RefContext ctx) => _pg.TargetAt(text, offset, ctx);
    public IReadOnlyList<(int Offset, int Length)>? LocalOccurrences(string text, int offset) => _pg.LocalOccurrences(text, offset);
    public string Rename(string original, string newName) => _pg.Rename(original, newName);

    /// <summary>Triggers only: CockroachDB rewrites nothing else, it refuses the rename instead (<see cref="BlocksRename"/>).</summary>
    public bool ServerTracked(string definition, ObjectKind kind) => kind == ObjectKind.Trigger;

    public bool BlocksRename(string definition, ObjectKind kind) => kind is ObjectKind.View or ObjectKind.Func or ObjectKind.Tvf or ObjectKind.Proc;
}
