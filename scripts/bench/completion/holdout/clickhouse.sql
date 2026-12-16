SELECT EventName, count() AS c, uniqExact(UserID) AS u FROM events PREWHERE EventDate = today() WHERE EventName = 'x' AND UserID > 1 GROUP BY EventName WITH TOTALS HAVING c > 1 ORDER BY c DESC LIMIT 10

SELECT * FROM orders_changes FINAL WHERE order_id = 1 SETTINGS max_threads = 4

SELECT * FROM orders_changes FINAL AS o PREWHERE o.order_id = 1

SELECT UserID, EventTime FROM events ORDER BY UserID, EventTime DESC LIMIT 1 BY UserID LIMIT 10

SELECT UserID FROM events SAMPLE 0.1 WHERE UserID > 1

SELECT tag, count() AS c FROM events ARRAY JOIN Tags AS tag WHERE tag != '' GROUP BY tag ORDER BY c DESC

SELECT UserID, tag FROM events LEFT ARRAY JOIN Tags AS tag

SELECT e.UserID FROM events AS e GLOBAL ANY LEFT JOIN customers AS c ON c.id = e.UserID WHERE c.id = 1

SELECT e.UserID FROM events e ANY LEFT JOIN customers c USING (id)

SELECT e.UserID FROM events e ANY INNER JOIN customers c ON c.id = e.UserID

SELECT e.UserID FROM events e LEFT SEMI JOIN customers c ON c.id = e.UserID

SELECT e.UserID FROM events e LEFT ANTI JOIN customers c ON c.id = e.UserID

SELECT e.UserID FROM events e ASOF LEFT JOIN customers c ON c.id = e.UserID AND c.created_at <= e.EventTime

SELECT UserID FROM events WHERE UserID GLOBAL IN (SELECT id FROM customers) AND UserID GLOBAL NOT IN (SELECT id FROM customers)

SELECT DISTINCT ON (UserID) * FROM events ORDER BY UserID

SELECT * EXCEPT (UserID) REPLACE (upper(URL) AS URL) FROM events

SELECT * EXCEPT UserID FROM events

SELECT COLUMNS('a') EXCEPT (UserID) FROM events

SELECT * APPLY(toString) FROM events

WITH today() AS d, (SELECT max(id) FROM orders) AS m SELECT d, m, UserID AS u FROM events WHERE EventDate = d AND u = m

SELECT toStartOfHour(EventTime) AS h, count() FROM events GROUP BY h ORDER BY h WITH FILL STEP INTERVAL 1 HOUR

SELECT h FROM events ORDER BY h ASC WITH FILL FROM 1 TO 10 STEP 1 LIMIT 5

SELECT day, sum(sessions_count) OVER (PARTITION BY user_id ORDER BY day ASC ROWS BETWEEN 6 PRECEDING AND CURRENT ROW) AS s FROM sessions_agg

SELECT leadInFrame(EventTime) OVER w AS nxt FROM events WINDOW w AS (PARTITION BY UserID ORDER BY EventTime)

SELECT EventName FROM events GROUP BY EventName WITH ROLLUP ORDER BY EventName FORMAT JSONEachRow

SELECT EventName FROM events GROUP BY ROLLUP (EventName) WITH TOTALS

SELECT if(UserID = 1 AND URL = 'x', 1, 0) AS f, UserID = 1 ? 'a' : 'b' AS g, Props['x'] AS p, Tags[1] AS t FROM events

SELECT arrayMap(x -> x + 1, [1, 2]) AS a, arrayFilter(x -> x > 1 AND x < 5, [1, 2]) AS b FROM events

SELECT quantile(0.5)(DurationMs) AS q, quantiles(0.5, 0.9)(DurationMs) AS qs, topK(5)(URL) AS t FROM events WHERE UserID = 1

SELECT countIf(UserID > 1 AND URL != '') AS c, sumIf(DurationMs, UserID = 1) AS s FROM events

SELECT EventTime - INTERVAL 1 DAY AS y, now() + toIntervalDay(1) AS t FROM events WHERE EventTime > now() - INTERVAL 1 HOUR AND UserID = 1

SELECT UserID AS u, u + 1 AS v FROM events WHERE (UserID AS z) > 1 AND z < 5

