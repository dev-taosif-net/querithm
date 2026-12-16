SELECT DISTINCT ON (customer_id) * FROM orders ORDER BY customer_id, placed_at DESC

SELECT DISTINCT ON (customer_id) id AS oid, status FROM orders ORDER BY customer_id, placed_at DESC NULLS LAST

SELECT DISTINCT ON (o.customer_id, o.status) o.id AS oid FROM orders o

SELECT COUNT(*) FILTER (WHERE status = 'open' AND id > 1) AS open_count, COUNT(*) FILTER (WHERE status = 'x') OVER (PARTITION BY customer_id) AS w FROM orders

SELECT percentile_cont(0.5) WITHIN GROUP (ORDER BY total_amount) AS med FROM orders GROUP BY status

SELECT percentile_cont(0.5) WITHIN GROUP (ORDER BY total_amount DESC) FILTER (WHERE id > 1) AS med FROM orders

SELECT array_agg(status ORDER BY id DESC NULLS LAST) AS a, string_agg(DISTINCT status, ',' ORDER BY status) AS s FROM orders

SELECT total_amount::double precision AS t, id::text AS i, placed_at::timestamp with time zone AS p FROM orders WHERE id::text LIKE '1%' AND placed_at::date = current_date

SELECT AVG(total_amount)::numeric(10, 2) AS a FROM orders

SELECT placed_at AT TIME ZONE 'UTC' AS u FROM orders WHERE placed_at AT TIME ZONE 'UTC' > now() - INTERVAL '1 day' AND id > 1

SELECT * FROM orders WHERE placed_at >= now() - INTERVAL '7 days' ORDER BY placed_at DESC LIMIT 10 OFFSET 5

SELECT * FROM orders WHERE id = 1 FOR UPDATE SKIP LOCKED

SELECT * FROM orders o JOIN customers c ON c.id = o.customer_id WHERE o.id = 1 FOR UPDATE OF o NOWAIT

SELECT * FROM orders ORDER BY id LIMIT 1 FOR NO KEY UPDATE

SELECT * FROM orders ORDER BY id OFFSET 5 ROWS FETCH FIRST 5 ROWS ONLY

SELECT * FROM orders ORDER BY id FETCH FIRST 5 ROWS WITH TIES

SELECT c.id, l.id FROM customers c LEFT JOIN LATERAL (SELECT o.id FROM orders o WHERE o.customer_id = c.id ORDER BY o.id DESC LIMIT 1) l ON TRUE WHERE l.id IS NOT NULL

SELECT c.id FROM customers c CROSS JOIN LATERAL (SELECT 1) x

SELECT g.day FROM generate_series('2026-01-01'::date, now(), INTERVAL '1 day') AS g(day) LEFT JOIN orders o ON o.placed_at::date = g.day

SELECT t.a, t.n FROM unnest(ARRAY['a', 'b']) WITH ORDINALITY AS t(a, n) WHERE t.n > 1

SELECT x.id FROM json_to_recordset('[]') AS x(id int, name text) WHERE x.id = 1

SELECT payload ->> 'a' AS a, payload -> 'b' ->> 'c' AS c FROM order_events WHERE payload @> '{}' AND payload ->> 'a' IS NOT NULL

SELECT jsonb_build_object('id', id, 'status', status) AS j FROM orders WHERE id = ANY (ARRAY[1, 2]) AND status = ANY ('{a}')

SELECT id FROM orders WHERE (id, status) IN (SELECT id, status FROM orders) AND ROW(id, status) = (1, 'a')

SELECT name FROM products WHERE name ILIKE 'a%' OR name NOT ILIKE 'b%' OR name SIMILAR TO 'a%' OR name ~* 'x' ORDER BY name COLLATE "C" DESC

SELECT name COLLATE "C" AS n FROM products

SELECT id FROM orders WHERE placed_at BETWEEN SYMMETRIC now() AND now() - INTERVAL '1 day' AND id IS DISTINCT FROM 5

SELECT id FROM orders WHERE id BETWEEN SYMMETRIC customer_id AND 5

SELECT status, SUM(total_amount) FROM orders GROUP BY ROLLUP (status) ORDER BY status NULLS FIRST

SELECT status, customer_id, GROUPING(status) FROM orders GROUP BY GROUPING SETS ((status), (customer_id), ()) HAVING COUNT(*) > 1

SELECT SUM(total_amount) OVER w AS s FROM orders WHERE id > 1 WINDOW w AS (PARTITION BY status ORDER BY id) ORDER BY id LIMIT 1

