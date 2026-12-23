-- Cassandra fixture objects for 4.1 and 5.0 (Phase D8). Loaded once by setup.sh, which drops the three keyspaces first.
-- A new table also goes into the list in setup.sh's objects_state, or a change of its rows is not seen.
-- Values come from the spike's type sheet (docs/plans/cassandra.md §10). What only 5.0 has is in objects-5.0.cql.
CREATE KEYSPACE querithm WITH replication = {'class': 'SimpleStrategy', 'replication_factor': 1};
USE querithm;

CREATE TYPE addr (street text, zip int, tags frozen<set<text>>);
CREATE TYPE person ("Full Name" text, home frozen<addr>, moves list<frozen<addr>>, since duration);

-- Every type but counter (page_hits) and vector (objects-5.0.cql).
CREATE TABLE all_types (
  id int PRIMARY KEY,
  about text,
  c_ascii ascii,
  c_text text,
  c_varchar varchar,
  c_tinyint tinyint,
  c_smallint smallint,
  c_int int,
  c_bigint bigint,
  c_varint varint,
  c_float float,
  c_double double,
  c_decimal decimal,
  c_boolean boolean,
  c_blob blob,
  c_uuid uuid,
  c_timeuuid timeuuid,
  c_inet inet,
  c_timestamp timestamp,
  c_date date,
  c_time time,
  c_duration duration,
  c_list list<int>,
  c_set set<text>,
  c_map map<text, int>,
  c_frozen_list frozen<list<int>>,
  c_nested list<frozen<map<text, frozen<set<int>>>>>,
  c_tuple tuple<int, text>,
  c_tuple8 tuple<int, int, int, int, int, int, int, int>,
  c_udt addr,
  c_frozen_udt frozen<person>,
  c_custom 'org.apache.cassandra.db.marshal.LexicalUUIDType'
) WITH comment = 'One column per type';

INSERT INTO all_types (id, about, c_ascii, c_text, c_varchar, c_tinyint, c_smallint, c_int, c_bigint, c_varint, c_float, c_double, c_decimal, c_boolean, c_blob,
  c_uuid, c_timeuuid, c_inet, c_timestamp, c_date, c_time, c_duration, c_list, c_set, c_map, c_frozen_list, c_nested, c_tuple, c_tuple8, c_udt, c_frozen_udt, c_custom)
VALUES (1, 'ordinary values', 'abc', 'héllo 🦀 it''s', 'x', 1, 2, 3, 4, 123456789012345678901234567890, 0.1, 123456789.123456789, 1.10, true, 0x00ff10,
  123e4567-e89b-42d3-a456-426614174000, 50554d6e-29bb-11e5-b345-feff819cdc9f, '127.0.0.1', '2011-02-03 04:05:06.789+0000', '2020-02-29', '12:34:56.7', 1y2mo3w4d5h6m7s8ms9us10ns,
  [3, 1, 1], {'b', 'a', 'it''s'}, {'a': 1, 'b': 2}, [1], [{'a': {1, 2}}, {}], (1, 'a'), (1, 2, 3, 4, 5, 6, 7, 8), {street: 'Main', zip: 12, tags: {'a', 'b'}},
  {"Full Name": 'Ann', home: {street: 'Main', zip: 1, tags: null}, moves: [{street: 'Old', zip: 2, tags: {}}], since: 1y}, 0x123e4567e89b42d3a456426614174000);

INSERT INTO all_types (id, about, c_text, c_tinyint, c_smallint, c_int, c_bigint, c_varint, c_float, c_double, c_decimal, c_boolean, c_inet, c_timestamp, c_date, c_time, c_duration, c_tuple)
VALUES (2, 'smallest values', '', -128, -32768, -2147483648, -9223372036854775808, -123456789012345678901234567890123456789012345678901234567890, 1.4E-45, 4.9E-324,
  0.0000000000000000000000000000000000000001, false, '::1', '0001-01-01 00:00:00.000+0000', '0001-01-01', '00:00:00', -1mo2d3h, (null, 'a'));

