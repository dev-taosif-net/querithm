-- sales by month and segment
SELECT d.year, d.month, c.segment, sum(f.net_amount) AS net
FROM mart.fct_sales f
JOIN mart.dim_date d ON d.date_key = f.date_key
JOIN mart.dim_customer c ON c.customer_key = f.customer_key
WHERE d.year >= 2025
GROUP BY d.year, d.month, c.segment
ORDER BY d.year, d.month;

-- newest order per customer
SELECT o.customer_id, o.order_no, o.placed_at
FROM orders o
QUALIFY row_number() OVER (PARTITION BY o.customer_id ORDER BY o.placed_at DESC) = 1;

-- everything but the load time
SELECT * EXCLUDE (loaded_at)
FROM staging.raw_orders
WHERE ShipCountry = 'Norway'
LIMIT 100;

-- group by all
SELECT p.category, p.brand, sum(f.quantity) AS units, avg(f.net_amount) AS average_net
FROM mart.fct_sales f
JOIN mart.dim_product p ON p.product_key = f.product_key
GROUP BY ALL
ORDER BY units DESC;

-- price at the time of each trade
SELECT t.symbol, t.traded_at, t.quantity, q.price
FROM stock_trades t
ASOF JOIN stock_ticks q ON t.symbol = q.symbol AND t.traded_at >= q.ts
WHERE t.side = 'buy';

-- clean the raw lines
CREATE OR REPLACE TABLE staging.clean_lines AS
SELECT l.OrderID AS order_id, l.ProductID AS product_id, l.Quantity AS quantity, l.UnitPrice * (1 - coalesce(l.Discount, 0)) AS net_price
FROM staging.raw_order_lines l
WHERE l.Quantity > 0;

-- daily readings with a moving average
WITH daily AS (
    SELECT sensor_id, date_trunc('day', read_at) AS day, avg(temperature) AS temperature
    FROM staging.sensor_readings
    GROUP BY sensor_id, day
)
SELECT daily.sensor_id, daily.day, daily.temperature,
       avg(daily.temperature) OVER (PARTITION BY daily.sensor_id ORDER BY daily.day ROWS BETWEEN 6 PRECEDING AND CURRENT ROW) AS week_average
FROM daily;

-- raw orders against the shop's orders
SELECT r.OrderID, r.Freight, o.total_amount
FROM staging.raw_orders r
LEFT JOIN orders o ON o.id = r.OrderID
WHERE o.id IS NULL OR o.total_amount < r.Freight;

-- best sellers
SELECT p.name, sum(oi.quantity) AS units, sum(oi.quantity * oi.unit_price) AS revenue
FROM order_items oi
JOIN products p ON p.id = oi.product_id
GROUP BY p.name
ORDER BY revenue DESC
LIMIT 20;

-- tags as a list
SELECT p.sku, list(t.name) AS tags, count(*) AS tag_count
FROM products p
JOIN product_tags pt ON pt.product_id = p.id
JOIN tags t ON t.id = pt.tag_id
GROUP BY p.sku
HAVING count(*) > 2;

-- unpack the tag list again
SELECT x.sku, unnest(x.names) AS tag
FROM (
    SELECT p.sku, list(tg.name) AS names
    FROM products p
    JOIN product_tags pt ON pt.product_id = p.id
    JOIN tags tg ON tg.id = pt.tag_id
    GROUP BY p.sku
) x;

-- revenue per weekday, one column a year
PIVOT mart.dim_date ON year USING count(*) GROUP BY weekday;

-- put a new price in place
INSERT INTO product_prices (product_id, price_list_id, valid_from_date, price)
VALUES (1187, 2, DATE '2026-07-01', 89.50)
ON CONFLICT DO UPDATE SET price = excluded.price;

-- replace the country names
SELECT c.* REPLACE (upper(c.country) AS country), c.full_name
FROM mart.dim_customer c
WHERE c.valid_to IS NULL;

-- orders with a late parcel
SELECT o.order_no, s.tracking_no, date_diff('day', s.shipped_at, s.delivered_at) AS days
FROM shipments s
JOIN orders o ON s.order_id = o.id
JOIN carriers ca ON s.carrier_id = ca.id
WHERE ca.code = 'POST' AND days > 5;

-- managers with the pay of their people
SELECT m.last_name, count(e.id) AS people, sum(sa.amount) AS payroll
FROM hr.employees e
JOIN hr.employees m ON m.id = e.manager_id
JOIN hr.salaries sa ON sa.employee_id = e.id
WHERE sa.valid_to_date IS NULL
GROUP BY m.last_name;

-- update the segment of the dimension
UPDATE mart.dim_customer
SET segment = seg.name
FROM customers cu
JOIN customer_segments seg ON seg.id = cu.segment_id
WHERE cu.id = mart.dim_customer.customer_id;

-- a sample of the page views
SELECT pv.url, pv.viewed_at
FROM staging.page_views pv
USING SAMPLE 10 PERCENT (bernoulli);

-- customers who opened a mail and ordered
SELECT ev.customer_id, min(ev.occurred_at) AS first_open
FROM staging.email_events ev
SEMI JOIN orders o ON o.customer_id = ev.customer_id
WHERE ev.event_type = 'open'
GROUP BY ev.customer_id;

-- a file straight from disk against the table
SELECT f.sku, p.name, f.new_price - p.list_price AS change
FROM read_csv('prices.csv', header = true) f
JOIN products p ON p.sku = f.sku;

-- median price per category
SELECT pc.name, median(p.list_price) AS middle, quantile_cont(p.list_price, 0.9) AS high
FROM products p
JOIN product_categories pc ON p.category_id = pc.id
WHERE p.status = 'active'
GROUP BY pc.name;

-- delete what was loaded twice
DELETE FROM staging.raw_orders
WHERE loaded_at < (SELECT max(loaded_at) FROM staging.raw_orders);

-- payments and refunds in one list
SELECT pay.received_at AS booked_at, pay.amount FROM payments pay
UNION ALL BY NAME
SELECT r.created_at AS booked_at, -r.amount AS amount FROM refunds r
ORDER BY booked_at;

-- share of vip customers in each country
SELECT co.name, count(*) FILTER (WHERE cu.is_vip) / count(*) AS vip_share
FROM customers cu
JOIN countries co ON co.code = cu.country_code
GROUP BY co.name
ORDER BY vip_share DESC NULLS LAST;

-- from first
FROM invoices i
SELECT i.status, count(*) AS invoices, sum(i.total_amount) AS total
WHERE i.issued_on > DATE '2026-01-01'
GROUP BY i.status;

-- stock value per warehouse
SELECT w.name, sum(sl.on_hand * p.cost_price) AS stock_value
FROM stock_levels sl
JOIN warehouses w ON w.id = sl.warehouse_id
JOIN products p ON p.id = sl.product_id
GROUP BY w.name;
