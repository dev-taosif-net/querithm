SELECT id, status FROM orders WHERE status = 'open' AND total_amount > 10 ORDER BY placed_at DESC

SELECT o.id, c.email AS mail FROM orders o INNER JOIN customers c ON c.id = o.customer_id WHERE c.status IN ('a', 'b') AND o.total_amount BETWEEN 1 AND 100 GROUP BY o.id, c.email HAVING COUNT(*) > 1 ORDER BY mail

SELECT status, COUNT(*) AS cnt FROM orders WHERE placed_at IS NOT NULL GROUP BY status HAVING COUNT(*) > 5 OR SUM(total_amount) > 100 ORDER BY cnt DESC, status ASC

SELECT CASE WHEN status = 'open' AND total_amount > 5 THEN 'x' WHEN status IS NULL THEN 'y' ELSE 'z' END AS kind FROM orders

SELECT CASE status WHEN 'open' THEN 1 ELSE 0 END FROM orders o WHERE CASE WHEN o.id > 1 THEN 1 ELSE 0 END = 1 AND o.id < 5

SELECT id FROM orders WHERE NOT EXISTS (SELECT 1 FROM order_items oi WHERE oi.order_id = orders.id AND oi.quantity > 1) AND status <> 'x'

SELECT id FROM customers WHERE id NOT IN (SELECT customer_id FROM orders WHERE status = 'open') ORDER BY id

SELECT name FROM products WHERE name LIKE '%a%' OR sku NOT LIKE 'b%' AND list_price NOT BETWEEN 1 AND 2

SELECT id FROM orders UNION ALL SELECT id FROM customers WHERE status = 'x' ORDER BY id

SELECT id FROM orders WHERE id = 1 UNION SELECT id FROM customers

WITH a AS (SELECT id, status FROM orders WHERE id > 5), b AS (SELECT id FROM customers) SELECT a.id FROM a LEFT JOIN b ON a.id = b.id WHERE b.id IS NULL ORDER BY a.id

SELECT o.id, ROW_NUMBER() OVER (PARTITION BY o.status ORDER BY o.placed_at DESC) AS rn, SUM(o.total_amount) OVER (ORDER BY o.id ROWS BETWEEN UNBOUNDED PRECEDING AND CURRENT ROW) AS running FROM orders o

SELECT SUM(total_amount) OVER (PARTITION BY status ORDER BY id ROWS BETWEEN 3 PRECEDING AND 1 FOLLOWING) FROM orders WHERE status = 'a'

INSERT INTO customers (first_name, email) VALUES ('a', 'b')

INSERT INTO customers (first_name, email) SELECT first_name, email FROM employees WHERE email IS NOT NULL

UPDATE orders SET status = 'x', total_amount = total_amount * 2 WHERE id = 5 AND status IS NOT NULL

UPDATE orders SET total_amount = (SELECT SUM(oi.unit_price) FROM order_items oi WHERE oi.order_id = orders.id) WHERE status = 'open'

DELETE FROM orders WHERE status = 'x' AND id IN (SELECT order_id FROM order_items WHERE quantity = 0)

SELECT d.name FROM (SELECT name, id FROM departments WHERE parent_id IS NULL) d WHERE d.id > 1

SELECT e.first_name, m.first_name AS boss FROM employees e LEFT OUTER JOIN employees m ON m.id = e.manager_id AND m.left_on IS NULL WHERE e.department_id = 3 ORDER BY boss

SELECT o.id /* the key */ FROM orders o -- all
WHERE /* only */ o.status /* s */ IS /* c */ NOT /* d */ NULL
ORDER /* by */ BY o.id

select o.id from orders o where o.status is not null group by o.id order by o.id desc

SELECT COUNT(DISTINCT customer_id) AS n, MAX(placed_at) AS last_at FROM orders WHERE placed_at > '2026-01-01' AND (status = 'a' OR status = 'b')

SELECT COALESCE(c.phone, c.email, 'none') AS contact FROM customers c WHERE (c.phone IS NOT NULL OR c.email IS NOT NULL) AND c.id > 5

SELECT o.id FROM orders o CROSS JOIN customers c WHERE o.customer_id = c.id

SELECT 1 FROM orders o JOIN order_items i ON i.order_id = o.id AND i.quantity > 0 JOIN products p ON p.id = i.product_id LEFT JOIN brands b ON b.id = p.brand_id WHERE b.name = 'x' OR b.name IS NULL

SELECT status type, id first, name date FROM products

SELECT p.status, p.id, t.type, t.date, t.key FROM products p, tags t WHERE t.key = p.id AND t.type = 'x' ORDER BY t.date DESC

SELECT type, date, name, status FROM products WHERE type = 1 AND date > 5 GROUP BY type, date ORDER BY type DESC, date ASC

SELECT last, first FROM products ORDER BY last DESC, first ASC

SELECT range, rows FROM products ORDER BY rows DESC, range ASC

SELECT level FROM products WHERE level > 1 ORDER BY level DESC

SELECT position, timestamp, value, label, version FROM products WHERE value IS NULL AND label = 'x' ORDER BY version DESC

SELECT CASE WHEN ROW_NUMBER() OVER (PARTITION BY status ORDER BY id) = 1 THEN 1 ELSE 0 END AS is_first FROM orders

SELECT CASE WHEN SUM(total_amount) OVER (PARTITION BY customer_id) > 100 THEN 'big' ELSE 'small' END AS size_label FROM orders

SELECT COUNT(*) + 1 AS n, AVG(total_amount) / 2 AS half FROM orders WHERE id <> 5

SELECT CAST(id AS INTEGER) AS a, CAST(total_amount AS DECIMAL(10, 2)) AS b FROM orders WHERE CAST(id AS INTEGER) = 1 AND status = 'x'