SELECT CAST(UserID AS String) AS s, UserID::String AS t, CAST(UserID, 'String') AS r FROM events

SELECT URL FROM events WHERE URL ILIKE '%a%' AND URL NOT ILIKE '%b%' OR URL LIKE 'c'

SELECT number FROM numbers(10) WHERE number > 1 UNION ALL SELECT number FROM numbers(5)

SELECT number FROM numbers(10) UNION DISTINCT SELECT number FROM system.numbers LIMIT 5

SELECT id FROM orders INTERSECT SELECT id FROM customers EXCEPT SELECT id FROM tags

INSERT INTO events (UserID, URL) SELECT user_id, url FROM page_hits WHERE user_id = 1

INSERT INTO events (UserID, URL) VALUES (1, 'a'), (2, 'b')

INSERT INTO events SETTINGS async_insert = 1 VALUES (1)

INSERT INTO events (UserID) FORMAT JSONEachRow

ALTER TABLE events DELETE WHERE UserID = 1 AND URL = 'x'

ALTER TABLE events UPDATE URL = 'x' WHERE UserID = 1

ALTER TABLE events ADD COLUMN a String DEFAULT 'x' AFTER URL

ALTER TABLE events MODIFY TTL EventDate + INTERVAL 30 DAY

DELETE FROM events ON CLUSTER main WHERE UserID = 1

DELETE FROM events WHERE UserID = 1

CREATE TABLE t11 ON CLUSTER main (id UInt64, d Date, s LowCardinality(String) CODEC(ZSTD(1)), INDEX ix s TYPE bloom_filter GRANULARITY 4) ENGINE = ReplacingMergeTree(id) PARTITION BY toYYYYMM(d) PRIMARY KEY (id) ORDER BY (id, d) TTL d + INTERVAL 1 MONTH DELETE SETTINGS index_granularity = 8192

CREATE MATERIALIZED VIEW mv TO sessions_agg AS SELECT EventDate AS day, UserID AS user_id, uniqState(SessionID) AS sessions_count FROM events GROUP BY day, user_id

OPTIMIZE TABLE events PARTITION '2026' FINAL DEDUPLICATE

SELECT id FROM orders LIMIT 5 OFFSET 10

SELECT id FROM orders LIMIT 5 WITH TIES

SELECT offset, partition, value, key, timestamp FROM page_hits WHERE offset > 1 AND key = 'x' ORDER BY offset DESC

SELECT id, offset, name FROM orders WHERE id = 1

SELECT UserID, start, end, format FROM events WHERE end > start ORDER BY end DESC

EXPLAIN PIPELINE SELECT * FROM events WHERE UserID = 1

SELECT user_id, groupArray(url) AS urls FROM page_hits GROUP BY user_id HAVING length(urls) > 1 AND user_id > 1 ORDER BY user_id

SELECT EventName FROM events WHERE EventDate BETWEEN '2026-01-01' AND today() AND UserID IN (1, 2) ORDER BY EventTime LIMIT 5 SETTINGS max_threads = 2 FORMAT Vertical

SELECT DISTINCT UserID, URL FROM events QUALIFY row_number() OVER (PARTITION BY UserID ORDER BY EventTime DESC) = 1

SELECT EventName, URL, FROM events WHERE UserID = 1

SELECT EventName, count(), FROM events GROUP BY EventName, ORDER BY EventName

SELECT id FROM orders INTERSECT DISTINCT SELECT id FROM customers

SELECT id FROM orders EXCEPT DISTINCT SELECT id FROM customers

SELECT id FROM orders UNION ALL WITH a AS (SELECT id FROM customers) SELECT id FROM a

SELECT e.URL FROM events e INNER ANY JOIN customers c ON c.id = e.UserID

SELECT e.URL FROM events e LEFT ALL JOIN customers c ON c.id = e.UserID

SELECT e.URL FROM events e FULL OUTER JOIN customers c ON c.id = e.UserID AND c.status = 'x' WHERE e.UserID = 1

SELECT e.URL FROM events e GLOBAL INNER JOIN customers c USING id WHERE e.UserID = 1

SELECT e.URL FROM events e LEFT JOIN customers c USING id ORDER BY e.URL

SELECT e.URL FROM events e PASTE JOIN customers c