SELECT AVG(total_amount) OVER (ORDER BY placed_at RANGE BETWEEN INTERVAL '7 days' PRECEDING AND CURRENT ROW EXCLUDE CURRENT ROW) AS a FROM orders

SELECT AVG(total_amount) OVER (ORDER BY placed_at GROUPS BETWEEN 1 PRECEDING AND 1 FOLLOWING) AS a FROM orders

WITH RECURSIVE tree AS (SELECT id, parent_id, 1 AS depth FROM departments WHERE parent_id IS NULL UNION ALL SELECT d.id, d.parent_id, t.depth + 1 FROM departments d JOIN tree t ON t.id = d.parent_id) SELECT * FROM tree ORDER BY depth

WITH moved AS (DELETE FROM orders WHERE id = 1 RETURNING *) INSERT INTO orders SELECT * FROM moved

WITH x AS MATERIALIZED (SELECT id FROM orders), y AS NOT MATERIALIZED (SELECT id FROM customers) SELECT * FROM x JOIN y USING (id) WHERE x.id > 1

INSERT INTO tags (id, name) VALUES (1, 'a') ON CONFLICT (id) DO UPDATE SET name = EXCLUDED.name WHERE tags.name IS DISTINCT FROM EXCLUDED.name RETURNING id, name AS n

INSERT INTO tags (id, name) VALUES (1, 'a') ON CONFLICT ON CONSTRAINT tags_pkey DO NOTHING

INSERT INTO tags (id, name) SELECT id, name FROM brands WHERE id > 1 ON CONFLICT DO NOTHING RETURNING *

INSERT INTO tags (id, name) OVERRIDING SYSTEM VALUE VALUES (1, 'a')

UPDATE orders AS o SET status = c.status FROM customers c WHERE c.id = o.customer_id AND o.id = 1 RETURNING o.id, o.status

UPDATE orders SET (status, notes) = (SELECT status, email FROM customers WHERE id = 1) WHERE id = 1

DELETE FROM orders o USING customers c WHERE c.id = o.customer_id AND c.status = 'x' RETURNING o.id

MERGE INTO tags t USING brands b ON t.id = b.id WHEN MATCHED AND b.name IS NULL THEN DELETE WHEN MATCHED THEN UPDATE SET name = b.name WHEN NOT MATCHED THEN INSERT (id, name) VALUES (b.id, b.name)

MERGE INTO tags t USING brands b ON t.id = b.id WHEN MATCHED THEN DO NOTHING WHEN NOT MATCHED THEN DO NOTHING

CREATE TABLE t3 (id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, total numeric(10, 2) GENERATED ALWAYS AS (a * b) STORED, kind text NOT NULL CHECK (kind IN ('a', 'b')), created timestamptz DEFAULT now() NOT NULL, EXCLUDE USING gist (a WITH =)) PARTITION BY RANGE (created)

CREATE TABLE p1 PARTITION OF orders FOR VALUES FROM ('2026-01-01') TO ('2027-01-01')

CREATE INDEX CONCURRENTLY IF NOT EXISTS ix5 ON orders USING btree (status DESC NULLS LAST, lower(status)) INCLUDE (id) WHERE status = 'x' AND id > 1

CREATE INDEX ix6 ON orders (status DESC) WHERE status IS NOT NULL

CREATE TABLE copy1 AS SELECT * FROM orders WHERE id > 1 WITH NO DATA

CREATE MATERIALIZED VIEW mv AS SELECT status, COUNT(*) AS n FROM orders GROUP BY status WITH DATA

ALTER TABLE orders ADD COLUMN note text NOT NULL DEFAULT 'x', DROP COLUMN status, ALTER COLUMN notes TYPE varchar(20) USING notes::varchar(20), ALTER COLUMN notes SET NOT NULL

ALTER TABLE orders ADD CONSTRAINT ck CHECK (status IS NOT NULL) NOT VALID

GRANT SELECT, INSERT, UPDATE ON orders TO reader

GRANT INSERT ON ALL TABLES IN SCHEMA public TO reader

CREATE TRIGGER tr BEFORE INSERT OR UPDATE ON orders FOR EACH ROW WHEN (NEW.id IS NOT NULL AND OLD.status = 'x') EXECUTE FUNCTION f()

CREATE TRIGGER tr AFTER INSERT ON orders FOR EACH ROW EXECUTE FUNCTION f()

CREATE POLICY pol ON orders FOR SELECT USING (customer_id = 1 AND status = 'x')

EXPLAIN (ANALYZE, BUFFERS) SELECT * FROM orders WHERE id = 1

