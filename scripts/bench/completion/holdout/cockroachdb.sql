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

SELECT r.city FROM rides r AS OF SYSTEM TIME '-10s' WHERE r.fare > 5 ORDER BY r.started_at DESC LIMIT 5

SELECT r.city FROM rides@primary r WHERE r.city = 'x'

SELECT r.city FROM rides@{FORCE_INDEX=primary} AS r JOIN riders u ON u.id = r.rider_id WHERE u.city = 'x'

SELECT r.city FROM rides r INNER LOOKUP JOIN riders u ON u.id = r.rider_id

SELECT r.city FROM rides r LEFT HASH JOIN riders u ON u.id = r.rider_id

SELECT r.city FROM rides r INNER MERGE JOIN riders u ON u.id = r.rider_id

SELECT DISTINCT ON (city) city, fare FROM rides ORDER BY city, fare DESC NULLS LAST

SELECT v.ext->'color' AS c, v.ext->>'a' AS a FROM vehicles v WHERE v.ext @> '{}' AND v.kind ILIKE 'b%'

SELECT city FROM rides EXCEPT ALL SELECT city FROM riders INTERSECT ALL SELECT city FROM vehicles

SELECT city, COUNT(*) FROM rides GROUP BY city HAVING COUNT(*) > 1 ORDER BY city ASC NULLS FIRST

SELECT id FROM rides WHERE ended_at IS NULL FOR UPDATE SKIP LOCKED

SELECT ARRAY[id] AS a, fare::FLOAT8 AS f, fare::STRING AS s, city:::STRING AS t FROM rides WHERE fare::INT8 > 1

UPDATE rides SET fare = 1 WHERE city = 'x' ORDER BY started_at LIMIT 5 RETURNING id

UPDATE rides r SET fare = u.num FROM ride_locations u WHERE u.ride_id = r.id RETURNING NOTHING

DELETE FROM rides WHERE city = 'x' ORDER BY started_at DESC LIMIT 10 RETURNING id

UPSERT INTO promo_codes (code, description) SELECT code, description FROM promo_codes WHERE valid_until IS NULL RETURNING code

UPSERT INTO promo_codes (code) VALUES ('a')

INSERT INTO rider_promo_codes SELECT rider_id, 'x', 1 FROM rides WHERE city = 'x' ON CONFLICT (rider_id, promo_code) DO UPDATE SET usage_count = excluded.usage_count + 1

WITH a AS (UPDATE rides SET fare = 2 WHERE id IS NOT NULL RETURNING id) SELECT id FROM a

SELECT * FROM [SHOW TABLES] AS t WHERE t.schema_name = 'public'

SELECT * FROM crdb_internal.ranges r WHERE r.range_id = 1

EXPLAIN ANALYZE SELECT city FROM rides WHERE fare > 1

CREATE VIEW v9 AS SELECT city FROM rides WHERE fare > 1

SELECT a.rider_name FROM active_rides a WHERE a.started_at > now() - INTERVAL '1 hour' AND a.city NOT IN ('x', 'y')

INSERT INTO promo_codes (code) SELECT p.code FROM promo_codes p ON CONFLICT (code) DO NOTHING

UPSERT INTO promo_codes SELECT p.code, p.description FROM promo_codes p RETURNING code
