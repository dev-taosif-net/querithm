using Querithm.Contract;
using Querithm.Intelligence.PgSql.Completion;

namespace Querithm.Intelligence.PgSql.Structure;

/// <summary>What a <see cref="ColumnReference"/> does with the column.</summary>
public enum ColumnRole
{
    /// <summary>Reads it.</summary>
    Read,
    /// <summary>Writes it: the left side of an assignment (SET, ON DUPLICATE KEY UPDATE), a name of an INSERT's column list. It belongs to the DML target alone.</summary>
    Target,
    /// <summary>Names a column of both sides of a join, in <c>USING ( … )</c>.</summary>
    Merged,
}

/// <summary>
/// One column reference of a clause: <see cref="Chain"/> holds the identifier tokens of its dotted name, qualifiers first
/// (<c>s.t.c</c>: three). What a qualifier names is the scope's answer (<see cref="StatementScope.Qualifier"/> for
/// <c>q.c</c>, <see cref="StatementScope.Owners"/> for a bare name): a chain may also read a field of a struct, an object
/// or a JSON column (<c>c.field</c>), which the tokens cannot tell from a table's column.
/// </summary>
public sealed record ColumnReference(IReadOnlyList<int> Chain, ColumnRole Role, QueryClause Clause)
{
    /// <summary>The last name's token: the column (the last qualifier of a <see cref="Star"/>).</summary>
    public int NameIndex => Chain[^1];
    public bool Qualified => Chain.Count > 1 || Star;
    /// <summary><c>t.*</c>, as an item or inside an expression (<c>count(t.*)</c>): the whole chain is the qualifier.</summary>
    public bool Star { get; init; }
    /// <summary>Inside the arguments of an aggregate call of its own query level (its FILTER and WITHIN GROUP too): no GROUP BY needs it.</summary>
    public bool InAggregate { get; init; }
    /// <summary>A name the engine gives every table without listing it (rowid, ctid, xmin, ROWID, crdb_internal_mvcc_timestamp): a listed column only when the table has one of that name.</summary>
    public bool System { get; init; }
    /// <summary>
    /// A bare name that a FROM item of the statement also has as its alias or name: where no column is called so, it is the
    /// item's whole row (<c>to_jsonb(t)</c>, <c>count(t)</c>, <c>SELECT t FROM t</c> on PostgreSQL, CockroachDB and DuckDB, Oracle's
    /// <c>VALUE(p)</c>).
    /// </summary>
    public bool MayBeRow { get; init; }
    /// <summary>A double-quoted name on SQLite: where no column is called so, it is a text (<c>WHERE name = "bob"</c>).</summary>
    public bool MayBeText { get; init; }
}

/// <summary>Whether a clause may name an output column by its select-list alias (<see cref="StatementStructure.AliasesIn"/>).</summary>
public enum SelectAliasUse
{
    /// <summary>Never: the name is a column of a FROM item.</summary>
    None,
    /// <summary>Only as a whole item of the clause (<c>ORDER BY total</c>, not <c>ORDER BY total + 1</c>).</summary>
    WholeItem,
    /// <summary>Anywhere in its expressions, their subqueries included.</summary>
    Anywhere,
}

public sealed partial class StatementStructure
{
    /// <summary>
    /// Which clauses of the dialect may name a select-list alias. Where a FROM item has a column of that name too, most
    /// clauses read the column; for an unresolved name that does not matter. Measured on every engine but ClickHouse
    /// (<c>StructureFileEngineTests</c>, <c>RightRowIntegrationTests</c>), on the newest supported version: Oracle 26ai reads an
    /// alias in GROUP BY and HAVING, 19c does not, so a name is called unknown only when no version reads it. A clause after a
    /// set operation (<see cref="QueryClause.OfSetOperation"/>) names the first operand's output columns only.
    /// </summary>
    public SelectAliasUse AliasesIn(ClauseKind clause) => _dialect switch
    {
        // ClickHouse: an alias is visible in the whole query, whatever clause defines it.
        Dialect.ClickHouse => SelectAliasUse.Anywhere,
        Dialect.Sqlite => clause is ClauseKind.Where or ClauseKind.On or ClauseKind.GroupBy or ClauseKind.Having or ClauseKind.OrderBy ? SelectAliasUse.Anywhere : SelectAliasUse.None,
        // DuckDB: the select list too, for the items after the alias.
        Dialect.DuckDb => clause switch
        {
            ClauseKind.SelectList or ClauseKind.Where or ClauseKind.Having or ClauseKind.Qualify or ClauseKind.Window or ClauseKind.OrderBy or ClauseKind.DistinctOn => SelectAliasUse.Anywhere,
            ClauseKind.GroupBy => SelectAliasUse.WholeItem,
            _ => SelectAliasUse.None,
        },
        Dialect.Oracle => clause is ClauseKind.Having or ClauseKind.OrderBy ? SelectAliasUse.Anywhere : clause == ClauseKind.GroupBy ? SelectAliasUse.WholeItem : SelectAliasUse.None,
        Dialect.MySql => clause is ClauseKind.GroupBy or ClauseKind.Having or ClauseKind.OrderBy ? SelectAliasUse.Anywhere : SelectAliasUse.None,
        // PostgreSQL, CockroachDB.
        _ => clause is ClauseKind.GroupBy or ClauseKind.OrderBy or ClauseKind.DistinctOn ? SelectAliasUse.WholeItem : SelectAliasUse.None,
    };

    /// <summary>
    /// The column references of a clause in text order, read on first use. Left out, because they are no columns: function,
    /// type, collation, window and named-argument names, keywords of the dialect, declared aliases, literals, parameters and
    /// variables, the date part of EXTRACT / TIMESTAMPDIFF / INTERVAL, lambda parameters, struct keys, the column definitions
    /// of JSON_TABLE — and everything inside a nested query, whose clauses have their own. A FROM clause gives the
    /// references in its functions' arguments; its joins' conditions are clauses of their own. Empty for
    /// <see cref="ClauseKind.Other"/> and for an operand the reader does not fully know (<see cref="QueryOperand.Unread"/>).
    /// Where the tokens leave a doubt the word is left out: a consumer may miss a column, not invent one. So the arguments of a
    /// function that takes other things than values (DuckDB's and Oracle's table functions but the known ones, ClickHouse's
    /// table functions, <c>dictGet</c>'s dictionary, SQLite's RAISE) give nothing. What a bare name may be besides a column is
    /// said on it: <see cref="ColumnReference.MayBeRow"/>, <see cref="ColumnReference.MayBeText"/>, <see cref="ColumnReference.System"/>,
    /// and a select alias where <see cref="AliasesIn"/> allows one. A qualifier that names no FROM item is a struct or object
    /// column, <c>excluded</c> in an ON CONFLICT, or <c>NEW</c> / <c>OLD</c> in a trigger or a RETURNING.
    /// </summary>
    public IReadOnlyList<ColumnReference> ReferencesOf(QueryClause clause) => Read(clause).References;

