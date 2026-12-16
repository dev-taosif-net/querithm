SELECT SQL_CALC_FOUND_ROWS * FROM orders WHERE id = 1

SELECT SQL_NO_CACHE id AS i, status FROM orders

SELECT HIGH_PRIORITY status FROM orders

SELECT DISTINCTROW status FROM orders

SELECT STRAIGHT_JOIN o.id AS i FROM orders o JOIN customers c ON c.id = o.customer_id

SELECT /*+ MAX_EXECUTION_TIME(1000) */ * FROM orders WHERE id = 1

SELECT id FROM customers WHERE email REGEXP '^a' AND email NOT REGEXP 'b' OR email RLIKE 'c' AND email NOT RLIKE 'd' ORDER BY id

SELECT id FROM orders USE INDEX (ix1) WHERE status = 'x' ORDER BY id LIMIT 5

SELECT o.id FROM orders o FORCE INDEX (ix1) JOIN customers c IGNORE INDEX (ix2) ON c.id = o.customer_id WHERE c.status = 'x'

SELECT id FROM orders PARTITION (p0, p1) WHERE id = 1

SELECT status, SUM(total_amount) FROM orders GROUP BY status WITH ROLLUP HAVING SUM(total_amount) > 1 ORDER BY status

SELECT GROUP_CONCAT(DISTINCT status ORDER BY status DESC SEPARATOR ',') AS s FROM orders GROUP BY customer_id

SELECT id FROM orders WHERE placed_at > NOW() - INTERVAL 5 DAY AND placed_at < DATE_ADD(NOW(), INTERVAL 1 MONTH) ORDER BY id

SELECT NOW() + INTERVAL 1 DAY AS tomorrow FROM orders

SELECT NOW() + INTERVAL id DAY AS d, NOW() + INTERVAL (id) HOUR AS e FROM orders

SELECT id, status FROM orders WHERE id = 1 FOR UPDATE SKIP LOCKED

SELECT id FROM orders WHERE id = 1 LOCK IN SHARE MODE

SELECT id FROM orders LIMIT 5 OFFSET 10

SELECT id INTO @x FROM orders WHERE id = 1

SELECT id FROM orders WHERE id = 1 INTO @x

SELECT id, status FROM orders INTO OUTFILE '/tmp/x' FIELDS TERMINATED BY ','

SELECT id DIV 2 AS half, id MOD 2 AS m FROM orders WHERE id DIV 2 = 1 AND status = 'x'

SELECT id FROM customers WHERE MATCH (first_name, last_name) AGAINST ('x' IN BOOLEAN MODE) AND id > 1

SELECT JSON_EXTRACT(notes, '$.a') AS a, notes->>'$.b' AS b FROM orders WHERE notes->>'$.b' = 'x' AND JSON_CONTAINS(notes, '1')

SELECT j.a FROM orders o JOIN JSON_TABLE(o.notes, '$[*]' COLUMNS (a INT PATH '$.a')) AS j ON TRUE WHERE j.a = 1

SELECT id FROM orders WHERE 5 MEMBER OF (notes) AND id = 1

INSERT INTO tags (id, name) VALUES (1, 'a') ON DUPLICATE KEY UPDATE name = VALUES(name), id = LAST_INSERT_ID(id)

INSERT INTO tags (id, name) VALUES (1, 'a') AS new ON DUPLICATE KEY UPDATE name = new.name

INSERT IGNORE INTO tags (id, name) VALUES (1, 'a')

INSERT INTO tags SET id = 1, name = 'x' ON DUPLICATE KEY UPDATE name = 'y'

INSERT LOW_PRIORITY INTO tags (id) VALUES (1)

REPLACE INTO tags (id, name) SELECT id, name FROM brands WHERE id > 1

UPDATE orders o JOIN customers c ON c.id = o.customer_id SET o.status = 'x' WHERE c.status = 'y'

UPDATE orders o, customers c SET o.status = 'x' WHERE c.id = o.customer_id

UPDATE orders SET status = 'x' WHERE id = 1 ORDER BY id LIMIT 1

DELETE o FROM orders o JOIN customers c ON c.id = o.customer_id WHERE c.status = 'x'

DELETE FROM orders WHERE id = 1 ORDER BY id DESC LIMIT 5

DELETE FROM o USING orders AS o INNER JOIN customers AS c ON c.id = o.customer_id WHERE c.id = 1

CREATE TABLE t5 (id INT UNSIGNED NOT NULL AUTO_INCREMENT, name VARCHAR(20) CHARACTER SET utf8mb4 COLLATE utf8mb4_bin DEFAULT NULL COMMENT 'x', total INT GENERATED ALWAYS AS (a + b) VIRTUAL, updated TIMESTAMP DEFAULT CURRENT_TIMESTAMP ON UPDATE CURRENT_TIMESTAMP, PRIMARY KEY (id), KEY ix (name), FULLTEXT KEY ft (name)) ENGINE = InnoDB DEFAULT CHARSET = utf8mb4 PARTITION BY RANGE (id) (PARTITION p0 VALUES LESS THAN (10))

