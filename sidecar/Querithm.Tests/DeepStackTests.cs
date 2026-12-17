using Querithm.Contract;
using Querithm.Contract.Providers;
using Querithm.Intelligence.DuckDb;
using Querithm.Intelligence.MySql;
using Querithm.Intelligence.Oracle;
using Querithm.Intelligence.PgSql;
using Querithm.Intelligence.Sqlite;
using Querithm.Intelligence.TSql;
using Querithm.Providers.SqlServer;

namespace Querithm.Tests;

/// <summary>
/// Completion audit 2026-11-25 (M8, found worse than suspected): ScriptDom recurses while it parses, so a 16,000-term
/// OR or UNION ALL chain, or 1,000 nested parentheses or CASEs, overflowed a thread-pool thread's stack inside
/// <c>TSql160Parser.Parse</c> and ended the process — the sidecar, from completion, diagnostics, folding, formatting or the
/// classifier every run goes through. Each case here crashed the test host before the fix. Every engine gets the same
/// inputs, so a recursion in another engine's own analysis shows up here too.
/// </summary>
public class DeepStackTests
{
    public static TheoryData<string, string> Inputs()
    {
        var d = new TheoryData<string, string>();
        foreach (var engine in new[] { "tsql", "pg", "mysql", "oracle", "sqlite", "duckdb" })
            foreach (var shape in new[] { "or", "union", "parens", "case" })
                d.Add(engine, shape);
        return d;
    }

    static string Sql(string shape) => shape switch
    {
        "or" => "SELECT a FROM t WHERE " + string.Join(" OR ", Enumerable.Range(0, 20_000).Select(i => $"a = {i}")),
        "union" => string.Join(" UNION ALL ", Enumerable.Range(0, 20_000).Select(i => $"SELECT {i} AS x")),
        "parens" => "SELECT " + new string('(', 2_000) + "1" + new string(')', 2_000) + " AS x FROM t",
        _ => "SELECT " + string.Concat(Enumerable.Repeat("CASE WHEN a = 1 THEN ", 2_000)) + "1" + string.Concat(Enumerable.Repeat(" END", 2_000)) + " AS x FROM t",
    };

    static IDialectService Service(string engine) => engine switch
    {
        "tsql" => new TSqlLanguageService(), "pg" => new PgLanguageService(), "mysql" => new MySqlLanguageService(),
        "oracle" => new OracleLanguageService(), "sqlite" => new SqliteLanguageService(), _ => new DuckDbLanguageService(),
    };

    static Dialect DialectOf(string engine) => engine switch
    {
        "tsql" => Dialect.Tsql, "pg" => Dialect.Pg, "mysql" => Dialect.MySql, "oracle" => Dialect.Oracle, "sqlite" => Dialect.Sqlite, _ => Dialect.DuckDb,
    };

    static readonly SchemaSnapshot Empty = new() { ProfileId = "p", Database = "db", Status = SnapshotStatus.Fresh, Objects = [], Fks = [] };

    [Theory, MemberData(nameof(Inputs))]
    public void Deep_and_long_sql_is_analysed_without_ending_the_process(string engine, string shape)
    {
        var svc = Service(engine);
        var sql = Sql(shape);
        var doc = $"deep-{engine}-{shape}";
        Assert.NotNull(svc.Classify(sql));
        Assert.NotNull(svc.Diagnostics(new DiagnosticsParams { DocId = doc, Text = sql, Dialect = DialectOf(engine) }));
        Assert.NotNull(svc.Folding(new FoldingParams { DocId = doc, Text = sql, Dialect = DialectOf(engine) }));
        Assert.NotNull(svc.Format(new FormatParams { Text = sql, Dialect = DialectOf(engine) }));
        var at = sql.Length;
        Assert.NotNull(svc.Complete(new CompleteParams { DocId = doc, Text = sql + " AND ", Offset = at + 5, Dialect = DialectOf(engine), ProfileId = "p", Database = "db", Schema = engine == "oracle" ? "APP" : null },
            new FakeSchema(Empty, "db"), CancellationToken.None));
        Assert.NotNull(svc.Signature(new SignatureParams { DocId = doc, Text = sql + " AND coalesce(", Offset = at + 14, Dialect = DialectOf(engine), ProfileId = "p", Database = "db" },
            new FakeSchema(Empty, "db"), CancellationToken.None));
        svc.Forget(doc);
    }