INSERT INTO all_types (id, about, c_tinyint, c_smallint, c_int, c_bigint, c_varint, c_float, c_double, c_decimal, c_inet, c_timestamp, c_date, c_time, c_duration, c_tuple)
VALUES (3, 'largest values', 127, 32767, 2147483647, 9223372036854775807, 123456789012345678901234567890123456789012345678901234567890123456789012345678901234567890, 3.4028235E38,
  1.7976931348623157E308, 1.2345678901234567890123456789012345678901, '2001:db8::ff00:42:8329', '9999-12-31 23:59:59.999+0000', '9999-12-31', '23:59:59.999999999',
  2147483647mo2147483647d9223372036854775807ns, (1, null));

INSERT INTO all_types (id, about, c_float, c_double, c_decimal, c_timestamp) VALUES (4, 'NaN, a decimal in scientific form, a time before 1970', NaN, NaN, 1E+3, '1969-12-31 23:59:59.999+0000');
INSERT INTO all_types (id, about, c_float, c_double) VALUES (5, 'infinity', Infinity, -Infinity);
INSERT INTO all_types (id, about) VALUES (6, 'every value null');

-- Zero bytes is a value of its own, not null; tinyint, smallint, date, time and duration refuse it.
INSERT INTO all_types (id, about, c_ascii, c_text, c_int, c_bigint, c_varint, c_float, c_double, c_decimal, c_boolean, c_blob, c_uuid, c_timeuuid, c_inet, c_timestamp, c_frozen_list, c_tuple)
VALUES (7, 'every value empty', '', '', blobAsInt(0x), blobAsBigint(0x), blobAsVarint(0x), blobAsFloat(0x), blobAsDouble(0x), blobAsDecimal(0x), blobAsBoolean(0x), 0x,
  blobAsUuid(0x), blobAsTimeuuid(0x), blobAsInet(0x), blobAsTimestamp(0x), [], (blobAsInt(0x), ''));

-- Dates and times .NET cannot hold: a table of its own, because reading one ends the result with an error (plan §5.4).
-- A date is written as its number of days, with 1970-01-01 at 2^31: the server reads no text for the year 10000.
CREATE TABLE out_of_range (id int PRIMARY KEY, about text, ts timestamp, d date);
INSERT INTO out_of_range (id, about, ts, d) VALUES (1, 'the year 10000', 253402300800000, 2150416545);
INSERT INTO out_of_range (id, about, ts, d) VALUES (2, 'before year 1', -62135596800001, 2146764485);
INSERT INTO out_of_range (id, about, ts, d) VALUES (3, 'the last there is', 9223372036854775807, 4294967295);
INSERT INTO out_of_range (id, about, ts, d) VALUES (4, 'the first there is', -9223372036854775808, 0);

-- A partition key of two columns, two clustering columns in different directions, static columns.
CREATE TABLE sensor_readings (
  site text,
  day date,
  at timestamp,
  sensor int,
  value double,
  note text,
  site_name text static,
  opened date static,
  PRIMARY KEY ((site, day), at, sensor)
) WITH CLUSTERING ORDER BY (at DESC, sensor ASC) AND comment = 'Readings of one site and day, newest first';
INSERT INTO sensor_readings (site, day, site_name, opened) VALUES ('north', '2026-01-01', 'North mill', '2019-05-01');
INSERT INTO sensor_readings (site, day, at, sensor, value, note) VALUES ('north', '2026-01-01', '2026-01-01 08:00:00+0000', 1, 20.5, null);
INSERT INTO sensor_readings (site, day, at, sensor, value, note) VALUES ('north', '2026-01-01', '2026-01-01 08:00:00+0000', 2, 21.25, 'checked');
INSERT INTO sensor_readings (site, day, at, sensor, value, note) VALUES ('north', '2026-01-01', '2026-01-01 09:00:00+0000', 1, 22, null);
INSERT INTO sensor_readings (site, day, at, sensor, value, note) VALUES ('north', '2026-01-02', '2026-01-02 08:00:00+0000', 1, 19.75, null);
-- A partition with static values only: one row, its clustering columns null.
INSERT INTO sensor_readings (site, day, site_name) VALUES ('south', '2026-01-01', 'South mill');