    /// <summary>
    /// Whether an item of <paramref name="clause"/> calls an aggregate at its own level (<c>count(*)</c>, <c>1 + sum(x)</c>;
    /// not one in a subquery, nor one that is a window call) and whether it makes a window call (<c>… OVER …</c>). The
    /// engine's built-in aggregates are known; a user-defined one is not.
    /// </summary>
    public (bool Aggregate, bool Window) CallsOf(QueryClause clause, SelectItem item) => Calls(Read(clause), item.Start, item.End);

    /// <summary>The same for a whole clause (HAVING, ORDER BY).</summary>
    public (bool Aggregate, bool Window) CallsOf(QueryClause clause) => Calls(Read(clause), clause.Start, clause.End);

    static (bool, bool) Calls(Reading read, int start, int end)
    {
        var (lo, hi) = (0, read.Calls.Count);
        while (lo < hi)
        {
            var mid = (lo + hi) >>> 1;
            if (read.Calls[mid].Index < start) lo = mid + 1;
            else hi = mid;
        }
        var (aggregate, window) = (false, false);
        for (; lo < read.Calls.Count && read.Calls[lo].Index < end; lo++)
        {
            if (read.Calls[lo].Window) window = true;
            else aggregate = true;
        }
        return (aggregate, window);
    }

    sealed class Reading
    {
        public readonly List<ColumnReference> References = [];
        /// <summary>The aggregate and window calls, by the index of their name, in text order.</summary>
        public readonly List<(int Index, bool Window)> Calls = [];
        /// <summary>A clause without any: not read yet, or an operand that is not.</summary>
        public static readonly Reading Nothing = new();
    }

    readonly Dictionary<QueryClause, Reading> _readings = [];
    ExpressionReader? _reader;

    Reading Read(QueryClause clause)
    {
        if (_readings.TryGetValue(clause, out var known)) return known;
        if (clause.Operand.Unread >= 0 || clause.Kind == ClauseKind.Other || clause.Start >= clause.End) return Reading.Nothing;
        // One reader for the statement: its brackets' stack is used again by each clause.
        var read = (_reader ??= new ExpressionReader(this)).Read(clause);
        return _readings[clause] = read;
    }

    // ------------------------------------------------------------------------------------------------ words

    /// <summary>
    /// The words SQLite refuses as a bare column name, or reads as a value (measured on 3.53: each keyword selected from a
    /// table with a column of that name, <c>StructureFileEngineTests</c>); its other keywords fall back to names.
    /// </summary>
    internal static readonly HashSet<string> SqliteReserved = Words("""
        ADD ALL ALTER AND AS AUTOINCREMENT BETWEEN CASE CAST CHECK COLLATE COMMIT CONSTRAINT CREATE CURRENT_DATE CURRENT_TIME CURRENT_TIMESTAMP DEFAULT
        DEFERRABLE DELETE DISTINCT DROP ELSE ESCAPE EXCEPT EXISTS FOREIGN FROM GROUP HAVING IN INDEX INSERT INTERSECT INTO IS ISNULL JOIN LIMIT NOT NOTHING
        NOTNULL NULL ON OR ORDER PRIMARY RAISE REFERENCES RETURNING SELECT SET TABLE THEN TO TRANSACTION UNION UNIQUE UPDATE USING VALUES WHEN WHERE
        """);

    /// <summary>Words of DuckDB's quoting list that are column names all the same (measured on 1.5.6).</summary>
    internal static readonly HashSet<string> DuckDbNames = Words("COLUMNS GENERATED MAP STRUCT TRY_CAST");

    /// <summary>Words that stand for a value where the dialect reserves them.</summary>
    static readonly HashSet<string> ReservedValues = Words("""
        NULL TRUE FALSE DEFAULT CURRENT_USER CURRENT_ROLE CURRENT_SCHEMA CURRENT_CATALOG SESSION_USER SYSTEM_USER USER LOCALTIME LOCALTIMESTAMP UTC_DATE
        UTC_TIME UTC_TIMESTAMP SYSDATE ROWNUM LEVEL UID MAXVALUE
        """);

    static readonly HashSet<string> AlwaysValues = Words("NULL TRUE FALSE CURRENT_DATE CURRENT_TIME CURRENT_TIMESTAMP");
    static readonly HashSet<string> DuckDbValues = Words("CURRENT_USER CURRENT_ROLE CURRENT_SCHEMA CURRENT_CATALOG SESSION_USER USER LOCALTIME LOCALTIMESTAMP");
    static readonly HashSet<string> OracleValues = Words("SYSTIMESTAMP LOCALTIMESTAMP SESSIONTIMEZONE DBTIMEZONE CONNECT_BY_ISLEAF CONNECT_BY_ISCYCLE");
    static readonly HashSet<string> ClickHouseValues = Words("INF NAN");

    bool IsValue(string word) =>
        AlwaysValues.Contains(word)
        || (_dialect == Dialect.DuckDb && DuckDbValues.Contains(word))
        || (_dialect == Dialect.Oracle && OracleValues.Contains(word))
        || (_dialect == Dialect.ClickHouse && ClickHouseValues.Contains(word))
        || (ReservedValues.Contains(word) && IsReserved(word));

    static readonly HashSet<string> PgSystem = Words("CTID XMIN XMAX CMIN CMAX TABLEOID");
    static readonly HashSet<string> CockroachSystem = Words("CRDB_INTERNAL_MVCC_TIMESTAMP CRDB_INTERNAL_ORIGIN_ID CRDB_INTERNAL_ORIGIN_TIMESTAMP TABLEOID");
    static readonly HashSet<string> SqliteSystem = Words("ROWID OID _ROWID_");
    static readonly HashSet<string> OracleSystem = Words("""
        ROWID ORA_ROWSCN COLUMN_VALUE OBJECT_VALUE OBJECT_ID VERSIONS_STARTTIME VERSIONS_STARTSCN VERSIONS_ENDTIME VERSIONS_ENDSCN VERSIONS_XID VERSIONS_OPERATION
        """);

    bool IsSystemColumn(string name) => _dialect switch
    {
        Dialect.Pg => PgSystem.Contains(name),
        Dialect.CockroachDb => CockroachSystem.Contains(name),
        Dialect.Sqlite => SqliteSystem.Contains(name),
        Dialect.DuckDb => name.Equals("rowid", StringComparison.OrdinalIgnoreCase),
        Dialect.Oracle => OracleSystem.Contains(name),
        Dialect.MySql => name.Equals("_tidb_rowid", StringComparison.OrdinalIgnoreCase),
        // ClickHouse's virtual columns: _part, _partition_id, _sample_factor, _table …
        Dialect.ClickHouse => name.Length > 1 && name[0] == '_',
        _ => false,
    };

    /// <summary>Words that join an operand to the next one; after them an operand is due.</summary>
    static readonly HashSet<string> Operators = Words("""
        AND OR XOR NOT LIKE ILIKE RLIKE REGEXP GLOB MATCH SIMILAR BETWEEN IN ESCAPE DIV MOD OVERLAPS MEMBER SOUNDS WHEN THEN ELSE FROM FOR PLACING ORDER GROUP
        PARTITION BY SEPARATOR STEP VALUE DEFAULT PASSING GLOBAL
        """);