EXPLAIN ANALYZE SELECT * FROM orders WHERE id = 1

COPY orders (id, status) TO STDOUT WITH (FORMAT csv, HEADER true)

COPY (SELECT id FROM orders WHERE id > 1) TO STDOUT

SET LOCAL statement_timeout = '5s'

BEGIN TRANSACTION ISOLATION LEVEL SERIALIZABLE

SELECT EXTRACT(YEAR FROM placed_at) AS y, date_trunc('month', placed_at) AS m, SUBSTRING(status FROM 1 FOR 3) AS s, TRIM(BOTH ' ' FROM status) AS t FROM orders WHERE EXTRACT(YEAR FROM placed_at) = 2026 AND SUBSTRING(status FROM 1 FOR customer_id) = 'abc'

SELECT POSITION('a' IN status) AS p FROM orders WHERE POSITION('a' IN status) > 0 AND id = 1

SELECT id = 1 AND status = 'x' AS flag, status IS NOT NULL AS has, NOT is_default AS nd FROM customer_addresses

SELECT id FROM orders WHERE status IS NOT NULL AND NOT (id = 1 OR id = 2) AND EXISTS (SELECT 1 FROM customers WHERE id = 1)

(SELECT id FROM orders ORDER BY id LIMIT 1) UNION ALL (SELECT id FROM customers ORDER BY id LIMIT 1) ORDER BY id

SELECT id FROM orders INTERSECT ALL SELECT id FROM customers EXCEPT SELECT id FROM tags

VALUES (1, 'a'), (2, 'b') ORDER BY 1

SELECT id FROM orders UNION ALL VALUES (1)

SELECT v.a FROM (VALUES (1, 'x'), (2, 'y')) AS v(a, b) WHERE v.a > 1

SELECT id FROM ONLY orders AS o WHERE o.id = 1

SELECT id FROM orders TABLESAMPLE SYSTEM (10) WHERE id > 1

SELECT o.id FROM orders o NATURAL JOIN customers c

SELECT o.id FROM orders o FULL OUTER JOIN customers c USING (id) WHERE o.id IS NULL

CREATE FUNCTION f1(a int) RETURNS int AS $$
DECLARE
  v int := 0;
  r record;
  cur CURSOR FOR SELECT id FROM orders WHERE id > 1;
BEGIN
  SELECT COUNT(*) INTO v FROM orders WHERE id = a;
  SELECT id INTO STRICT v FROM orders WHERE id = a;
  IF v > 0 AND a IS NOT NULL THEN
    UPDATE orders SET status = 'x' WHERE id = a;
  ELSIF v = 0 THEN
    RAISE NOTICE 'x %', v;
  ELSE
    RETURN 0;
  END IF;
  FOR r IN SELECT id FROM orders WHERE id > 1 ORDER BY id LOOP
    PERFORM f(r.id);
    EXIT WHEN r.id > 5;
  END LOOP;
  FOR i IN 1..10 LOOP
    v := v + i;
  END LOOP;
  WHILE v < 10 LOOP
    v := v + 1;
  END LOOP;
  CASE v WHEN 1 THEN v := 2; ELSE v := 3; END CASE;
  IF NOT FOUND THEN
    INSERT INTO tags (name) VALUES ('x') ON CONFLICT DO NOTHING;
  END IF;
  RETURN v;
EXCEPTION
  WHEN OTHERS THEN
    RETURN -1;
END;
$$ LANGUAGE plpgsql

CREATE FUNCTION f2() RETURNS SETOF orders AS $$
BEGIN
  RETURN QUERY SELECT * FROM orders WHERE id = 1;
  IF EXISTS (SELECT 1 FROM orders WHERE id = 1) THEN
    DELETE FROM orders WHERE id = 1;
  END IF;
END
$$ LANGUAGE plpgsql

DO $$
BEGIN
  INSERT INTO tags (name)
  SELECT name FROM brands
  WHERE id > 1;
  EXECUTE format('x %I', 'a') USING 1;
END
$$

SELECT id FROM orders o WHERE o.status = 'a'
GROUP BY o.id
HAVING COUNT(*) > 1
ORDER BY o.id
LIMIT 5
OFFSET 5

SELECT count(*), status FROM orders WHERE id > 1
AND status IS NOT NULL
GROUP BY status
UNION ALL
SELECT 1, 'x'

REFRESH MATERIALIZED VIEW CONCURRENTLY mv

SELECT interval '1 day' AS d, date '2026-01-01' AS e, timestamp '2026-01-01' AS f FROM orders