CREATE TABLE page_hits (page text, day date, hits counter, PRIMARY KEY (page, day));
UPDATE page_hits SET hits = hits + 5 WHERE page = '/home' AND day = '2026-01-01';
UPDATE page_hits SET hits = hits - 7 WHERE page = '/home' AND day = '2026-01-02';

CREATE TABLE customers (id int PRIMARY KEY, name text, email text, city text, tags set<text>, attributes map<text, text>);
CREATE INDEX customers_email ON customers (email);
CREATE INDEX customers_tags ON customers (tags);
CREATE INDEX customers_attribute_names ON customers (KEYS(attributes));
CREATE CUSTOM INDEX customers_name_sasi ON customers (name) USING 'org.apache.cassandra.index.sasi.SASIIndex' WITH OPTIONS = {'mode': 'CONTAINS'};
CREATE MATERIALIZED VIEW customers_by_city AS
  SELECT id, city, name FROM customers WHERE city IS NOT NULL AND id IS NOT NULL
  PRIMARY KEY (city, id) WITH CLUSTERING ORDER BY (id DESC);
INSERT INTO customers (id, name, email, city, tags, attributes) VALUES (1, 'Ann', 'ann@example.com', 'Dhaka', {'new'}, {'level': 'gold'});
INSERT INTO customers (id, name, email, city, tags, attributes) VALUES (2, 'Bob', 'bob@example.com', 'Khulna', {'new', 'press'}, {});
INSERT INTO customers (id, name, email, city) VALUES (3, 'Chen', 'chen@example.com', 'Dhaka');

-- Two functions of one name with different arguments, and an aggregate.
CREATE FUNCTION add_to(total bigint, value int) CALLED ON NULL INPUT RETURNS bigint LANGUAGE java AS $$ return value == null ? total : Long.valueOf(total + value); $$;
CREATE FUNCTION add_to(total double, value double) RETURNS NULL ON NULL INPUT RETURNS double LANGUAGE java AS 'return total + value;';
CREATE AGGREGATE total_of(int) SFUNC add_to STYPE bigint INITCOND 0;

-- Names that need quotes, and two tables whose names differ only by case.
CREATE KEYSPACE "QuerithmMixed" WITH replication = {'class': 'SimpleStrategy', 'replication_factor': 1};
CREATE TYPE "QuerithmMixed"."ItemKind" ("Code" int, "Long Name" text);
CREATE TABLE "QuerithmMixed"."OrderItems" (
  "OrderId" int,
  "Line No" int,
  "select" text,
  "Unit Price" decimal,
  "say ""hi""" text,
  "Kind" frozen<"ItemKind">,
  PRIMARY KEY ("OrderId", "Line No")
);
CREATE INDEX "OrderItems_Price" ON "QuerithmMixed"."OrderItems" ("Unit Price");
INSERT INTO "QuerithmMixed"."OrderItems" ("OrderId", "Line No", "select", "Unit Price", "say ""hi""", "Kind") VALUES (1, 1, 'a reserved word', 9.90, 'quotes', {"Code": 7, "Long Name": 'Seven'});
CREATE TABLE "QuerithmMixed".orderitems (id int PRIMARY KEY, note text);
INSERT INTO "QuerithmMixed".orderitems (id, note) VALUES (1, 'the lower-case table');

-- Not granted to querithm_ro.
CREATE KEYSPACE querithm_private WITH replication = {'class': 'SimpleStrategy', 'replication_factor': 1};
CREATE TABLE querithm_private.payroll (id int PRIMARY KEY, amount decimal);
INSERT INTO querithm_private.payroll (id, amount) VALUES (1, 100.00);
