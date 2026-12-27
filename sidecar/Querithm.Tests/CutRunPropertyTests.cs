using System.Text;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Execution;
using Querithm.Core.Sessions;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.Sqlite;
using Querithm.Intelligence.TSql;
using Xunit.Abstractions;

namespace Querithm.Tests;

/// <summary>
/// §7's promise about a run that was cut short, held against random scripts instead of examples. Each script is run by a
/// small model of the server's transaction rules (<see cref="World"/>) over every outcome its text leaves open (which branch,
/// how many turns, what a procedure or a trigger did, how a failed batch failed, what was open before the run) and cut after
/// every statement of one batch, in each way a run is cut (<see cref="How"/>). What the user is told (<see cref="CutRun"/>)
/// must then hold in all of them: a write that stands or was lost in some outcome is told of, "rolled back by the server" is
/// said plainly only when it is true in every one, a transaction is spoken of only where one can have been open, and a script
/// whose text settles everything gets the exact answer. ClickHouse has no transactions, so there is nothing to model.
/// Seeded; <c>QUERITHM_CUTRUN_SCRIPTS</c> sets how many scripts each family gets (default 250), <c>QUERITHM_CUTRUN_PATHS</c> how
/// many outcomes of a cut are gone through one by one before as many again are drawn, <c>QUERITHM_CUTRUN_SEED</c> which scripts.
/// </summary>
public sealed class CutRunPropertyTests(ITestOutputHelper output)
{
    public enum Family { TSql, MySql, Postgres, Cockroach, Oracle, Sqlite, TiDb, DuckDb }

    /// <summary>
    /// How the run was cut: the connection went without an answer; the server could not say whether the batch took effect and
    /// the connection stays (40003); it went with the server's own answer (a killed session); it went after the last answer.
    /// </summary>
    enum How { Lost, Doubt, Ended, After }

    /// <summary>MySQL's rules: DDL and BEGIN commit what is open, and one batch may hold several statements (DELIMITER).</summary>
    static bool LikeMySql(Family family) => family is Family.MySql or Family.TiDb;

    /// <summary>BEGIN in a transaction, and COMMIT or ROLLBACK without one, are errors.</summary>
    static bool LikeSqlite(Family family) => family is Family.Sqlite or Family.DuckDb;

    static IDialectService Language(Family family) => family switch
    {
        Family.TSql => new TSqlLanguageService(),
        Family.MySql => new MySqlLanguageService(),
        Family.Postgres => new PgLanguageService(),
        Family.Cockroach => new CockroachDbLanguageService(),
        Family.Oracle => new OracleLanguageService(),
        Family.TiDb => new TiDbLanguageService(),
        Family.DuckDb => new DuckDbLanguageService(),
        _ => new SqliteLanguageService(),
    };

    // ------------------------------------------------------------------ scripts

    abstract record Node;
    /// <summary>One row, known by its number.</summary>
    sealed record Write(int Id) : Node;
    sealed record Read : Node;
    sealed record Ddl(int Id) : Node;
    sealed record Begin(string? Name = null) : Node;
    sealed record Commit(bool Chain = false) : Node;
    sealed record Rollback(bool Chain = false) : Node;
    sealed record Save(string Name) : Node;
    sealed record RollbackTo(string Name) : Node;
    /// <summary>A procedure: any of <see cref="Bodies"/>.</summary>
    sealed record Call(int Id, bool Insert = false) : Node;
    /// <summary>A block that commits or not (MariaDB's compound statement, PL/SQL).</summary>
    sealed record MayCommit : Node;
    sealed record Autocommit(bool On) : Node;
    /// <summary>MySQL's completion_type = 1; a statement that commits on MySQL and not on MariaDB; one that writes nothing and commits.</summary>
    sealed record Completion : Node;
    sealed record LoadIndex : Node;
    /// <summary>A query to a server that reads a backslash as an escape. Under NO_BACKSLASH_ESCAPES its string ends early and holds a statement of its own.</summary>
    /// <param name="Refused">Behind that statement the string goes on with prose, at which such a server stops.</param>
    sealed record Elsewhere(Node Does, bool Refused = false) : Node;
    /// <summary>A row with <c>it\'s</c>, semicolons and prose in its data, which a server under NO_BACKSLASH_ESCAPES refuses.</summary>
    sealed record Prose(int Id) : Node;
    sealed record Flush : Node;
    /// <summary>Of CockroachDB's restart savepoint, or of the one that began a transaction (SQLite), it commits.</summary>
    sealed record Release(string Name) : Node;
    /// <summary>SQL Server skips every statement until it is off again.</summary>
    sealed record NoExec(bool On) : Node;
    sealed record If(Node[] Then, Node[] Else) : Node;
    sealed record While(Node[] Body) : Node;
    sealed record Try(Node[] Body, Node[] Catch) : Node;
    sealed record Goto : Node;
    sealed record Label : Node;
    sealed record Return : Node;
    sealed record Break(bool Continue) : Node;

    /// <param name="Fails">The run's earlier batches whose answer was an error (SQL Server runs on).</param>
    sealed record Batch(Node[] Nodes, int Times = 1, bool Fails = false);

    static readonly Read R = new();

