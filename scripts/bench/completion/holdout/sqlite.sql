SELECT id FROM customers WHERE email GLOB 'a*' AND email NOT GLOB 'b*' OR email REGEXP 'c' AND email NOT REGEXP 'd' ORDER BY id

SELECT id FROM customers WHERE email MATCH 'x' AND id = 1

SELECT id FROM customers WHERE email NOT NULL AND phone ISNULL AND id NOTNULL

SELECT id FROM orders WHERE status IS 'x' AND status IS NOT 'y' AND id IS NOT NULL

SELECT name COLLATE NOCASE AS n FROM products WHERE name = 'x' COLLATE NOCASE AND id = 1 ORDER BY name COLLATE NOCASE DESC NULLS LAST LIMIT 5 OFFSET 5

SELECT id FROM orders INDEXED BY ix1 WHERE id = 1

SELECT id FROM orders NOT INDEXED WHERE id = 1

INSERT OR REPLACE INTO tags (id, name) VALUES (1, 'a')

INSERT OR IGNORE INTO tags (id, name) SELECT id, name FROM brands WHERE true ON CONFLICT (id) DO UPDATE SET name = excluded.name WHERE excluded.id > 1

REPLACE INTO tags (id, name) VALUES (1, 'a')

UPDATE OR IGNORE tags SET name = 'x' WHERE id = 1

UPDATE orders SET status = c.status FROM customers c WHERE c.id = orders.customer_id RETURNING id

DELETE FROM orders WHERE id = 1 RETURNING id AS gone

CREATE TABLE t8 (id INTEGER PRIMARY KEY AUTOINCREMENT, name TEXT NOT NULL UNIQUE ON CONFLICT REPLACE, total REAL GENERATED ALWAYS AS (a * b) STORED, FOREIGN KEY (id) REFERENCES orders (id) ON DELETE CASCADE DEFERRABLE INITIALLY DEFERRED) STRICT, WITHOUT ROWID

CREATE INDEX IF NOT EXISTS ix8 ON orders (status COLLATE NOCASE DESC) WHERE status IS NOT NULL AND id > 1

CREATE TRIGGER tr AFTER INSERT ON orders WHEN NEW.id > 1 AND NEW.status IS NOT NULL BEGIN UPDATE tags SET name = 'x' WHERE id = NEW.id; INSERT INTO tags (name) VALUES ('x'); END

CREATE TRIGGER tr2 BEFORE UPDATE OF status ON orders FOR EACH ROW BEGIN SELECT RAISE(ABORT, 'x') WHERE NEW.id < 1; END

CREATE VIRTUAL TABLE ft USING fts5(a, b)

WITH RECURSIVE n(i) AS (SELECT 1 UNION ALL SELECT i + 1 FROM n WHERE i < 10) SELECT i FROM n

WITH n(i) AS (VALUES (1), (2)) SELECT i FROM n WHERE i > 1

SELECT COUNT(*) FILTER (WHERE id > 1) OVER (PARTITION BY status) AS n FROM orders

SELECT value FROM json_each('[1]') WHERE value > 1

SELECT j.value AS v FROM orders o, json_each(o.notes) j WHERE j.value = 'x'

SELECT notes ->> '$.a' AS a FROM orders WHERE notes ->> '$.a' IS NOT NULL

PRAGMA table_info(orders)

EXPLAIN QUERY PLAN SELECT * FROM orders WHERE id = 1

SELECT id, offset, name FROM orders WHERE id = 1

SELECT id FROM orders LEFT JOIN customers USING (id) WHERE id = 1

SELECT id FROM orders NATURAL LEFT JOIN customers

SELECT SUM(total_amount) OVER w AS s FROM orders WINDOW w AS (PARTITION BY status ORDER BY id GROUPS BETWEEN 1 PRECEDING AND CURRENT ROW EXCLUDE TIES)

SELECT id FROM orders UNION VALUES (1)

SELECT IIF(id = 1 AND status = 'x', 1, 0) AS f FROM orders

BEGIN IMMEDIATE TRANSACTION

ATTACH DATABASE 'x' AS y

SELECT id FROM orders WHERE id IN (1, 2) AND status LIKE 'a' ESCAPE '!' AND id = 1

SELECT t.Name FROM Track t CROSS JOIN Album a ON a.AlbumId = t.AlbumId WHERE a.Title = 'x'

