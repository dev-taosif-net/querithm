-- what one sensor measured on a day
SELECT reading_time, temperature, humidity
FROM readings_by_sensor
WHERE sensor_id = 8a3c2f10-5f0e-11ee-8c99-0242ac120002 AND day = '2026-04-12';

-- its last ten readings
SELECT reading_time, temperature
FROM readings_by_sensor
WHERE sensor_id = ? AND day = ?
ORDER BY reading_time DESC
LIMIT 10;

-- the readings of one morning, oldest first
SELECT reading_time, temperature, battery_level
FROM readings_by_sensor
WHERE sensor_id = ? AND day = '2026-04-12' AND reading_time >= '2026-04-12 06:00:00' AND reading_time < '2026-04-12 12:00:00'
ORDER BY reading_time ASC;

-- the day in three numbers
SELECT AVG(temperature) AS average, MIN(temperature) AS coldest, COUNT(*) AS readings
FROM readings_by_sensor
WHERE sensor_id = ? AND day = '2026-04-12';

-- the hottest moment of each day
SELECT day, MAX(temperature) AS hottest
FROM readings_by_sensor
WHERE sensor_id = ? AND day IN ('2026-04-10', '2026-04-11', '2026-04-12')
GROUP BY sensor_id, day;

-- the sensors of a site
SELECT sensor_id, label, sensor_kind, installed_on
FROM sensors_by_site
WHERE site_id = ?;

-- one setting of each sensor
SELECT label, settings['unit']
FROM sensors_by_site
WHERE site_id = ?;

-- every sensor on a roof
SELECT site_id, sensor_id, label
FROM sensors_by_site
WHERE tags CONTAINS 'roof'
ALLOW FILTERING;

-- sensors of a kind, from the view
SELECT site_id, label
FROM sensors_by_kind
WHERE sensor_kind = 'thermometer'
LIMIT 50;

-- the newest message of a room
SELECT message_id, sender_id, body
FROM messages_by_room
WHERE room_id = ? AND bucket = 202604
LIMIT 1;

-- messages since a moment
SELECT message_id, body, reactions
FROM messages_by_room
WHERE room_id = ? AND bucket = 202604 AND message_id > minTimeuuid('2026-04-01 00:00:00')
ORDER BY message_id ASC;

-- when each message was sent
SELECT toTimestamp(message_id) AS sent_at, sender_id, edited_at
FROM messages_by_room
WHERE room_id = :room AND bucket = :bucket;

-- one message of every room
SELECT room_id, bucket, message_id
FROM messages_by_room
PER PARTITION LIMIT 1
LIMIT 100;

-- a member's rooms, the liveliest first
SELECT title, unread_count, last_message_at
FROM rooms_by_member
WHERE member_id = ?
LIMIT 20;

-- a customer's orders of this year
SELECT order_date, order_id, status, total_amount
FROM orders_by_customer
WHERE customer_id = 1042 AND order_date >= '2026-01-01'
ORDER BY order_date DESC;

-- where an order went
SELECT order_id, ship_to.city, ship_to.country_code
FROM orders_by_customer
WHERE customer_id = 1042 AND order_date = '2026-03-30';

-- everything that happened to an order
SELECT event_id, event_kind, actor, payload
FROM northstar.order_events
WHERE order_id = ?;

-- sign in by address
SELECT user_id, password_hash, is_verified
FROM users_by_email
WHERE email = 'ada@example.com';

-- the next page of all users
SELECT email, user_id, created_at
FROM users_by_email
WHERE token(email) > token('m@example.com')
LIMIT 1000;

-- how long a session still lives
SELECT user_id, expires_at, TTL(device_name)
FROM login_sessions
WHERE session_id = ?;

-- what a user did in a month
SELECT activity_kind, properties
FROM activity_by_user
WHERE user_id = ? AND activity_month = '2026-04' AND happened_at < now();

-- views of a page since the first of the month
SELECT view_date, view_count, visitor_count
FROM page_view_counts
WHERE page_url = '/pricing' AND view_date >= '2026-04-01';

-- stock of three products
SELECT product_id, on_hand, reserved
FROM stock_by_warehouse
WHERE warehouse_code = 'OSL' AND product_id IN (11, 12, 13);

-- which warehouses there are
SELECT DISTINCT warehouse_code
FROM stock_by_warehouse;

-- a device, in the names its maker chose
SELECT "lastSeen", "State", firmware
FROM "DeviceState"
WHERE "deviceId" = ?;

-- one order from the shop's copy
SELECT order_no, status, total_amount
FROM orders
WHERE id = 5001;

-- its lines
SELECT line_no, product_id, quantity, unit_price
FROM order_items
WHERE order_id = 5001;

-- store a reading for thirty days
INSERT INTO readings_by_sensor (sensor_id, day, reading_time, temperature, humidity)
VALUES (?, '2026-04-12', toTimestamp(now()), 21.5, 40.2)
USING TTL 2592000;

-- a new user, unless the address is taken
INSERT INTO users_by_email (email, user_id, display_name, is_verified, created_at)
VALUES ('grace@example.com', uuid(), 'Grace', false, toTimestamp(now()))
IF NOT EXISTS;

-- a new sensor with its tags and settings
INSERT INTO sensors_by_site (site_id, sensor_id, label, sensor_kind, installed_on, tags, settings)
VALUES (?, uuid(), 'North door', 'contact', '2026-04-12', {'door', 'north'}, {'interval': '30', 'unit': 'none'});

-- an event from JSON
INSERT INTO order_events JSON '{"order_id": "50554d6e-29bb-11e5-b345-feff819cdc9f", "event_kind": "packed"}';

-- rename a sensor and tag it
UPDATE sensors_by_site
SET label = 'South door', tags = tags + {'south'}
WHERE site_id = ? AND sensor_id = ?;

-- count a view
UPDATE page_view_counts
SET view_count = view_count + 1
WHERE page_url = '/pricing' AND view_date = '2026-04-12';

-- note a session's device for an hour
UPDATE login_sessions
USING TTL 3600
SET device_name = 'phone'
WHERE session_id = ?;

-- reserve stock only when nobody did before
UPDATE stock_by_warehouse
SET reserved = 3, updated_at = toTimestamp(now())
WHERE warehouse_code = 'OSL' AND product_id = 11
IF reserved = 0;

-- forget a message's text
DELETE body
FROM messages_by_room
WHERE room_id = ? AND bucket = 202604 AND message_id = ?;

-- drop old readings of a day
DELETE FROM readings_by_sensor
WHERE sensor_id = ? AND day = '2025-04-12' AND reading_time < '2025-04-12 12:00:00';

-- an order and its first event together
BEGIN BATCH
  INSERT INTO orders_by_customer (customer_id, order_date, order_id, status, total_amount)
  VALUES (1042, '2026-04-12', 50554d6e-29bb-11e5-b345-feff819cdc9f, 'new', 99.5);
  INSERT INTO order_events (order_id, event_id, event_kind)
  VALUES (50554d6e-29bb-11e5-b345-feff819cdc9f, now(), 'created');
APPLY BATCH;

-- two pages counted at once
BEGIN COUNTER BATCH
  UPDATE page_view_counts SET visitor_count = visitor_count + 1 WHERE page_url = '/' AND view_date = '2026-04-12';
  UPDATE page_view_counts SET visitor_count = visitor_count + 1 WHERE page_url = '/pricing' AND view_date = '2026-04-12';
APPLY BATCH;
