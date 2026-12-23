-- The stored 1,000,000-row table of the benchmark (docs/ARCHITECTURE.md §14: first batch, cancel). rows.py makes the rows.
CREATE KEYSPACE querithm_bench WITH replication = {'class': 'SimpleStrategy', 'replication_factor': 1};
CREATE TABLE querithm_bench.rows_1m (
  bucket int,
  id int,
  amount bigint,
  price decimal,
  label text,
  PRIMARY KEY (bucket, id)
) WITH comment = '1,000 partitions of 1,000 rows';