    [Fact]
    public void Tsql_right_at_both_limits_is_analysed_without_ending_the_process()
    {
        // Review 2026-11-26: the other cases stop at 20,000 terms and 2,000 levels, far below the limits text is parsed
        // up to. A chain just under MaxChainOperators inside parentheses just under MaxNesting: every walk over it
        // (the classifier, diagnostics, folding, completion's containment walk) runs on the deep stack.
        var depth = TSqlParsing.MaxNesting - 10;
        var terms = TSqlParsing.MaxChainOperators - depth - 10;
        var sql = "SELECT a FROM t WHERE " + new string('(', depth) + string.Join(" OR ", Enumerable.Repeat("a = 1", terms)) + new string(')', depth);
        var svc = new TSqlLanguageService();
        Assert.Empty(svc.Classify(sql).ParseErrors);
        Assert.Empty(svc.Diagnostics(new DiagnosticsParams { DocId = "limits", Text = sql, Dialect = Dialect.Tsql }));
        Assert.NotNull(svc.Folding(new FoldingParams { DocId = "limits", Text = sql, Dialect = Dialect.Tsql }));
        Assert.StartsWith("Cannot format:", svc.Format(new FormatParams { Text = sql, Dialect = Dialect.Tsql }).Error); // Formatting.MaxChainOperators
        Assert.NotNull(svc.Complete(new CompleteParams { DocId = "limits", Text = sql + " AND ", Offset = sql.Length + 5, Dialect = Dialect.Tsql, ProfileId = "p", Database = "db" },
            new FakeSchema(Empty, "db"), CancellationToken.None));
        svc.Forget("limits");
    }

