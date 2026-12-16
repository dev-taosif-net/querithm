-- newest open orders with their customer
SELECT o.order_no, o.placed_at, c.first_name, c.last_name, o.total_amount
FROM orders o
JOIN customers c ON c.id = o.customer_id
WHERE o.status = 'open'
ORDER BY o.placed_at DESC
LIMIT 50;

-- the three last tickets of every vip customer
SELECT c.customer_no, t.subject, t.opened_at
FROM customers c
CROSS JOIN LATERAL (
    SELECT tk.subject, tk.opened_at
    FROM tickets tk
    WHERE tk.customer_id = c.id
    ORDER BY tk.opened_at DESC
    LIMIT 3
) t
WHERE c.is_vip;

-- monthly revenue by channel
SELECT date_trunc('month', o.placed_at) AS month, sc.name, count(*) AS orders, sum(o.total_amount) AS revenue
FROM orders o
LEFT JOIN sales_channels sc ON o.channel_id = sc.id
WHERE o.placed_at >= now() - INTERVAL '12 months'
GROUP BY 1, sc.name
HAVING sum(o.total_amount) > 1000
ORDER BY month;

-- upsert a stock level
INSERT INTO stock.stock_levels (warehouse_id, product_id, on_hand, reserved, reorder_level, updated_at)
VALUES (3, 1187, 40, 0, 10, now())
ON CONFLICT (warehouse_id, product_id) DO UPDATE
SET on_hand = EXCLUDED.on_hand, updated_at = EXCLUDED.updated_at
RETURNING warehouse_id, product_id, on_hand;

-- first order of each customer, by cohort
WITH first_orders AS (
    SELECT customer_id, min(placed_at) AS first_at
    FROM orders
    GROUP BY customer_id
), cohorts AS (
    SELECT date_trunc('quarter', f.first_at) AS quarter, f.customer_id
    FROM first_orders f
)
SELECT co.quarter, count(DISTINCT co.customer_id) AS customers, sum(o.total_amount) AS revenue
FROM cohorts co
JOIN orders o ON o.customer_id = co.customer_id
GROUP BY co.quarter
ORDER BY co.quarter;

-- category tree
WITH RECURSIVE tree AS (
    SELECT id, parent_id, name, 1 AS level
    FROM product_categories
    WHERE parent_id IS NULL
    UNION ALL
    SELECT child.id, child.parent_id, child.name, tree.level + 1
    FROM product_categories child
    JOIN tree ON child.parent_id = tree.id
)
SELECT name, level FROM tree ORDER BY level, name;

-- products never sold
SELECT p.sku, p.name
FROM products p
WHERE NOT EXISTS (SELECT 1 FROM order_items oi WHERE oi.product_id = p.id)
  AND p.created_at < now() - INTERVAL '90 days';

-- close tickets nobody answered
UPDATE tickets t
SET status = 'closed', closed_at = now()
FROM customers c
WHERE c.id = t.customer_id AND c.status = 'inactive' AND t.closed_at IS NULL;

-- payload fields of the order events
SELECT e.order_id, e.payload ->> 'carrier' AS carrier, (e.payload -> 'weight')::numeric AS weight
FROM order_events e
WHERE e.kind = 'shipped' AND e.payload ? 'weight'
ORDER BY e.created_at DESC;

-- accounts of the old system
SELECT a."DisplayName", sum(en."Amount") AS balance
FROM legacy."CustomerAccount" a
JOIN legacy."AccountEntry" en ON en."AccountId" = a."AccountId"
WHERE NOT a."IsClosed"
GROUP BY a."DisplayName";

-- revenue share of each brand
SELECT b.name, sum(oi.quantity * oi.unit_price) AS revenue,
       round(100 * sum(oi.quantity * oi.unit_price) / sum(sum(oi.quantity * oi.unit_price)) OVER (), 2) AS share
FROM order_items oi
JOIN products p ON p.id = oi.product_id
JOIN brands b ON b.id = p.brand_id
GROUP BY b.name
ORDER BY revenue DESC;

-- delete expired sessions
DELETE FROM auth.sessions s
USING auth.users u
WHERE u.id = s.user_id AND NOT u.is_active AND s.expires_at < now()
RETURNING s.id;

-- overdue invoices with what is still owed
SELECT i.invoice_no, c.email, i.due_on, i.total_amount - COALESCE(sum(p.amount), 0) AS open_amount
FROM billing.invoices i
JOIN customers c ON i.customer_id = c.id
LEFT JOIN billing.payments p ON p.invoice_id = i.id AND p.status = 'settled'
WHERE i.due_on < CURRENT_DATE AND i.paid_at IS NULL
GROUP BY i.id, i.invoice_no, c.email, i.due_on, i.total_amount;