    static string Sql(Family family, Node node) => node switch
    {
        Write w => family == Family.TSql ? $"INSERT dbo.t VALUES ({w.Id})" : $"INSERT INTO t VALUES ({w.Id})",
        Read => family == Family.TSql ? "SELECT a FROM dbo.t" : "SELECT a FROM t",
        Ddl d => $"CREATE TABLE t{d.Id} (a INT)",
        Begin b => family switch { Family.TSql => $"BEGIN TRAN {b.Name}".TrimEnd(), Family.MySql => "START TRANSACTION", _ => "BEGIN" },
        Flush => LikeMySql(family) ? "FLUSH TABLES" : "ANALYZE t",
        NoExec n => $"SET NOEXEC {(n.On ? "ON" : "OFF")}",
        Commit c => c.Chain ? "COMMIT AND CHAIN" : "COMMIT",
        Rollback r => r.Chain ? "ROLLBACK AND CHAIN" : "ROLLBACK",
        Save s => family == Family.TSql ? $"SAVE TRAN {s.Name}" : $"SAVEPOINT {s.Name}",
        RollbackTo r => family == Family.TSql ? $"ROLLBACK TRAN {r.Name}" : $"ROLLBACK TO {r.Name}",
        Call { Insert: true } => "INSERT dbo.t EXEC dbo.p",
        Call => family switch { Family.TSql => "EXEC dbo.p", Family.TiDb or Family.DuckDb => "EXECUTE monthly", _ => "CALL p()" },
        MayCommit => family == Family.Oracle ? "BEGIN IF a = 1 THEN COMMIT; END IF; END;" : "BEGIN NOT ATOMIC IF 1 = @a THEN COMMIT; END IF; END",
        Autocommit a => family == Family.TSql ? $"SET IMPLICIT_TRANSACTIONS {(a.On ? "OFF" : "ON")}" : $"SET autocommit = {(a.On ? 1 : 0)}",
        Completion => "SET completion_type = 1",
        LoadIndex => "LOAD INDEX INTO CACHE t",
        Elsewhere e => $"SELECT 'a\\'; {Sql(family, e.Does)}; {(e.Refused ? "so it is'" : "SELECT 1 /* ' /* */")}",
        Prose p => $"UPDATE t SET a = 'it\\'s &lt;b&gt; so; do it; ok' WHERE b = {p.Id}",
        Release r => $"RELEASE SAVEPOINT {r.Name}",
        If i => $"IF @a = 1 BEGIN {Sql(family, i.Then)} END{(i.Else.Length > 0 ? $" ELSE BEGIN {Sql(family, i.Else)} END" : "")}",
        While w => $"WHILE @a < 3 BEGIN {Sql(family, w.Body)} END",
        Try t => $"BEGIN TRY {Sql(family, t.Body)} END TRY BEGIN CATCH {Sql(family, t.Catch)} END CATCH",
        Goto => "GOTO again",
        Label => "again:",
        Return => "RETURN",
        Break b => b.Continue ? "CONTINUE" : "BREAK",
        _ => throw new ArgumentOutOfRangeException(nameof(node)),
    };

    static string Sql(Family family, Node[] nodes)
    {
        var text = new StringBuilder();
        foreach (var n in nodes) text.Append(Sql(family, n)).Append(n is Label ? " " : "; ");
        return text.ToString().TrimEnd();
    }

    static string Sql(Family family, Batch[] batches) => family == Family.TSql
        ? string.Concat(batches.Select(b => $"{Sql(family, b.Nodes)}\nGO{(b.Times > 1 ? $" {b.Times}" : "")}\n"))
        : string.Concat(batches.Select(b => family != Family.Oracle && (b.Nodes.Length > 1 || b.Nodes[0] is MayCommit)
            ? $"DELIMITER //\n{Sql(family, b.Nodes)}//\nDELIMITER ;\n"
            : Sql(family, b.Nodes[0]) + (b.Nodes[0] is MayCommit ? "\n/\n" : ";\n")));

    // ------------------------------------------------------------------ the model server

    readonly record struct Row(int Id, int Run, bool Hidden);

    /// <summary>The choices of one outcome, stepped through in order until every one was seen; where there are too many, the rest are drawn.</summary>
    sealed class Choices
    {
        readonly List<(int Value, int Of)> _path = [];
        int _at;
        public Random? Drawn { get; set; }
        public int Next(int of)
        {
            if (Drawn != null) return Drawn.Next(of);
            if (_at == _path.Count) _path.Add((0, of));
            return _path[_at++].Value;
        }
        public bool Advance()
        {
            if (Drawn != null) return true;
            _at = 0;
            while (_path.Count > 0 && _path[^1].Value + 1 >= _path[^1].Of) _path.RemoveAt(_path.Count - 1);
            if (_path.Count == 0) return false;
            _path[^1] = (_path[^1].Value + 1, _path[^1].Of);
            return true;
        }
    }

    /// <summary>What all outcomes of one cut have in common, or not.</summary>
    sealed class Seen
    {
        public int Outcomes;
        /// <summary>Stand in some outcome; do not although they ran; went with the connection.</summary>
        public readonly HashSet<Row> Stands = [], Gone = [], Lost = [];
        /// <summary>The cut batch's own rows that stand although one of its later statements is running.</summary>
        public readonly HashSet<Row> Partly = [];
        /// <summary>The cut batch's own ROLLBACK ended them: what its text asks for, whether or not it ran.</summary>
        public readonly HashSet<Row> RolledBackByText = [];
        /// <summary>
        /// Some outcome: a row of a transaction the cut batch was in stands; the batch ran without one, to its end or to an error with nothing behind it that may
        /// begin one; none was open when it began; one was open.
        /// </summary>
        public bool TransactionKept, EndsWithoutAny, StartsWithoutAny, OneWasOpen;
        /// <summary>Some outcome: the cut batch committed what an earlier one wrote.</summary>
        public bool CommitsEarlier;
    }

    enum Flow { Next, Break, Continue, Leave, Goto, Throw }

    /// <summary>One server connection in one outcome. The rules are the documented ones; where servers differ, that is a choice.</summary>
    /// <param name="noEscapes">The session's sql_mode has NO_BACKSLASH_ESCAPES: one setting for the whole run, so outcomes under the other one are not compared with these.</param>
    sealed class World(Family family, Choices choices, Seen seen, bool noEscapes)
    {
        int _count;
        bool _auto = true, _completion, _released, _restart, _noExec, _bySavepoint;
        string? _outer;
        readonly List<Row> _pending = [];
        readonly HashSet<Row> _stands = [], _gone = [], _during = [];
        readonly List<(string Name, int At)> _savepoints = [];
        readonly bool _variant = family is Family.MySql or Family.Cockroach && choices.Next(2) == 1; // MariaDB; autocommit_before_ddl off
        bool _elsewhere;
        int _run = -1, _jumps, _throwIn = -1, _failIn = -1, _failMode, _depthOfTry;
        bool _cutting, _hadAny, _mayFail, _failed;
        Row[] _earlier = [];
        /// <summary>An outcome that contradicts what the run saw (an error it was not told of): not one.</summary>
        public bool Dead { get; private set; }

