using System.Text;
using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Core.Execution;
using Querithm.Core.Sessions;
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
/// how many turns, what a procedure did, how a failed batch failed, what was open before the run) and cut after every
/// statement of one batch. What the user is told (<see cref="CutRun"/>) must then hold in all of them:
/// a write that stands or was lost in some outcome is told of, "rolled back by the server" is said plainly only when it is
/// true in every one, and a script whose text settles everything gets the exact answer.
/// Seeded; <c>QUERITHM_CUTRUN_SCRIPTS</c> sets how many scripts each family gets (default 400), <c>QUERITHM_CUTRUN_PATHS</c> how
/// many outcomes of a cut are gone through one by one before as many again are drawn, <c>QUERITHM_CUTRUN_SEED</c> which scripts.
/// </summary>
public sealed class CutRunPropertyTests(ITestOutputHelper output)
{
    public enum Family { TSql, MySql, Postgres, Cockroach, Oracle, Sqlite }

    static IDialectService Language(Family family) => family switch
    {
        Family.TSql => new TSqlLanguageService(),
        Family.MySql => new MySqlLanguageService(),
        Family.Postgres => new PgLanguageService(),
        Family.Cockroach => new CockroachDbLanguageService(),
        Family.Oracle => new OracleLanguageService(),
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
    /// <summary>MySQL's completion_type = 1; a statement that commits on MySQL and not on MariaDB; CockroachDB's restart savepoint and its release.</summary>
    sealed record Completion : Node;
    sealed record LoadIndex : Node;
    sealed record Release : Node;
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
        Commit c => c.Chain ? "COMMIT AND CHAIN" : "COMMIT",
        Rollback r => r.Chain ? "ROLLBACK AND CHAIN" : "ROLLBACK",
        Save s => family == Family.TSql ? $"SAVE TRAN {s.Name}" : $"SAVEPOINT {s.Name}",
        RollbackTo r => family == Family.TSql ? $"ROLLBACK TRAN {r.Name}" : $"ROLLBACK TO {r.Name}",
        Call { Insert: true } => "INSERT dbo.t EXEC dbo.p",
        Call => family == Family.TSql ? "EXEC dbo.p" : "CALL p()",
        MayCommit => family == Family.Oracle ? "BEGIN IF a = 1 THEN COMMIT; END IF; END;" : "DELIMITER //\nBEGIN NOT ATOMIC IF 1 = @a THEN COMMIT; END IF; END//\nDELIMITER ",
        Autocommit a => family == Family.TSql ? $"SET IMPLICIT_TRANSACTIONS {(a.On ? "OFF" : "ON")}" : $"SET autocommit = {(a.On ? 1 : 0)}",
        Completion => "SET completion_type = 1",
        LoadIndex => "LOAD INDEX INTO CACHE t",
        Release => "RELEASE SAVEPOINT cockroach_restart",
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
        : string.Concat(batches.Select(b => Sql(family, b.Nodes[0]) + (b.Nodes[0] is MayCommit && family == Family.Oracle ? "\n/\n" : ";\n")));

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
        /// <summary>The cut batch's own ROLLBACK ended them: what its text asks for, whether or not it ran.</summary>
        public readonly HashSet<Row> RolledBackByText = [];
        /// <summary>Some outcome: a row of a transaction the cut batch was in stands; the batch ran to its end without one; none was open when it began.</summary>
        public bool TransactionKept, EndsWithoutAny, StartsWithoutAny;
        /// <summary>Some outcome: the cut batch committed what an earlier one wrote.</summary>
        public bool CommitsEarlier;
    }

    enum Flow { Next, Break, Continue, Leave, Goto, Throw }

