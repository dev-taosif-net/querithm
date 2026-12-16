using Querithm.Contract;

namespace Querithm.Intelligence.PgSql.Completion;

/// <summary>
/// Names a routine written in the script gives its body, outside PL/pgSQL's dollar-quoted bodies (completion audit M12,
/// Phase 1): the table a trigger's NEW / OLD rows come from (SQLite, MySQL / MariaDB, Oracle — and a PostgreSQL trigger
/// function, through the CREATE TRIGGER that runs it), and the parameters and variables of a MySQL stored program or an
/// Oracle PL/SQL unit. On tokens only.
/// </summary>
static class RoutineScope
{
    /// <summary>
    /// CREATE … TRIGGER name {BEFORE | AFTER | INSTEAD OF} event [OF cols] ON [schema.]table …: the table, and the names its
    /// rows go by (<c>REFERENCING NEW [ROW] AS n OLD [ROW] AS o</c>, else NEW and OLD). Null when the tokens are no trigger.
    /// </summary>
    public static (string? Schema, string Table, string New, string Old)? Trigger(List<Tok> header)
    {
        // Only a CREATE … TRIGGER header: a column named trigger (SELECT a.trigger, new.| …) is no trigger (review 2026-12-03).
        var at = header.FindIndex(t => t.Is("TRIGGER"));
        if (at < 0 || at > 12 || !header[0].Is("CREATE")) return null;
        var depth = 0;
        for (var i = at + 1; i < header.Count; i++)
        {
            if (header[i].IsP("(")) { depth++; continue; }
            if (header[i].IsP(")")) { depth = Math.Max(0, depth - 1); continue; } // a stray ) never hides the rest
            if (depth > 0 || !header[i].Is("ON") || i + 1 >= header.Count || !header[i + 1].IsIdent) continue;
            if (header[i + 1].Is("DATABASE") || header[i + 1].Is("SCHEMA")) return null; // an Oracle system trigger
            var chain = PgScopeBuilder.Chain(header, i + 1);
            string newName = "NEW", oldName = "OLD";
            for (var k = chain[^1] + 1; k + 1 < header.Count && !header[k].Is("BEGIN"); k++)
            {
                if (!header[k].Is("REFERENCING")) continue;
                for (var j = k + 1; j + 2 < header.Count; j++)
                {
                    var isNew = header[j].Is("NEW");
                    if (!isNew && !header[j].Is("OLD")) break;
                    var n = j + 1;
                    if (header[n].Is("ROW")) n++;
                    if (n + 1 < header.Count && header[n].Is("AS")) n++;
                    if (n >= header.Count || !header[n].IsIdent) break;
                    if (isNew) newName = header[n].Name; else oldName = header[n].Name;
                    j = n;
                }
                break;
            }
            return (chain.Count >= 2 ? header[chain[^2]].Name : null, header[chain[^1]].Name, newName, oldName);
        }
        return null;
    }

    /// <summary>
    /// The table of the trigger that runs the PostgreSQL trigger function <paramref name="function"/>: a CREATE TRIGGER
    /// … ON table … EXECUTE {FUNCTION | PROCEDURE} function(…) anywhere in the script.
    /// </summary>
    public static (string? Schema, string Table, string New, string Old)? TriggerRunning(PgDocument doc, string function)
    {
        foreach (var (_, t) in doc.Facts("triggers", RunningTrigger))
            if (PgCompletionRules.Current.Names.Equals(t.Function, function)) return t.Trigger;
        return null;
    }

    /// <summary>The trigger a statement creates and the function it runs; null for any other statement.</summary>
    static (int At, ((string? Schema, string Table, string New, string Old) Trigger, string Function) Value)? RunningTrigger(List<PgToken> st, bool startsUnit)
    {
        var first = st.FindIndex(t => !t.IsTrivia);
        if (first < 0 || !st[first].Is("CREATE") || !st.Take(first + 16).Any(t => t.Is("TRIGGER"))) return null;
        var code = PgDocument.Code(st);
        if (Trigger(code) is not { } trigger) return null;
        var exec = code.FindIndex(t => t.Is("EXECUTE"));
        if (exec < 0 || exec + 2 >= code.Count || !(code[exec + 1].Is("FUNCTION") || code[exec + 1].Is("PROCEDURE"))) return null;
        var chain = PgScopeBuilder.Chain(code, exec + 2);
        return (code[0].Offset, (trigger, code[chain[^1]].Name));
    }