        /// <summary>None: autocommit, nothing open. Open: row 0 in it, its depth and autocommit unknown. Unknown: either.</summary>
        public void StartIn(TxState before)
        {
            if (before == TxState.None) return;
            var open = before == TxState.Open || choices.Next(2) == 0;
            if (family == Family.TSql || LikeMySql(family)) _auto = choices.Next(2) == 0;
            if (family == Family.Oracle) _auto = !open; // the Tx button's mode
            if (!open) return;
            _count = family == Family.TSql ? 1 + choices.Next(2) : 1;
            if (family == Family.Sqlite && choices.Next(2) == 0) // SAVEPOINT a began it
            {
                _bySavepoint = true;
                _savepoints.Add(("a", 0));
            }
            _pending.Add(new Row(0, -1, false));
        }

        /// <summary>The connection goes after the last answer.</summary>
        public void After()
        {
            Cutting();
            seen.EndsWithoutAny |= !_hadAny;
        }

        void Cutting()
        {
            _cutting = true;
            _hadAny = _count > 0;
            seen.StartsWithoutAny |= _count == 0;
            _earlier = [.. _pending];
            _during.UnionWith(_pending);
            Point();
        }

        public void Batch(Batch batch, bool cut)
        {
            _run++;
            _jumps = 0;
            _failed = false;
            _mayFail = batch.Fails && !cut;
            (_failIn, _failMode) = _mayFail ? (choices.Next(4), choices.Next(3)) : (-1, 0);
            if (cut) Cutting();
            var refusedAt = batch.Nodes.Length;
            for (var pc = 0; pc < batch.Nodes.Length && !Dead; pc++)
            {
                var flow = Step(batch.Nodes[pc]);
                if (_failed && flow == Flow.Leave) refusedAt = pc;
                if (flow is Flow.Leave or Flow.Throw) break;
                if (flow != Flow.Goto) continue;
                if (++_jumps > 2) Dead = true; // a longer run of the same
                pc = Array.FindIndex(batch.Nodes, n => n is Label);
            }
            if (Dead) return;
            if (_mayFail && !_failed) Dead = true; // the run saw an error
            // "Rolled back" is no wrong word for a BEGIN that the server never came to: nothing the sentence speaks of stands, and an "unless" for each it\'s in a
            // row's data, which some sql_mode refuses, would be worse.
            else if (cut) seen.EndsWithoutAny |= !_hadAny && !batch.Nodes.Skip(refusedAt).Any(n => MayOpen(family, n));
        }

        /// <summary>The connection goes here.</summary>
        void Point()
        {
            if (!_cutting || Dead) return;
            seen.Outcomes++;
            seen.OneWasOpen |= _count > 0;
            seen.Stands.UnionWith(_stands);
            seen.Gone.UnionWith(_gone);
            seen.Gone.UnionWith(_pending);
            seen.Lost.UnionWith(_pending);
            foreach (var r in _during) seen.TransactionKept |= _stands.Contains(r);
            foreach (var r in _earlier) seen.CommitsEarlier |= _stands.Contains(r);
        }

        Flow All(Node[] nodes)
        {
            foreach (var n in nodes)
                if (Step(n) is var flow && (flow != Flow.Next || Dead)) return flow;
            return Flow.Next;
        }

        Flow Step(Node node)
        {
            if (Dead) return Flow.Leave;
            if (_noExec && node is not NoExec { On: false }) return Flow.Next;
            switch (node)
            {
                case If i: return All(choices.Next(2) == 0 ? i.Then : i.Else);
                case While w:
                    for (var turns = choices.Next(3); turns > 0; turns--)
                    {
                        var flow = All(w.Body);
                        if (flow == Flow.Break) break;
                        if (flow is not (Flow.Next or Flow.Continue)) return flow;
                    }
                    return Flow.Next;
                case Try t:
                    var outer = _throwIn;
                    _throwIn = choices.Next(4) - 1; // -1: no error
                    _depthOfTry++;
                    var ended = All(t.Body);
                    _depthOfTry--;
                    _throwIn = outer;
                    return ended == Flow.Throw ? All(t.Catch) : ended;
                case Return: return Flow.Leave;
                case Break b: return b.Continue ? Flow.Continue : Flow.Break;
                case Goto: return Flow.Goto;
                case Label: return Flow.Next;
            }
            if (_throwIn >= 0 && _throwIn-- == 0) return Flow.Throw;
            if (_failIn >= 0 && _failIn-- == 0)
            {
                _failed = true;
                if (_failMode == 0 && family == Family.TSql) return Flow.Next; // the statement alone
                if (_failMode == 2) End(_gone); // XACT_ABORT, a deadlock
                return Flow.Leave;
            }
            if (_depthOfTry > 0 && family == Family.TSql && node is Write && _count > 0 && choices.Next(3) == 0)
            {
                End(_gone, byText: false); // a trigger's ROLLBACK, whose error the CATCH takes
                Point();
                return Flow.Throw;
            }
            var ok = Leaf(node);
            Point();
            return ok ? Flow.Next : Error();
        }

        Flow Error()
        {
            if (_depthOfTry > 0) return Flow.Throw;
            _failed = true;
            if (!_cutting && !_mayFail) Dead = true;
            return family == Family.TSql ? Flow.Next : Flow.Leave;
        }

        void Apply(Row row)
        {
            if (_count == 0 && !_auto) Open(1);
            if (_count == 0) _stands.Add(row);
            else
            {
                _pending.Add(row);
                if (_cutting) _during.Add(row);
            }
        }

        void Open(int count)
        {
            _count = count;
            if (_cutting) _hadAny = true;
        }

        /// <summary>Every statement of it is over: its rows stand, or do not.</summary>
        void End(HashSet<Row> into, bool byText = true)
        {
            into.UnionWith(_pending);
            if (_cutting && into == _gone && byText) seen.RolledBackByText.UnionWith(_pending);
            _pending.Clear();
            _savepoints.Clear();
            (_count, _outer, _released, _restart, _bySavepoint) = (0, null, false, false, false);
            if (family == Family.Oracle && !_auto) Open(1);
        }

        /// <summary>The batch goes on: what it has saved by now stands, whatever ends it.</summary>
        void Partly()
        {
            if (_cutting) seen.Partly.UnionWith(_stands.Where(r => r.Run == _run));
        }