    /// <summary>One server connection in one outcome. The rules are the documented ones; where servers differ, that is a choice.</summary>
    sealed class World(Family family, Choices choices, Seen seen)
    {
        int _count;
        bool _auto = true, _completion, _released, _restart;
        string? _outer;
        readonly List<Row> _pending = [];
        readonly HashSet<Row> _stands = [], _gone = [], _during = [];
        readonly List<(string Name, int At)> _savepoints = [];
        readonly bool _variant = family is Family.MySql or Family.Cockroach && choices.Next(2) == 1; // MariaDB; autocommit_before_ddl off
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
            if (family is Family.TSql or Family.MySql) _auto = choices.Next(2) == 0;
            if (family == Family.Oracle) _auto = !open; // the Tx button's mode
            if (!open) return;
            _count = family == Family.TSql ? 1 + choices.Next(2) : 1;
            _pending.Add(new Row(0, -1, false));
        }

        public void Batch(Batch batch, bool cut)
        {
            _run++;
            _jumps = 0;
            _failed = false;
            _mayFail = batch.Fails && !cut;
            (_failIn, _failMode) = _mayFail ? (choices.Next(4), choices.Next(3)) : (-1, 0);
            if (cut)
            {
                _cutting = true;
                _hadAny = _count > 0;
                seen.StartsWithoutAny |= _count == 0;
                _earlier = [.. _pending];
                _during.UnionWith(_pending);
                Point();
            }
            for (var pc = 0; pc < batch.Nodes.Length && !Dead; pc++)
            {
                var flow = Step(batch.Nodes[pc]);
                if (flow is Flow.Leave or Flow.Throw) break;
                if (flow != Flow.Goto) continue;
                if (++_jumps > 2) Dead = true; // a longer run of the same
                pc = Array.FindIndex(batch.Nodes, n => n is Label);
            }
            if (Dead) return;
            if (_mayFail && !_failed) Dead = true; // the run saw an error
            else if (cut) seen.EndsWithoutAny |= !_hadAny;
        }

