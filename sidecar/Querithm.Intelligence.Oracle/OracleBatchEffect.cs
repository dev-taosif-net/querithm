using Querithm.Contract.Providers;

namespace Querithm.Intelligence.Oracle;

/// <summary>
/// What an Oracle batch does to data (<see cref="IDialectService.ReadEffect"/>), on tokens. DDL commits before and after
/// itself; a PL/SQL block may do anything its calls do, and may commit. Outside the Tx button the driver commits every
/// statement, also after a typed SET TRANSACTION (measured); under it, the statement after a typed COMMIT begins the next
/// transaction.
/// </summary>
static class OracleBatchEffect
{
    static readonly HashSet<string> RowWrites = new(["INSERT", "UPDATE", "DELETE", "MERGE"], StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<string> Reads = new(["SELECT", "WITH", "EXPLAIN", "SET", "LOCK", "SAVEPOINT"], StringComparer.OrdinalIgnoreCase);

    public static void Read(string text, IReadOnlySet<string> ddlVerbs, BatchEffect effect)
    {
        if (effect.BeganInTransaction) effect.Autocommit(false);
        foreach (var st in OracleSplitter.Split(text))
        {
            if (st.Kind == OracleStatementKind.ClientCommand) continue;
            var code = st.Code.ToList();
            while (code.Count > 0 && code[0].IsP("(")) code.RemoveAt(0);
            if (code.Count == 0) continue;
            var verb = OracleLanguageService.Verb(code);
            if (st.Kind == OracleStatementKind.PlSql && verb != "CREATE")
            {
                effect.Statement(WriteEffect.Possible);
                if (code.Exists(t => t.Is("COMMIT"))) effect.ImpliedCommit();
            }
            else if (verb == "COMMIT") effect.Commit();
            else if (verb == "ROLLBACK")
            {
                if (!code.Exists(t => t.Is("TO"))) effect.Rollback(); // back to a savepoint: the transaction stays open
            }
            else if (verb == "ALTER" && code.Count > 1 && code[1].Is("SESSION")) effect.Statement(WriteEffect.None);
            else if (verb == "ALTER" && code.Count > 1 && code[1].Is("SYSTEM")) effect.WriteOutside();
            else if (verb == "CREATE" && code.Count > 2 && code[1].Is("PRIVATE") && code[2].Is("TEMPORARY")) effect.Statement(WriteEffect.None); // the session's own; commits nothing
            else if (ddlVerbs.Contains(verb)) effect.CommittingWrite();
            else effect.Statement(RowWrites.Contains(verb) ? WriteEffect.Write : Reads.Contains(verb) ? WriteEffect.None : WriteEffect.Possible);
        }
    }
}