        /// <returns>False: the server refuses it.</returns>
        bool Leaf(Node node)
        {
            Partly();
            if (_released && node is not (Commit or Rollback)) return false;
            switch (node)
            {
                case Write w: Apply(new Row(w.Id, _run, _elsewhere)); return true;
                case Prose p:
                    if (noEscapes) return false;
                    Apply(new Row(p.Id, _run, false));
                    return true;
                case Elsewhere e:
                    Leaf(R);
                    if (!noEscapes) return true;
                    Point(); // cut inside it
                    _elsewhere = true;
                    Leaf(e.Does);
                    _elsewhere = false;
                    Point();
                    return !e.Refused && Leaf(R);
                case Read:
                    if (_count == 0 && !_auto) Open(1);
                    return true;
                case Ddl d:
                    if (LikeMySql(family) || family == Family.Oracle || (family == Family.Cockroach && !_variant))
                    {
                        End(_stands);
                        _stands.Add(new Row(d.Id, _run, _elsewhere));
                    }
                    else Apply(new Row(d.Id, _run, false));
                    return true;
                case Begin b:
                    if (family == Family.TSql)
                    {
                        if (_count == 0) _outer = b.Name;
                        Open(_count + (_count == 0 && !_auto ? 2 : 1));
                        return true;
                    }
                    if (LikeMySql(family)) End(_stands);
                    if (LikeSqlite(family) && _count > 0) return false;
                    Open(1);
                    return true;
                case Commit c:
                    if (family == Family.TSql)
                    {
                        if (_count == 0) return false;
                        if (--_count == 0) End(_stands);
                        return true;
                    }
                    if (_count == 0 && (LikeSqlite(family) || (c.Chain && family is Family.Postgres or Family.Cockroach))) return false;
                    End(_stands);
                    if (c.Chain || _completion) Open(1);
                    return true;
                case Rollback r:
                    if (_count == 0 && (family == Family.TSql || LikeSqlite(family) || (r.Chain && family is Family.Postgres or Family.Cockroach))) return false;
                    End(_gone);
                    if (r.Chain || _completion) Open(1);
                    return true;
                case Save s:
                    if (_count == 0 && family is Family.TSql or Family.Postgres or Family.Cockroach) return false;
                    if (_count == 0 && family == Family.Sqlite)
                    {
                        Open(1);
                        _bySavepoint = true;
                    }
                    if (s.Name == "cockroach_restart") _restart = true;
                    if (_count > 0) _savepoints.Add((s.Name, _pending.Count));
                    return true;
                case RollbackTo r:
                    var at = _savepoints.FindLastIndex(s => s.Name == r.Name);
                    if (at < 0)
                    {
                        if (family != Family.TSql || _count == 0 || _outer != r.Name) return false;
                        End(_gone);
                        return true;
                    }
                    var from = _savepoints[at].At;
                    _gone.UnionWith(_pending[from..]);
                    _pending.RemoveRange(from, _pending.Count - from);
                    _savepoints.RemoveRange(at + 1, _savepoints.Count - at - 1);
                    return true;
                case Release { Name: "cockroach_restart" }:
                    if (_count == 0 || !_restart) return false;
                    End(_stands);
                    Open(1);
                    _released = true;
                    return true;
                case Release r:
                    var of = _savepoints.FindLastIndex(s => s.Name == r.Name);
                    if (of < 0) return false;
                    if (of == 0 && _bySavepoint) End(_stands);
                    else _savepoints.RemoveRange(of, _savepoints.Count - of);
                    return true;
                case NoExec n: _noExec = n.On; return true;
                case Flush:
                    if (!(family == Family.Cockroach && _variant)) End(_stands);
                    return true;
                case Autocommit a:
                    if (LikeMySql(family) && a.On && !_auto) End(_stands);
                    _auto = a.On;
                    return true;
                case Completion: _completion = true; return true;
                case LoadIndex:
                    if (!_variant) End(_stands);
                    return true;
                case MayCommit:
                    if (choices.Next(2) == 0) End(_stands);
                    return true;
                case Call c:
                    if (c.Insert) Apply(new Row(c.Id, _run, false));
                    var hidden = new Row(-c.Id, _run, true);
                    foreach (var step in Bodies(family)[choices.Next(Bodies(family).Length)])
                    {
                        Point(); // cut inside it
                        switch (step)
                        {
                            case 'w': Apply(hidden); break;
                            // A procedure of PostgreSQL ends no transaction it is called in, and leaves none open.
                            case 'c' when family is Family.Postgres or Family.Cockroach: break;
                            case 'o': _auto = false; break;
                            case 'b': Leaf(new Begin()); break;
                            case 'c': Leaf(new Commit()); break;
                            case 'r': Leaf(new Rollback()); break;
                        }
                        if (family is Family.TSql or Family.MySql or Family.Oracle) Partly(); // it may have more to do (a prepared statement is one)
                    }
                    if (family == Family.Oracle && _auto) End(_stands); // the driver commits the statement
                    return true;
                default: throw new ArgumentOutOfRangeException(nameof(node));
            }
        }

        /// <summary>What a procedure may do: write, begin, commit, roll back, turn autocommit off.</summary>
        static string[] Bodies(Family family) => family switch
        {
            Family.TSql => ["", "w", "c", "r", "bw", "wc", "bwc"],
            Family.MySql => ["", "w", "c", "r", "bw", "wc", "o", "ow", "bwr"],
            Family.Oracle => ["", "w", "c", "r", "wc", "cw"],
            Family.TiDb => ["", "w", "b", "c", "r", "o"], // one prepared statement
            Family.DuckDb => ["", "w", "b", "c", "r"],
            _ => ["", "w", "wc"],
        };
    }

    // ------------------------------------------------------------------ random scripts

    sealed class Maker(Family family, Random random)
    {
        int _id;
        bool _label;
        /// <summary>
        /// How many things but plain BEGIN, COMMIT, ROLLBACK, reads and writes the script may still have. Many scripts get none
        /// or one: the reading is certain up to there, so what that one thing changes is what is checked.
        /// </summary>
        int _odd = random.Next(4) switch { 0 => 0, 1 or 2 => 1, _ => int.MaxValue };

