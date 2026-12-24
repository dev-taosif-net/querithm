-- T1 corpus, CQL: every Monarch rule of cqlLanguage() fires at least once (highlightGolden.test.ts checks it).
CREATE TABLE IF NOT EXISTS shop.orders (id uuid, "Odd ""Name""" text, tags set<text>, props map<text, frozen<list<int>>>, PRIMARY KEY ((id), "Odd ""Name"""))
  WITH CLUSTERING ORDER BY ("Odd ""Name""" DESC) AND comment = 'it''s one' AND compaction = {'class': 'LeveledCompactionStrategy'};
SELECT id, count(*) AS n, props['a'], ttl(tags), 0xCAFE, 0x, 42, 1.5e3, -7, 1h30m, 500ms, 2d FROM shop.orders // a slash comment
WHERE id = 5f2e8400-e29b-41d4-a716-446655440000 AND n >= 1 AND n <= 9 AND n != 3 AND n < 8 AND n > 2 AND tags CONTAINS 'x' AND id IN (?, :id, :"Id") LIMIT 10 ALLOW FILTERING;
UPDATE shop.orders USING TTL 60 SET tags += {'a', 'b'}, tags -= {:gone}, n = n + 1 - 2 * 3 / 4 % 5, props = {'k':now(), 'l'::v, :m : :n}, addr = {street: 'x', zip: {1, 2}} WHERE id = ? IF EXISTS;
INSERT INTO shop.orders (id, a, b, c, d, e) VALUES (uuid(), TRUE, false, NULL, NaN, Infinity) IF NOT EXISTS;
SELECT {/* before a key */ -- and a line comment in an entry
  'a' /* after it */ : 1, // the next entry
  'b': 2 -- the last
} FROM t WHERE c IS NOT NULL AND s LIKE 'x%';
SELECT {5f2e8400-e29b-41d4-a716-446655440000: 0xCAFE, 0xCAFE: 5f2e8400-e29b-41d4-a716-446655440000, $$k$$: $$v$$, "K": "V", 1h30m: 2d, ?: ?, (1, 2): (3, 4),
        {'in a key'}: {'in a value'}, sys.a: sys.b, -1.5: -2.5, 'line' -- comment in a key
        : 1 // comment in a value
        , 'slashes' // comment in a key
        : 2 /* comment in a value */, k k: v v} FROM t;
SELECT {}, { }, {'one'}, {:k: :v}, {TRUE AND view int now() x: FALSE AND view int now() x} FROM t;
CREATE FUNCTION f (i int) CALLED ON NULL INPUT RETURNS int LANGUAGE java AS $$ return "$" + i; /* not a comment */
$$;
/* a comment /* that does * not */ nest */
