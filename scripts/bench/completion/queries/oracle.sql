-- newest open orders
SELECT o.order_no, o.placed_at, c.first_name, c.last_name, o.total_amount
FROM orders o
JOIN customers c ON c.id = o.customer_id
WHERE o.status = 'open'
ORDER BY o.placed_at DESC
FETCH FIRST 50 ROWS ONLY;

-- the department tree
SELECT LEVEL, LPAD(' ', 2 * LEVEL) || d.name AS department, d.cost_center
FROM hr.departments d
START WITH d.parent_id IS NULL
CONNECT BY PRIOR d.id = d.parent_id
ORDER SIBLINGS BY d.name;

-- who reports to whom
SELECT e.employee_no, e.last_name, CONNECT_BY_ROOT e.last_name AS top_manager, SYS_CONNECT_BY_PATH(e.last_name, '/') AS path
FROM hr.employees e
WHERE e.left_on IS NULL
START WITH e.manager_id IS NULL
CONNECT BY PRIOR e.id = e.manager_id;

-- revenue by month and channel
SELECT TRUNC(o.placed_at, 'MM') AS month, NVL(ch.name, 'none') AS channel, SUM(o.total_amount) AS revenue
FROM orders o
LEFT JOIN sales_channels ch ON o.channel_id = ch.id
WHERE o.placed_at >= ADD_MONTHS(SYSDATE, -12)
GROUP BY TRUNC(o.placed_at, 'MM'), ch.name
HAVING SUM(o.total_amount) > 1000
ORDER BY month;

-- the old style outer join
SELECT c.customer_no, c.email, i.invoice_no
FROM customers c, invoices i
WHERE i.customer_id (+) = c.id AND c.status = 'active';

-- counted stock into the levels
MERGE INTO stock_levels sl
USING (SELECT warehouse_id, product_id, SUM(counted) AS counted FROM stock_counts GROUP BY warehouse_id, product_id) sc
ON (sl.warehouse_id = sc.warehouse_id AND sl.product_id = sc.product_id)
WHEN MATCHED THEN UPDATE SET sl.on_hand = sc.counted, sl.updated_at = SYSTIMESTAMP
WHEN NOT MATCHED THEN INSERT (warehouse_id, product_id, on_hand, reserved, reorder_level, updated_at)
    VALUES (sc.warehouse_id, sc.product_id, sc.counted, 0, 10, SYSTIMESTAMP);

-- each customer's order beside the one before
SELECT o.customer_id, o.order_no, o.placed_at, LAG(o.placed_at) OVER (PARTITION BY o.customer_id ORDER BY o.placed_at) AS previous_at
FROM orders o
WHERE o.status != 'cancelled';

-- header and lines of the terminal system
SELECT h.ord_no, m.cust_nm, SUM(l.qty * l.unt_prc) AS amount
FROM ord_hdr h
JOIN cust_mst m ON m.cust_cd = h.cust_cd
JOIN ord_dtl l ON l.ord_no = h.ord_no
WHERE h.stat_cd = 'OP'
GROUP BY h.ord_no, m.cust_nm;

-- ten most expensive products, the old way
SELECT *
FROM (SELECT p.sku, p.name, p.list_price FROM products p ORDER BY p.list_price DESC)
WHERE ROWNUM <= 10;

-- products with the names of their tags
SELECT p.sku, LISTAGG(t.name, ', ') WITHIN GROUP (ORDER BY t.name) AS tags
FROM products p
JOIN product_tags pt ON pt.product_id = p.id
JOIN tags t ON t.id = pt.tag_id
GROUP BY p.sku;

-- a new quote with a number from the sequence
INSERT INTO quotes (id, quote_no, customer_id, employee_id, status, total_amount, expires_on, created_at)
VALUES (quote_seq.NEXTVAL, 'Q-2201', 1042, 17, 'draft', 1250, DATE '2026-12-31', SYSTIMESTAMP);

-- price of the products bought from one supplier
UPDATE products p
SET p.cost_price = (SELECT sp.unit_cost FROM supplier_products sp WHERE sp.product_id = p.id AND sp.supplier_id = 12)
WHERE EXISTS (SELECT 1 FROM supplier_products sp WHERE sp.product_id = p.id AND sp.supplier_id = 12);