    /// <summary>Words before an operand that are no name in any dialect, reserved or not.</summary>
    static readonly HashSet<string> Prefixes = Words("NOT DISTINCT CASE WHEN THEN ELSE EXISTS AND OR BY");

    /// <summary>The side TRIM works on.</summary>
    static readonly HashSet<string> TrimSides = Words("BOTH LEADING TRAILING");

    static readonly HashSet<string> LimitWords = Words("FIRST NEXT ROW ROWS ONLY PERCENT TIES ALL");

    /// <summary>Calls whose argument ends in <c>AS type</c>.</summary>
    static readonly HashSet<string> Casts = Words("CAST TRY_CAST SAFE_CAST XMLCAST TREAT XMLSERIALIZE WEIGHT_STRING");

    static readonly HashSet<string> Units = Words("""
        MICROSECOND MILLISECOND NANOSECOND SECOND MINUTE HOUR DAY WEEK MONTH QUARTER YEAR DECADE CENTURY MILLENNIUM SECONDS MINUTES HOURS DAYS WEEKS MONTHS
        QUARTERS YEARS SQL_TSI_MICROSECOND SQL_TSI_SECOND SQL_TSI_MINUTE SQL_TSI_HOUR SQL_TSI_DAY SQL_TSI_WEEK SQL_TSI_MONTH SQL_TSI_QUARTER SQL_TSI_YEAR
        """);

    /// <summary>MySQL / TiDB and ClickHouse calls whose first argument is a date part (elsewhere it is a string).</summary>
    static readonly HashSet<string> MySqlUnitCalls = Words("TIMESTAMPDIFF TIMESTAMPADD GET_FORMAT");
    static readonly HashSet<string> ClickHouseUnitCalls = Words("""
        DATE_ADD DATEADD DATE_SUB DATESUB DATE_DIFF DATEDIFF TIMESTAMP_ADD TIMESTAMPADD TIMESTAMP_SUB TIMESTAMPSUB TIMESTAMP_DIFF TIMESTAMPDIFF
        """);

    /// <summary>What IS [NOT] compares with besides an expression.</summary>
    static readonly HashSet<string> IsWords = Words("NULL TRUE FALSE UNKNOWN JSON NORMALIZED DOCUMENT NAN EMPTY INFINITE PRESENT DANGLING NFC NFD NFKC NFKD");

    /// <summary>DuckDB functions that take <c>x -&gt; …</c>; anywhere else <c>c -&gt; '$.a'</c> reads JSON.</summary>
    internal static readonly HashSet<string> DuckDbLambdas = Words("""
        LIST_TRANSFORM ARRAY_TRANSFORM LIST_APPLY ARRAY_APPLY APPLY LIST_FILTER ARRAY_FILTER FILTER LIST_REDUCE ARRAY_REDUCE REDUCE COLUMNS
        """);

    /// <summary>The table functions whose arguments are values. DuckDB's others take options (<c>read_csv('a.csv', header = true)</c>) and table names, Oracle's tables and column lists.</summary>
    static readonly HashSet<string> DuckDbRowSources = Words("UNNEST GENERATE_SERIES RANGE JSON_EACH JSON_TREE GENERATE_SUBSCRIPTS");
    static readonly HashSet<string> OracleRowSources = Words("TABLE XMLTABLE JSON_TABLE");

    static readonly HashSet<string> NormalForms = Words("NFC NFD NFKC NFKD");

    static readonly HashSet<string> CommonAggregates = Words("COUNT SUM AVG MIN MAX");

    static readonly HashSet<string> PgAggregates = Words("""
        ARRAY_AGG STRING_AGG BOOL_AND BOOL_OR EVERY BIT_AND BIT_OR BIT_XOR JSON_AGG JSONB_AGG JSON_OBJECT_AGG JSONB_OBJECT_AGG JSON_ARRAYAGG JSON_OBJECTAGG XMLAGG
        RANGE_AGG RANGE_INTERSECT_AGG ANY_VALUE CORR COVAR_POP COVAR_SAMP REGR_AVGX REGR_AVGY REGR_COUNT REGR_INTERCEPT REGR_R2 REGR_SLOPE REGR_SXX REGR_SXY
        REGR_SYY STDDEV STDDEV_POP STDDEV_SAMP VARIANCE VAR_POP VAR_SAMP MODE PERCENTILE_CONT PERCENTILE_DISC JSON_AGG_STRICT JSONB_AGG_STRICT
        CONCAT_AGG SQRDIFF XOR_AGG COUNT_ROWS
        """);

    static readonly HashSet<string> MySqlAggregates = Words("""
        GROUP_CONCAT BIT_AND BIT_OR BIT_XOR JSON_ARRAYAGG JSON_OBJECTAGG STD STDDEV STDDEV_POP STDDEV_SAMP VAR_POP VAR_SAMP VARIANCE ANY_VALUE ST_COLLECT
        APPROX_COUNT_DISTINCT APPROX_PERCENTILE
        """);

    static readonly HashSet<string> OracleAggregates = Words("""
        LISTAGG MEDIAN STDDEV STDDEV_POP STDDEV_SAMP VARIANCE VAR_POP VAR_SAMP CORR CORR_S CORR_K COVAR_POP COVAR_SAMP COLLECT XMLAGG JSON_ARRAYAGG JSON_OBJECTAGG
        PERCENTILE_CONT PERCENTILE_DISC STATS_MODE APPROX_COUNT_DISTINCT APPROX_MEDIAN APPROX_PERCENTILE GROUP_ID ANY_VALUE CHECKSUM BIT_AND_AGG BIT_OR_AGG
        BIT_XOR_AGG BOOLEAN_AND_AGG BOOLEAN_OR_AGG REGR_SLOPE REGR_INTERCEPT REGR_COUNT REGR_R2 REGR_AVGX REGR_AVGY REGR_SXX REGR_SYY REGR_SXY WM_CONCAT
        """);

    static readonly HashSet<string> SqliteAggregates = Words("""
        GROUP_CONCAT STRING_AGG TOTAL JSON_GROUP_ARRAY JSON_GROUP_OBJECT JSONB_GROUP_ARRAY JSONB_GROUP_OBJECT MEDIAN PERCENTILE PERCENTILE_CONT PERCENTILE_DISC
        """);

    static readonly HashSet<string> DuckDbAggregates = Words("""
        ANY_VALUE APPROX_COUNT_DISTINCT APPROX_QUANTILE APPROX_TOP_K ARG_MAX ARG_MIN ARGMAX ARGMIN MAX_BY MIN_BY ARRAY_AGG LIST STRING_AGG GROUP_CONCAT LISTAGG BIT_AND
        BIT_OR BIT_XOR BITSTRING_AGG BOOL_AND BOOL_OR COUNTIF COUNT_IF COUNT_STAR COVAR_POP COVAR_SAMP CORR ENTROPY FAVG FIRST LAST ARBITRARY FSUM SUMKAHAN KAHAN_SUM
        GEOMEAN GEOMETRIC_MEAN HISTOGRAM HISTOGRAM_EXACT KURTOSIS KURTOSIS_POP MAD MEAN MEDIAN MODE PRODUCT QUANTILE QUANTILE_CONT QUANTILE_DISC RESERVOIR_QUANTILE
        REGR_AVGX REGR_AVGY REGR_COUNT REGR_INTERCEPT REGR_R2 REGR_SLOPE REGR_SXX REGR_SXY REGR_SYY SEM SKEWNESS STDDEV STDDEV_POP STDDEV_SAMP SUM_NO_OVERFLOW VARIANCE
        VAR_POP VAR_SAMP WEIGHTED_AVG JSON_GROUP_ARRAY JSON_GROUP_OBJECT JSON_GROUP_STRUCTURE PERCENTILE_CONT PERCENTILE_DISC
        """);

