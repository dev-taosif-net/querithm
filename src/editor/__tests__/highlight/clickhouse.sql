-- T1 corpus, ClickHouse: every Monarch rule of clickhouseLanguage() fires at least once (highlightGolden.test.ts checks it).
SELECT toUInt64(42) AS n, count() AS c, toDateTime64(now(), 3) AS t, 'it''s \'esc\'', "dq \"esc\" ""x""", `bt``x\`y`,
       0x1F, 0b101, 1_000.5e3, .5, [1, 2], (3, 4), a -> b, x::UInt8, a || b, a == b, a != b, a <> b, a <= b, a >= b, a % 2;
SELECT a ILIKE 'x', b GLOBAL IN (1), c IS NOT NULL, NOT TRUE, FALSE, NULL, inf, nan, {id:UInt64}, {d : DateTime64(3, 'UTC')} FROM t # hash comment
#! shebang-style comment
-- dash comment
/* outer /* nested */ still a comment * / */ SELECT 1;
SELECT $$a $ heredoc with $x$ inside$$, $tag$tagged $other$ text$tag$, my_col, Array(String) FROM db.tbl FINAL SAMPLE 0.1;
INSERT INTO t SETTINGS max_threads = 1 VALUES (1, 'a'), (2, 'b');