    [Fact]
    public void A_long_tsql_chain_still_classifies_its_statements()
    {
        // 20,000 ORs is far below what the deep stack holds: parsed, and the DELETE without WHERE is still found.
        var sql = Sql("or") + ";\nDELETE FROM dbo.Orders;";
        var c = new TSqlLanguageService().Classify(sql);
        Assert.Empty(c.ParseErrors);
        Assert.Contains(c.Destructive, f => f.Rule == "deleteWithoutWhere" || f.Statement.StartsWith("DELETE", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Tsql_nested_past_the_limit_is_not_parsed_and_counts_as_unchecked()
    {
        var n = TSqlParsing.MaxNesting + 1;
        var sql = "SELECT " + new string('(', n) + "1" + new string(')', n) + ";\nDROP TABLE dbo.Orders;";
        var c = new TSqlLanguageService().Classify(sql);
        // Not parsed: one parse error saying why, so QueryGuard asks for the destructive confirmation on production ("unparsed").
        var e = Assert.Single(c.ParseErrors);
        Assert.Contains("too deep", e.Message);
        Assert.Empty(c.Destructive);
    }

    [Fact]
    public void Tsql_with_more_chain_operators_than_the_limit_is_not_parsed()
    {
        var tokens = new Microsoft.SqlServer.TransactSql.ScriptDom.TSql160Parser(true)
            .GetTokenStream(new StringReader("SELECT 1 WHERE " + string.Join(" OR ", Enumerable.Range(0, TSqlParsing.MaxChainOperators + 2).Select(_ => "1=1"))), out _);
        Assert.Contains("too many", TSqlParsing.TooDeep(tokens));
        Assert.Null(TSqlParsing.TooDeep(new Microsoft.SqlServer.TransactSql.ScriptDom.TSql160Parser(true).GetTokenStream(new StringReader(Sql("or")), out _)));
    }

    static IList<Microsoft.SqlServer.TransactSql.ScriptDom.TSqlParserToken> Lex(string s) =>
        new Microsoft.SqlServer.TransactSql.ScriptDom.TSql160Parser(true).GetTokenStream(new StringReader(s), out _);

    // Review 2026-11-25 (Gemini, B#2): shapes ScriptDom recurses on that the limits did not count. Before, each of these
    // three was parsed (TooDeep returned null), so a deeper copy of it could still end the process.

    [Fact]
    public void Nested_begin_blocks_and_runs_of_not_count_as_nesting()
    {
        var n = TSqlParsing.MaxNesting + 1;
        Assert.Contains("too deep", TSqlParsing.TooDeep(Lex(string.Concat(Enumerable.Repeat("BEGIN ", n)) + "SELECT 1 " + string.Concat(Enumerable.Repeat("END ", n)))));
        Assert.Contains("too deep", TSqlParsing.TooDeep(Lex("SELECT 1 WHERE " + string.Concat(Enumerable.Repeat("NOT ", n)) + "1 = 1")));
        // CASE and BEGIN share END: a CASE closed inside a block leaves the block open.
        Assert.Contains("too deep", TSqlParsing.TooDeep(Lex(string.Concat(Enumerable.Repeat("BEGIN SELECT CASE WHEN 1=1 THEN 1 END; ", n)) + string.Concat(Enumerable.Repeat("END ", n)))));
    }

    [Fact]
    public void Nested_ifs_count_four_chain_terms_each()
    {
        // 250,000 nested IFs parse on the deep stack; one IF costs about four chain terms of stack. At the edge, not past it.
        var edge = (int)(TSqlParsing.MaxChainOperators / TSqlParsing.ControlFlowWeight);
        Assert.Null(TSqlParsing.TooDeep(Lex(string.Concat(Enumerable.Repeat("IF 1=1 ", edge)) + "SELECT 1")));
        Assert.Contains("too many", TSqlParsing.TooDeep(Lex(string.Concat(Enumerable.Repeat("IF 1=1 ", edge + 1)) + "SELECT 1")));
        Assert.Null(TSqlParsing.TooDeep(Lex(string.Concat(Enumerable.Repeat("IF 1=1 ", 1_000)) + "SELECT 1")));
    }

    [Fact]
    public void Statements_that_are_not_blocks_do_not_count_as_nesting()
    {
        // BEGIN TRAN / TRANSACTION / DISTRIBUTED TRAN / DIALOG open no block; END CONVERSATION closes none.
        Assert.Null(TSqlParsing.TooDeep(Lex(string.Concat(Enumerable.Repeat(
            "BEGIN TRAN; COMMIT; BEGIN TRANSACTION t; ROLLBACK; BEGIN DISTRIBUTED TRAN; COMMIT; BEGIN DIALOG @h FROM SERVICE a TO SERVICE 'b'; ", 4))), maxNesting: 2, maxChain: 1_000));
        // END CONVERSATION inside a block: the block stays open, so three BEGINs are three levels.
        Assert.Contains("too deep", TSqlParsing.TooDeep(Lex("BEGIN END CONVERSATION @h; BEGIN BEGIN SELECT 1 END END END"), maxNesting: 2, maxChain: 1_000));
    }

    [Fact]
    public void A_script_of_many_short_statements_is_not_refused_for_its_total_size()
    {
        // B#6: 75,001 statements of ten operators each were refused as one 750,010-operator chain (and shown as "syntax
        // errors" on production). A chain ends at its statement's ';'.
        Assert.Null(TSqlParsing.TooDeep(Lex(string.Concat(Enumerable.Repeat("SELECT 1+1+1+1+1+1+1+1+1+1+1;", 75_001)))));
        // … but not inside parentheses, where ';' ends nothing, and IFs add up over the batch until GO.
        Assert.Contains("too many", TSqlParsing.TooDeep(Lex("SELECT (1+1+1;1+1+1+1)"), maxNesting: 100, maxChain: 4)); // 5 terms, none reset
        Assert.Contains("too many", TSqlParsing.TooDeep(Lex("IF 1=1 SELECT 1; IF 1=1 SELECT 1;"), maxNesting: 100, maxChain: 7));
        Assert.Null(TSqlParsing.TooDeep(Lex("IF 1=1 SELECT 1;\nGO\nIF 1=1 SELECT 1;"), maxNesting: 100, maxChain: 7));
    }

    [Fact]
    public void A_thread_the_system_refuses_fails_the_call_instead_of_running_on_a_small_stack()
    {
        // B#4: Linux with strict overcommit can refuse the 256 MiB stack. The call fails like any error; running inline on
        // the caller's small stack could overflow it on deep text, which no catch survives.
        var ran = false;
        var ex = Assert.Throws<InvalidOperationException>(() => DeepStack.Run(() => { ran = true; return 1; }, _ => throw new OutOfMemoryException()));
        Assert.False(ran);
        Assert.IsType<OutOfMemoryException>(ex.InnerException);
        Assert.Equal(2, DeepStack.Run(() => 2)); // and the next call starts a thread as before
    }

    [Fact]
    public void Lexer_errors_are_reported_as_before_the_token_parse()
    {
        // ParseText lexes first, then parses the tokens: an unclosed string still reports the lexer's message, as Parse(TextReader) did.
        var parsed = TSqlParsing.ParseUncached("SELECT 'abc");
        Assert.Contains(parsed.Errors, e => e.Message.Contains("closing quotation mark", StringComparison.Ordinal));
    }

    [Fact]
    public void Sql_server_plan_refusal_and_data_compare_survive_a_long_chain()
    {
        var sql = Sql("union");
        Assert.Null(new SqlServerPlans().Refusal(sql, PlanMode.Estimated));
        Assert.Null(new SqlServerDataCompare().QueryRefusal(sql)); // one SELECT statement (a UNION): accepted, parsed without crashing
        Assert.NotNull(new SqlServerDataCompare().DerivedQuery(sql).Body);
    }

    [Fact]
    public void Reference_finder_and_result_sources_survive_a_long_chain()
    {
        var sql = Sql("or");
        var finder = new TSqlReferenceFinder();
        var ctx = new RefContext { DefaultSchema = "dbo", Columns = (_, _) => ["a"], SchemasOf = _ => ["dbo"] };
        var scan = finder.Find(sql, new RefTarget(RefKind.Table, "dbo", "t"), ctx);
        Assert.NotEmpty(scan.Hits);
        finder.TargetAt(sql, 16, ctx);
        finder.LocalOccurrences(sql, 16);
        Assert.NotNull(ResultSources.Trace(sql, Empty, 0));
    }

    static string Exec(string inner) => "EXEC('" + inner.Replace("'", "''", StringComparison.Ordinal) + "')";

    static string Nested(int depth) => "SELECT " + new string('(', depth) + "1" + new string(')', depth);

    /// <summary>
    /// OPEN-ITEMS 2026-12-08: dynamic SQL is parsed and walked while the walk of the text holding it is open, so each
    /// literal gets only what the text around it leaves of the limits (chain terms and nesting alike, Peak). Four nested
    /// EXEC literals, the outer text and the first three nesting 2,600 parentheses each (each fits the 10,000 limit alone):
    /// the third is past what is left, so it is counted as unparsed (before, it was parsed with the whole limit and its
    /// DROP read on a stack already three walks deep).
    /// </summary>
    [Fact]
    public void Nested_exec_literals_share_the_analysis_limits()
    {
        var level4 = "DROP TABLE dbo.d4";
        var level3 = Nested(2_600) + "; DROP TABLE dbo.d3; " + Exec(level4);
        var level2 = Nested(2_600) + "; " + Exec(level3);
        var level1 = Nested(2_600) + "; " + Exec(level2);
        var sql = Nested(2_600) + "; " + Exec(level1);
        var c = new TSqlLanguageService().Classify(sql);
        Assert.Contains(c.Destructive, f => f.Rule == "dynamicSql" && f.Description.Contains("could not be parsed", StringComparison.Ordinal));
        Assert.DoesNotContain(c.Destructive, f => f.Rule == "drop");
        // Small literals still nest to the depth limit and are read there.
        var small = "SELECT 1; " + Exec("SELECT 2; " + Exec("SELECT 3; " + Exec("DROP TABLE dbo.d3")));
        Assert.Contains(new TSqlLanguageService().Classify(small).Destructive, f => f.Rule == "drop");
    }

    [Fact]
    public void The_peak_counts_what_the_limits_count()
    {
        var parsed = TSqlParsing.ParseUncached("SELECT 1 WHERE 1=1 OR 1=1 OR (1=1 AND 1=1); IF 1=1 SELECT 2");
        var (chain, nesting) = TSqlParsing.Peak(parsed.Tokens);
        Assert.Equal(4, chain); // two ORs and an AND, then the IF (4) in a new statement's chain
        Assert.Equal(1, nesting);
    }

    static string JoinChain(int joins) =>
        "SELECT t0.a FROM dbo.t t0" + string.Concat(Enumerable.Range(1, joins).Select(i => $" JOIN dbo.t t{i} ON 1=1"));

    [Fact]
    public void Joins_count_as_from_items_against_the_chain_limit()
    {
        // 2026-12-08: Querithm's own walks recurse once per JOIN at about four times ScriptDom's stack a level, so a JOIN
        // weighs FromItemWeight terms; 390,000 JOINs (inside the old 750,000 limit) overflowed the deep stack.
        var edge = (int)(TSqlParsing.MaxChainOperators / TSqlParsing.FromItemWeight);
        Assert.Null(TSqlParsing.TooDeep(Lex(JoinChain(edge))));
        Assert.Contains("too many", TSqlParsing.TooDeep(Lex(JoinChain(edge + 1))));
        // A MERGE join hint is not a MERGE statement: it does not start a new count (2026-12-08 review).
        static string MergeJoins(int joins) =>
            "SELECT t0.a FROM dbo.t t0" + string.Concat(Enumerable.Range(1, joins).Select(i => $" INNER MERGE JOIN dbo.t t{i} ON 1=1"));
        Assert.Null(TSqlParsing.TooDeep(Lex(MergeJoins(edge))));
        Assert.Contains("too many", TSqlParsing.TooDeep(Lex(MergeJoins(edge + 1))));
        // A MERGE statement after a SELECT (no ';' between them) still starts a new count: its own JOIN would go past the
        // limit otherwise.
        Assert.Null(TSqlParsing.TooDeep(Lex(JoinChain(edge) + Environment.NewLine + "MERGE dbo.t AS x USING dbo.t AS y JOIN dbo.t z ON 1=1 ON 1=1 WHEN MATCHED THEN DELETE;")));
    }

    [Fact]
    public void Format_counts_a_join_once()
    {
        // Format's limit is about its generator's time, not stack: 5,000 JOINs (30,000 weighted) still format.
        var sql = JoinChain(5_000);
        Assert.Null(TSqlParsing.TooDeep(Lex(sql), Formatting.MaxStatementDepth, Formatting.MaxChainOperators, controlWeight: 0, fromItemWeight: 1));
        var r = new TSqlLanguageService().Format(new FormatParams { Text = sql, Dialect = Dialect.Tsql });
        Assert.Null(r.Error);
    }

    [Fact]
    public void Result_sources_trace_a_join_chain_at_the_limit_without_ending_the_process()
    {
        // ResultSources.Flatten recurses once per JOIN: the longest chain the parse accepts must trace on the deep stack.
        var sql = JoinChain((int)(TSqlParsing.MaxChainOperators / TSqlParsing.FromItemWeight));
        var traced = ResultSources.Trace(sql, Empty, 0);
        Assert.False(traced.Why?.StartsWith("Querithm could not parse", StringComparison.Ordinal) ?? false, traced.Why); // it reached Flatten
    }

    [Fact]
    public void Deep_work_runs_on_a_deep_stack_and_nests_inline()
    {
        Assert.False(DeepStack.OnDeepStack);
        Assert.True(DeepStack.Run(() => DeepStack.OnDeepStack && DeepStack.Run(() => DeepStack.OnDeepStack)));
        var ex = Assert.Throws<InvalidOperationException>(() => DeepStack.Run<int>(() => throw new InvalidOperationException("kept")));
        Assert.Equal("kept", ex.Message);
    }
}

/// <summary>
/// OPEN-ITEMS 2026-12-08 "stack per level on Linux not measured": a probe that runs on every OS in CI's test job. It
/// parses a long chain on <see cref="DeepStack"/>, then walks the tree with ScriptDom's visitor on a thread with a small
/// stack, stopping (never overflowing: an overflow ends the process) when
/// <see cref="System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack"/> says the stack is nearly
/// used up. The depth reached gives the bytes a level takes on this OS and build, and from them how deep a walk gets on the
/// 256 MiB deep stack; the limits must leave at least 30 % of that unused. It prints the numbers (ubuntu-24.04 overflowed
/// at about 668,000 ORs, about 400 B a level; Windows about 160 B).
/// </summary>
public class DeepStackProbeTests(Xunit.Abstractions.ITestOutputHelper output)
{
    const int ProbeStackBytes = 8 * 1024 * 1024;
    const double Headroom = 0.30;

    /// <summary>Counts how far down the left spine of a chain the walk got (each <typeparamref name="TLink"/> is one level).</summary>
    sealed class SpineProbe<TLink> : Microsoft.SqlServer.TransactSql.ScriptDom.TSqlFragmentVisitor where TLink : Microsoft.SqlServer.TransactSql.ScriptDom.TSqlFragment
    {
        public int Depth;
        public bool Stopped;

        public override void Visit(Microsoft.SqlServer.TransactSql.ScriptDom.TSqlFragment node)
        {
            if (!System.Runtime.CompilerServices.RuntimeHelpers.TryEnsureSufficientExecutionStack()) { Stopped = true; throw new StopWalk(); }
            if (node is TLink) Depth++;
        }
    }

    sealed class StopWalk : Exception;

    /// <summary>How deep the walk got on a <see cref="ProbeStackBytes"/> stack, and whether it stopped for lack of stack.</summary>
    static (int Depth, bool Stopped) WalkOnSmallStack<TLink>(Microsoft.SqlServer.TransactSql.ScriptDom.TSqlFragment tree) where TLink : Microsoft.SqlServer.TransactSql.ScriptDom.TSqlFragment
    {
        var probe = new SpineProbe<TLink>();
        Exception? failure = null;
        var t = new Thread(() =>
        {
            try { tree.Accept(probe); }
            catch (StopWalk) { /* stopped before the stack ran out */ }
            catch (Exception e) { failure = e; }
        }, ProbeStackBytes) { IsBackground = true, Name = "deep-stack-probe" };
        t.Start();
        t.Join(); // CPU work in this process, bounded by the chain's size
        Assert.Null(failure);
        return (probe.Depth, probe.Stopped);
    }

    static Microsoft.SqlServer.TransactSql.ScriptDom.TSqlFragment ParseDeep(string sql) => DeepStack.Run(() =>
    {
        var tree = TSqlParsing.ParseText(TSqlParsing.NewParser(), sql, out var errors);
        Assert.Empty(errors);
        return tree!;
    });

    void Check(string what, int depth, bool stopped, int terms, double allowedLevels)
    {
        // Stopped at depth d on the probe stack: a level takes about ProbeStackBytes / d bytes, so the deep stack holds
        // about d * (StackBytes / ProbeStackBytes) levels.
        var bytesPerLevel = (double)ProbeStackBytes / Math.Max(1, depth);
        var capacity = (double)depth * DeepStack.StackBytes / ProbeStackBytes;
        var line = $"{what} on {System.Runtime.InteropServices.RuntimeInformation.OSDescription} ({System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}): "
            + $"{(stopped ? "stopped at" : "walked all")} {depth:N0} levels of {terms:N0} on {ProbeStackBytes / 1024 / 1024} MiB, "
            + $"about {bytesPerLevel:0} B a level, about {capacity:N0} levels on the {DeepStack.StackBytes / 1024 / 1024} MiB deep stack; "
            + $"the limit allows {allowedLevels:N0} ({allowedLevels / capacity:P0} of it)";
        output.WriteLine(line);
        // CI's test job shows passed tests' output nowhere else: each OS's numbers go into the run's summary page.
        if (Environment.GetEnvironmentVariable("GITHUB_STEP_SUMMARY") is { Length: > 0 } summary)
            try { File.AppendAllText(summary, $"- Deep stack probe: {line}{Environment.NewLine}"); }
            catch (IOException) { /* the summary is a nicety */ }
        // A chain that fit whole on the probe stack (code the JIT has optimized takes less a level: 60,000 joins once, 2026-12-17)
        // gives the least the deep stack holds, and the limit is held to that.
        Assert.True(stopped || depth >= terms - 1, $"{what}: the walk ended at {depth:N0} of {terms:N0} levels without running short of stack");
        Assert.True(allowedLevels <= (1 - Headroom) * capacity,
            $"{what}: the limit allows {allowedLevels:N0} levels, more than {1 - Headroom:P0} of the {capacity:N0} the deep stack holds at {bytesPerLevel:0} B a level");
    }

    [Fact]
    public void An_or_chain_at_the_limit_leaves_30_percent_of_the_deep_stack()
    {
        const int terms = 150_000; // more than 8 MiB holds at 160–400 B a level
        var tree = ParseDeep("SELECT a FROM t WHERE " + string.Join(" OR ", Enumerable.Repeat("a = 1", terms)));
        var (depth, stopped) = WalkOnSmallStack<Microsoft.SqlServer.TransactSql.ScriptDom.BooleanBinaryExpression>(tree);
        Check("OR chain", depth, stopped, terms, TSqlParsing.MaxChainOperators);
    }

    [Fact]
    public void A_join_chain_at_the_limit_leaves_30_percent_of_the_deep_stack()
    {
        // ScriptDom's walk only: Querithm's own walks over a FROM clause take more a level (about 600 B in Release on
        // Windows), which is what FromItemWeight is for; this checks the weighted limit against ScriptDom's share.
        const int joins = 60_000;
        var tree = ParseDeep("SELECT t0.a FROM dbo.t t0" + string.Concat(Enumerable.Range(1, joins).Select(i => $" JOIN dbo.t t{i} ON 1=1")));
        var (depth, stopped) = WalkOnSmallStack<Microsoft.SqlServer.TransactSql.ScriptDom.QualifiedJoin>(tree);
        Check("JOIN chain", depth, stopped, joins, (double)TSqlParsing.MaxChainOperators / TSqlParsing.FromItemWeight);
    }
}