    /// <summary>ClickHouse's aggregates without their combinators (<see cref="IsAggregate"/> takes those off).</summary>
    static readonly HashSet<string> ClickHouseAggregates = Words("""
        ANY ANYLAST ANYHEAVY ANY_VALUE FIRST_VALUE LAST_VALUE ARGMIN ARGMAX AVGWEIGHTED CORR CORRSTABLE COVARPOP COVARSAMP COVAR_POP COVAR_SAMP STDDEVPOP STDDEVSAMP
        STDDEV_POP STDDEV_SAMP VARPOP VARSAMP VAR_POP VAR_SAMP GROUPARRAY GROUPUNIQARRAY GROUPARRAYINSERTAT GROUPARRAYMOVINGAVG GROUPARRAYMOVINGSUM GROUPARRAYSAMPLE
        GROUPARRAYSORTED GROUPARRAYLAST GROUPBITAND GROUPBITOR GROUPBITXOR GROUPBITMAP GROUPCONCAT GROUP_CONCAT ARRAY_AGG SUMWITHOVERFLOW SUMMAP MINMAP MAXMAP SUMCOUNT
        SUMKAHAN SKEWSAMP SKEWPOP KURTSAMP KURTPOP UNIQ UNIQEXACT UNIQCOMBINED UNIQCOMBINED64 UNIQHLL12 UNIQTHETA QUANTILE QUANTILES QUANTILEEXACT QUANTILESEXACT
        QUANTILEEXACTLOW QUANTILEEXACTHIGH QUANTILEEXACTWEIGHTED QUANTILETIMING QUANTILETIMINGWEIGHTED QUANTILEDETERMINISTIC QUANTILETDIGEST QUANTILETDIGESTWEIGHTED
        QUANTILEBFLOAT16 QUANTILEDD QUANTILEINTERPOLATEDWEIGHTED MEDIAN TOPK TOPKWEIGHTED SIMPLELINEARREGRESSION ENTROPY DELTASUM DELTASUMTIMESTAMP MAXINTERSECTIONS
        RETENTION WINDOWFUNNEL SEQUENCEMATCH SEQUENCECOUNT HISTOGRAM BOUNDINGRATIO CRAMERSV RANKCORR STUDENTTTEST WELCHTTEST MANNWHITNEYUTEST SPARKBAR
        """);

    static readonly string[] ClickHouseCombinators =
        ["If", "Array", "Map", "Distinct", "OrNull", "OrDefault", "State", "Merge", "MergeState", "ForEach", "Resample", "SimpleState", "ArgMin", "ArgMax"];

    bool IsAggregate(string name)
    {
        if (CommonAggregates.Contains(name)) return true;
        if (_dialect != Dialect.ClickHouse)
            return (_dialect switch
            {
                Dialect.Pg or Dialect.CockroachDb => PgAggregates,
                Dialect.MySql => MySqlAggregates,
                Dialect.Oracle => OracleAggregates,
                Dialect.Sqlite => SqliteAggregates,
                _ => DuckDbAggregates,
            }).Contains(name);
        // countIf, sumArrayIf, uniqState: combinators stack at the end of the name.
        while (true)
        {
            if (ClickHouseAggregates.Contains(name) || CommonAggregates.Contains(name)) return true;
            var cut = ClickHouseCombinators.FirstOrDefault(c => name.Length > c.Length && name.EndsWith(c, StringComparison.OrdinalIgnoreCase));
            if (cut == null) return false;
            name = name[..^cut.Length];
        }
    }

    // ------------------------------------------------------------------------------------------------ reader

    /// <summary>
    /// Reads a clause's expressions token by token with one stack for the open brackets, never a call per nesting level. At
    /// each word it knows whether an operand is due (a name there can be a column) or just ended (a word there is an
    /// operator, an alias or a modifier, whatever the dialect reserves).
    /// </summary>
    sealed class ExpressionReader(StatementStructure s)
    {
        QueryClause _clause = null!;
        Reading _into = null!;


        enum Kind { Plain, Call, Cast, Window, Brace, Bracket }

        /// <param name="First">Its first token.</param>
        /// <param name="Keep">How many lambda parameters stay when it closes.</param>
        /// <param name="Base">How many stay at each of its commas (a list comprehension's names last to its end).</param>
        record struct Frame(Kind Kind, int Close, string? Call, bool Aggregate, int Arg, int First, int Keep, int Base);

        readonly Dialect _dialect = s._dialect;
        readonly List<string> _lambdas = [];
        readonly Stack<Frame> _frames = [];
        int _end;
        /// <summary>The call about to open has a first argument that is no value: where the next one starts (-1: none).</summary>
        int _skipTo = -1;

        Tok T(int i) => s.T(i);
        bool Is(int i, string word) => i < _end && s.Is(i, word);
        bool IsP(int i, string punct) => i < _end && s.IsP(i, punct);
        bool OpStarts(int i, string op) => i < _end && T(i).Kind is PgTokenKind.Operator or PgTokenKind.Punct && T(i).Text.StartsWith(op, StringComparison.Ordinal);
        int Past(int open) => Math.Min(_end, s.CloseOf(open) + 1);
        static bool Same(string a, string b) => a.Equals(b, StringComparison.OrdinalIgnoreCase);

        public Reading Read(QueryClause read)
        {
            (_clause, _into) = (read, new Reading());
            Read();
            return _into;
        }

