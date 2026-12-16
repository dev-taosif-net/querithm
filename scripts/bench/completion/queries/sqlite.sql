-- longest tracks with album and artist
SELECT t.Name, al.Title, ar.Name AS ArtistName, t.Milliseconds / 1000 AS Seconds
FROM Track t
JOIN Album al ON al.AlbumId = t.AlbumId
JOIN Artist ar ON ar.ArtistId = al.ArtistId
WHERE t.Milliseconds > 600000
ORDER BY t.Milliseconds DESC
LIMIT 25;

-- number of tracks per genre
SELECT g.Name, COUNT(*) AS Tracks, ROUND(AVG(t.UnitPrice), 2) AS AveragePrice
FROM Genre g
LEFT JOIN Track t ON t.GenreId = g.GenreId
GROUP BY g.Name
HAVING COUNT(*) > 10
ORDER BY Tracks DESC;

-- the tracks of a playlist in order
SELECT pt.Position, t.Name
FROM Playlist p
INNER JOIN PlaylistTrack pt ON pt.PlaylistId = p.PlaylistId
INNER JOIN Track t ON t.TrackId = pt.TrackId
WHERE p.Name = 'Road trip'
ORDER BY pt.Position;

-- albums without a track
SELECT Title
FROM Album
WHERE AlbumId NOT IN (SELECT AlbumId FROM Track);

-- remember how far a device is
INSERT INTO sync_state (device_id, last_seq, synced_at)
VALUES ('phone-7', 4411, datetime('now'))
ON CONFLICT (device_id) DO UPDATE SET last_seq = excluded.last_seq, synced_at = excluded.synced_at;

-- pinned notes first
SELECT id, title, substr(body, 1, 80) AS preview
FROM notes
WHERE updated_at IS NOT NULL
ORDER BY is_pinned DESC, updated_at DESC;

-- newest open orders
SELECT o.order_no, o.placed_at, c.first_name || ' ' || c.last_name AS customer, o.total_amount
FROM orders o
JOIN customers c ON o.customer_id = c.id
WHERE o.status = 'open'
ORDER BY o.placed_at DESC
LIMIT 20 OFFSET 40;

-- revenue per month
SELECT strftime('%Y-%m', o.placed_at) AS month, SUM(o.total_amount) AS revenue
FROM orders o
WHERE o.placed_at >= date('now', '-12 months')
GROUP BY month
ORDER BY month;

-- tree of categories
WITH RECURSIVE tree(id, name, depth) AS (
    SELECT id, name, 0 FROM product_categories WHERE parent_id IS NULL
    UNION ALL
    SELECT pc.id, pc.name, tree.depth + 1
    FROM product_categories pc
    JOIN tree ON pc.parent_id = tree.id
)
SELECT printf('%s%s', substr('          ', 1, depth * 2), name) AS category
FROM tree;

-- customers with more than one address
SELECT c.email, COUNT(a.id) AS addresses
FROM customers c
JOIN customer_addresses a ON a.customer_id = c.id
GROUP BY c.id
HAVING COUNT(a.id) > 1;

-- move the price into the track
UPDATE Track
SET UnitPrice = 1.29
WHERE GenreId IN (SELECT GenreId FROM Genre WHERE Name = 'Jazz');

-- mark orders whose parcel arrived
UPDATE orders
SET status = 'delivered', updated_at = s.delivered_at
FROM shipments s
WHERE s.order_id = orders.id AND s.delivered_at IS NOT NULL;

-- clean up old carts
DELETE FROM carts
WHERE status = 'abandoned' AND created_at < datetime('now', '-30 days')
RETURNING id, session_id;

-- two newest reviews per product
SELECT product_id, rating, title
FROM (
    SELECT r.product_id, r.rating, r.title, ROW_NUMBER() OVER (PARTITION BY r.product_id ORDER BY r.created_at DESC) AS n
    FROM product_reviews r
)
WHERE n <= 2;

-- values inside the audit details
SELECT al.id, je.key, je.value
FROM audit_log al, json_each(al.details) je
WHERE al.action = 'update';

-- invoice lines with their tax
SELECT inv.invoice_no, li.description, li.quantity * li.unit_price AS net, li.quantity * li.unit_price * tr.rate AS tax
FROM invoices inv
JOIN invoice_items li ON li.invoice_id = inv.id
LEFT JOIN tax_rates tr ON tr.id = li.tax_rate_id
WHERE inv.issued_on > '2026-01-01';

-- keep one tag per name
INSERT OR IGNORE INTO tags (name)
SELECT DISTINCT lower(trim(size_label))
FROM product_variants
WHERE size_label IS NOT NULL;

-- products nobody reviewed
SELECT p.sku, p.name
FROM products p
WHERE NOT EXISTS (SELECT 1 FROM product_reviews pr WHERE pr.product_id = p.id)
ORDER BY p.name COLLATE NOCASE;

-- employees and their managers
SELECT e.last_name, m.last_name AS manager, d.name AS department
FROM employees e
LEFT JOIN employees m ON m.id = e.manager_id
JOIN departments d ON d.id = e.department_id
WHERE e.status = 'active';

-- which columns a table has
SELECT ti.name, ti.type, ti.pk
FROM pragma_table_info('orders') ti
WHERE ti.pk > 0;

-- stock over all warehouses
SELECT p.sku, SUM(sl.on_hand) AS on_hand, SUM(sl.reserved) AS reserved
FROM stock_levels sl
JOIN products p ON p.id = sl.product_id
GROUP BY p.sku
HAVING SUM(sl.on_hand) - SUM(sl.reserved) < 5;

-- a customer's spending class
SELECT c.customer_no, CASE WHEN SUM(i.total_amount) > 10000 THEN 'high' ELSE 'low' END AS spending
FROM customers c
JOIN invoices i ON i.customer_id = c.id
GROUP BY c.customer_no;

-- notes of the last days from the view
SELECT v.title
FROM v_recent_notes v
WHERE v.created_at >= date('now', '-7 days');

-- all mail and web activity of a customer
SELECT occurred_at AS at, event_type AS what FROM email_events WHERE customer_id = 1042
UNION ALL
SELECT viewed_at, url FROM page_views WHERE customer_id = 1042
ORDER BY at DESC;

-- copy an album's tracks to a playlist
INSERT INTO PlaylistTrack (PlaylistId, TrackId, Position)
SELECT 3, t.TrackId, ROW_NUMBER() OVER (ORDER BY t.TrackId)
FROM Track t
WHERE t.AlbumId = 88;

-- returns with the returned quantity
SELECT rt.id, rt.reason, SUM(ri.quantity) AS items
FROM returns rt
JOIN return_items ri ON ri.return_id = rt.id
WHERE rt.status = 'requested'
GROUP BY rt.id, rt.reason;