ALTER TABLE orders ADD COLUMN note VARCHAR(20) NOT NULL AFTER status, ADD INDEX ixn (note), DROP COLUMN notes, MODIFY COLUMN status VARCHAR(10) NULL, CHANGE COLUMN status st VARCHAR(5)

CREATE TRIGGER tr BEFORE INSERT ON orders FOR EACH ROW SET NEW.status = 'x'

CREATE TRIGGER tr AFTER UPDATE ON orders FOR EACH ROW
BEGIN
  IF NEW.status <> OLD.status AND NEW.id > 1 THEN
    INSERT INTO tags (name) VALUES (NEW.status);
  ELSEIF NEW.id = 2 THEN
    UPDATE tags SET name = 'x' WHERE id = NEW.id;
  END IF;
END

CREATE PROCEDURE p1(IN a INT, OUT b INT)
BEGIN
  DECLARE done INT DEFAULT FALSE;
  DECLARE cur CURSOR FOR SELECT id FROM orders WHERE id > a;
  DECLARE CONTINUE HANDLER FOR NOT FOUND SET done = TRUE;
  OPEN cur;
  read_loop: LOOP
    FETCH cur INTO b;
    IF done THEN
      LEAVE read_loop;
    END IF;
  END LOOP;
  CLOSE cur;
  WHILE a < 10 DO
    SET a = a + 1;
  END WHILE;
  REPEAT
    SET a = a + 1;
  UNTIL a > 20 END REPEAT;
  CASE a WHEN 1 THEN SELECT 1; ELSE SELECT 2; END CASE;
  SELECT COUNT(*) INTO b FROM orders WHERE id = a;
END

GRANT SELECT, INSERT ON shop.* TO 'x'@'%'

SET SESSION TRANSACTION ISOLATION LEVEL READ COMMITTED

SET @x = 1, @y = 2

SHOW COLUMNS FROM orders LIKE 'a%'

SHOW FULL TABLES WHERE Table_type = 'VIEW'

EXPLAIN FORMAT=JSON SELECT * FROM orders WHERE id = 1

EXPLAIN ANALYZE SELECT * FROM orders WHERE id = 1

SELECT start, end, offset, name FROM orders WHERE end > start AND offset = 1 ORDER BY end DESC

SELECT id, offset, name FROM orders WHERE id = 1

SELECT id AS key_id, value, type FROM orders WHERE value IS TRUE AND type IS NOT FALSE

SELECT id FROM orders WHERE binary status = 'x' AND id IN (1, 2) OR status SOUNDS LIKE 'x'

SELECT BINARY status AS s FROM orders

SELECT id FROM orders NATURAL LEFT JOIN customers

SELECT id FROM orders STRAIGHT_JOIN customers ON customers.id = orders.customer_id

WITH RECURSIVE n AS (SELECT 1 AS i UNION ALL SELECT i + 1 FROM n WHERE i < 10) SELECT i FROM n

SELECT id FROM orders WHERE status = 'a' XOR id = 1

SELECT c.id FROM customers c LEFT JOIN LATERAL (SELECT id FROM orders o WHERE o.customer_id = c.id) l ON TRUE

SELECT SUM(total_amount) OVER w AS s FROM orders WINDOW w AS (PARTITION BY status)

SELECT id FROM orders INTERSECT SELECT id FROM customers EXCEPT SELECT id FROM tags

SELECT NOT is_default AS nd, id = 1 AS eq FROM customer_addresses

CALL p1(1, @b)

LOAD DATA LOCAL INFILE 'x' INTO TABLE orders FIELDS TERMINATED BY ','

CREATE VIEW v3 AS SELECT id FROM orders WHERE id > 1 WITH CASCADED CHECK OPTION

INSERT INTO tags (id, name) VALUES (1, 'a') RETURNING id

DELETE FROM orders WHERE id = 1 RETURNING id

SELECT o.id FROM orders o CROSS JOIN customers c ON c.id = o.customer_id WHERE c.status = 'x'

SELECT o.id FROM orders o CROSS JOIN customers c USING (id) WHERE c.status = 'x'

SELECT status, COUNT(*) FROM orders GROUP BY status DESC HAVING COUNT(*) > 1

SELECT status, COUNT(*) FROM orders GROUP BY status ASC, customer_id DESC ORDER BY NULL

SELECT id FROM orders INTERSECT ALL SELECT id FROM customers

SELECT id FROM orders EXCEPT DISTINCT SELECT id FROM customers EXCEPT ALL SELECT id FROM tags

SELECT id FROM orders UNION TABLE tags

SELECT o.status SOUNDS LIKE 'x' AS s, o.status REGEXP 'a' AS r, o.id XOR 1 AS x, o.id DIV 2 AS d FROM orders o

SELECT o.status IS TRUE AS a, o.status IS NOT UNKNOWN AS b, o.id IN (1, 2) AS c, o.status LIKE 'x' ESCAPE '!' AS d FROM orders o