        void Read()
        {
            switch (_clause.Kind)
            {
                case ClauseKind.Returning when _dialect == Dialect.CockroachDb && _clause.End == _clause.Start + 1 && T(_clause.Start).Is("NOTHING"):
                    return;
                // CockroachDB ORDER BY PRIMARY KEY t, ORDER BY INDEX t@ix.
                case ClauseKind.OrderBy when _dialect == Dialect.CockroachDb && (s.Is(_clause.Start, "PRIMARY") || (s.Is(_clause.Start, "INDEX") && _clause.End > _clause.Start + 1 && T(_clause.Start + 1).IsIdent)):
                    return;
                // UPDATE t … WHERE CURRENT OF c: a cursor.
                case ClauseKind.Where when s.Is(_clause.Start, "CURRENT") && s.Is(_clause.Start + 1, "OF"):
                    return;
                case ClauseKind.SelectList or ClauseKind.Returning:
                    foreach (var item in s.ItemsOf(_clause)) Expressions(item.ExpressionStart, item.ExpressionEnd);
                    return;
                case ClauseKind.ArrayJoin:
                    foreach (var (a, b) in s.Split(_clause.Start, _clause.End))
                        if (b > a && s.ReadItem(a, b) is var part) Expressions(part.ExpressionStart, part.ExpressionEnd);
                    return;
                case ClauseKind.From:
                    if (_dialect == Dialect.ClickHouse) return; // remote(addr, db, table), url(…, CSV), cluster(c, db.t): names of everything but columns
                    foreach (var item in _clause.Operand.Items)
                        if (item.Kind == ScopeItemKind.Function
                            && (_dialect == Dialect.DuckDb ? DuckDbRowSources : _dialect == Dialect.Oracle ? OracleRowSources : null) is var known && (known == null || known.Contains(T(item.NameIndex).Text)) && item.NameIndex >= _clause.Start && item.NameIndex < _clause.End)
                            Expressions(item.Chain[0], Math.Min(_clause.End, s.IsP(item.NameIndex + 1, "(") ? s.CloseOf(item.NameIndex + 1) + 1 : item.NameIndex + 1));
                    return;
                case ClauseKind.Using or ClauseKind.InsertColumns:
                    foreach (var (a, b) in s.Split(_clause.Start, _clause.End))
                        if (b > a && T(a).IsIdent) Add(Chain(a, b), _clause.Kind == ClauseKind.Using ? ColumnRole.Merged : ColumnRole.Target, false);
                    return;
                case ClauseKind.Set:
                    foreach (var (a, b) in s.Split(_clause.Start, _clause.End)) Assignment(a, b);
                    return;
                case ClauseKind.Window:
                    // w AS ( … ), v AS ( … )
                    foreach (var (a, b) in s.Split(_clause.Start, _clause.End))
                        if (a + 2 < b && s.IsP(a + 2, "(")) Expressions(a + 2, b, window: true);
                    return;
                case ClauseKind.MergeWhen:
                    for (var i = _clause.Start; i < _clause.End; i++)
                        if (T(i).Is("AND")) { Expressions(i + 1, _clause.End); return; }
                    return;
                default:
                    Expressions(_clause.Start, _clause.End);
                    return;
            }
        }

        /// <summary><c>a = x</c>, <c>t.a = x</c>, <c>(a, b) = (…)</c>, <c>a[1] = x</c>: the names before '=' are written.</summary>
        void Assignment(int a, int b)
        {
            if (a >= b) return;
            _end = b;
            if (T(a).IsP("("))
            {
                var close = Math.Min(s.CloseOf(a), b);
                foreach (var (x, y) in s.Split(a + 1, close))
                    if (y > x && T(x).IsIdent) Add(Chain(x, y), ColumnRole.Target, false);
                Expressions(close + 1, b, after: true);
                return;
            }
            if (T(a).IsIdent)
            {
                var chain = Chain(a, b);
                var next = chain[^1] + 1;
                if (next >= b || OpStarts(next, "=") || OpStarts(next, ":=") || T(next).IsP("["))
                {
                    Add(chain, ColumnRole.Target, false);
                    Expressions(next, b, after: true);
                    return;
                }
            }
            Expressions(a, b);
        }

        /// <summary>The dotted name at <paramref name="i"/>: its identifiers' indices.</summary>
        int[] Chain(int i, int end)
        {
            var parts = 1;
            while (i + 2 * parts < end && T(i + 2 * parts - 1).IsP(".") && T(i + 2 * parts).IsIdent) parts++;
            var chain = new int[parts];
            for (var k = 0; k < parts; k++) chain[k] = i + 2 * k;
            return chain;
        }

        void Add(int[] chain, ColumnRole role, bool aggregate, bool star = false) =>
            _into.References.Add(new ColumnReference(chain, role, _clause)
            {
                MayBeRow = !star && chain.Length == 1 && role == ColumnRole.Read && s.NamesItem(T(chain[0])),
                MayBeText = _dialect == Dialect.Sqlite && chain.Length == 1 && T(chain[0]) is { Kind: PgTokenKind.QuotedIdent, Text: ['"', ..] },
                Star = star, InAggregate = aggregate, System = !star && T(chain[^1]).Kind == PgTokenKind.Word && s.IsSystemColumn(T(chain[^1]).Text),
            });

        /// <summary>The expressions of [start, end); <paramref name="after"/>: an operand stands before it; <paramref name="window"/>: its first bracket holds a window's definition.</summary>
        void Expressions(int start, int end, bool after = false, bool window = false)
        {
            _end = end;
            _frames.Clear();
            _lambdas.Clear();
            _skipTo = -1;
            var top = new Frame(Kind.Plain, end, null, false, 0, start, 0, 0);
            // What the next '(' is: set by the name or keyword before it.
            (Kind Kind, string? Call, bool Aggregate)? pending = window ? (Kind.Window, null, false) : null;
            var closedAggregate = false; // the bracket that closed last held an aggregate's arguments
            for (var i = start; i < end;)
            {
                Tier2Cancellation.Check(i - start);
                if (_frames.Count > 0 && i >= top.Close)
                {
                    var closed = top.Close;
                    closedAggregate = top.Aggregate;
                    if (_lambdas.Count > top.Keep) _lambdas.RemoveRange(top.Keep, _lambdas.Count - top.Keep);
                    top = _frames.Pop();
                    after = true;
                    if (i == closed) i++;
                    continue;
                }
                var t = T(i);
                if (IsOpen(t))
                {
                    var close = Math.Min(s.CloseOf(i), end);
                    if (t.IsP("("))
                    {
                        if (s.QueryAt(i + 1, end)) { i = close + 1; after = true; pending = null; continue; } // a nested query has its own clauses
                        if (_dialect == Dialect.Oracle && IsP(i + 1, "+") && IsP(i + 2, ")")) { i += 3; continue; } // c (+)
                        if (!after && pending == null && Arrow(close + 1, top))
                        {
                            // (x, y) -> …
                            for (var k = i + 1; k < close; k++)
                                if (T(k).IsIdent) _lambdas.Add(s.NameOf(T(k)));
                            i = close + 2;
                            continue;
                        }
                    }
                    var keep = _lambdas.Count;
                    if (t.IsP("[") && !after && _dialect == Dialect.DuckDb) Comprehension(i + 1, close);
                    // quantile(0.5)(x): the second list is the aggregate's too.
                    var (kind, call, aggregate) = pending ?? (t.IsP("{") ? Kind.Brace : t.IsP("[") ? Kind.Bracket : Kind.Plain, null, after && closedAggregate && t.IsP("("));
                    pending = null;
                    _frames.Push(top);
                    top = new Frame(kind, close, call, top.Aggregate || aggregate, 0, i + 1, keep, _lambdas.Count);
                    (after, i) = _skipTo > i ? (true, _skipTo) : (false, i + 1);
                    _skipTo = -1;
                    continue;
                }
                pending = null;
                if (t.IsP(","))
                {
                    if (_lambdas.Count > top.Base) _lambdas.RemoveRange(top.Base, _lambdas.Count - top.Base);
                    top.Arg++;
                    after = false;
                    i++;
                    // MySQL CONVERT(x, type), CockroachDB ANNOTATE_TYPE(x, type), PostgreSQL xmlroot(x, version …, standalone yes).
                    if (top is { Arg: 1, Call: { } call } && ((_dialect == Dialect.MySql && Same(call, "CONVERT")) || (_dialect == Dialect.CockroachDb && Same(call, "ANNOTATE_TYPE")) || Same(call, "XMLROOT")))
                    {
                        i = top.Close;
                        after = true;
                    }
                    continue;
                }
                if (!t.IsIdent)
                {
                    i = Other(i, end, ref after);
                    continue;
                }
                // `id=:p`: the operator run took the parameter's colon (PostgreSQL's lexer).
                if (i > start && _dialect != Dialect.ClickHouse && T(i - 1) is { Kind: PgTokenKind.Operator } glued && glued.Text.Length > 1 && glued.Text[^1] == ':' && glued.Text[^2] != ':' && glued.End == t.Offset)
                {
                    after = true;
                    i++;
                    continue;
                }
                // MySQL INSERT … VALUES (…) AS n (x) ON DUPLICATE KEY UPDATE a = n.x: the new row's names.
                if (!after && _clause.Kind == ClauseKind.Set && _clause.Operand.RowAlias is { } row && row.Contains(s.NameOf(t)))
                {
                    i = Chain(i, end)[^1] + 1;
                    after = true;
                    continue;
                }
                if (after)
                {
                    // A quoted name after an operand is an alias.
                    i = t.Kind == PgTokenKind.Word ? Modifier(i, end, top, closedAggregate, ref after, ref pending) : i + 1;
                    continue;
                }
                if (top.Kind == Kind.Window && i == top.First && !(Is(i, "PARTITION") || Is(i, "ORDER") || Is(i, "ROWS") || Is(i, "RANGE") || Is(i, "GROUPS")))
                {
                    after = true; // ( base … ): the window it is built on
                    i++;
                    continue;
                }
                if (t.Kind == PgTokenKind.Word && Keyword(i, end, top, ref after) is var skipped and > 0) { i = skipped; continue; }
                i = Name(i, end, top, ref after, ref pending);
            }
        }