        bool Odd(bool wanted)
        {
            if (!wanted || _odd == 0) return false;
            _odd--;
            return true;
        }

        T Pick<T>(params T[] of) => of[random.Next(of.Length)];
        string Name() => Pick("a", "b");

        /// <summary>Anything the family has.</summary>
        public Batch[] Any(TxState before)
        {
            _open = before == TxState.None ? 0 : 1;
            var batches = new List<Batch>();
            for (var n = random.Next(1, family == Family.TSql ? 5 : 8); n > 0; n--)
                if (family == Family.TSql)
                {
                    _label = Odd(random.Next(6) == 0);
                    var nodes = Many(random.Next(1, 5), 0, loop: false);
                    if (_label) nodes.Insert(random.Next(nodes.Count + 1), new Label());
                    batches.Add(new Batch([.. nodes], Odd(random.Next(8) == 0) ? 3 : 1, Odd(random.Next(8) == 0)));
                }
                else if (family == Family.Cockroach && random.Next(6) == 0)
                {
                    batches.AddRange([new Batch([new Begin()]), new Batch([new Save("cockroach_restart")]), new Batch([new Write(++_id)]), new Batch([new Release("cockroach_restart")]), new Batch([new Commit()])]);
                    break;
                }
                else
                {
                    var nodes = new List<Node>();
                    for (var k = LikeMySql(family) && random.Next(3) == 0 ? random.Next(2, 4) : 1; k > 0; k--) nodes.Add(Plain());
                    var last = random.Next(10) == 0; // the run stops at an error: what is asked then is only what a later loss leaves
                    batches.Add(new Batch([.. nodes], Fails: last));
                    if (last) break;
                }
            return [.. batches];
        }

        List<Node> Many(int count, int depth, bool loop)
        {
            var nodes = new List<Node>();
            for (; count > 0; count--)
            {
                var kind = random.Next(depth < 2 ? 18 : 11);
                if (kind >= 10 && !Odd(true)) kind = 0;
                nodes.Add(kind switch
                {
                    < 9 => Plain(),
                    9 => loop && random.Next(2) == 0 ? new Break(random.Next(2) == 0) : _label ? new Goto() : Plain(),
                    10 => random.Next(3) == 0 ? new Return() : Plain(),
                    < 14 => new If([.. Many(random.Next(1, 3), depth + 1, loop)], random.Next(2) == 0 ? [] : [.. Many(1, depth + 1, loop)]),
                    14 => new While([.. Many(random.Next(1, 4), depth + 1, loop: true)]),
                    _ => new Try([.. Many(random.Next(1, 4), depth + 1, loop)], [.. Many(1, depth + 1, loop)]),
                });
            }
            return nodes;
        }

        /// <summary>
        /// Mostly a statement the server takes at this point of the text (<see cref="_open"/>: how many BEGINs deep it is, read
        /// straight on): the run saw no error, so outcomes that have one are none, and a script full of them checks nothing.
        /// </summary>
        Node Plain()
        {
            while (true)
            {
                var node = Draw();
                var needsOne = family == Family.TSql || LikeSqlite(family);
                var refused = node switch
                {
                    Commit c => _open == 0 && (needsOne || (c.Chain && family == Family.Postgres)),
                    Rollback r => _open == 0 && (needsOne || (r.Chain && family == Family.Postgres)),
                    Begin => _open > 0 && LikeSqlite(family),
                    Save => _open == 0 && family is Family.TSql or Family.Postgres or Family.Cockroach,
                    RollbackTo r => !_saved.Contains(r.Name),
                    Release r => !_saved.Contains(r.Name),
                    _ => false,
                };
                if (refused && random.Next(20) > 0) continue;
                if (node is not (Write or Prose or Read or Ddl or Begin { Name: null } or Commit { Chain: false } or Rollback { Chain: false }) && !Odd(true)) continue;
                switch (node)
                {
                    case Begin: _open = family == Family.TSql ? _open + 1 : 1; break;
                    case Commit c: _open = family == Family.TSql ? Math.Max(0, _open - 1) : c.Chain ? 1 : 0; break;
                    case Rollback r: _open = r.Chain ? 1 : 0; break;
                    case Ddl when LikeMySql(family): _open = 0; break;
                    case Save s:
                        _saved.Add(s.Name);
                        _open = Math.Max(_open, 1);
                        break;
                }
                if (_open == 0) _saved.Clear();
                return node;
            }
        }

        int _open;
        readonly HashSet<string> _saved = [];

        Node Draw() => random.Next(14) switch
        {
            0 when LikeMySql(family) => new Prose(++_id),
            1 when LikeMySql(family) => new Elsewhere(Pick<Node>(new Write(++_id), new Commit(), new Commit(Chain: true), new Rollback(), new Begin(), new Ddl(++_id)), random.Next(3) == 0),
            < 3 => new Write(++_id),
            3 => R,
            4 or 5 when family != Family.Oracle => new Begin(family == Family.TSql && random.Next(4) == 0 ? Name() : null),
            6 or 7 => new Commit((LikeMySql(family) || family == Family.Postgres) && random.Next(4) == 0),
            8 => new Rollback((LikeMySql(family) || family == Family.Postgres) && random.Next(4) == 0),
            9 or 10 when family == Family.DuckDb => R, // it has no savepoints
            9 => new Save(Name()),
            10 => family is Family.TSql or Family.Oracle || random.Next(2) == 0 ? new RollbackTo(Name()) : new Release(Name()),
            11 => new Ddl(++_id),
            4 or 5 => new Write(++_id),
            12 => family == Family.Sqlite ? new Save(Name()) : new Call(++_id, family == Family.TSql && random.Next(4) == 0),
            _ => family switch
            {
                Family.TSql => Pick<Node>(new Autocommit(false), new Autocommit(true), new NoExec(true), new NoExec(false)),
                Family.MySql => Pick<Node>(new Autocommit(false), new Autocommit(true), new MayCommit(), new LoadIndex(), new Completion(), new Flush()),
                Family.TiDb => Pick<Node>(new Autocommit(false), new Autocommit(true), new Flush()),
                Family.Cockroach => new Flush(),
                Family.Oracle => new MayCommit(),
                _ => new Write(++_id),
            },
        };