        /// <summary>The connection goes here.</summary>
        void Point()
        {
            if (!_cutting || Dead) return;
            seen.Outcomes++;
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
                if (_failMode == 0) return Flow.Next; // the statement alone
                if (_failMode == 2) End(_gone); // XACT_ABORT, a deadlock
                return Flow.Leave;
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
            return Flow.Next;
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
        void End(HashSet<Row> into)
        {
            into.UnionWith(_pending);
            if (_cutting && into == _gone) seen.RolledBackByText.UnionWith(_pending);
            _pending.Clear();
            _savepoints.Clear();
            (_count, _outer, _released, _restart) = (0, null, false, false);
            if (family == Family.Oracle && !_auto) Open(1);
        }

        /// <returns>False: the server refuses it.</returns>
        bool Leaf(Node node)
        {
            if (_released && node is not (Commit or Rollback)) return false;
            switch (node)
            {
                case Write w: Apply(new Row(w.Id, _run, false)); return true;
                case Read:
                    if (_count == 0 && !_auto) Open(1);
                    return true;
                case Ddl d:
                    if (family is Family.MySql or Family.Oracle || (family == Family.Cockroach && !_variant))
                    {
                        End(_stands);
                        _stands.Add(new Row(d.Id, _run, false));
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
                    if (family == Family.MySql) End(_stands);
                    if (family == Family.Sqlite && _count > 0) return false;
                    Open(1);
                    return true;
                case Commit c:
                    if (family == Family.TSql)
                    {
                        if (_count == 0) return false;
                        if (--_count == 0) End(_stands);
                        return true;
                    }
                    if (_count == 0 && (family == Family.Sqlite || (c.Chain && family is Family.Postgres or Family.Cockroach))) return false;
                    End(_stands);
                    if (c.Chain || _completion) Open(1);
                    return true;
                case Rollback r:
                    if (_count == 0 && (family is Family.TSql or Family.Sqlite || (r.Chain && family is Family.Postgres or Family.Cockroach))) return false;
                    End(_gone);
                    if (r.Chain || _completion) Open(1);
                    return true;
                case Save s:
                    if (_count == 0 && family is not (Family.MySql or Family.Sqlite or Family.Oracle)) return false;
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
                case Release:
                    if (_count == 0 || !_restart) return false;
                    End(_stands);
                    Open(1);
                    _released = true;
                    return true;
                case Autocommit a:
                    if (family == Family.MySql && a.On && !_auto) End(_stands);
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
            _ => ["", "w", "wc"],
        };
    }

    // ------------------------------------------------------------------ random scripts

    sealed class Maker(Family family, Random random)
    {
        int _id;
        bool _label;

        T Pick<T>(params T[] of) => of[random.Next(of.Length)];
        string Name() => Pick("a", "b");

        /// <summary>Anything the family has.</summary>
        public Batch[] Any()
        {
            var batches = new List<Batch>();
            for (var n = random.Next(1, family == Family.TSql ? 5 : 8); n > 0; n--)
                if (family == Family.TSql)
                {
                    _label = random.Next(6) == 0;
                    var nodes = Many(random.Next(1, 5), 0, loop: false);
                    if (_label) nodes.Insert(random.Next(nodes.Count + 1), new Label());
                    batches.Add(new Batch([.. nodes], random.Next(8) == 0 ? 3 : 1, random.Next(8) == 0));
                }
                else if (family == Family.Cockroach && random.Next(6) == 0)
                {
                    batches.AddRange([new Batch([new Begin()]), new Batch([new Save("cockroach_restart")]), new Batch([new Write(++_id)]), new Batch([new Release()]), new Batch([new Commit()])]);
                    break;
                }
                else batches.Add(new Batch([Plain()]));
            return [.. batches];
        }

        List<Node> Many(int count, int depth, bool loop)
        {
            var nodes = new List<Node>();
            for (; count > 0; count--)
            {
                var kind = random.Next(depth < 2 ? 16 : 11);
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

        Node Plain() => random.Next(14) switch
        {
            < 3 => new Write(++_id),
            3 => R,
            4 or 5 when family != Family.Oracle => new Begin(family == Family.TSql && random.Next(4) == 0 ? Name() : null),
            6 or 7 => new Commit(family is Family.MySql or Family.Postgres && random.Next(4) == 0),
            8 => new Rollback(family is Family.MySql or Family.Postgres && random.Next(4) == 0),
            9 => new Save(Name()),
            10 => new RollbackTo(Name()),
            11 => new Ddl(++_id),
            4 or 5 => new Write(++_id),
            12 => family == Family.Sqlite ? R : new Call(++_id, family == Family.TSql && random.Next(4) == 0),
            _ => family switch
            {
                Family.TSql => new Autocommit(random.Next(2) == 0),
                Family.MySql => Pick<Node>(new Autocommit(false), new Autocommit(true), new MayCommit(), new LoadIndex(), new Completion()),
                Family.Oracle => new MayCommit(),
                _ => new Write(++_id),
            },
        };

        /// <summary>Only what the text settles: BEGIN where none is open, COMMIT and ROLLBACK where one is, plain statements, branches of those.</summary>
        public Batch[] Settled(TxState before)
        {
            var open = before == TxState.Open;
            var first = open && family is Family.TSql or Family.MySql; // how it was begun is not known: it is not ended here
            var batches = new List<Batch>();
            for (var n = random.Next(1, 7); n > 0; n--)
            {
                var nodes = new List<Node>();
                for (var k = family == Family.TSql ? random.Next(1, 5) : 1; k > 0; k--) nodes.Add(One());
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
                    case 2 when open && !first && family is Family.MySql or Family.Postgres: return new Commit(Chain: true);
                    case 3 when open && family is Family.Postgres: return new Begin(); // a warning
                    case 3 when open && !first && family is Family.MySql: return new Begin();
                    case 4 when !(open && family == Family.Cockroach) && !(first && family == Family.MySql):
                        if (family == Family.MySql) open = false;
                        return new Ddl(++_id);
                    case 5 when family is Family.Postgres or Family.Cockroach || (family == Family.Oracle && before == TxState.None): return new Call(++_id);
                    case 5 or 6 when family == Family.TSql:
                        Node[] body = random.Next(2) == 0 ? [new Write(++_id)] : [new Write(++_id), R];
                        return Pick<Node>(new If(body, []), new If([R], body), new While(body), new Try(body, [R]));
                    case 7 or 8: return R;
                    default: return new Write(++_id);
                }
            }
        }
    }

    // ------------------------------------------------------------------ the check

    static readonly int Paths = Setting("QUERITHM_CUTRUN_PATHS", 250);
    const string CommitUnknown = "whether the transaction committed is unknown";

    sealed record Result(string Told, Seen Seen, bool Certain, bool Bounded);

    static Result Cut(Family family, IDialectService language, string sql, Batch[] batches, BatchInfo[] infos, int cut, int rep, TxState before)
    {
        // As ExecutionService keeps them.
        var answered = rep > 0 ? infos[cut].StartOffset + infos[cut].Length : cut > 0 ? infos[cut - 1].StartOffset + infos[cut - 1].Length : 0;
        var unsettled = int.MaxValue;
        for (var i = 0; i <= cut; i++)
            if (batches[i].Times > 1 || (batches[i].Fails && i < cut)) unsettled = Math.Min(unsettled, infos[i].StartOffset);
        var effect = CutRun.Read(language, sql, infos[cut], answered, unsettled, before);
        var (said, transaction) = CutRun.Tell(effect, unknown: true, lost: true);
        var told = string.Concat(said.Append(transaction).Select(t => t switch
        {
            null => "",
            ExecutionService.WriteOutcomeUnknown => "W",
            ExecutionService.MayWriteOutcomeUnknown => "M",
            ExecutionService.AlsoCommitsOutcomeUnknown => "A",
            SessionManager.TransactionGone => "R",
            SessionManager.TransactionGoneUnlessCommitted => "U",
            _ => t.Contains(CommitUnknown) ? "C" : "?",
        }));

        var seen = new Seen();
        var choices = new Choices();
        var count = 0;
        var all = true;
        do
        {
            var world = new World(family, choices, seen);
            world.StartIn(before);
            for (var i = 0; i <= cut && !world.Dead; i++)
                for (var r = 0; r < (i < cut ? batches[i].Times : rep + 1) && !world.Dead; r++) world.Batch(batches[i], cut: i == cut && r == rep);
            if (++count != Paths) continue;
            all = false;
            choices.Drawn = new Random(sql.Length + cut);
        } while (choices.Advance() && count < 2 * Paths);
        return new Result(told, seen, effect.Certain, !all);
    }

    /// <summary>What the user was told against every outcome; null when it holds.</summary>
    static string? Wrong(Result r, Batch cut, int run)
    {
        var (told, seen) = (r.Told, r.Seen);
        bool Says(string any) => any.Any(told.Contains);
        foreach (var row in seen.Stands.Where(w => w.Run == run))
            if (!Says(row.Hidden ? "WM" : "W")) return $"the cut batch's own write {row.Id} may stand and is not told";
        foreach (var row in seen.Lost.Where(w => w.Run < run && (seen.Stands.Contains(w) || !seen.RolledBackByText.Contains(w))))
            if (!Says("CARU")) return $"the earlier write {row.Id} may have gone with the connection and nothing says so";
        foreach (var row in seen.Stands.Where(w => w.Run < run && seen.Gone.Contains(w)))
            if (!Says("CAU")) return $"the earlier write {row.Id} stands or not, and nothing says so";
        if (seen.CommitsEarlier && cut.Nodes.Any(HasCommit) && !told.Contains('C')) return "the cut batch's COMMIT may have kept earlier work and is not told as unknown";
        if (told.Contains('R') && seen.TransactionKept) return "told as rolled back, and it may be committed";
        if (told.Contains('R') && seen.EndsWithoutAny) return "told as rolled back, and there may have been nothing open";
        if (told.Contains('A') && seen.StartsWithoutAny) return "told that it commits the open transaction, and there may be none";
        if (told.Contains('?')) return "an unknown sentence";
        return null;
    }

    static bool HasCommit(Node n) => n switch
    {
        Commit => true,
        If i => i.Then.Any(HasCommit) || i.Else.Any(HasCommit),
        While w => w.Body.Any(HasCommit),
        Try t => t.Body.Any(HasCommit) || t.Catch.Any(HasCommit),
        _ => false,
    };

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
        var scripts = Setting("QUERITHM_CUTRUN_SCRIPTS", 400);
        var random = new Random(Setting("QUERITHM_CUTRUN_SEED", 20261223) + (int)family);
        TxState[] states = settled ? [TxState.None, TxState.Open] : [TxState.None, TxState.None, TxState.Open, TxState.Unknown];
        (int cuts, int bounded, long outcomes, int certain) total = default;
        string? worst = null;
        for (var n = 0; n < scripts; n++)
        {
            var maker = new Maker(family, random);
            var before = states[random.Next(states.Length)];
            var batches = settled ? maker.Settled(before) : maker.Any();
            var sql = Sql(family, batches);
            var infos = language.Classify(sql).Batches;
            Assert.True(infos.Length == batches.Length, $"{infos.Length} batches, not {batches.Length}:\n{sql}");
            var run = 0;
            for (var cut = 0; cut < batches.Length; cut++)
                for (var rep = 0; rep < batches[cut].Times; rep++, run++)
                {
                    var result = Cut(family, language, sql, batches, infos, cut, rep, before);
                    total.cuts++;
                    total.outcomes += result.Seen.Outcomes;
                    if (result.Bounded) total.bounded++;
                    if (result.Certain) total.certain++;
                    if (result.Seen.Outcomes == 0) continue; // no server answers the batches before it so
                    var wrong = Wrong(result, batches[cut], run);
                    if (settled && wrong == null)
                    {
                        var exact = Exact(result.Seen, run, implied: !batches[cut].Nodes.Any(HasCommit));
                        if (!result.Certain) wrong = "the text settles it, and the reading is not certain";
                        else if (result.Told != exact) wrong = $"the outcomes say exactly '{exact}'";
                    }
                    if (wrong == null) continue;
                    var report = $"{family}, before the run: {before}, cut in batch {cut + 1}, repetition {rep + 1}, failed before: {string.Join(',', batches.Take(cut).Select((b, i) => b.Fails ? i + 1 : 0).Where(i => i > 0))}\n{sql}\ntold '{result.Told}': {wrong}";
                    if (worst == null || report.Length < worst.Length) worst = report; // the shortest one is the one to read
                }
        }
        output.WriteLine($"{family}: {scripts} scripts, {total.cuts} cuts ({total.certain} read as certain), {total.outcomes} outcomes; {total.bounded} cuts have more than {Paths} and were sampled");
        Assert.True(worst == null, worst);
    }

    [Theory]
    [InlineData(Family.TSql)]
    [InlineData(Family.MySql)]
    [InlineData(Family.Postgres)]
    [InlineData(Family.Cockroach)]
    [InlineData(Family.Oracle)]
    [InlineData(Family.Sqlite)]
    public void Whatever_the_script_does_the_user_is_told_what_may_stand_and_never_of_a_rollback_that_may_not_be_one(Family family) => Check(family, settled: false);

    [Theory]
    [InlineData(Family.TSql)]
    [InlineData(Family.MySql)]
    [InlineData(Family.Postgres)]
    [InlineData(Family.Cockroach)]
    [InlineData(Family.Oracle)]
    [InlineData(Family.Sqlite)]
    public void A_script_whose_text_settles_everything_gets_the_exact_answer(Family family) => Check(family, settled: true);
}