        /// <summary>A literal, a parameter or an operator.</summary>
        int Other(int i, int end, ref bool after)
        {
            var t = T(i);
            if (t.Kind is not (PgTokenKind.Operator or PgTokenKind.Punct)) { after = true; return i + 1; }
            switch (t.Text)
            {
                case "::":
                    after = true;
                    return AfterType(i + 1, end);
                case ".":
                    // (row).field, f(x).field: a field of what is before it.
                    after = true;
                    return i + 1 < end && T(i + 1).IsIdent ? Chain(i + 1, end)[^1] + 1 : i + 1;
                case ".*" or ")" or "]" or "}":
                    after = true;
                    return i + 1;
                case "*":
                    after = !after; // count(*), or a product
                    return i + 1;
                default:
                    after = t.IsDbLink;
                    return i + 1;
            }
        }

        /// <summary>A name where an operand is due: a call, a lambda's parameter, or a column reference.</summary>
        int Name(int i, int end, Frame top, ref bool after, ref (Kind, string?, bool)? pending)
        {
            var chain = Chain(i, end);
            var next = chain[^1] + 1;
            var first = T(i);
            // x -> …, at the start of an argument.
            if (chain.Length == 1 && _frames.Count > 0 && (i == top.First || T(i - 1).IsP(",")) && Arrow(next, top))
            {
                _lambdas.Add(s.NameOf(first));
                return next + 1;
            }
            if (next < _end && T(next).IsDbLink)
            {
                // Oracle fn@link( … ), seq.NEXTVAL@link: another database's.
                after = !IsP(next + 1, "(");
                if (!after) pending = (Kind.Call, null, false);
                return next + 1;
            }
            if (IsP(next, "(") && !(_dialect == Dialect.Oracle && IsP(next + 1, "+")))
            {
                // RAISE(ABORT, …) in a trigger.
                if (_dialect == Dialect.Sqlite && first.Is("RAISE")) { after = true; return Past(next); }
                pending = Call(chain, next, end);
                // dictGet(db.dictionary, 'attribute', key), joinGet(t, …); Oracle's XMLELEMENT("tag", …).
                var name = T(chain[^1]).Text;
                if (_dialect == Dialect.ClickHouse && (name.StartsWith("dict", StringComparison.OrdinalIgnoreCase) || name.StartsWith("joinGet", StringComparison.OrdinalIgnoreCase))
                    || Same(name, "XMLELEMENT") && !Is(next + 1, "NAME") && !Is(next + 1, "ENTITYESCAPING") && !Is(next + 1, "NOENTITYESCAPING"))
                    _skipTo = next + 1 < _end && T(next + 1).IsIdent ? Chain(next + 1, end)[^1] + 1 : -1;
                return next;
            }
            if (IsP(next, ".*") || (IsP(next, ".") && IsP(next + 1, "*")))
            {
                if (!Lambda(first)) Add(chain, ColumnRole.Read, top.Aggregate, star: true);
                after = true;
                return next + (IsP(next, ".*") ? 1 : 2);
            }
            if (chain.Length == 1 && first.Kind == PgTokenKind.Word)
            {
                if (s.IsValue(first.Text)) { after = true; return next; }
                if (s.IsReserved(first.Text) && !(_dialect == Dialect.Oracle && first.Is("ROWID"))) return next;
            }
            // seq.NEXTVAL: a sequence's value.
            var sequence = _dialect == Dialect.Oracle && chain.Length > 1 && (T(chain[^1]).Is("NEXTVAL") || T(chain[^1]).Is("CURRVAL"));
            if (!sequence && !Lambda(first)) Add(chain, ColumnRole.Read, top.Aggregate);
            after = true;
            return next;
        }

        bool Lambda(Tok name) => _lambdas.Count > 0 && _lambdas.Contains(s.NameOf(name), s._rules.Names);

        /// <summary>'->' at <paramref name="at"/> is a lambda's arrow: always in ClickHouse; in DuckDB unless it reads JSON (<c>c -> '$.a'</c>).</summary>
        bool Arrow(int at, Frame top) =>
            _dialect is Dialect.ClickHouse or Dialect.DuckDb && _frames.Count > 0 && OpStarts(at, "->") && !OpStarts(at, "->>")
            && (_dialect == Dialect.ClickHouse || (top.Call != null && DuckDbLambdas.Contains(top.Call)) || !(at + 1 < _end && T(at + 1).Kind is PgTokenKind.String or PgTokenKind.Number));

        /// <summary>DuckDB <c>[x + 1 FOR x, i IN list IF …]</c>: x and i are the comprehension's own.</summary>
        void Comprehension(int start, int close)
        {
            for (var i = start; i < close; i++)
            {
                if (IsOpen(T(i))) { i = Math.Min(s.CloseOf(i), close); continue; }
                if (!T(i).Is("FOR")) continue;
                for (i++; i < close && !T(i).Is("IN"); i++)
                    if (T(i).IsIdent) _lambdas.Add(s.NameOf(T(i)));
                return;
            }
        }

