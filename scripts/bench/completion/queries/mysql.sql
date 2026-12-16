-- newest open orders
SELECT o.order_no, o.placed_at, c.first_name, c.last_name, o.total_amount
FROM orders o
INNER JOIN customers c ON c.id = o.customer_id
WHERE o.status = 'open'
ORDER BY o.placed_at DESC
LIMIT 20;

-- revenue of the last six months
SELECT DATE_FORMAT(o.placed_at, '%Y-%m') AS month, COUNT(*) AS orders, SUM(o.total_amount) AS revenue
FROM orders o
WHERE o.placed_at >= DATE_SUB(CURDATE(), INTERVAL 6 MONTH)
GROUP BY month
ORDER BY month;

-- add to the daily sales
INSERT INTO daily_sales (sales_date, product_id, units, revenue)
SELECT DATE(o.placed_at), oi.product_id, SUM(oi.quantity), SUM(oi.quantity * oi.unit_price)
FROM order_items oi
JOIN orders o ON o.id = oi.order_id
WHERE o.placed_at >= '2026-06-01'
GROUP BY DATE(o.placed_at), oi.product_id
ON DUPLICATE KEY UPDATE units = VALUES(units), revenue = VALUES(revenue);

-- give vip customers more credit
UPDATE customers c
JOIN customer_segments s ON s.id = c.segment_id
SET c.credit_limit = c.credit_limit * 1.2, c.updated_at = NOW()
WHERE s.code = 'VIP' AND c.credit_limit IS NOT NULL;

-- remove the items of old carts
DELETE ci
FROM cart_items ci
JOIN carts ca ON ca.id = ci.cart_id
WHERE ca.status = 'abandoned' AND ca.created_at < NOW() - INTERVAL 30 DAY;

-- best sellers by category
WITH sold AS (
    SELECT p.category_id, p.name, SUM(oi.quantity) AS units,
           RANK() OVER (PARTITION BY p.category_id ORDER BY SUM(oi.quantity) DESC) AS position
    FROM products p
    JOIN order_items oi ON oi.product_id = p.id
    GROUP BY p.category_id, p.name
)
SELECT pc.name AS category, sold.name, sold.units
FROM sold
JOIN product_categories pc ON pc.id = sold.category_id
WHERE sold.position <= 5
ORDER BY pc.name, sold.position;

-- posts with their author
SELECT p.post_title, u.display_name, p.post_date
FROM wp_posts p
LEFT JOIN wp_users u ON u.ID = p.post_author
WHERE p.post_status = 'publish' AND p.post_type = 'post'
ORDER BY p.post_date DESC;

-- posts with a price in their meta data
SELECT p.ID, p.post_title, m.meta_value
FROM wp_posts p
JOIN wp_postmeta m ON m.post_id = p.ID AND m.meta_key = '_price'
WHERE m.meta_value > 100;

-- customers who came back
SELECT cust.email, COUNT(ord.id) AS orders, MAX(ord.placed_at) AS last_order
FROM customers cust
JOIN orders ord ON ord.customer_id = cust.id
GROUP BY cust.id, cust.email
HAVING COUNT(ord.id) >= 3
ORDER BY orders DESC;

-- old customers missing in the new table
SELECT l.CustomerID, l.FullName
FROM CustomerLegacy l
LEFT JOIN customers c ON c.customer_no = l.CustomerID
WHERE c.id IS NULL;

-- what the old shop sold per customer
SELECT cl.FullName, SUM(ol.OrderTotal) AS total
FROM OrderLegacy ol
JOIN CustomerLegacy cl ON cl.CustomerID = ol.CustomerID
GROUP BY cl.FullName;

-- notes in the table named like a keyword
SELECT x.id, x.note
FROM `order` x
WHERE x.created_at > '2026-01-01';

-- products and their tags
SELECT p.sku, GROUP_CONCAT(t.name ORDER BY t.name SEPARATOR ', ') AS tags
FROM products p
LEFT JOIN product_tags pt ON pt.product_id = p.id
LEFT JOIN tags t ON t.id = pt.tag_id
GROUP BY p.sku;

-- invoices with their payments
SELECT i.invoice_no, i.total_amount, IFNULL(SUM(pay.amount), 0) AS paid
FROM invoices i
LEFT JOIN payments pay ON pay.invoice_id = i.id
WHERE i.status <> 'void'
GROUP BY i.id, i.invoice_no, i.total_amount
HAVING paid < i.total_amount;

-- stock below the reorder level
SELECT w.name, p.sku, sl.on_hand, sl.reorder_level
FROM stock_levels sl
JOIN warehouses w ON w.id = sl.warehouse_id
JOIN products p ON p.id = sl.product_id
WHERE sl.on_hand < sl.reorder_level AND w.is_active = 1;

-- login names without a role
SELECT u.username, u.last_login_at
FROM users u
WHERE u.id NOT IN (SELECT user_id FROM user_roles)
ORDER BY u.last_login_at;

-- keep a price list's dates
REPLACE INTO product_prices (product_id, price_list_id, valid_from_date, price)
VALUES (1187, 2, '2026-07-01', 89.50);

-- tickets per agent
SELECT e.first_name, e.last_name, COUNT(*) AS open_tickets, AVG(TIMESTAMPDIFF(HOUR, t.opened_at, NOW())) AS hours_open
FROM tickets t
JOIN employees e ON e.id = t.assigned_to
WHERE t.closed_at IS NULL
GROUP BY e.id, e.first_name, e.last_name;

-- managers and the number of their people
SELECT m.last_name AS manager, COUNT(e.id) AS people
FROM employees m
JOIN employees e ON e.manager_id = m.id
WHERE e.left_on IS NULL
GROUP BY m.id, m.last_name;

-- campaign results
SELECT cp.name, COUNT(cm.customer_id) AS members, SUM(cm.converted_at IS NOT NULL) AS converted
FROM campaigns cp
STRAIGHT_JOIN campaign_members cm ON cm.campaign_id = cp.id
GROUP BY cp.name;

-- the audit entries of one user
SELECT al.action, al.details->>'$.field' AS field_name, al.created_at
FROM audit_log al
USE INDEX (ix_audit_user)
WHERE al.user_id = 77;

-- the returned share of each product
SELECT p.name, SUM(ri.quantity) / NULLIF(SUM(oi.quantity), 0) AS returned_share
FROM products p
JOIN order_items oi ON oi.product_id = p.id
LEFT JOIN return_items ri ON ri.order_id = oi.order_id AND ri.order_line_no = oi.line_no
GROUP BY p.name
ORDER BY returned_share DESC
LIMIT 10;

-- region names for addresses
SELECT ca.city, r.name AS region, co.name AS country
FROM customer_addresses ca
LEFT JOIN regions r ON ca.region_id = r.id
JOIN countries co ON ca.country_code = co.code
WHERE ca.is_default = 1;

-- a page view count per customer
SELECT pv.customer_id, COUNT(*) AS views, MIN(pv.viewed_at) AS first_seen
FROM page_views pv
WHERE pv.customer_id IS NOT NULL
GROUP BY pv.customer_id
UNION ALL
SELECT ev.customer_id, COUNT(*), MIN(ev.occurred_at)
FROM email_events ev
GROUP BY ev.customer_id;

-- shipments with a running number per order
SELECT s.order_id, s.tracking_no, ROW_NUMBER() OVER (PARTITION BY s.order_id ORDER BY s.created_at) AS parcel
FROM shipments s
WHERE s.status IN ('packed', 'shipped');

-- close the stale carts
CALL close_stale_carts(45);
