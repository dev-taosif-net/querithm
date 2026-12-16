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

SELECT status, total_amount, FROM orders WHERE id = 1

SELECT status, COUNT(*), FROM orders GROUP BY status, HAVING COUNT(*) > 1

SELECT status, COUNT(*) FROM orders GROUP BY status, ORDER BY status

SELECT o.status AS s, o.id AS i, FROM orders o ORDER BY s

SELECT status FROM orders WHERE id > 1 USING SAMPLE 10 PERCENT

SELECT status FROM orders USING SAMPLE reservoir(50 ROWS) REPEATABLE (100)

SELECT o.status FROM orders o JOIN customers c ON c.id = o.customer_id USING SAMPLE 5 ROWS

SELECT status FROM orders TABLESAMPLE 10% WHERE id > 1

FROM orders SELECT status, COUNT(*) WHERE id > 1 GROUP BY ALL ORDER BY ALL

FROM orders o LEFT JOIN customers c ON c.id = o.customer_id WHERE c.status = 'x' SELECT o.id LIMIT 5

SELECT t.symbol, q.price FROM stock_trades t ASOF JOIN stock_ticks q ON q.symbol = t.symbol AND q.ts <= t.traded_at

SELECT t.symbol, q.price FROM stock_trades t ASOF LEFT JOIN stock_ticks q USING (symbol, ts) WHERE q.price IS NULL

SELECT t.symbol FROM stock_trades t SEMI JOIN stock_ticks q ON q.symbol = t.symbol ANTI JOIN orders o ON o.id = t.quantity

SELECT t.symbol FROM stock_trades t POSITIONAL JOIN stock_ticks q WHERE t.quantity > 1

SELECT * EXCLUDE (ts) REPLACE (price * 2 AS price) RENAME (volume AS v) FROM stock_ticks WHERE price > 1

SELECT COLUMNS('a.*')::VARCHAR FROM stock_ticks

SELECT symbol, price, row_number() OVER (PARTITION BY symbol ORDER BY ts DESC) AS rn FROM stock_ticks QUALIFY rn = 1 ORDER BY symbol

SELECT symbol, avg(price) OVER w AS a FROM stock_ticks WHERE price > 0 WINDOW w AS (PARTITION BY symbol ORDER BY ts RANGE BETWEEN INTERVAL 1 DAY PRECEDING AND CURRENT ROW) QUALIFY a > 5

SELECT symbol FROM stock_ticks UNION BY NAME SELECT symbol FROM stock_trades UNION ALL BY NAME SELECT symbol FROM stock_ticks

SELECT symbol FROM stock_ticks INTERSECT ALL SELECT symbol FROM stock_trades EXCEPT ALL SELECT sku FROM products

SELECT symbol FROM stock_ticks UNION ALL FROM stock_trades SELECT symbol

SELECT symbol FROM stock_ticks UNION FROM stock_trades SELECT symbol

SELECT [x * 2 for x in [1, 2, 3] if x > 1] AS l, {'a': 1, 'b': symbol} AS s, MAP {'k': 1} AS m FROM stock_ticks

SELECT list_transform([1, 2], lambda x : x + 1) AS l, price // 2 AS q, price ** 2 AS p FROM stock_ticks

SELECT symbol SIMILAR TO 'a.*' AS s, symbol ILIKE 'a%' AS i, symbol GLOB 'a*' AS g, price IS DISTINCT FROM 5 AS d FROM stock_ticks

SELECT DISTINCT ON (symbol) symbol, price FROM stock_ticks ORDER BY symbol, ts DESC NULLS LAST

SELECT ts AT TIME ZONE 'UTC' AS u, ts::DATE AS d, date_trunc('day', ts) AS g FROM stock_ticks GROUP BY ALL HAVING count(*) > 1

SELECT arg_max(price, ts) FILTER (price > 1) AS m, quantile_cont(price, 0.5) AS q FROM stock_ticks GROUP BY symbol

SELECT u.x FROM (SELECT unnest([1, 2]) AS x) u CROSS JOIN LATERAL (SELECT u.x + 1 AS y) v WHERE v.y = 2

SELECT * FROM (VALUES (1, 'a'), (2, 'b')) t (id, name) WHERE t.id > 1 ORDER BY t.name LIMIT 10%

SELECT * FROM read_parquet('a.parquet', hive_partitioning = true) p WHERE p.id = 1

PIVOT stock_trades ON side USING sum(quantity) AS q GROUP BY symbol ORDER BY symbol

UNPIVOT dim_date ON year, quarter INTO NAME part VALUE v

SELECT * FROM stock_trades PIVOT (sum(quantity) FOR side IN ('buy', 'sell') GROUP BY symbol) ORDER BY symbol

INSERT INTO orders BY NAME SELECT 1 AS id, 'x' AS status

INSERT INTO tags SELECT id, name FROM brands WHERE id > 1 ON CONFLICT DO NOTHING

INSERT OR REPLACE INTO tags SELECT id, name FROM brands

UPDATE orders SET status = c.status FROM customers c WHERE c.id = orders.customer_id RETURNING orders.id

DELETE FROM orders USING customers c WHERE c.id = orders.customer_id AND c.status = 'x'

CREATE TABLE t9 AS SELECT symbol, price FROM stock_ticks WHERE price > 1 ORDER BY ts LIMIT 5

CREATE OR REPLACE MACRO m9(a, b) AS TABLE SELECT symbol FROM stock_ticks WHERE price > a

COPY (SELECT symbol FROM stock_ticks WHERE price > 1) TO 'x.parquet' (FORMAT parquet)

SUMMARIZE SELECT symbol, price FROM stock_ticks WHERE price > 1

WITH a AS (FROM stock_ticks WHERE price > 1) SELECT symbol FROM a GROUP BY symbol ORDER BY symbol DESC

SELECT f.net_amount, d.year FROM mart.fct_sales f JOIN mart.dim_date d USING (date_key) WHERE d.year BETWEEN 2024 AND 2026 AND d.weekday NOT IN ('Sat') ORDER BY f.net_amount

INSERT INTO tags SELECT b.id, b.name FROM brands b ON CONFLICT (id) DO UPDATE SET name = excluded.name

INSERT INTO tags BY NAME SELECT b.id, b.name FROM brands b ON CONFLICT DO NOTHING

SELECT o.status, o.id, FROM orders o LEFT JOIN customers c ON c.id = o.customer_id GROUP BY ALL

WITH a AS (SELECT status, id, FROM orders) SELECT a.status FROM a

SELECT o.status FROM orders o GROUP BY o.status, QUALIFY row_number() OVER (ORDER BY o.status) = 1
