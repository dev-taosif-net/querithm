FROM orders SELECT id, status WHERE id = 1 ORDER BY id

FROM orders WHERE id = 1

SELECT * EXCLUDE (id) REPLACE (upper(status) AS status) FROM orders WHERE id = 1

SELECT * EXCLUDE id FROM orders

SELECT * RENAME (id AS oid) FROM orders

SELECT * LIKE 'a%' FROM orders

SELECT COLUMNS('a.*') AS x, COLUMNS(c -> c LIKE 'i%') FROM orders

SELECT DISTINCT ON (customer_id) * FROM orders ORDER BY customer_id

SELECT DISTINCT ON (customer_id) id AS oid FROM orders

SELECT status, SUM(total_amount) AS s FROM orders GROUP BY ALL HAVING s > 1 ORDER BY ALL LIMIT 5

SELECT id, ROW_NUMBER() OVER (PARTITION BY status ORDER BY id) AS rn FROM orders QUALIFY rn = 1 AND id > 1 ORDER BY id

SELECT id FROM orders WHERE id = 1 QUALIFY ROW_NUMBER() OVER (PARTITION BY status ORDER BY id DESC) = 1

SELECT o.id FROM orders o ASOF JOIN customers c ON c.id = o.customer_id AND c.created_at <= o.placed_at WHERE o.id = 1

SELECT o.id FROM orders o ASOF LEFT JOIN customers c USING (id) WHERE o.id = 1

SELECT o.id FROM orders o SEMI JOIN customers c ON c.id = o.customer_id

SELECT o.id FROM orders o ANTI JOIN customers c USING (id) ORDER BY o.id

SELECT o.id FROM orders o POSITIONAL JOIN customers c

SELECT id FROM orders UNION BY NAME SELECT id FROM customers

SELECT id FROM orders UNION ALL BY NAME SELECT id FROM customers

SELECT id FROM orders UNION ALL FROM customers

PIVOT orders ON status USING SUM(total_amount) AS s, COUNT(*) GROUP BY customer_id ORDER BY customer_id LIMIT 5

PIVOT orders ON status IN ('a', 'b') USING SUM(total_amount)

UNPIVOT orders ON id, customer_id INTO NAME k VALUE v

SELECT * FROM orders PIVOT (SUM(total_amount) FOR status IN ('a', 'b') GROUP BY customer_id)

SELECT * FROM orders USING SAMPLE 10 PERCENT (bernoulli)

SELECT id FROM orders TABLESAMPLE 10% WHERE id = 1

SELECT * FROM read_parquet('x.parquet', hive_partitioning = true) AS p WHERE p.id = 1

SELECT * FROM 'x.csv' WHERE id = 1

COPY orders TO 'x.parquet' (FORMAT parquet, COMPRESSION zstd)

COPY (SELECT * FROM orders WHERE id = 1) TO 'x.csv' (HEADER, DELIMITER ',')

CREATE OR REPLACE TABLE t9 AS SELECT * FROM orders WHERE id = 1

CREATE TABLE t10 (id INTEGER PRIMARY KEY DEFAULT nextval('s'), s STRUCT(a INTEGER, b VARCHAR), l INTEGER[], total INTEGER GENERATED ALWAYS AS (a + b) VIRTUAL, CHECK (id > 0 AND id < 5))

INSERT OR REPLACE INTO tags VALUES (1, 'a')

INSERT INTO tags BY NAME SELECT id, name FROM brands

INSERT INTO tags (id, name) VALUES (1, 'a') ON CONFLICT (id) DO UPDATE SET name = EXCLUDED.name RETURNING *

SELECT list_transform([1, 2], x -> x + 1) AS l, [x * 2 FOR x IN [1, 2] IF x > 1] AS m, {'a': 1} AS s FROM orders

SELECT id::DOUBLE AS d, TRY_CAST(status AS INTEGER) AS t FROM orders WHERE status::VARCHAR = 'x' AND id = 1

SELECT COUNT(*) FILTER (WHERE id > 1) OVER (PARTITION BY status) AS n, COUNT(*) FILTER (status = 'a') AS m FROM orders

SELECT QUANTILE_CONT(total_amount, 0.5) AS q, ARG_MAX(status, id) AS a, FIRST(status ORDER BY id) AS f FROM orders

SELECT id FROM orders WHERE status NOT GLOB 'a*' AND status SIMILAR TO 'a.*' AND status NOT SIMILAR TO 'b.*'

ATTACH 'x.db' AS y (READ_ONLY)

SUMMARIZE SELECT * FROM orders

DESCRIBE orders

SET threads = 4

SELECT placed_at + INTERVAL 5 DAY AS d FROM orders WHERE placed_at > now() - INTERVAL '1 day' AND id = 1

SELECT placed_at + INTERVAL (id) DAY AS d FROM orders

SELECT total: id + 1, name: status FROM orders

CREATE MACRO m1(a) AS a + 1

SELECT unnest([1, 2]) AS u, id FROM orders, range(5) AS r(i) WHERE r.i > 1

SELECT LAST_VALUE(status IGNORE NULLS) OVER (ORDER BY id) AS s FROM orders

WITH x AS MATERIALIZED (FROM orders) FROM x SELECT id

SELECT id FROM orders EXCEPT ALL SELECT id FROM customers

MERGE INTO tags t USING brands b ON t.id = b.id WHEN MATCHED THEN UPDATE SET name = b.name WHEN NOT MATCHED BY SOURCE THEN DELETE
