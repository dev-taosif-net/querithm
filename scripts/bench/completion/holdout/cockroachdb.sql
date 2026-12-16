SELECT * FROM orders AS OF SYSTEM TIME '-10s' WHERE id = 1

SELECT * FROM orders@{FORCE_INDEX=ix} WHERE id = 1 ORDER BY id

SELECT * FROM orders AS o AS OF SYSTEM TIME follower_read_timestamp() WHERE o.id = 1

UPSERT INTO tags (id, name) VALUES (1, 'a') RETURNING id

UPSERT INTO tags SELECT id, name FROM brands

CREATE TABLE t4 (id UUID PRIMARY KEY DEFAULT gen_random_uuid(), a STRING NOT NULL, b INT8 AS (c + 1) STORED, INDEX ix (a) STORING (b), FAMILY f (id))

UPDATE orders SET status = 'x' WHERE id = 1 ORDER BY id LIMIT 10 RETURNING id

DELETE FROM orders WHERE id = 1 ORDER BY id LIMIT 10 RETURNING id

SELECT * FROM orders INNER LOOKUP JOIN customers ON customers.id = orders.customer_id

SELECT DISTINCT ON (customer_id) * FROM orders ORDER BY customer_id

INSERT INTO tags (id, name) VALUES (1, 'a') ON CONFLICT (id) DO UPDATE SET name = excluded.name RETURNING id

SHOW TABLES FROM public

EXPLAIN ANALYZE (DEBUG) SELECT * FROM orders WHERE id = 1

BEGIN TRANSACTION AS OF SYSTEM TIME '-1s'

SELECT total_amount::FLOAT8 AS f FROM orders WHERE id = 1 FOR UPDATE SKIP LOCKED

SELECT COUNT(*) FILTER (WHERE id > 1) OVER (PARTITION BY status) AS n FROM orders

SELECT total_amount::double precision AS t FROM orders

SELECT name FROM products WHERE name NOT ILIKE 'x' OR name NOT SIMILAR TO 'y'