SELECT e.URL FROM events e RIGHT ANTI JOIN customers c ON c.id = e.UserID SETTINGS join_algorithm = 'hash'

SELECT URL FROM events WHERE UserID IN orders AND UserID NOT IN customers

SELECT URL FROM events WHERE (UserID, URL) IN ((1, 'a'), (2, 'b')) AND URL NOT LIKE '%x%' LIMIT 5, 10

SELECT URL, DurationMs / 1000 AS sec, sec * 2 AS dbl, UserID AS u FROM events WHERE sec > 1 GROUP BY ALL

SELECT URL FROM events ORDER BY ALL DESC

SELECT URL FROM events ORDER BY EventTime DESC, UserID ASC NULLS LAST COLLATE 'en' LIMIT 2 OFFSET 1 BY UserID

SELECT URL FROM events SAMPLE 1/10 OFFSET 1/2 WHERE UserID = 1

SELECT host, metric, avg(value) AS v FROM metrics WHERE ts >= now() - INTERVAL 5 MINUTE GROUP BY host, metric HAVING v > 1 ORDER BY v DESC LIMIT 5 BY host

SELECT host, value - lagInFrame(value, 1) OVER (PARTITION BY host ORDER BY ts ASC ROWS BETWEEN 1 PRECEDING AND CURRENT ROW) AS d FROM metrics

SELECT host, argMax(value, ts) AS last_v FROM metrics GROUP BY GROUPING SETS ((host), (metric)) ORDER BY host

SELECT metric FROM metrics WHERE value > 1 QUALIFY row_number() OVER (PARTITION BY host ORDER BY ts) = 1 ORDER BY metric

SELECT metric FROM metrics WHERE value BETWEEN 1 AND 2 INTO OUTFILE 'x.csv' FORMAT CSV

SELECT value IS NULL AS n, value IS NOT NULL AS m, metric ILIKE 'a' AS i, value DIV 2 AS d, value MOD 2 AS r FROM metrics

SELECT CASE metric WHEN 'a' THEN 1 ELSE 2 END AS k, multiIf(value > 1, 'x', value > 2, 'y', 'z') AS l FROM metrics

SELECT day, users FROM daily_active_users v WHERE v.day = yesterday() ORDER BY day WITH FILL FROM '2026-01-01' TO '2026-02-01' INTERPOLATE (users AS users + 1)

FROM metrics SELECT host, value WHERE value > 1 ORDER BY value

WITH 5 AS k SELECT host FROM metrics WHERE value > k

WITH (SELECT max(value) FROM metrics) AS mx SELECT host FROM metrics WHERE value = mx

WITH RECURSIVE t AS (SELECT 1 AS n UNION ALL SELECT n + 1 FROM t WHERE n < 5) SELECT n FROM t

SELECT * FROM numbers(5) n CROSS JOIN metrics m WHERE n.number = 1

SELECT * FROM file('x.csv', CSV) f WHERE f.a = 1

SELECT * FROM remote('h', db, t) AS r PREWHERE r.a = 1

SELECT phrase, cid FROM search_queries ARRAY JOIN clicked_ids AS cid WHERE cid > 1 AND results_count = 0

SELECT DISTINCT ON (phrase) phrase, query_time FROM search_queries ORDER BY phrase, query_time DESC

INSERT INTO metrics (host, value) SELECT host, value FROM metrics WHERE value > 1 SETTINGS max_threads = 2

INSERT INTO metrics SELECT * FROM metrics EXCEPT SELECT * FROM metrics

UPDATE orders SET status = 'x' WHERE id = 1

DELETE FROM orders ON CLUSTER main IN PARTITION '202601' WHERE id = 1

DELETE FROM orders IN PARTITION '202601' WHERE id = 1

CREATE TABLE c9 ENGINE = MergeTree ORDER BY host AS SELECT host, value FROM metrics WHERE value > 1

CREATE VIEW v9 AS SELECT host FROM metrics WHERE value > 1 GROUP BY host

EXPLAIN SYNTAX SELECT host FROM metrics WHERE value > 1

DESCRIBE TABLE (SELECT host FROM metrics WHERE value > 1)

SELECT e.URL, e.UserID, FROM events e PREWHERE e.UserID = 1

SELECT e.URL FROM events e CROSS JOIN customers c WHERE c.id = e.UserID