    static readonly HashSet<string> Modes = new(["IN", "OUT", "INOUT", "NOCOPY"], StringComparer.OrdinalIgnoreCase);

    /// <summary>Words a declaration section entry starts with that declare no variable.</summary>
    static readonly HashSet<string> NotVariable = new(["TYPE", "SUBTYPE", "PROCEDURE", "FUNCTION", "PRAGMA", "CONTINUE", "EXIT", "UNDO"], StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// The parameters and variables declared before <paramref name="cursor"/> in <paramref name="routine"/> — a MySQL /
    /// MariaDB stored program (<c>CREATE PROCEDURE p(IN a INT) BEGIN DECLARE v, w INT; …</c>) or an Oracle PL/SQL unit
    /// (<c>CREATE PROCEDURE p(a NUMBER) IS v NUMBER; … BEGIN</c>, <c>DECLARE v NUMBER; BEGIN</c>). A name counts from its
    /// declaration to the end of the routine (block scoping is approximated, as in PL/pgSQL).
    /// </summary>
    public static List<Var> Variables(List<Tok> routine, int cursor, PgResolver r)
    {
        var vars = new List<Var>();
        Parameters(routine, vars);
        var rules = PgCompletionRules.Current;
        var headerEnds = HeaderEnds(routine);
        for (var i = 0; i < routine.Count && routine[i].Offset < cursor; i++)
        {
            Tier2Cancellation.Check(i);
            var t = routine[i];
            // A declaration section: after DECLARE, or after the IS / AS that ends a subprogram's header (Oracle).
            var opens = t.Is("DECLARE") || headerEnds.Contains(i);
            if (!opens) continue;
            var j = i + 1;
            while (j < routine.Count && routine[j].Offset < cursor && !routine[j].Is("BEGIN"))
            {
                if (routine[j].IsP(";")) { j++; continue; }
                var end = j;
                for (var depth = 0; end < routine.Count && !(depth == 0 && routine[end].IsP(";")); end++)
                    depth += routine[end].IsP("(") ? 1 : routine[end].IsP(")") ? -1 : 0;
                // A statement, not a declaration, ends the section (MySQL declares one entry per DECLARE).
                if (!routine[j].IsIdent || routine[j].Kind == PgTokenKind.Word && rules.IsReserved(routine[j].Text) && !routine[j].Is("CURSOR")) break;
                if (end - j >= 2 && !(routine[j].Kind == PgTokenKind.Word && NotVariable.Contains(routine[j].Text)))
                    Declare(routine, j, Math.Min(end, routine.Count), vars, r);
                j = end + 1;
                if (j < routine.Count && routine[j].Is("DECLARE")) j++; // MySQL: DECLARE a INT; DECLARE b INT;
            }
            i = j - 1;
        }
        return vars.GroupBy(v => v.Name, rules.Names).Select(g => g.Last()).ToList();
    }

    /// <summary>
    /// The IS / AS tokens that end a PROCEDURE / FUNCTION / TRIGGER / PACKAGE [BODY] header (not <c>CURSOR c IS</c>, not
    /// <c>TYPE t IS</c>, not a select list's AS), in one pass: walking back from every AS was quadratic in a long routine.
    /// </summary>
    static HashSet<int> HeaderEnds(List<Tok> s)
    {
        var ends = new HashSet<int>();
        var open = false;
        var depth = 0;
        for (var k = 0; k < s.Count; k++)
        {
            Tier2Cancellation.Check(k);
            var t = s[k];
            if (t.IsP("(")) { depth++; continue; }
            if (t.IsP(")")) { depth = Math.Max(0, depth - 1); continue; }
            if (depth != 0) continue;
            if (t.Is("PROCEDURE") || t.Is("FUNCTION") || t.Is("TRIGGER") || t.Is("PACKAGE") || t.Is("BODY")) open = true;
            // RETURN emp.sal%TYPE IS: a %TYPE is part of the header, not a TYPE declaration.
            else if (t.IsP(";") || t.Is("BEGIN") || t.Is("CURSOR") || (t.Is("TYPE") && !(k > 0 && s[k - 1].IsP("%")))) open = false;
            else if (open && (t.Is("IS") || t.Is("AS"))) { ends.Add(k); open = false; }
        }
        return ends;
    }

    /// <summary>One entry of a declaration section: <c>a[, b] type …</c> (MySQL), <c>name [CONSTANT] type …</c>, <c>CURSOR c IS …</c>, <c>c CURSOR FOR …</c>.</summary>
    static void Declare(List<Tok> s, int j, int end, List<Var> vars, PgResolver r)
    {
        if (s[j].Is("CURSOR") && j + 1 < end && s[j + 1].IsIdent)
        {
            vars.Add(new Var(s[j + 1].Name, "cursor", CompletionKind.Cursor, s[j + 1].Offset, "cursor"));
            return;
        }
        // MySQL: DECLARE a, b INT — every name before the type.
        var names = new List<Tok> { s[j] };
        var k = j + 1;
        while (k + 1 < end && s[k].IsP(",") && s[k + 1].IsIdent) { names.Add(s[k + 1]); k += 2; }
        if (k >= end) return;
        if (s[k].Is("CURSOR")) { vars.Add(new Var(s[j].Name, "cursor", CompletionKind.Cursor, s[j].Offset, "cursor")); return; }
        if (s[k].Is("CONDITION") || s[k].Is("EXCEPTION")) return;
        if (names.Count == 1)
        {
            vars.Add(PlpgsqlBlockScanner.Declaration(s, j, end, r));
            return;
        }
        var typeEnd = k;
        while (typeEnd < end && !s[typeEnd].Is("DEFAULT")) typeEnd++;
        var type = PgScopeBuilder.Join(s, k, typeEnd);
        foreach (var n in names) vars.Add(new Var(n.Name, type, CompletionKind.Variable, n.Offset, "variable"));
    }

    /// <summary>The parameters of the routine's header: <c>PROCEDURE p([IN | OUT | INOUT | IN OUT | NOCOPY] name type [DEFAULT …], …)</c>.</summary>
    static void Parameters(List<Tok> s, List<Var> vars)
    {
        var k = s.FindIndex(t => t.Is("PROCEDURE") || t.Is("FUNCTION"));
        if (k < 0 || k > 12 || k + 1 >= s.Count || !s[k + 1].IsIdent) return;
        var chain = PgScopeBuilder.Chain(s, k + 1);
        var open = chain[^1] + 1;
        if (open >= s.Count || !s[open].IsP("(")) return;
        var close = PgScopeBuilder.Matches(s)[open];
        foreach (var item in PgScopeBuilder.Split(s, open + 1, close))
        {
            var a = item.TakeWhile(t => !t.Is("DEFAULT") && !t.IsP(":=") && !t.IsP("=")).ToList();
            var at = 0;
            while (at < a.Count && a[at].Kind == PgTokenKind.Word && Modes.Contains(a[at].Text)) at++;
            if (at >= a.Count || !a[at].IsIdent) continue;
            // MySQL's IN / OUT come first; Oracle's after the name (p IN OUT NUMBER).
            var typeAt = at + 1;
            while (typeAt < a.Count && a[typeAt].Kind == PgTokenKind.Word && Modes.Contains(a[typeAt].Text)) typeAt++;
            vars.Add(new Var(a[at].Name, PgScopeBuilder.Join(a, typeAt, a.Count), CompletionKind.Parameter, a[at].Offset, "parameter"));
        }
    }
}
