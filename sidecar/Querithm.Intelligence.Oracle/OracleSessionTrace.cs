using Querithm.Contract.Providers;

namespace Querithm.Intelligence.Oracle;

/// <summary>
/// What an Oracle run leaves on its connection (<see cref="IDbProvider.LeavesOnSession"/>), on tokens: settings (ALTER SESSION, a role),
/// what PL/SQL keeps in packages, and rows in temporary tables. Oracle's driver has no reset, so a connection with something
/// left on it is closed instead of going to anybody else: "nothing" is said only of statements known to leave nothing. What
/// no text shows is not seen: a function called without parentheses or inside a view, and a trigger.
/// </summary>
public static class OracleSessionTrace
{
    static HashSet<string> Set(string words) => new(words.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries), StringComparer.OrdinalIgnoreCase);

    /// <summary>End with the transaction, or are the server's.</summary>
    static readonly HashSet<string> Nothing = Set("COMMIT ROLLBACK SAVEPOINT LOCK");

    /// <summary>
    /// Words a parenthesis may follow in a query without a call of somebody's function: SQL's own words, types, and built-in
    /// functions. One that is missing here costs a connection, never a statement in the wrong place.
    /// </summary>
    static readonly HashSet<string> OwnCalls = Set("""
        ANY SOME AND OR NOT IN EXISTS ALL AS ON USING BY FROM WHERE HAVING SELECT DISTINCT UNIQUE CASE WHEN THEN ELSE END LIKE LIKEC LIKE2 LIKE4 BETWEEN
        UNION INTERSECT MINUS EXCEPT OVER KEEP GROUP ROLLUP CUBE SETS GROUPING PARTITION SUBPARTITION SAMPLE BLOCK SEED PIVOT UNPIVOT FOR XML MODEL MEASURES
        DIMENSION RULES LATERAL TABLE THE CURSOR MULTISET CAST COLUMNS PATH NESTED VALUES SET RETURNING WITH JOIN APPLY FETCH OFFSET LIMIT PRIOR CONNECT START
        VARCHAR VARCHAR2 NVARCHAR2 CHAR NCHAR NUMBER NUMERIC DECIMAL DEC FLOAT RAW TIMESTAMP INTERVAL DAY SECOND YEAR INTEGER VECTOR
        ABS ACOS ADD_MONTHS APPROX_COUNT_DISTINCT ASCII ASCIISTR ASIN ATAN ATAN2 AVG BFILENAME BIN_TO_NUM BITAND BIT_AND_AGG BIT_OR_AGG BIT_XOR_AGG CARDINALITY
        CEIL CHARTOROWID CHR COALESCE COLLECT COMPOSE CONCAT CONVERT CORR COS COSH COUNT COVAR_POP COVAR_SAMP CUME_DIST DBTIMEZONE DECODE DECOMPOSE DENSE_RANK
        DUMP EMPTY_BLOB EMPTY_CLOB EXP EXTRACT EXTRACTVALUE FIRST_VALUE FLOOR FROM_TZ GREATEST GROUPING_ID GROUP_ID HEXTORAW INITCAP INSTR INSTRB INSTRC
        JSON_ARRAY JSON_ARRAYAGG JSON_EQUAL JSON_EXISTS JSON_MERGEPATCH JSON_OBJECT JSON_OBJECTAGG JSON_QUERY JSON_SCALAR JSON_SERIALIZE JSON_TABLE JSON_TRANSFORM
        JSON_VALUE LAG LAST_DAY LAST_VALUE LEAD LEAST LENGTH LENGTHB LENGTHC LISTAGG LN LNNVL LOG LOWER LPAD LTRIM MAX MEDIAN MIN MOD MONTHS_BETWEEN NANVL NEW_TIME
        NEXT_DAY NLSSORT NLS_CHARSET_DECL_LEN NLS_CHARSET_ID NLS_CHARSET_NAME NLS_INITCAP NLS_LOWER NLS_UPPER NTH_VALUE NTILE NULLIF NUMTODSINTERVAL NUMTOYMINTERVAL
        NVL NVL2 ORA_HASH PERCENTILE_CONT PERCENTILE_DISC PERCENT_RANK POWER RANK RATIO_TO_REPORT RAWTOHEX RAWTONHEX REGEXP_COUNT REGEXP_INSTR REGEXP_LIKE
        REGEXP_REPLACE REGEXP_SUBSTR REGR_AVGX REGR_AVGY REGR_COUNT REGR_INTERCEPT REGR_R2 REGR_SLOPE REMAINDER REPLACE ROUND ROWIDTOCHAR ROW_NUMBER RPAD RTRIM
        SCN_TO_TIMESTAMP SIGN SIN SINH SOUNDEX SQRT STANDARD_HASH STATS_MODE STDDEV STDDEV_POP STDDEV_SAMP SUBSTR SUBSTRB SUBSTRC SUM SYS_CONNECT_BY_PATH SYS_CONTEXT
        SYS_EXTRACT_UTC SYS_GUID SYS_TYPEID SYS_XMLAGG SYS_XMLGEN TAN TANH TIMESTAMP_TO_SCN TO_BINARY_DOUBLE TO_BINARY_FLOAT TO_BLOB TO_CHAR TO_CLOB TO_DATE
        TO_DSINTERVAL TO_LOB TO_MULTI_BYTE TO_NCHAR TO_NCLOB TO_NUMBER TO_SINGLE_BYTE TO_TIMESTAMP TO_TIMESTAMP_TZ TO_YMINTERVAL TRANSLATE TREAT TRIM TRUNC TZ_OFFSET
        UNISTR UPPER USERENV VALIDATE_CONVERSION VARIANCE VAR_POP VAR_SAMP VSIZE WIDTH_BUCKET XMLAGG XMLATTRIBUTES XMLCAST XMLCONCAT XMLELEMENT XMLEXISTS XMLFOREST
        XMLPARSE XMLQUERY XMLROOT XMLSERIALIZE XMLTABLE
        """);

    public static SessionTrace Read(string text, IReadOnlySet<string> ddlVerbs) =>
        OracleSplitter.Split(text).Exists(st => Kept(st, ddlVerbs)) ? SessionTrace.Kept : SessionTrace.None;

    static bool Kept(OracleStatement st, IReadOnlySet<string> ddlVerbs)
    {
        if (st.Kind == OracleStatementKind.ClientCommand) return false; // never sent
        var code = st.Code.SkipWhile(t => t.IsP("(")).ToList();
        if (code.Count == 0) return false;
        bool Second(string word) => code.Count > 1 && code[1].Is(word);
        var verb = OracleLanguageService.Verb(code);
        if (verb == "CREATE") return Second("PRIVATE"); // a private temporary table; a unit's own statements run when it is called
        if (st.Kind == OracleStatementKind.PlSql) return true;
        if (Nothing.Contains(verb)) return false;
        if (verb == "SET") return !(Second("TRANSACTION") || Second("CONSTRAINT") || Second("CONSTRAINTS"));
        if (verb == "ALTER") return Second("SESSION");
        if (ddlVerbs.Contains(verb)) return false;
        // Rows of a temporary table stay with the session (ON COMMIT PRESERVE ROWS); the text does not show which table is one.
        return verb is not ("SELECT" or "UPDATE" or "DELETE" or "EXPLAIN") || CallsSomebodys(code);
    }

    /// <summary>A name before a parenthesis that is none of Oracle's own; <c>t.id(+)</c> is an outer join and <c>WITH x (a, b) AS (</c> names columns.</summary>
    static bool CallsSomebodys(List<OracleToken> code)
    {
        for (var i = 0; i + 1 < code.Count; i++)
        {
            if (!code[i + 1].IsP("(") || code[i].Kind is not (OracleTokenKind.Word or OracleTokenKind.QuotedIdent or OracleTokenKind.DbLink)) continue;
            if (i + 3 < code.Count && code[i + 2].IsP("+") && code[i + 3].IsP(")")) continue;
            if (i > 0 && (code[i - 1].Is("WITH") || code[i - 1].IsP(",")) && NamesColumns(code, i + 2)) continue;
            if (code[i].Kind != OracleTokenKind.Word || (i > 0 && code[i - 1].IsP(".")) || !OwnCalls.Contains(code[i].Text)) return true;
        }
        return false;
    }

    /// <summary><c>a, b) AS (</c> from <paramref name="i"/> on.</summary>
    static bool NamesColumns(List<OracleToken> code, int i)
    {
        while (i < code.Count && (code[i].Kind is OracleTokenKind.Word or OracleTokenKind.QuotedIdent || code[i].IsP(","))) i++;
        return i + 2 < code.Count && code[i].IsP(")") && code[i + 1].Is("AS") && code[i + 2].IsP("(");
    }
}