SELECT x AS "end", y AS "user" FROM orders WHERE "end" = 1 AND "user" = 2 ORDER BY "end" DESC

SELECT DISTINCT ON (o.customer_id) o.customer_id, o.placed_at FROM orders o ORDER BY o.customer_id, o.placed_at DESC

SELECT ARRAY[o.id, o.customer_id] AS ids, ARRAY(SELECT i.line_no FROM order_items i WHERE i.order_id = o.id) AS lines FROM orders o WHERE o.id = ANY (ARRAY[1, 2])

SELECT o.status FROM orders o WHERE o.customer_id = ANY (SELECT id FROM customers WHERE is_vip) AND o.status NOT SIMILAR TO 'a%'

SELECT o.status FROM orders o WHERE o.status ILIKE 'x%' ESCAPE '!' OR o.status ~ '^a' AND o.total_amount IS NOT DISTINCT FROM 4

SELECT o.placed_at AT TIME ZONE 'UTC' AS utc, o.placed_at::date AS d FROM orders o WHERE o.placed_at::date = CURRENT_DATE GROUP BY o.placed_at

SELECT o.placed_at::timestamp with time zone AS z, o.total_amount::double precision AS f FROM orders o

SELECT o.total_amount::numeric(10, 2) AS n FROM orders o WHERE o.id::text LIKE '1%' AND o.id::bigint > 5 ORDER BY o.id::text DESC NULLS LAST

SELECT e.payload -> 'a' ->> 'b' AS v FROM order_events e WHERE e.payload @> '{"a":1}' AND e.payload ? 'k' ORDER BY e.created_at USING >

SELECT e.kind FROM order_events e WHERE e.payload IS JSON OBJECT AND e.kind IS NOT NULL

SELECT status, COUNT(*) FILTER (WHERE tax_amount > 1) AS n, SUM(total_amount) FILTER (WHERE status = 'x') OVER (PARTITION BY status) AS s FROM orders GROUP BY status

SELECT status FROM orders GROUP BY GROUPING SETS ((status), ()) HAVING COUNT(*) > 1 WINDOW w AS (ORDER BY status) ORDER BY status

SELECT status FROM orders GROUP BY DISTINCT ROLLUP (status, customer_id) ORDER BY status LIMIT ALL

SELECT status, rank() OVER w FROM orders WINDOW w AS (PARTITION BY status ORDER BY id DESC NULLS FIRST) LIMIT 5

SELECT id FROM orders WHERE id = 1 FOR UPDATE OF orders NOWAIT

SELECT id FROM orders ORDER BY id LIMIT 5 OFFSET 2 FOR SHARE SKIP LOCKED

SELECT id FROM orders ORDER BY id FETCH FIRST 5 ROWS WITH TIES

SELECT id FROM orders OFFSET 5 ROWS FETCH NEXT 1 ROW ONLY

SELECT id FROM orders TABLESAMPLE BERNOULLI (10) REPEATABLE (1) WHERE status = 'x'

SELECT a.id FROM orders a CROSS JOIN LATERAL (SELECT i.line_no FROM order_items i WHERE i.order_id = a.id LIMIT 1) l WHERE l.line_no = 1

SELECT a.id FROM orders a JOIN LATERAL (SELECT 1 AS one) x ON TRUE NATURAL JOIN customers

SELECT g.n FROM generate_series(1, 10) WITH ORDINALITY AS g (n, pos) WHERE g.n > 5

SELECT x.a FROM ROWS FROM (generate_series(1, 2), generate_series(1, 3)) AS x (a, b) ORDER BY x.a

SELECT id FROM orders EXCEPT ALL SELECT id FROM customers

SELECT id FROM orders INTERSECT DISTINCT SELECT id FROM customers

SELECT id FROM orders UNION DISTINCT SELECT id FROM customers UNION ALL VALUES (1), (2)

SELECT id FROM orders UNION ALL TABLE tags

SELECT INTERVAL '1 day' * 2 AS d, TIMESTAMP '2026-01-01' AS t, DATE '2026-01-01' + 1 AS e FROM orders

SELECT (o.updated_at - o.created_at) DAY TO SECOND AS span FROM orders o

SELECT o.status COLLATE "C" AS s FROM orders o ORDER BY o.status COLLATE "C" ASC, o.id DESC

SELECT (o.created_at, o.updated_at) OVERLAPS (o.placed_at, o.placed_at) AS ov FROM orders o

SELECT o.status IS NULL AS a, o.total_amount BETWEEN SYMMETRIC 5 AND 1 AS b, o.status IN ('x') AS c FROM orders o