CREATE TABLE t1 (id INTEGER NOT NULL PRIMARY KEY, name VARCHAR(20) DEFAULT 'x' NOT NULL, amount DECIMAL(10, 2) CHECK (amount > 0 AND amount < 10), customer_id INTEGER REFERENCES customers (id) ON DELETE CASCADE, CONSTRAINT uq UNIQUE (name), CONSTRAINT fk FOREIGN KEY (customer_id) REFERENCES customers (id) ON DELETE SET NULL)

CREATE INDEX ix1 ON orders (status ASC, placed_at DESC)

CREATE UNIQUE INDEX ix2 ON orders (status, placed_at)

CREATE VIEW v1 AS SELECT id, status FROM orders WHERE status = 'open' AND id > 1

ALTER TABLE orders ADD note VARCHAR(20) NOT NULL

ALTER TABLE orders DROP COLUMN status

DROP TABLE IF EXISTS orders

DROP VIEW v1

SELECT id FROM orders WHERE id = 1 OR (status = 'a' AND (id > 5 OR id IS NULL)) ORDER BY id

SELECT (SELECT COUNT(*) FROM order_items i WHERE i.order_id = o.id) AS lines FROM orders o WHERE o.id > 0

SELECT id FROM orders WHERE customer_id = (SELECT MAX(id) FROM customers WHERE status = 'x') AND id > 0

SELECT o.id FROM orders o, customers c WHERE o.customer_id = c.id AND c.status = 'a' GROUP BY o.id

SELECT offset, output, name FROM products WHERE id = 1

SELECT start, end, window FROM products WHERE id = 1 ORDER BY id DESC

SELECT o.order_no, o.status FROM orders o JOIN order_items i JOIN products p ON p.id = i.product_id ON i.order_id = o.id WHERE p.sku = 'a'

SELECT o.order_no FROM orders o LEFT JOIN order_items i INNER JOIN products p ON p.id = i.product_id ON i.order_id = o.id ORDER BY o.order_no

SELECT i.quantity * i.unit_price AS line_total, -i.discount_amount AS less FROM order_items i WHERE NOT i.quantity = 0 AND i.unit_price >= 10

SELECT status FROM orders WHERE (total_amount - tax_amount) / 2 > 5 OR total_amount IS NULL GROUP BY status HAVING MIN(tax_amount) BETWEEN 1 AND 3

SELECT (SELECT MAX(p.amount) FROM payments p WHERE p.invoice_id = v.id) top_payment, v.invoice_no FROM invoices v WHERE v.status IN ('due', 'late') ORDER BY v.due_on DESC

SELECT t.subject FROM tickets t WHERE t.priority = (SELECT MAX(x.priority) FROM tickets x WHERE x.customer_id = t.customer_id) AND t.closed_at IS NULL

SELECT x.status, x.n FROM (SELECT status, COUNT(*) n FROM tickets GROUP BY status) x LEFT JOIN orders o ON o.status = x.status WHERE x.n > 1

SELECT c.name FROM countries c WHERE EXISTS (SELECT 1 FROM regions r WHERE r.country_code = c.code) OR c.continent = 'Asia'

SELECT r.name, COUNT(ci.id) FROM regions r LEFT JOIN cities ci ON ci.region_id = r.id GROUP BY r.name, r.id HAVING COUNT(ci.id) = 0

SELECT name FROM brands UNION SELECT name FROM carriers UNION ALL SELECT name FROM roles ORDER BY name

WITH open_t AS (SELECT id, customer_id FROM tickets WHERE status = 'open'), per_c (cid, n) AS (SELECT customer_id, COUNT(*) FROM open_t GROUP BY customer_id) SELECT cid, n FROM per_c WHERE n > 3

WITH a AS (SELECT id FROM orders) SELECT a.id FROM a UNION SELECT id FROM customers WHERE id > 5

SELECT CASE WHEN o.total_amount > 100 THEN CASE WHEN o.status = 'x' THEN 1 ELSE 2 END ELSE 3 END + 1 AS grade FROM orders o

SELECT COUNT(*), SUM(CASE WHEN paid_at IS NULL THEN total_amount ELSE 0 END) AS unpaid FROM invoices WHERE issued_on < due_on

UPDATE employees SET status = 'left', left_on = NULL WHERE manager_id = 4 OR department_id IN (SELECT id FROM departments WHERE name = 'x')

UPDATE products SET list_price = CASE WHEN cost_price IS NULL THEN list_price ELSE cost_price * 2 END WHERE brand_id = 7

DELETE FROM cart_items WHERE cart_id IN (SELECT id FROM carts WHERE updated_at IS NULL) OR quantity < 1

INSERT INTO tags (name) SELECT DISTINCT p.name FROM products p LEFT JOIN tags t ON t.name = p.name WHERE t.id IS NULL

SELECT u.username, r.name FROM users u, user_roles ur, roles r WHERE ur.user_id = u.id AND r.id = ur.role_id AND NOT u.is_active = 0

SELECT s.tracking_no FROM shipments s WHERE s.shipped_at IS NOT NULL AND s.delivered_at IS NULL OR NOT EXISTS (SELECT 1 FROM shipment_items si WHERE si.shipment_id = s.id)

SELECT e.last_name, RANK() OVER (ORDER BY s.amount DESC) AS rk FROM employees e JOIN salaries s ON s.employee_id = e.id WHERE s.valid_to_date IS NULL ORDER BY rk

SELECT o.id FROM orders o JOIN customers c ON c.id = o.customer_id AND (c.status = 'a' OR c.is_vip = 1) LEFT JOIN invoices v ON v.order_id = o.id GROUP BY o.id HAVING COUNT(v.id) > 1
