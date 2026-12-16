-- rides that are still running
SELECT r.id, r.city, rd.full_name, r.started_at
FROM rides r
JOIN riders rd ON rd.id = r.rider_id
WHERE r.ended_at IS NULL
ORDER BY r.started_at DESC
LIMIT 50;

-- money earned by vehicle
SELECT v.id, v.kind, count(*) AS rides, sum(r.fare) AS earned
FROM vehicles v
JOIN rides r ON r.vehicle_id = v.id
WHERE r.started_at > now() - INTERVAL '30 days'
GROUP BY v.id, v.kind
HAVING count(*) > 10
ORDER BY earned DESC;

-- write a vehicle whole
UPSERT INTO vehicles (id, city, kind, owner_id, status, created_at)
VALUES (gen_random_uuid(), 'oslo', 'scooter', gen_random_uuid(), 'available', now());

-- count a promo code's use
INSERT INTO rider_promo_codes (rider_id, promo_code, usage_count)
VALUES ('6f1a2b1e-0000-4000-8000-000000000001', 'SPRING', 1)
ON CONFLICT (rider_id, promo_code) DO UPDATE SET usage_count = rider_promo_codes.usage_count + 1
RETURNING usage_count;

-- slightly old numbers, read without waiting
SELECT count(*) AS rides, avg(fare) AS average_fare
FROM rides AS OF SYSTEM TIME follower_read_timestamp()
WHERE city = 'bergen';

-- next messages to send
SELECT ob.id, ob.topic, ob.payload
FROM outbox ob
WHERE ob.published_at IS NULL
ORDER BY ob.created_at
LIMIT 100
FOR UPDATE SKIP LOCKED;

-- the last place of each ride
SELECT DISTINCT ON (loc.ride_id) loc.ride_id, loc.lat, loc.long
FROM ride_locations loc
ORDER BY loc.ride_id, loc.recorded_at DESC;

-- open orders with their customer
SELECT o.order_no, c.email, o.total_amount
FROM orders o
INNER JOIN customers c ON o.customer_id = c.id
WHERE o.status = 'open' AND c.is_vip;

-- revenue by month
SELECT date_trunc('month', o.placed_at) AS month, sum(o.total_amount) AS revenue
FROM orders o
WHERE o.status != 'cancelled'
GROUP BY month
ORDER BY month;

-- unpaid invoices
SELECT i.invoice_no, c.email, i.total_amount
FROM billing.invoices i
JOIN customers c ON c.id = i.customer_id
LEFT JOIN billing.payments p ON p.invoice_id = i.id
WHERE p.id IS NULL AND i.due_on < current_date();

-- rides that cost more than the city's average
WITH city_average AS (
    SELECT city, avg(fare) AS fare
    FROM rides
    GROUP BY city
)
SELECT r.id, r.fare, ca.fare AS usual
FROM rides r
JOIN city_average ca ON ca.city = r.city
WHERE r.fare > ca.fare * 2;

-- battery level out of the vehicle's extras
SELECT v.id, v.ext->>'brand' AS brand, (v.ext->>'battery')::INT AS battery
FROM vehicles v
WHERE v.status = 'in_use' AND v.ext @> '{"electric": true}';

-- end rides that were forgotten
UPDATE rides
SET ended_at = now(), end_address = 'unknown'
WHERE ended_at IS NULL AND started_at < now() - INTERVAL '1 day'
RETURNING id, rider_id;

-- riders without a ride
SELECT rd.full_name, rd.city
FROM riders rd
WHERE NOT EXISTS (SELECT 1 FROM rides r WHERE r.rider_id = rd.id);

-- rides beside the one before
SELECT r.rider_id, r.started_at, lag(r.started_at) OVER (PARTITION BY r.rider_id ORDER BY r.started_at) AS previous
FROM rides r
WHERE r.city = 'oslo';

-- force an index
SELECT o.id, o.placed_at
FROM orders@orders_placed_at_idx o
WHERE o.placed_at > '2026-06-01';

-- remove used promo codes
DELETE FROM promo_codes
WHERE valid_until < now()
LIMIT 1000;

-- products and their stock
SELECT p.sku, p.name, sum(sl.on_hand) AS on_hand
FROM products p
JOIN stock_levels sl ON sl.product_id = p.id
JOIN warehouses w ON w.id = sl.warehouse_id
WHERE w.country_code = 'NO'
GROUP BY p.sku, p.name;

-- people per department
SELECT d.name, count(e.id) AS people
FROM hr.departments d
LEFT JOIN hr.employees e ON e.department_id = d.id AND e.left_on IS NULL
GROUP BY d.name
ORDER BY people DESC;

-- copy finished rides to the ledger
INSERT INTO billing.ledger_entries (account_id, posted_on, debit, credit, memo)
SELECT 41, r.ended_at::DATE, r.fare, 0, r.city
FROM rides r
WHERE r.ended_at >= '2026-06-01' AND r.fare IS NOT NULL;

-- department tree
WITH RECURSIVE tree AS (
    SELECT d.id, d.name, 1 AS depth FROM hr.departments d WHERE d.parent_id IS NULL
    UNION ALL
    SELECT sub.id, sub.name, tree.depth + 1
    FROM hr.departments sub
    JOIN tree ON sub.parent_id = tree.id
)
SELECT tree.name, tree.depth FROM tree;

-- each owner's newest vehicle
SELECT o.full_name, nv.kind, nv.created_at
FROM riders o, LATERAL (
    SELECT v.kind, v.created_at FROM vehicles v WHERE v.owner_id = o.id ORDER BY v.created_at DESC LIMIT 1
) nv;

-- active rides from the view
SELECT ar.rider_name, ar.started_at
FROM active_rides ar
WHERE ar.city IN ('oslo', 'bergen');

-- tickets by category
SELECT tc.name, count(*) AS open_tickets, max(t.opened_at) AS newest
FROM tickets t
JOIN ticket_categories tc ON t.category_id = tc.id
WHERE t.closed_at IS NULL
GROUP BY tc.name;

-- shipped orders and their carrier
SELECT o.order_no, cr.name AS carrier, s.shipped_at
FROM shipments s
JOIN orders o ON o.id = s.order_id
JOIN carriers cr ON cr.id = s.carrier_id
WHERE s.status = 'shipped';

-- codes used most
SELECT pc.code, pc.description, COALESCE(sum(rp.usage_count), 0) AS uses
FROM promo_codes pc
LEFT JOIN rider_promo_codes rp ON rp.promo_code = pc.code
GROUP BY pc.code, pc.description;