SELECT percentile_cont(0.5) WITHIN GROUP (ORDER BY total_amount DESC) AS med, string_agg(status, ',' ORDER BY id) AS l FROM orders

UPDATE orders o SET status = c.status FROM customers c WHERE c.id = o.customer_id RETURNING o.id, o.status

UPDATE ONLY orders SET (status, tax_amount) = (SELECT 'x', 1) WHERE id = 1

UPDATE orders SET status = DEFAULT, updated_at = now() WHERE id = 1 AND status <> 'x' RETURNING *

WITH moved AS (DELETE FROM orders WHERE status = 'x' RETURNING id, status) INSERT INTO order_events (order_id, kind) SELECT id, status FROM moved ON CONFLICT (id) DO UPDATE SET kind = excluded.kind WHERE order_events.kind <> 'y' RETURNING id

WITH RECURSIVE t (id, depth) AS (SELECT id, 1 FROM departments UNION ALL SELECT d.id, t.depth + 1 FROM departments d JOIN t ON t.id = d.parent_id) SEARCH DEPTH FIRST BY id SET ord SELECT id FROM t ORDER BY ord

WITH a AS MATERIALIZED (SELECT id FROM orders) SELECT id FROM a WHERE id > 1 ORDER BY id DESC LIMIT 1

INSERT INTO tags (name) SELECT name FROM brands WHERE name IS NOT NULL ON CONFLICT DO NOTHING

INSERT INTO settings AS s (key, value) VALUES ('a', '1') ON CONFLICT (key) DO UPDATE SET value = excluded.value

MERGE INTO tags t USING brands b ON b.id = t.id WHEN MATCHED AND t.name IS DISTINCT FROM b.name THEN UPDATE SET name = b.name WHEN NOT MATCHED THEN INSERT (name) VALUES (b.name)

SELECT status INTO TEMP TABLE st FROM orders WHERE id = 1

EXPLAIN (ANALYZE, BUFFERS) SELECT status FROM orders WHERE id = 1 ORDER BY status

CREATE MATERIALIZED VIEW mv AS SELECT status, COUNT(*) AS n FROM orders GROUP BY status WITH NO DATA

COPY (SELECT id FROM orders WHERE status = 'x') TO STDOUT WITH (FORMAT csv)

PREPARE q (int) AS SELECT id FROM orders WHERE id = $1 ORDER BY id

DECLARE c CURSOR WITH HOLD FOR SELECT id FROM orders WHERE id > 1 FOR UPDATE

DO $$ DECLARE r record; BEGIN FOR r IN SELECT id, status FROM orders WHERE id > 1 LOOP UPDATE orders SET status = 'x' WHERE id = r.id; END LOOP; END $$

CREATE FUNCTION f1(a int) RETURNS int LANGUAGE plpgsql AS $$ BEGIN IF EXISTS (SELECT 1 FROM orders WHERE id = a) THEN RETURN 1; ELSIF a = 2 THEN RETURN 2; END IF; RETURN QUERY SELECT id FROM orders WHERE id = a; SELECT status INTO STRICT a FROM orders WHERE id = 1; END $$

SELECT a."AccountId" AS k, a."DisplayName" FROM legacy."CustomerAccount" a WHERE a."IsClosed" IS NOT TRUE ORDER BY a."AccountId"

SELECT m.name, m.channel FROM marketing.campaigns m WHERE m.budget_amount NOTNULL AND m.starts_on ISNULL

INSERT INTO tags (id, name) SELECT b.id, b.name FROM brands b ON CONFLICT (id) DO UPDATE SET name = excluded.name

INSERT INTO tags (id, name) SELECT id, name FROM brands ON CONFLICT ON CONSTRAINT tags_pkey DO NOTHING RETURNING id

INSERT INTO tags (id, name) SELECT b.id, b.name FROM brands b JOIN roles r ON r.id = b.id ON CONFLICT DO NOTHING

INSERT INTO tags (id, name) SELECT b.id, b.name FROM brands b JOIN roles r USING (id) ON CONFLICT DO NOTHING

INSERT INTO tags (id, name) SELECT b.id, MAX(b.name) FROM brands b GROUP BY b.id ON CONFLICT DO NOTHING

WITH a AS (SELECT id FROM brands) INSERT INTO tags (id) SELECT a.id FROM a RETURNING id

SELECT o.id FROM orders o LEFT JOIN customers c ON c.id = o.customer_id WHERE c.id IS NULL FOR NO KEY UPDATE OF o
