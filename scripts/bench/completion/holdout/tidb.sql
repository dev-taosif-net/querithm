SELECT * FROM orders AS OF TIMESTAMP NOW() - INTERVAL 5 SECOND WHERE id = 1

SELECT * FROM orders AS OF TIMESTAMP '2026-01-01' AS o WHERE o.id = 1

SELECT * FROM orders TABLESAMPLE REGIONS() WHERE id = 1

SELECT /*+ HASH_JOIN(o, c) */ o.id FROM orders o JOIN customers c ON c.id = o.customer_id WHERE o.id = 1

SELECT SQL_NO_CACHE * FROM orders WHERE id = 1

SELECT SQL_NO_CACHE status FROM orders WHERE id = 1

SELECT id FROM customers WHERE email NOT REGEXP 'b'

BATCH ON id LIMIT 1000 DELETE FROM orders WHERE id < 10

START TRANSACTION READ ONLY AS OF TIMESTAMP '2026-01-01'

ALTER TABLE orders SET TIFLASH REPLICA 1

INSERT INTO tags (id, name) VALUES (1, 'a') ON DUPLICATE KEY UPDATE name = VALUES(name)

SELECT status, COUNT(*) FROM orders GROUP BY status WITH ROLLUP

CREATE TABLE t6 (id BIGINT PRIMARY KEY AUTO_RANDOM, a INT, KEY ix (a)) SHARD_ROW_ID_BITS = 4

SELECT id FROM orders USE INDEX (ix1) WHERE id = 1 FOR UPDATE NOWAIT

CREATE TRIGGER tr AFTER INSERT ON orders FOR EACH ROW SET @x = 1

SELECT m.id FROM chat_messages m CROSS JOIN chat_rooms r ON r.id = m.room_id WHERE r.title = 'x'

SELECT id FROM chat_messages AS OF TIMESTAMP NOW() - INTERVAL 1 HOUR WHERE room_id = 1

SELECT /*+ HASH_JOIN(m, r) */ m.body FROM chat_messages m STRAIGHT_JOIN chat_rooms r ON r.id = m.room_id ORDER BY m.sent_at DESC LIMIT 5

SELECT room_id, SUM(messages) OVER (PARTITION BY room_id ORDER BY stat_date ROWS BETWEEN 6 PRECEDING AND CURRENT ROW) s FROM daily_message_stats WHERE senders > 1

SELECT id FROM chat_messages EXCEPT ALL SELECT id FROM chat_rooms

SELECT id FROM chat_rooms TABLESAMPLE REGIONS()

SELECT id FROM chat_rooms PARTITION (p0) WHERE is_archived = 0 FOR UPDATE WAIT 5

UPDATE chat_members cm, chat_rooms r SET cm.muted_until = NULL WHERE r.id = cm.room_id AND r.is_archived = 1

UPDATE chat_rooms SET title = 'x' WHERE id = 1 ORDER BY id LIMIT 1

BATCH ON id LIMIT 1000 DELETE FROM chat_messages WHERE sent_at < '2026-01-01'

BATCH ON id LIMIT 1000 UPDATE chat_messages SET body = NULL WHERE room_id = 1

DELETE FROM message_reactions WHERE emoji IN ('a', 'b') AND user_id = 1 ORDER BY created_at LIMIT 10

INSERT INTO chat_members (room_id, user_id) SELECT id, created_by FROM chat_rooms WHERE is_archived = 0 ON DUPLICATE KEY UPDATE muted_until = NULL

SELECT DisplayName FROM UserProfile u WHERE u.TimeZone LIKE 'Asia%' AND u.AvatarUrl IS NOT NULL GROUP BY DisplayName HAVING COUNT(*) > 1

SELECT platform, COUNT(DISTINCT user_id) users FROM device_tokens GROUP BY platform WITH ROLLUP

TRACE FORMAT = 'row' SELECT id FROM chat_rooms WHERE id = 1

INSERT INTO chat_members (room_id, user_id) SELECT r.id, r.created_by FROM chat_rooms r ON DUPLICATE KEY UPDATE muted_until = NULL

SELECT m.id FROM chat_messages m CROSS JOIN chat_rooms r USING (id) ORDER BY m.id
