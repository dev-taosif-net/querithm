SELECT sensor_id, day, reading_time, temperature FROM readings_by_sensor WHERE sensor_id = ? AND day = '2026-03-01' AND reading_time >= '2026-03-01 08:00:00' ORDER BY reading_time ASC LIMIT 100

SELECT DISTINCT sensor_id, day FROM readings_by_sensor

SELECT JSON message_id, body FROM messages_by_room WHERE room_id = 5b6962dd-3f90-4c93-8f61-eabfa4a803e2 AND bucket = 12 LIMIT 20

SELECT count(*) AS total, max(temperature) AS hottest FROM readings_by_sensor WHERE sensor_id = ? AND day IN ('2026-03-01', '2026-03-02') GROUP BY sensor_id, day

SELECT room_id, message_id, dateOf(message_id) FROM messages_by_room PER PARTITION LIMIT 1 ALLOW FILTERING

SELECT label, tags FROM sensors_by_site WHERE site_id = :site AND tags CONTAINS 'outdoor' ALLOW FILTERING

SELECT settings['interval'] FROM sensors_by_site WHERE site_id = ? AND settings CONTAINS KEY 'interval' ALLOW FILTERING

SELECT * FROM orders_by_customer WHERE token(customer_id) > token(100) AND token(customer_id) <= 9000 LIMIT 500

SELECT ship_to.city, ship_to.postal_code FROM northstar.orders_by_customer WHERE customer_id = 42 AND order_date = '2026-02-14'

SELECT TTL(device_name), WRITETIME(device_name) FROM login_sessions WHERE session_id = uuid()

SELECT CAST(unread_count AS text), title FROM rooms_by_member WHERE member_id = ? AND (last_message_at, room_id) < (?, ?)

SELECT toDate(happened_at), activity_kind FROM activity_by_user WHERE user_id = ? AND activity_month = '2026-03' AND happened_at > maxTimeuuid('2026-03-05') AND happened_at < minTimeuuid('2026-03-06') ORDER BY happened_at DESC

SELECT "deviceId", "State" FROM "DeviceState" WHERE "deviceId" = ?

INSERT INTO login_sessions (session_id, user_id, device_name, ip_address, started_at, expires_at) VALUES (uuid(), ?, 'laptop', '10.0.0.7', toTimestamp(now()), ?) IF NOT EXISTS USING TTL 86400

INSERT INTO users_by_email JSON '{"email": "a@example.com"}' DEFAULT UNSET

INSERT INTO rate_limits (client_key, window_start, hits) VALUES ('c1', ?, 1) USING TTL 60 AND TIMESTAMP 1772000000000000

UPDATE sensors_by_site USING TTL 3600 SET label = 'Roof', tags = tags + {'outdoor'}, settings['interval'] = '60' WHERE site_id = ? AND sensor_id = ?

UPDATE page_view_counts SET view_count = view_count + 1, visitor_count = visitor_count + 1 WHERE page_url = '/home' AND view_date = '2026-03-01'

UPDATE stock_by_warehouse SET on_hand = 5, updated_at = toTimestamp(now()) WHERE warehouse_code = 'W1' AND product_id = 7 IF on_hand = 6 AND reserved < 2

UPDATE users_by_email SET display_name = 'Ada' WHERE email = 'ada@example.com' IF EXISTS

DELETE FROM login_sessions WHERE session_id = ? IF EXISTS

DELETE body, reactions FROM messages_by_room USING TIMESTAMP 1772000000000000 WHERE room_id = ? AND bucket = 3 AND message_id = ?

DELETE settings['interval'] FROM sensors_by_site WHERE site_id = ? AND sensor_id IN (?, ?)

BEGIN BATCH INSERT INTO order_events (order_id, event_id, event_kind) VALUES (?, now(), 'paid'); UPDATE orders_by_customer SET status = 'paid' WHERE customer_id = 1 AND order_date = '2026-02-14' AND order_id = ?; DELETE FROM rate_limits WHERE client_key = 'c1'; APPLY BATCH

BEGIN UNLOGGED BATCH USING TIMESTAMP 1772000000000000 INSERT INTO rate_limits (client_key, window_start, hits) VALUES ('c1', ?, 1); APPLY BATCH;

BEGIN COUNTER BATCH UPDATE page_view_counts SET view_count = view_count + 5 WHERE page_url = '/home' AND view_date = '2026-03-01'; APPLY BATCH;

CREATE TABLE IF NOT EXISTS northstar.alerts_by_site (site_id uuid, raised_at timestamp, severity tinyint, note text, owner text STATIC, PRIMARY KEY ((site_id), raised_at)) WITH CLUSTERING ORDER BY (raised_at DESC) AND comment = 'open alerts' AND default_time_to_live = 86400

CREATE KEYSPACE IF NOT EXISTS reporting WITH replication = {'class': 'SimpleStrategy', 'replication_factor': 1} AND durable_writes = true

CREATE INDEX IF NOT EXISTS sensors_label_idx ON sensors_by_site (label)

CREATE MATERIALIZED VIEW rooms_by_title AS SELECT title, member_id, last_message_at, room_id FROM rooms_by_member WHERE title IS NOT NULL AND member_id IS NOT NULL AND last_message_at IS NOT NULL AND room_id IS NOT NULL PRIMARY KEY (title, member_id, last_message_at, room_id)

CREATE TYPE geo_point (latitude double, longitude double)

ALTER TABLE sensors_by_site ADD serial_no text

ALTER TABLE sensors_by_site RENAME site_id TO location_id

ALTER TABLE readings_by_sensor WITH gc_grace_seconds = 3600

DROP TABLE IF EXISTS rate_limits

DROP MATERIALIZED VIEW sensors_by_kind

TRUNCATE TABLE rate_limits

DESCRIBE TABLE sensors_by_site

GRANT SELECT ON TABLE sensors_by_site TO analyst

USE northstar; SELECT display_name FROM users_by_email WHERE email = 'ada@example.com'
