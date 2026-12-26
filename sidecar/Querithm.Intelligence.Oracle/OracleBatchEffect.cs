using Querithm.Contract.Providers;

namespace Querithm.Intelligence.Oracle;

/// <summary>
/// What an Oracle batch does to data (<see cref="IDialectService.ReadEffect"/>), on tokens. DDL commits before and after
/// itself; a PL/SQL block or CALL may do anything its calls do, and may commit. Outside the Tx button the driver commits
/// every statement, also after a typed SET TRANSACTION (measured), so nothing stays open; under it, the statement after a
/// typed COMMIT begins the next transaction.
/// </summary>
static class OracleBatchEffect
{
    static readonly HashSet<string> RowWrites = new(["INSERT", "UPDATE", "DELETE", "MERGE"], StringComparer.OrdinalIgnoreCase);
    static readonly HashSet<string> Reads = new(["SELECT", "WITH", "EXPLAIN", "SET", "LOCK", "SAVEPOINT"], StringComparer.OrdinalIgnoreCase);

    public static void Read(string text, IReadOnlySet<string> ddlVerbs, BatchEffect effect)
    {
        var held = effect.BeganInTransaction; // the Tx button's mode: a transaction follows each one that ends
        foreach (var st in OracleSplitter.Split(text))
        {
            if (st.Kind == OracleStatementKind.ClientCommand) continue;
            var code = st.Code.SkipWhile(t => t.IsP("(")).ToList();
            if (code.Count == 0) continue;
            var verb = OracleLanguageService.Verb(code);
            if (st.Kind == OracleStatementKind.PlSql && verb != "CREATE") Hidden(code, held, effect);
            else if (verb == "COMMIT") effect.Commit(chain: held);
            else if (verb == "ROLLBACK")
            {
                if (!code.Exists(t => t.Is("TO"))) effect.Rollback(chain: held); // back to a savepoint: the transaction stays open
            }
            else if (verb == "ALTER" && code.Count > 1 && code[1].Is("SESSION")) effect.Statement(WriteEffect.None);
            else if (verb == "ALTER" && code.Count > 1 && code[1].Is("SYSTEM"))
            {
                effect.Statement(WriteEffect.Write);
                effect.MayEnd(); // the documentation says it does not; not measured (the fixture's user may not run it)
            }
            else if ((verb == "CREATE" && code.Count > 2 && code[1].Is("PRIVATE") && code[2].Is("TEMPORARY")) || (verb is "DROP" or "TRUNCATE" && PrivateTable(code)))
            {
                // The session's own table. One that goes at the end of the transaction commits nothing; one that stays (ON COMMIT
                // PRESERVE DEFINITION) commits when it is made and dropped, against the documentation (both measured on 23.26). A
                // DROP does not show which it is.
                if (verb != "CREATE" || code.Exists(t => t.Is("PRESERVE")))
                {
                    effect.MayEnd();
                    effect.ImpliedCommit(chain: held);
                }
                effect.Statement(WriteEffect.None);
            }
            else if (ddlVerbs.Contains(verb)) effect.CommittingWrite(chain: held);
            else if (RowWrites.Contains(verb)) effect.Statement(WriteEffect.Write);
            else if (Reads.Contains(verb)) effect.Statement(WriteEffect.None);
            else Hidden(code, held, effect);
        }
    }

    /// <summary>DROP or TRUNCATE TABLE of a name with the prefix the server demands for a private temporary table (its default, PRIVATE_TEMP_TABLE_PREFIX).</summary>
    static bool PrivateTable(List<OracleToken> code) =>
        code.Count > 2 && code[1].Is("TABLE") && code.Skip(2).Any(t => t.Text.TrimStart('"').StartsWith("ORA$PTT_", StringComparison.OrdinalIgnoreCase));

    static void Hidden(List<OracleToken> code, bool held, BatchEffect effect)
    {
        if (!held)
        {
            effect.Statement(WriteEffect.Possible);
            effect.GoesOn(); // it may commit, and go on
            return;
        }
        effect.Call();
        if (code.Exists(t => t.Is("COMMIT"))) effect.Commit(chain: true);
    }
}