SELECT t.Name FROM Track t CROSS JOIN Album a USING (AlbumId) WHERE a.Title = 'x'

SELECT t.Name FROM Track t LEFT JOIN Album a USING (AlbumId) ORDER BY t.Name COLLATE NOCASE DESC NULLS LAST LIMIT 5 OFFSET 2

SELECT Name FROM Track INDEXED BY ix1 WHERE AlbumId = 1

SELECT Name FROM Track WHERE GenreId ISNULL OR AlbumId NOTNULL AND Name GLOB 'a*'

SELECT Name FROM Track WHERE GenreId IS NOT AlbumId AND GenreId IS 5 OR Name MATCH 'x'

SELECT t.Name REGEXP 'a' AS r, t.Name GLOB 'b*' AS g, t.GenreId IS NULL AS n FROM Track t

SELECT AlbumId, COUNT(*) FILTER (WHERE GenreId = 1) AS n FROM Track GROUP BY AlbumId HAVING n > 1

SELECT Name, SUM(Milliseconds) OVER (PARTITION BY AlbumId ORDER BY TrackId GROUPS BETWEEN 1 PRECEDING AND CURRENT ROW EXCLUDE TIES) AS s FROM Track

SELECT Name FROM Track EXCEPT SELECT Name FROM Artist UNION ALL VALUES ('a') ORDER BY Name

SELECT Title FROM Album NATURAL LEFT OUTER JOIN Artist

SELECT value FROM json_each('[1,2]') AS j WHERE j.value > 1

SELECT * FROM notes WHERE body LIKE '%a!%' ESCAPE '!' AND is_pinned ORDER BY updated_at DESC

SELECT CAST(Milliseconds AS REAL) / 1000 AS sec, Milliseconds % 60 AS m FROM Track WHERE (AlbumId, GenreId) IN (SELECT AlbumId, 1 FROM Album)

UPDATE OR IGNORE Track SET Name = 'x' WHERE TrackId = 1

UPDATE Track SET Name = a.Title FROM Album AS a WHERE a.AlbumId = Track.AlbumId RETURNING TrackId AS id

UPDATE Track SET Name = 'x' WHERE TrackId = 1 ORDER BY TrackId LIMIT 1

DELETE FROM notes WHERE is_pinned = 0 AND updated_at IS NULL RETURNING id, title

DELETE FROM notes NOT INDEXED WHERE id = 1

INSERT INTO notes (title) SELECT Name FROM Track WHERE TRUE ON CONFLICT (id) DO UPDATE SET title = excluded.title WHERE notes.title <> 'x' RETURNING id

INSERT OR ABORT INTO notes (title, body) VALUES ('a', 'b') ON CONFLICT DO NOTHING

WITH RECURSIVE c (x) AS (VALUES (1) UNION ALL SELECT x + 1 FROM c WHERE x < 10 LIMIT 5) SELECT x FROM c WHERE x % 2 = 0

WITH a AS NOT MATERIALIZED (SELECT Title FROM Album) SELECT Title FROM a ORDER BY Title

CREATE TRIGGER tr9 AFTER UPDATE OF title ON notes FOR EACH ROW WHEN new.title <> old.title BEGIN UPDATE notes SET updated_at = datetime('now') WHERE id = new.id; DELETE FROM sync_state WHERE last_seq = 1; SELECT RAISE(ABORT, 'x'); END

CREATE INDEX ix9 ON Track (Name COLLATE NOCASE DESC) WHERE GenreId IS NOT NULL

CREATE VIEW v9 AS SELECT Name FROM Track WHERE GenreId = 1

EXPLAIN QUERY PLAN SELECT Name FROM Track WHERE TrackId = 1

SELECT n.title FROM v_recent_notes n WHERE n.created_at BETWEEN '2026' AND '2027' GROUP BY n.title WINDOW w AS (ORDER BY n.title) ORDER BY n.title

SELECT t.Name FROM Track AS t CROSS JOIN Album AS a ON a.AlbumId = t.AlbumId AND a.Title = 'x' GROUP BY t.Name

INSERT INTO notes (title) SELECT a.Title FROM Album a CROSS JOIN Artist r ON r.ArtistId = a.ArtistId

SELECT t.Name FROM Track t, Album a WHERE a.AlbumId = t.AlbumId AND t.GenreId IS NOT DISTINCT FROM 5