        /// <summary>Only what the text settles: BEGIN where none is open, COMMIT and ROLLBACK where one is, plain statements, branches of those.</summary>
        public Batch[] Settled(TxState before)
        {
            var open = before == TxState.Open;
            var first = open && (family == Family.TSql || LikeMySql(family)); // how it was begun is not known: it is not ended here
            var batches = new List<Batch>();
            for (var n = random.Next(1, 7); n > 0; n--)
            {
                var nodes = new List<Node>();
                for (var k = family == Family.TSql ? random.Next(1, 5) : LikeMySql(family) ? random.Next(1, 3) : 1; k > 0; k--) nodes.Add(One());
                batches.Add(new Batch([.. nodes]));
            }
            return [.. batches];

            Node One()
            {
                switch (random.Next(10))
                {
                    case 0 or 1 or 2 when !open && family != Family.Oracle: open = true; return new Begin();
                    case 0 when open && !first: open = family == Family.Oracle; return new Rollback();
                    case 1 when open && !first: open = family == Family.Oracle; return new Commit();
                    case 2 when open && !first && (LikeMySql(family) || family == Family.Postgres): return new Commit(Chain: true);
                    case 3 when open && family is Family.Postgres: return new Begin(); // a warning
                    case 3 when open && !first && LikeMySql(family): return new Begin();
                    case 4 when !(open && family == Family.Cockroach) && !(first && LikeMySql(family)):
                        if (LikeMySql(family)) open = false;
                        return new Ddl(++_id);
                    case 5 when family is Family.Postgres or Family.Cockroach || (family == Family.Oracle && before == TxState.None): return new Call(++_id);
                    case 5 or 6 when family == Family.TSql:
                        Node[] body = random.Next(2) == 0 ? [new Write(++_id)] : [new Write(++_id), R];
                        return Pick<Node>(new If(body, []), new If([R], body), new While(body), open ? new Try([R], body) : new Try(body, [R]));
                    case 7 or 8: return R;
                    case 9 when LikeMySql(family): return new Prose(++_id);
                    default: return new Write(++_id);
                }
            }
        }
    }

    // ------------------------------------------------------------------ the check

    static readonly int Paths = Setting("QUERITHM_CUTRUN_PATHS", 250);
    const string CommitUnknown = "whether the transaction committed is unknown";

    /// <param name="cut">The batch the run was cut in, or after.</param>
    /// <param name="rep">Which repetition of it (GO n).</param>
    static RunCut Where(Batch[] batches, BatchInfo[] infos, int cut, int rep, bool after)
    {
        var progress = new RunProgress();
        for (var i = 0; i <= cut; i++)
            for (var r = 0; r < (i < cut ? batches[i].Times : rep + 1); r++)
            {
                progress.Sent(infos[i]);
                if (after || i < cut || r < rep) progress.Answered(infos[i], batches[i].Fails);
            }
        return progress.Cut();
    }

    /// <summary>Every outcome of the run up to its cut, or a sample where there are more than <see cref="Paths"/>.</summary>
    static (Seen Seen, bool All) Outcomes(Family family, Batch[] batches, int cut, int rep, bool after, TxState before, bool noEscapes)
    {
        var seen = new Seen();
        var choices = new Choices();
        var count = 0;
        var all = true;
        do
        {
            var world = new World(family, choices, seen, noEscapes);
            world.StartIn(before);
            for (var i = 0; i <= cut && !world.Dead; i++)
                for (var r = 0; r < (i < cut ? batches[i].Times : rep + 1) && !world.Dead; r++) world.Batch(batches[i], cut: !after && i == cut && r == rep);
            if (after && !world.Dead) world.After();
            if (++count != Paths) continue;
            all = false;
            choices.Drawn = new Random(cut + batches.Length);
        } while (choices.Advance() && count < 2 * Paths);
        return (seen, all);
    }

    static string Told(BatchEffect effect, How how)
    {
        var (said, transaction) = CutRun.Tell(effect, unknown: how is How.Lost or How.Doubt, lost: how != How.Doubt);
        return string.Concat(said.Append(transaction).Select(t => t switch
        {
            null => "",
            ExecutionService.WriteOutcomeUnknown => "W",
            ExecutionService.MayWriteOutcomeUnknown => "M",
            ExecutionService.AlsoCommitsOutcomeUnknown => "A",
            ExecutionService.BatchEndedPartway => "P",
            SessionManager.TransactionGone => "R",
            SessionManager.TransactionGoneUnlessCommitted => "U",
            _ => t.Contains(CommitUnknown) ? "C" : "?",
        }));
    }

    /// <summary>What the user was told against every outcome; null when it holds.</summary>
    /// <param name="run">The cut batch's number, repetitions counted; after the last answer, one that no batch has.</param>
    static string? Wrong(Family family, string told, Seen seen, bool certain, How how, Batch[] batches, int cut, int run, TxState before)
    {
        bool Says(string any) => any.Any(told.Contains);
        if (told.Contains('?')) return "an unknown sentence";
        // Of a batch the server ended itself, its own error speaks; of what stands before it in the batch, a sentence.
        // "Unless this run committed it" says as much of what a COMMIT, or a procedure's, kept of the transaction (the exact check knows them apart).
        if (how == How.Ended && !Says("P") && !Says("U") && seen.Partly.FirstOrDefault() is { Id: not 0 } stands) return $"the server ended the batch after its write {stands.Id}, which may stand and is not told";
        if (how != How.Ended && Says("P")) return "told that the server ended the batch, and it did not";
        if (how is How.Lost or How.Doubt)
            foreach (var row in seen.Stands.Where(w => w.Run == run))
                if (!Says(row.Hidden ? "WM" : "W")) return $"the cut batch's own write {row.Id} may stand and is not told";
        if (how != How.After && seen.CommitsEarlier)
        {
            var (commits, implied) = (batches[cut].Nodes.Any(HasCommit), batches[cut].Nodes.Any(n => Implies(family, n)));
            if (how != How.Ended && commits && !implied && !Says("C")) return "the cut batch's COMMIT may have kept earlier work and is not told as unknown";
            if ((commits || implied) && !Says(how == How.Doubt ? "CA" : "CAU")) return "the cut batch may have committed earlier work and nothing says so";
        }
        if (how == How.Doubt) return Says("RU") ? "told of a lost transaction on a connection that stays" : null;
        // What the cut batch rolls back in every outcome is gone as its text asks, also when an error came before the ROLLBACK.
        var asked = how != How.After && batches[cut].Nodes.Any(n => n is Rollback);
        foreach (var row in seen.Lost.Where(w => w.Run < run && (seen.Stands.Contains(w) || !(asked || seen.RolledBackByText.Contains(w)))))
            if (!Says("CARU")) return $"the earlier write {row.Id} may have gone with the connection and nothing says so";
        foreach (var row in seen.Stands.Where(w => w.Run < run && seen.Gone.Contains(w)))
            if (!Says("CAU")) return $"the earlier write {row.Id} stands or not, and nothing says so";
        if (told.Contains('R') && (seen.TransactionKept || seen.Lost.Overlaps(seen.Stands))) return "told as rolled back, and it may be committed";
        if (told.Contains('R') && seen.EndsWithoutAny) return "told as rolled back, and there may have been nothing open";
        if (told.Contains('A') && certain && seen.StartsWithoutAny) return "told that it commits the open transaction, and there may be none";
        if (told.Contains('U') && before == TxState.None && !batches.Take(cut + 1).SelectMany(b => b.Nodes).Any(n => MayOpen(family, n))) return "told of a transaction, and nothing can have opened one";
        return null;
    }