-- employees who earn more than their manager
SELECT e.last_name, es.amount, m.last_name AS manager
FROM hr.employees e
JOIN hr.employees m ON m.id = e.manager_id
JOIN hr.salaries es ON es.employee_id = e.id AND es.valid_to_date IS NULL
JOIN hr.salaries ms ON ms.employee_id = m.id AND ms.valid_to_date IS NULL
WHERE es.amount > ms.amount;

-- latest price in every list
SELECT DISTINCT ON (pp.product_id, pp.price_list_id) pp.product_id, pl.name, pp.price
FROM product_prices pp
JOIN price_lists pl ON pl.id = pp.price_list_id
WHERE pl.is_active
ORDER BY pp.product_id, pp.price_list_id, pp.valid_from_date DESC;

-- mail funnel of a campaign
SELECT cp.name,
       count(*) FILTER (WHERE ev.event_type = 'sent') AS sent,
       count(*) FILTER (WHERE ev.event_type = 'open') AS opened
FROM marketing.campaigns cp
JOIN marketing.email_events ev ON ev.campaign_id = cp.id
WHERE cp.starts_on > '2026-01-01'
GROUP BY cp.name;

-- archive old page views
WITH moved AS (
    DELETE FROM marketing.page_views
    WHERE viewed_at < '2025-01-01'
    RETURNING session_id, url, viewed_at
)
SELECT count(*) FROM moved;

-- average delivery time per carrier
SELECT ca.name, avg(s.delivered_at - s.shipped_at) AS average_time, percentile_cont(0.9) WITHIN GROUP (ORDER BY s.delivered_at - s.shipped_at) AS slow
FROM shipments s
JOIN carriers ca ON s.carrier_id = ca.id
WHERE s.delivered_at IS NOT NULL
GROUP BY ca.name;

-- one row per day, days without orders too
SELECT d.day, count(o.id) AS orders
FROM generate_series('2026-01-01'::date, '2026-01-31'::date, INTERVAL '1 day') AS d(day)
LEFT JOIN orders o ON o.placed_at::date = d.day
GROUP BY d.day
ORDER BY d.day;

-- tags of each product in one column
SELECT p.sku, string_agg(tg.name, ', ' ORDER BY tg.name) AS tags
FROM products p
JOIN product_tags pt ON pt.product_id = p.id
JOIN tags tg ON tg.id = pt.tag_id
GROUP BY p.sku;

-- suppliers with more than one late order
SELECT su.name, count(*) AS late
FROM stock.purchase_orders po
JOIN stock.suppliers su ON po.supplier_id = su.id
WHERE po.expected_on < CURRENT_DATE AND po.status IN ('sent', 'confirmed')
GROUP BY su.name
HAVING count(*) > 1;

-- the review before and after
SELECT pr.product_id, pr.rating, lag(pr.rating) OVER w AS previous, avg(pr.rating) OVER (PARTITION BY pr.product_id) AS average
FROM product_reviews pr
WHERE pr.status = 'published'
WINDOW w AS (PARTITION BY pr.product_id ORDER BY pr.created_at);

-- add customers to a campaign
INSERT INTO marketing.campaign_members (campaign_id, customer_id, joined_at)
SELECT 12, c.id, now()
FROM customers c
JOIN loyalty_accounts la ON la.customer_id = c.id
WHERE la.tier = 'gold'
ON CONFLICT DO NOTHING;

-- open orders above their customer's usual
SELECT v.order_no, v.customer_name, v.total_amount
FROM open_orders v
WHERE v.total_amount > (SELECT avg(o.total_amount) FROM orders o WHERE o.customer_id = v.customer_id);

-- who changed what
SELECT u.username, al.action, al.entity, al.details -> 'before' AS old_values, al.created_at
FROM auth.audit_log al
LEFT JOIN auth.users u ON u.id = al.user_id
WHERE al.entity = 'product' AND al.created_at BETWEEN '2026-05-01' AND '2026-05-31';

-- balance of the open invoices
SELECT inv.invoice_no, billing.invoice_balance(inv.id) AS balance, public.fiscal_year(inv.issued_on) AS year
FROM billing.invoices inv
WHERE inv.status = 'sent';

-- orders of one customer through the function
SELECT f.order_no, f.total_amount
FROM orders_of_customer(1042, '2026-01-01') f
WHERE f.total_amount > 100;

-- fix a wrong category
UPDATE products
SET category_id = (SELECT id FROM product_categories WHERE slug = 'rain-jackets'), updated_at = now()
WHERE sku LIKE 'RJ-%'
RETURNING id, sku, category_id;
