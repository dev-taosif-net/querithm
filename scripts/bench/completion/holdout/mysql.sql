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