    static bool Any(Node n, Func<Node, bool> is_) => is_(n) || n switch
    {
        If i => i.Then.Any(c => Any(c, is_)) || i.Else.Any(c => Any(c, is_)),
        While w => w.Body.Any(c => Any(c, is_)),
        Try t => t.Body.Any(c => Any(c, is_)) || t.Catch.Any(c => Any(c, is_)),
        Elsewhere e => Any(e.Does, is_),
        _ => false,
    };

    static bool ReadsOtherwise(Node n) => Any(n, c => c is Elsewhere or Prose);

    static bool HasCommit(Node n) => Any(n, c => c is Commit);

    /// <summary>Its text says that it commits, though it is no COMMIT.</summary>
    static bool Implies(Family family, Node n) => n switch
    {
        Ddl => LikeMySql(family) || family is Family.Oracle or Family.Cockroach,
        Begin => LikeMySql(family),
        Flush or Release { Name: "cockroach_restart" } => true,
        Elsewhere e => Implies(family, e.Does),
        Release => family == Family.Sqlite,
        _ => false,
    };

    static bool MayOpen(Family family, Node node) => Any(node, n => n switch
    {
        Begin or Autocommit or Completion or Commit { Chain: true } or Rollback { Chain: true } => true,
        Call or MayCommit => family is not (Family.Postgres or Family.Cockroach or Family.Oracle),
        Save => family == Family.Sqlite,
        _ => false,
    });

    /// <summary>Where the text settles everything: exactly what the outcomes say, no more.</summary>
    static string Exact(Seen seen, int run, bool implied)
    {
        var told = "";
        if (seen.CommitsEarlier) told = implied ? "" : "C";
        var own = seen.Stands.Where(w => w.Run == run).ToList();
        if (own.Count > 0) told += own.Exists(w => !w.Hidden) ? "W" : "M";
        if (seen.CommitsEarlier) return implied ? told + "A" : told;
        return seen.Lost.Count > 0 && !seen.TransactionKept ? told + "R" : told;
    }

    static int Setting(string name, int otherwise) => int.TryParse(Environment.GetEnvironmentVariable(name), out var n) ? n : otherwise;

    void Check(Family family, bool settled)
    {
        var language = Language(family);
        var scripts = Setting("QUERITHM_CUTRUN_SCRIPTS", 250);
        var random = new Random(Setting("QUERITHM_CUTRUN_SEED", 20261223) + (int)family);
        TxState[] states = settled ? [TxState.None, TxState.Open] : [TxState.None, TxState.None, TxState.Open, TxState.Unknown];
        (int cuts, int empty, int sampled, long outcomes, int certain) total = default;
        string? worst = null;
        for (var n = 0; n < scripts; n++)
        {
            var maker = new Maker(family, random);
            var before = states[random.Next(states.Length)];
            var batches = settled ? maker.Settled(before) : maker.Any(before);
            var sql = Sql(family, batches);
            var infos = language.Classify(sql).Batches;
            Assert.True(infos.Length == batches.Length, $"{infos.Length} batches, not {batches.Length}:\n{sql}");
            var run = 0;
            for (var cut = 0; cut < batches.Length; cut++)
                for (var rep = 0; rep < batches[cut].Times; rep++, run++)
                    foreach (var (after, noEscapes) in batches.Any(b => b.Nodes.Any(ReadsOtherwise)) ? new[] { (false, false), (true, false), (false, true), (true, true) } : [(false, false), (true, false)])
                    {
                        var (seen, all) = Outcomes(family, batches, cut, rep, after, before, noEscapes);
                        total.cuts++;
                        total.outcomes += seen.Outcomes;
                        if (!all) total.sampled++;
                        if (seen.Outcomes == 0)
                        {
                            total.empty++; // no server answers the batches before it so
                            continue;
                        }
                        var effect = CutRun.Read(language, sql, Where(batches, infos, cut, rep, after), before);
                        if (effect.Certain) total.certain++;
                        foreach (var how in after ? new[] { How.After } : [How.Lost, How.Doubt, How.Ended])
                        {
                            var told = Told(effect, how);
                            var wrong = Wrong(family, told, seen, effect.Certain, how, batches, cut, after ? run + 1 : run, before);
                            if (settled && wrong == null && !noEscapes)
                            {
                                var (commits, implied) = (batches[cut].Nodes.Any(HasCommit), batches[cut].Nodes.Any(c => Implies(family, c)));
                                var exact = how switch
                                {
                                    How.After => seen.Lost.Count > 0 ? "R" : "",
                                    How.Lost when !(commits && implied) => Exact(seen, run, implied: !commits),
                                    // The text has the CATCH behind the TRY, whether it ran or not.
                                    How.Ended when !batches[cut].Nodes.Any(c => c is Call or Try) => (seen.Partly.Count > 0 ? "P" : "") + told.Replace("P", ""),
                                    _ => told,
                                };
                                if (!effect.Certain) wrong = "the text settles it, and the reading is not certain";
                                else if (told != exact) wrong = $"the outcomes say exactly '{exact}'";
                            }
                            if (wrong == null) continue;
                            var failed = string.Join(',', batches.Take(after ? cut + 1 : cut).Select((b, i) => b.Fails ? i + 1 : 0).Where(i => i > 0));
                            var report = $"{family}{(noEscapes ? " with NO_BACKSLASH_ESCAPES" : "")}, before the run: {before}, {how} in batch {cut + 1}, repetition {rep + 1}, failed: {failed}\n{sql}\ntold '{told}': {wrong}";
                            if (worst == null || report.Length < worst.Length) worst = report; // the shortest one is the one to read
                        }
                    }
        }
        output.WriteLine($"{family}: {scripts} scripts, {total.cuts} cuts ({total.empty} with no outcome, {total.certain} read as certain), {total.outcomes} outcomes; {total.sampled} cuts have more than {Paths} and were sampled");
        Assert.True(worst == null, worst);
        Assert.True(total.empty * 4 < total.cuts, $"{total.empty} of {total.cuts} cuts check nothing");
    }