SELECT SQL_BIG_RESULT status, COUNT(*) FROM orders GROUP BY status

SELECT ALL status FROM orders o WHERE o.status = 'a' COLLATE utf8mb4_bin OR o.id = 1

SELECT o.id FROM orders o LEFT JOIN (customers c, tags t) ON (c.id = o.customer_id AND t.id = o.id) WHERE t.name IS NULL

SELECT o.id FROM (orders o JOIN customers c ON c.id = o.customer_id) LEFT JOIN tags t ON t.id = o.id

SELECT o.id FROM orders o NATURAL JOIN customers NATURAL RIGHT JOIN tags

SELECT id, status FROM orders ORDER BY FIELD(status, 'a', 'b') DESC, id LIMIT 5, 10

SELECT id FROM orders WHERE status = 'x' LIMIT 1 FOR SHARE OF orders SKIP LOCKED

SELECT id FROM orders FOR SYSTEM_TIME AS OF TIMESTAMP '2026-01-01 00:00:00' WHERE id = 1

SELECT id FROM orders ORDER BY id LIMIT 5 INTO @a

SELECT id, RANK() OVER (PARTITION BY status ORDER BY id DESC) r FROM orders WHERE id > 5 HAVING r = 1 ORDER BY r

SELECT id FROM orders WHERE placed_at BETWEEN '2026-01-01' AND '2026-01-01' + INTERVAL 1 DAY AND status NOT IN ('a')

SELECT post_title FROM wp_posts p INNER JOIN wp_users u ON u.ID = p.post_author WHERE p.post_status = 'publish' AND p.post_type NOT LIKE 'rev%' ORDER BY p.post_date DESC LIMIT 10 OFFSET 20

SELECT JSON_OBJECT('a', id) AS j FROM orders WHERE status <=> NULL AND !(id = 1) OR id && 1

UPDATE LOW_PRIORITY orders SET status = 'x' WHERE id = 1

UPDATE IGNORE orders SET status = 'x' WHERE id = 1 LIMIT 1

UPDATE orders INNER JOIN customers ON customers.id = orders.customer_id SET orders.status = 'x' WHERE customers.status = 'y'

UPDATE orders SET status = IF(id = 1, 'a', 'b'), updated_at = NOW() WHERE id IN (1, 2) ORDER BY id DESC LIMIT 5

DELETE QUICK FROM orders WHERE id = 1 LIMIT 1

DELETE FROM orders FOR PORTION OF valid_period FROM '2026-01-01' TO '2026-02-01' WHERE id = 1

DELETE FROM orders, customers USING orders INNER JOIN customers ON customers.id = orders.customer_id WHERE customers.status = 'x'

INSERT INTO tags (name) SELECT name FROM brands WHERE id > 1 ON DUPLICATE KEY UPDATE name = VALUES(name)

INSERT INTO tags (id, name) SELECT id, name FROM brands UNION SELECT id, name FROM roles

INSERT HIGH_PRIORITY INTO tags (name) VALUES ('a'), (DEFAULT)

WITH a AS (SELECT id FROM orders) UPDATE orders JOIN a ON a.id = orders.id SET status = 'x'

WITH a AS (SELECT id FROM orders WHERE id > 1) DELETE FROM orders WHERE id IN (SELECT id FROM a)

SELECT status, GROUP_CONCAT(id ORDER BY id SEPARATOR '-') ids FROM orders GROUP BY status ORDER BY status LIMIT 3

SELECT id FROM orders PROCEDURE ANALYSE(10, 2000)

CREATE TABLE copy1 AS SELECT id, status FROM orders WHERE id > 1 ORDER BY id

CREATE PROCEDURE p9(IN a INT) BEGIN IF a = 1 THEN SELECT id FROM orders WHERE id = a; ELSEIF a = 2 THEN UPDATE orders SET status = 'x' WHERE id = a; ELSE DELETE FROM orders WHERE id = a; END IF; END

CREATE EVENT ev ON SCHEDULE EVERY 1 DAY DO DELETE FROM carts WHERE updated_at < NOW() - INTERVAL 5 DAY

HANDLER orders READ FIRST WHERE id > 1

INSERT INTO tags (id, name) SELECT b.id, b.name FROM brands b ON DUPLICATE KEY UPDATE name = b.name

INSERT INTO tags (id, name) SELECT id, name FROM brands ON DUPLICATE KEY UPDATE name = 'x'

INSERT IGNORE INTO tags (id, name) SELECT b.id, b.name FROM brands b JOIN roles r ON r.id = b.id ON DUPLICATE KEY UPDATE name = r.name

UPDATE orders o CROSS JOIN customers c ON c.id = o.customer_id SET o.status = 'x'

SELECT o.id FROM orders o INNER JOIN customers c INNER JOIN tags t ON t.id = c.id ON c.id = o.customer_id

SELECT o.id FROM orders AS o CROSS JOIN customers AS c ON c.id = o.customer_id AND c.status = 'x' ORDER BY o.id
