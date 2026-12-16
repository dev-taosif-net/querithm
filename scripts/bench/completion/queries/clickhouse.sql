-- visitors per day
SELECT toDate(EventTime) AS day, uniq(UserID) AS visitors, count() AS events
FROM events
WHERE EventDate >= today() - 30
GROUP BY day
ORDER BY day;

-- slow pages
SELECT h.url, quantile(0.95)(h.response_ms) AS p95, count() AS hits
FROM page_hits h
PREWHERE h.hit_date = yesterday()
WHERE h.status_code = 200
GROUP BY h.url
HAVING hits > 100
ORDER BY p95 DESC
LIMIT 20;

-- how often each tag was used
SELECT tag, count() AS uses
FROM events
ARRAY JOIN Tags AS tag
WHERE EventName = 'search'
GROUP BY tag
ORDER BY uses DESC;

-- the last state of every order
SELECT c.order_id, c.status, c.total_amount
FROM orders_changes AS c FINAL
WHERE c.updated_at > now() - INTERVAL 1 DAY;

-- orders with their customer
SELECT o.order_no, c.email, o.total_amount
FROM orders o
INNER JOIN customers c ON c.id = o.customer_id
WHERE o.status = 'open'
ORDER BY o.placed_at DESC
LIMIT 100;

-- conversion per variant
SELECT a.variant, uniqExact(a.user_id) AS people, uniqExactIf(e.UserID, e.EventName = 'purchase') AS buyers, buyers / people AS rate
FROM ab_assignments a
LEFT JOIN events e ON e.UserID = a.user_id
WHERE a.experiment = 'checkout-3'
GROUP BY a.variant;

-- requests per minute and host
SELECT toStartOfMinute(m.ts) AS minute, m.host, sum(m.value) AS requests
FROM metrics m
WHERE m.metric = 'http_requests' AND m.ts >= now() - INTERVAL 1 HOUR
GROUP BY minute, m.host
ORDER BY minute WITH FILL STEP 60;

-- three top pages of each country
SELECT country, url, count() AS hits
FROM page_hits
WHERE hit_date >= '2026-06-01'
GROUP BY country, url
ORDER BY country, hits DESC
LIMIT 3 BY country;

-- sessions from the aggregated states
SELECT s.day, uniqMerge(s.sessions_count) AS sessions, sum(s.pages) AS pages
FROM sessions_agg s
GROUP BY s.day
ORDER BY s.day;

-- cost of a new customer by campaign
WITH costs AS (
    SELECT campaign_id, sum(cost) AS spent, sum(clicks) AS clicks
    FROM ad_costs
    WHERE cost_date BETWEEN '2026-01-01' AND '2026-03-31'
    GROUP BY campaign_id
), joined AS (
    SELECT cm.campaign_id, count() AS people
    FROM campaign_members cm
    WHERE cm.converted_at > '2026-01-01'
    GROUP BY cm.campaign_id
)
SELECT cp.name, costs.spent / joined.people AS per_customer
FROM campaigns cp
JOIN costs ON costs.campaign_id = cp.id
JOIN joined ON joined.campaign_id = cp.id;

-- price at the moment of the click
SELECT e.UserID, e.EventTime, pp.price
FROM events e
ASOF LEFT JOIN exchange_rates er ON er.from_code = e.SessionID AND e.EventDate >= er.rate_date
LEFT JOIN product_prices pp ON pp.product_id = e.UserID;

-- fill the hit table from the events
INSERT INTO page_hits (hit_date, hit_time, user_id, url, status_code, response_ms, country, user_agent)
SELECT e.EventDate, e.EventTime, e.UserID, e.URL, 200, e.DurationMs, 'NO', ''
FROM events e
WHERE e.EventName = 'page_view';

-- property values
SELECT Props['plan'] AS plan, countIf(EventName = 'login') AS logins, avg(DurationMs) AS duration
FROM events
GROUP BY plan;

-- searches without a click
SELECT q.phrase, count() AS searches, avg(q.results_count) AS average_results
FROM search_queries q
WHERE empty(q.clicked_ids)
GROUP BY q.phrase
ORDER BY searches DESC
LIMIT 50;

-- a sample of the users
SELECT user_id, any(country) AS country, max(hit_time) AS last_seen
FROM page_hits SAMPLE 0.1
GROUP BY user_id;

-- change of the active users
SELECT d.day, d.users, d.users - lagInFrame(d.users) OVER (ORDER BY d.day) AS change
FROM daily_active_users d
ORDER BY d.day;

-- revenue by brand
SELECT b.name, sum(oi.quantity * oi.unit_price) AS revenue
FROM order_items oi
JOIN products p ON p.id = oi.product_id
JOIN brands b ON b.id = p.brand_id
GROUP BY b.name
ORDER BY revenue DESC;

-- the steps of one session
SELECT groupArray(EventName) AS steps, min(EventTime) AS started, max(EventTime) - min(EventTime) AS seconds
FROM (SELECT EventName, EventTime, SessionID FROM events ORDER BY EventTime)
WHERE SessionID = 'f3a1';

-- totals by country with a grand total
SELECT co.name, sum(o.total_amount) AS total
FROM orders o
JOIN customers c ON o.customer_id = c.id
JOIN countries co ON co.code = c.country_code
GROUP BY co.name WITH TOTALS
ORDER BY total DESC;

-- remove one user's events
ALTER TABLE events DELETE WHERE UserID = 991;

-- error share per hour
SELECT toStartOfHour(hit_time) AS hour, countIf(status_code >= 500) / count() AS error_share
FROM page_hits
WHERE hit_date = today()
GROUP BY hour
SETTINGS max_threads = 4;

-- hosts above the average
SELECT m.host, avg(m.value) AS load
FROM metrics m
WHERE m.metric = 'cpu'
GROUP BY m.host
HAVING load > (SELECT avg(value) FROM metrics WHERE metric = 'cpu');

-- users in both months
SELECT user_id FROM page_hits WHERE hit_date BETWEEN '2026-04-01' AND '2026-04-30'
INTERSECT
SELECT user_id FROM page_hits WHERE hit_date BETWEEN '2026-05-01' AND '2026-05-31';

-- latest status by argMax
SELECT oc.order_id, argMax(oc.status, oc.version) AS status
FROM orders_changes oc
GROUP BY oc.order_id
HAVING status = 'shipped';

-- tickets opened by people with slow pages
SELECT t.subject, t.opened_at
FROM tickets t
WHERE t.customer_id IN (SELECT h.user_id FROM page_hits h WHERE h.response_ms > 5000);

-- stock in each warehouse
SELECT w.name, p.sku, sl.on_hand
FROM stock_levels sl
ANY LEFT JOIN warehouses w ON w.id = sl.warehouse_id
ANY LEFT JOIN products p ON p.id = sl.product_id
WHERE sl.on_hand > 0
FORMAT JSONEachRow;