    [Theory]
    [InlineData(Family.TSql)]
    [InlineData(Family.MySql)]
    [InlineData(Family.Postgres)]
    [InlineData(Family.Cockroach)]
    [InlineData(Family.Oracle)]
    [InlineData(Family.Sqlite)]
    [InlineData(Family.TiDb)]
    [InlineData(Family.DuckDb)]
    public void Whatever_the_script_does_the_user_is_told_what_may_stand_and_never_of_a_rollback_that_may_not_be_one(Family family) => Check(family, settled: false);

    /// <summary>
    /// A run asked about after each of its batches (rows too large for the window, one batch after the other) reads its text once: it
    /// says each time what a reading from the start says, or something more careful.
    /// </summary>
    [Theory]
    [InlineData(Family.TSql)]
    [InlineData(Family.MySql)]
    [InlineData(Family.Postgres)]
    [InlineData(Family.Cockroach)]
    [InlineData(Family.Oracle)]
    [InlineData(Family.Sqlite)]
    [InlineData(Family.TiDb)]
    [InlineData(Family.DuckDb)]
    public void A_reading_kept_between_two_batches_says_what_a_new_one_says(Family family)
    {
        var random = new Random(7 + (int)family);
        var maker = new Maker(family, random);
        var counted = new Counted(Language(family));
        int asked = 0, same = 0;
        for (var n = 0; n < 200; n++)
        {
            var before = new[] { TxState.None, TxState.Open, TxState.Unknown }[n % 3];
            var batches = maker.Any(before);
            var sql = Sql(family, batches);
            var infos = counted.Language.Classify(sql).Batches;
            var progress = new RunProgress();
            var kept = new CutRun.Reading(counted.Language, sql, before);
            foreach (var info in infos)
            {
                progress.Sent(info);
                if (random.Next(3) == 0)
                {
                    progress.Answered(info, failed: false);
                    continue;
                }
                var at = progress.Cut();
                var (one, other) = (kept.Up(at), CutRun.Read(counted.Language, sql, at, before));
                foreach (var how in new[] { How.Lost, How.Doubt, How.Ended })
                {
                    asked++;
                    var (told, anew) = (Told(one, how), Told(other, how));
                    if (told == anew) same++;
                    Assert.True(!told.Contains('R') || anew.Contains('R'), $"{family}, {how}, '{told}', not '{anew}':\n{sql}");
                    foreach (var c in anew.Where(c => c != 'R')) Assert.True(told.Contains(c) || c == 'M' && told.Contains('W'), $"{family}, {how}, '{told}', not '{anew}':\n{sql}");
                }
            }
        }
        output.WriteLine($"{family}: {same} of {asked} the same");
        Assert.True(same * 20 >= asked * 19, $"{same} of {asked}");
    }

    /// <summary>A thousand batches that each could not be shown: the text is read a few times over, not once for each.</summary>
    [Theory]
    [InlineData(Family.TSql)]
    [InlineData(Family.MySql)]
    [InlineData(Family.Postgres)]
    [InlineData(Family.Oracle)]
    public void The_work_of_a_run_asked_about_after_each_batch_grows_with_its_text(Family family)
    {
        var batches = Enumerable.Range(1, 1_000).Select(i => new Batch([new Write(i)])).ToArray();
        var sql = Sql(family, batches);
        var counted = new Counted(Language(family));
        var infos = counted.Language.Classify(sql).Batches;
        Assert.Equal(1_000, infos.Length);
        var progress = new RunProgress();
        var kept = new CutRun.Reading((IDialectService)(object)counted.Proxy(), sql, TxState.None);
        foreach (var info in infos)
        {
            progress.Sent(info);
            Assert.Equal(WriteEffect.Write, kept.Up(progress.Cut()).Lasting);
        }
        Assert.InRange(counted.Read, sql.Length, 3 * sql.Length);
    }

    /// <summary>Counts the characters a dialect is given to read.</summary>
    sealed class Counted(IDialectService language)
    {
        public IDialectService Language { get; } = language;
        public long Read;

        public object Proxy()
        {
            var proxy = System.Reflection.DispatchProxy.Create<IDialectService, Through>();
            ((Through)(object)proxy).To = this;
            return proxy;
        }

        public class Through : System.Reflection.DispatchProxy
        {
            internal object? To;
            protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
            {
                var to = (Counted)To!;
                if (method!.Name == nameof(IDialectService.ReadEffect)) to.Read += ((string)args![0]!).Length;
                return method.Invoke(to.Language, args);
            }
        }
    }

    [Theory]
    [InlineData(Family.TSql)]
    [InlineData(Family.MySql)]
    [InlineData(Family.Postgres)]
    [InlineData(Family.Cockroach)]
    [InlineData(Family.Oracle)]
    [InlineData(Family.Sqlite)]
    [InlineData(Family.TiDb)]
    [InlineData(Family.DuckDb)]
    public void A_script_whose_text_settles_everything_gets_the_exact_answer(Family family) => Check(family, settled: true);
}