        /// <summary>The call whose '(' is at <paramref name="open"/>: what its bracket is, noted when it is an aggregate or a window call.</summary>
        (Kind, string?, bool) Call(int[] chain, int open, int end)
        {
            var name = T(chain[^1]).Text;
            var bare = chain.Length == 1 || (_dialect is Dialect.Pg or Dialect.CockroachDb && T(chain[0]).Is("pg_catalog"));
            var close = Math.Min(s.CloseOf(open), end);
            // After the arguments: a second list (quantile(0.5)(x)), FILTER, WITHIN GROUP, KEEP, IGNORE NULLS, then OVER.
            var k = close + 1;
            while (k < end)
            {
                if (T(k).IsP("(") && _dialect == Dialect.ClickHouse) k = s.CloseOf(k) + 1;
                else if ((T(k).Is("FILTER") || T(k).Is("KEEP")) && IsP(k + 1, "(")) k = s.CloseOf(k + 1) + 1;
                else if (T(k).Is("WITHIN") && Is(k + 1, "GROUP") && IsP(k + 2, "(")) k = s.CloseOf(k + 2) + 1;
                else if ((T(k).Is("IGNORE") || T(k).Is("RESPECT")) && Is(k + 1, "NULLS")) k += 2;
                else if (T(k).Is("FROM") && (Is(k + 1, "FIRST") || Is(k + 1, "LAST"))) k += 2; // NTH_VALUE … FROM LAST
                else break;
            }
            var window = k < end && T(k).Is("OVER");
            var aggregate = !window && bare && s.IsAggregate(name);
            // SQLite: min(a, b) and max(a, b) are scalar.
            if (aggregate && _dialect == Dialect.Sqlite && (Same(name, "MIN") || Same(name, "MAX")))
                for (var i = open + 1; i < close && aggregate; i++)
                {
                    if (IsOpen(T(i))) i = Math.Min(s.CloseOf(i), close);
                    else if (T(i).IsP(",")) aggregate = false;
                }
            if (aggregate || window) _into.Calls.Add((chain[^1], window));
            return (bare && Casts.Contains(name) ? Kind.Cast : Kind.Call, bare ? name : null, aggregate);
        }

        /// <summary>A word where an operand is due that is no name: the index after what it covers, or -1 when it may be a name.</summary>
        int Keyword(int i, int end, Frame top, ref bool after)
        {
            var t = T(i);
            var next = i + 1 < end ? T(i + 1) : default;
            if (next.IsP(".")) return -1; // a qualifier, whatever the word
            if (top.Kind == Kind.Window)
            {
                // ( [base] PARTITION BY … ORDER BY … ROWS … )
                if (t.Is("PARTITION") || t.Is("ORDER")) return next.Is("BY") ? i + 2 : -1;
                if (i == top.First) return top.Close; // ROWS / RANGE / GROUPS: the frame
            }
            // DATE '…', app.money '…', _utf8'…', WHEN 'a': no column stands right before a string here.
            if (next.Kind == PgTokenKind.String) return i + 1;
            if ((t.Is("TIMESTAMP") || t.Is("TIME")) && (next.Is("WITH") || next.Is("WITHOUT"))) return Math.Min(end, Is(i + 2, "LOCAL") ? i + 5 : i + 4);
            if (t.Is("INTERVAL") && s.StartsOperand(i + 1, end)) return i + 1;
            if (t.Is("GROUPING") && next.Is("SETS")) return i + 2;
            if ((t.Is("ARRAY") && next.IsP("[")) || (t.Is("MAP") && next.IsP("{"))) return i + 1;
            if (_clause.Kind == ClauseKind.Limit && _frames.Count == 0 && LimitWords.Contains(t.Text)) return i + 1;
            if (_dialect == Dialect.DuckDb && t.Is("LAMBDA"))
            {
                // lambda x, y: …  (`x:y` reads as one parameter token)
                var k = i + 1;
                for (; k < end && (T(k).IsIdent || T(k).IsP(",")); k++)
                    if (T(k).IsIdent) _lambdas.Add(s.NameOf(T(k)));
                after = k < end && T(k).Kind == PgTokenKind.Param;
                return Math.Min(end, k + 1);
            }
            // name => value, name := value; a struct's key.
            if (top.Kind == Kind.Call && _dialect != Dialect.MySql && (OpStarts(i + 1, "=>") || OpStarts(i + 1, ":="))) return i + 2;
            if (top.Kind == Kind.Brace && next.IsP(":")) return i + 2;
            if (top.Kind == Kind.Brace && next.Kind == PgTokenKind.Param && next.Text[0] == ':') { after = true; return i + 2; }
            if (top.Call is { } call)
            {
                if (top.Arg == 1 && NormalForms.Contains(t.Text) && Same(call, "NORMALIZE") && i + 1 == top.Close) { after = true; return i + 1; }
                if (t.Is("KEY") && call.StartsWith("JSON", StringComparison.OrdinalIgnoreCase) && s.StartsOperand(i + 1, end)) return i + 1;
                if (i == top.First && FirstWord(i, end, top, call, next, ref after) is var first and > 0) return first;
            }
            if (t.Is("ANY") && next.IsP("(") && _dialect == Dialect.ClickHouse) return -1; // an aggregate there
            if (Prefixes.Contains(t.Text) || ((t.Is("ANY") || t.Is("SOME") || t.Is("ALL")) && (next.IsP("(") || s.IsReserved(t.Text)))) return i + 1;
            if (_dialect == Dialect.Oracle && t.Is("CONNECT_BY_ROOT")) return i + 1;
            if (t.Is("IN")) return Operand(i, end, ref after); // GLOBAL NOT IN t
            return t.Is("OF") && s.IsReserved(t.Text) ? i + 1 : -1; // MEMBER OF (…)
        }

        /// <summary>The first word of a call's arguments that is part of the call's own syntax, or -1.</summary>
        int FirstWord(int i, int end, Frame top, string call, Tok next, ref bool after)
        {
            var t = T(i);
            if (Same(call, "EXTRACT") && next.Is("FROM")) return i + 2;
            if (next.IsP(",") && (_dialect == Dialect.MySql ? MySqlUnitCalls.Contains(call) : _dialect == Dialect.ClickHouse && ClickHouseUnitCalls.Contains(call))
                && (Units.Contains(t.Text) || Same(call, "GET_FORMAT")))
            {
                after = true;
                return i + 1;
            }
            if (TrimSides.Contains(t.Text) && Same(call, "TRIM") && !next.IsP(",") && !next.IsP(")")) return next.Is("FROM") ? i + 2 : i + 1;
            if (call.StartsWith("XML", StringComparison.OrdinalIgnoreCase) && s.StartsOperand(i + 1, end))
            {
                if (t.Is("NAME")) { after = true; return i + 2; } // XMLELEMENT(NAME tag, …)
                if (t.Is("CONTENT") || t.Is("DOCUMENT")) return i + 1;
            }
            if (call == Keep)
            {
                // KEEP (DENSE_RANK FIRST ORDER BY c)
                for (var k = i; k < top.Close; k++) if (T(k).Is("BY")) return k + 1;
                return top.Close;
            }
            return -1;
        }

