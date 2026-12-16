-- last messages of a room
SELECT m.id, up.DisplayName, m.body, m.sent_at
FROM chat_messages m
JOIN UserProfile up ON up.UserId = m.sender_id
WHERE m.room_id = 8812
ORDER BY m.sent_at DESC
LIMIT 50;

-- busiest rooms of the week
SELECT r.title, COUNT(*) AS messages, COUNT(DISTINCT m.sender_id) AS senders
FROM chat_rooms r
JOIN chat_messages m ON m.room_id = r.id
WHERE m.sent_at >= NOW() - INTERVAL 7 DAY AND r.is_archived = 0
GROUP BY r.id, r.title
HAVING COUNT(*) > 100
ORDER BY messages DESC;

-- store the numbers of a day
INSERT INTO daily_message_stats (stat_date, room_id, messages, senders)
SELECT DATE(m.sent_at), m.room_id, COUNT(*), COUNT(DISTINCT m.sender_id)
FROM chat_messages m
WHERE m.sent_at >= '2026-06-01' AND m.sent_at < '2026-06-02'
GROUP BY DATE(m.sent_at), m.room_id
ON DUPLICATE KEY UPDATE messages = VALUES(messages), senders = VALUES(senders);

-- read from the column store
SELECT /*+ READ_FROM_STORAGE(TIFLASH[s]) */ s.stat_date, SUM(s.messages) AS messages
FROM daily_message_stats s
GROUP BY s.stat_date
ORDER BY s.stat_date;

-- members who never wrote
SELECT cm.room_id, cm.user_id
FROM chat_members cm
LEFT JOIN chat_messages m ON m.room_id = cm.room_id AND m.sender_id = cm.user_id
WHERE m.id IS NULL;

-- favourite emoji of a room
SELECT mr.emoji, COUNT(*) AS uses
FROM message_reactions mr
INNER JOIN chat_messages msg ON msg.id = mr.message_id
WHERE msg.room_id = 8812
GROUP BY mr.emoji
ORDER BY uses DESC
LIMIT 5;

-- archive rooms nobody uses
UPDATE chat_rooms r
LEFT JOIN chat_messages m ON m.room_id = r.id AND m.sent_at > '2026-01-01'
SET r.is_archived = 1
WHERE m.id IS NULL;

-- drop tokens of old devices
DELETE FROM device_tokens
WHERE last_seen_at < DATE_SUB(NOW(), INTERVAL 180 DAY)
LIMIT 5000;

-- the state of yesterday
SELECT o.id, o.status
FROM orders AS OF TIMESTAMP '2026-06-01 12:00:00' o
WHERE o.customer_id = 1042;

-- newest open orders
SELECT o.order_no, c.email, o.total_amount
FROM orders o
JOIN customers c ON c.id = o.customer_id
WHERE o.status = 'open'
ORDER BY o.placed_at DESC
LIMIT 20;

-- the longest pause between two messages
WITH gaps AS (
    SELECT m.room_id, m.sent_at, LAG(m.sent_at) OVER (PARTITION BY m.room_id ORDER BY m.sent_at) AS before_it
    FROM chat_messages m
)
SELECT g.room_id, MAX(TIMESTAMPDIFF(MINUTE, g.before_it, g.sent_at)) AS pause
FROM gaps g
GROUP BY g.room_id;

-- customers who are also chat users
SELECT c.customer_no, p.DisplayName, p.TimeZone
FROM customers c
JOIN users u ON u.customer_id = c.id
JOIN UserProfile p ON p.UserId = u.id
WHERE c.status = 'active' AND u.is_active = 1;

-- revenue by brand
SELECT b.name, SUM(oi.quantity * oi.unit_price) AS revenue
FROM order_items oi
JOIN products p ON oi.product_id = p.id
JOIN brands b ON p.brand_id = b.id
GROUP BY b.name
ORDER BY revenue DESC;

-- silence a room for one member
INSERT INTO chat_members (room_id, user_id, joined_at, muted_until)
VALUES (8812, 77, NOW(), '2026-12-31')
ON DUPLICATE KEY UPDATE muted_until = VALUES(muted_until);

-- rooms of one user with the newest message
SELECT r.title, (SELECT MAX(m.sent_at) FROM chat_messages m WHERE m.room_id = r.id) AS newest
FROM chat_rooms r
JOIN chat_members cm ON cm.room_id = r.id
WHERE cm.user_id = 77;

-- active rooms from the view
SELECT v.title, v.members
FROM v_active_rooms v
WHERE v.members > 50;

-- invoices and what was paid
SELECT i.invoice_no, i.total_amount, SUM(pay.amount) AS paid
FROM invoices i
LEFT JOIN payments pay ON pay.invoice_id = i.id
WHERE i.issued_on > '2026-01-01'
GROUP BY i.id, i.invoice_no, i.total_amount;

-- devices per platform
SELECT d.platform, COUNT(*) AS devices, MAX(d.last_seen_at) AS last_seen
FROM device_tokens d
GROUP BY d.platform;

-- edited messages
SELECT id, body, TIMESTAMPDIFF(SECOND, sent_at, edited_at) AS seconds_later
FROM chat_messages
WHERE edited_at IS NOT NULL AND room_id IN (SELECT room_id FROM chat_members WHERE user_id = 77);

-- price of each product today
SELECT p.sku, pp.price, pl.currency_code
FROM products p
JOIN product_prices pp ON pp.product_id = p.id
JOIN price_lists pl ON pl.id = pp.price_list_id
WHERE pp.valid_from_date <= CURDATE() AND (pp.valid_to_date IS NULL OR pp.valid_to_date > CURDATE());

-- stock to reorder
SELECT w.code, p.sku, sl.on_hand
FROM stock_levels sl
JOIN warehouses w ON w.id = sl.warehouse_id
JOIN products p ON p.id = sl.product_id
WHERE sl.on_hand < sl.reorder_level;

-- people and their manager
SELECT e.last_name, m.last_name AS manager
FROM employees e
LEFT JOIN employees m ON m.id = e.manager_id
WHERE e.left_on IS NULL;

-- tickets by priority
SELECT t.priority, COUNT(*) AS tickets, SUM(CASE WHEN t.closed_at IS NULL THEN 1 ELSE 0 END) AS still_open
FROM tickets t
GROUP BY t.priority
ORDER BY t.priority;

-- who reacted to his own message
SELECT DISTINCT mr.user_id
FROM message_reactions mr
JOIN chat_messages m ON m.id = mr.message_id
WHERE m.sender_id = mr.user_id;

-- running count in a room
SELECT m.sent_at, COUNT(*) OVER (PARTITION BY m.room_id ORDER BY m.sent_at) AS number
FROM chat_messages m
WHERE m.room_id = 8812;

-- unused coupons
SELECT co.code, co.valid_to_date
FROM coupons co
LEFT JOIN coupon_redemptions cr ON cr.coupon_id = co.id
WHERE cr.id IS NULL AND co.is_active = 1;