-- remove expired coupons nobody used
DELETE FROM coupons cp
WHERE cp.valid_to_date < SYSDATE AND NOT EXISTS (SELECT 1 FROM coupon_redemptions cr WHERE cr.coupon_id = cp.id);

-- orders by status, one column each
SELECT *
FROM (SELECT channel_id, status, id FROM orders)
PIVOT (COUNT(id) FOR status IN ('open' AS opened, 'shipped' AS shipped));

-- payment total per invoice
WITH paid AS (
    SELECT pay.invoice_id, SUM(pay.amount) AS amount
    FROM payments pay
    WHERE pay.status = 'settled'
    GROUP BY pay.invoice_id
)
SELECT i.invoice_no, i.total_amount, NVL(paid.amount, 0) AS paid_amount
FROM invoices i
LEFT JOIN paid ON paid.invoice_id = i.id
WHERE i.due_on < TRUNC(SYSDATE);

-- how long a ticket waits
SELECT tc.name, COUNT(*) AS tickets, ROUND(AVG(CAST(t.first_response_at AS DATE) - CAST(t.opened_at AS DATE)) * 24, 1) AS hours
FROM tickets t
JOIN ticket_categories tc ON tc.id = t.category_id
WHERE t.first_response_at IS NOT NULL
GROUP BY tc.name
ORDER BY hours DESC NULLS LAST;

-- text of a status code
SELECT s.tracking_no, DECODE(s.status, 'P', 'packed', 'S', 'shipped', 'unknown') AS state, ca.name
FROM shipments s
INNER JOIN carriers ca ON ca.id = s.carrier_id
WHERE s.shipped_at > SYSDATE - 7;

-- customers in one list and not in the other
SELECT customer_id FROM campaign_members WHERE campaign_id = 12
MINUS
SELECT customer_id FROM orders WHERE placed_at > DATE '2026-01-01';

-- salaries against the range of the position
SELECT e.last_name, pos.title, sal.amount, pos.max_salary
FROM hr.employees e
JOIN hr.positions pos ON pos.id = e.position_id
JOIN hr.salaries sal ON sal.employee_id = e.id
WHERE sal.valid_to_date IS NULL AND sal.amount > pos.max_salary;

-- names that need their quotes
SELECT mc."Id", mc."Label"
FROM "MixedCase" mc
WHERE mc."ChangedOn" > SYSDATE - 30;

-- purchase orders not received in full
SELECT po.po_no, su.name, poi.line_no, poi.quantity - poi.received_quantity AS missing
FROM purchase_orders po
JOIN suppliers su ON su.id = po.supplier_id
JOIN purchase_order_items poi ON poi.purchase_order_id = po.id
WHERE poi.received_quantity < poi.quantity;

-- best customer of every region
SELECT region_name, email, spent
FROM (
    SELECT r.name AS region_name, c.email, SUM(o.total_amount) AS spent,
           RANK() OVER (PARTITION BY r.name ORDER BY SUM(o.total_amount) DESC) AS place
    FROM orders o
    JOIN customers c ON c.id = o.customer_id
    JOIN customer_addresses a ON a.id = o.shipping_address_id
    JOIN regions r ON r.id = a.region_id
    GROUP BY r.name, c.email
)
WHERE place = 1;

-- open orders from the view with the fiscal year
SELECT v.order_no, v.customer_name, fiscal_year(SYSDATE) AS year
FROM open_orders_v v
WHERE v.total_amount BETWEEN 100 AND 500;

-- lock the rows of one cart
SELECT ci.id, ci.quantity
FROM cart_items ci
WHERE ci.cart_id = 991
FOR UPDATE NOWAIT;

-- loop over the late invoices
BEGIN
  FOR r IN (SELECT inv.id, inv.invoice_no FROM invoices inv WHERE inv.status = 'late') LOOP
    UPDATE invoices SET status = 'reminded' WHERE id = r.id;
  END LOOP;
END;

-- ledger balance per account
SELECT la.code, la.name, SUM(le.debit) - SUM(le.credit) AS balance
FROM ledger_accounts la
JOIN ledger_entries le ON le.account_id = la.id
GROUP BY ROLLUP (la.code, la.name);