        /// <summary>The <see cref="Frame.Call"/> of KEEP ( … ) and AGAINST ( … ), which are no functions.</summary>
        const string Keep = "KEEP", Against = "AGAINST";

        /// <summary>A word right after an operand: an operator, or a modifier that names no column. Returns the index after what it covers.</summary>
        int Modifier(int i, int end, Frame top, bool closedAggregate, ref bool after, ref (Kind, string?, bool)? pending)
        {
            var t = T(i);
            if (t.Is("AS"))
            {
                if (top.Kind == Kind.Cast) return top.Close; // the type
                // VALUES (…) AS n (x, y): the row's alias and its columns' new names.
                if (_clause.Kind == ClauseKind.Values && _frames.Count == 0) return i + 2 < end && T(i + 2).IsP("(") ? Past(i + 2) : Math.Min(end, i + 2);
                return Math.Min(end, i + 1 < end && (T(i + 1).IsIdent || T(i + 1).Kind == PgTokenKind.String) ? i + 2 : i + 1); // an alias declared here
            }
            if (t.Is("IS")) return AfterIs(i + 1, end, ref after);
            if (t.Is("NOT"))
            {
                // x NOT NULL (SQLite); x NOT LIKE y.
                if (Is(i + 1, "NULL")) return i + 2;
                after = false;
                return i + 1 < end && T(i + 1).Kind == PgTokenKind.Word && Operators.Contains(T(i + 1).Text) ? Operand(i + 1, end, ref after) : i + 1;
            }
            if (t.Is("OVER"))
            {
                if (IsP(i + 1, "(")) { pending = (Kind.Window, null, false); return i + 1; }
                return Math.Min(end, i + 2); // OVER w
            }
            // The aggregate's own: what they name needs no GROUP BY either.
            if (t.Is("FILTER") && IsP(i + 1, "(")) { pending = (Kind.Plain, null, closedAggregate); return i + 1; }
            if (t.Is("WITHIN") && Is(i + 1, "GROUP") && IsP(i + 2, "(")) { pending = (Kind.Plain, null, closedAggregate); return i + 2; }
            if (t.Is("KEEP") && IsP(i + 1, "(")) { pending = (Kind.Call, Keep, closedAggregate); return i + 1; }
            if (t.Is("AGAINST") && IsP(i + 1, "(")) { pending = (Kind.Call, Against, false); return i + 1; }
            if (t.Is("COLLATE")) return i + 1 < end && T(i + 1).IsIdent ? Chain(i + 1, end)[^1] + 1 : Math.Min(end, i + 2);
            if (t.Is("AT"))
            {
                if (!(Is(i + 1, "TIME") && Is(i + 2, "ZONE"))) return Math.Min(end, i + 2); // AT LOCAL
                after = false;
                return i + 3;
            }
            if (top.Kind == Kind.Window && (t.Is("ROWS") || t.Is("RANGE") || t.Is("GROUPS"))) return top.Close;
            if (t.Is("TO") || t.Is("WITH") || t.Is("WITHOUT")) return i + 1 < end && T(i + 1).Kind == PgTokenKind.Word ? i + 2 : i + 1; // DAY TO SECOND, WITH ROLLUP / TOTALS / FILL
            if (_frames.Count > 0)
            {
                if (top.Call == Against || t.Is("USING") || t.Is("COLUMNS")) return top.Close; // IN BOOLEAN MODE; CONVERT(x USING utf8mb4); JSON_TABLE's definitions
                if (t.Is("RETURNING")) return AfterType(i + 1, end);
                if (t.Is("ON")) return Math.Min(end, i + 2); // NULL ON ERROR
            }
            if (t.Is("OPERATOR") && IsP(i + 1, "(")) { after = false; return Past(i + 1); }
            if (t.Is("USING")) { after = false; return i + 1; }
            // ClickHouse * APPLY(sum), COLUMNS('x') APPLY f: a function's name.
            if (t.Is("APPLY") && _dialect == Dialect.ClickHouse) return IsP(i + 1, "(") ? Past(i + 1) : Math.Min(end, i + 2);
            if (Operators.Contains(t.Text)) return Operand(i, end, ref after);
            return i + 1; // END, ASC, NULLS FIRST, a unit, an alias …
        }

        /// <summary>After the operator word at <paramref name="i"/>: the next operand, past what belongs to the operator.</summary>
        int Operand(int i, int end, ref bool after)
        {
            after = false;
            // SQLite and ClickHouse: x IN t, x IN s.t, x IN f( … ) read a table there.
            if (Is(i, "IN") && _dialect is Dialect.Sqlite or Dialect.ClickHouse && i + 1 < end && T(i + 1).IsIdent)
            {
                after = true;
                var past = Chain(i + 1, end)[^1] + 1;
                return IsP(past, "(") ? Past(past) : past;
            }
            // XMLEXISTS(… PASSING BY REF x), BY VALUE.
            if (Is(i, "PASSING") && Is(i + 1, "BY")) return Math.Min(end, i + 3);
            return Is(i + 1, "BY") ? i + 2 : i + 1;
        }

        /// <summary>After IS [NOT]: the predicate's own words, or an expression (SQLite's <c>a IS b</c>, <c>IS DISTINCT FROM b</c>).</summary>
        int AfterIs(int i, int end, ref bool after)
        {
            if (Is(i, "NOT")) i++;
            if (Is(i, "DISTINCT") && Is(i + 1, "FROM")) { after = false; return i + 2; }
            if (Is(i, "OF"))
            {
                while (i < end && !T(i).IsP("(")) i++;
                return i < end ? Past(i) : end;
            }
            if (i >= end || T(i).Kind != PgTokenKind.Word || !IsWords.Contains(T(i).Text) || (_dialect == Dialect.Sqlite && !s.IsValue(T(i).Text))) { after = false; return i; }
            if (T(i).Is("JSON")) while (Is(i + 1, "VALUE") || Is(i + 1, "ARRAY") || Is(i + 1, "OBJECT") || Is(i + 1, "SCALAR")) i++;
            return i + 1;
        }

        static readonly HashSet<string> TypeWords = Words("PRECISION VARYING UNSIGNED SIGNED ZEROFILL ARRAY");

        /// <summary>After the type name at <paramref name="i"/> (<c>x::numeric(10, 2)[]</c>, <c>x::timestamp with time zone</c>).</summary>
        int AfterType(int i, int end)
        {
            if (i >= end || !T(i).IsIdent) return i;
            var interval = T(i).Is("INTERVAL");
            i = Chain(i, end)[^1] + 1;
            while (i < end)
            {
                var t = T(i);
                if (t.IsP("(") || t.IsP("[")) i = Past(i);
                else if (t.Kind == PgTokenKind.Word && (TypeWords.Contains(t.Text) || (interval && (Units.Contains(t.Text) || t.Is("TO"))))) i++;
                else if ((t.Is("WITH") || t.Is("WITHOUT")) && (Is(i + 1, "TIME") || Is(i + 1, "LOCAL"))) i = Math.Min(end, Is(i + 1, "LOCAL") ? i + 4 : i + 3);
                else break;
            }
            return i;
        }
    }
}
