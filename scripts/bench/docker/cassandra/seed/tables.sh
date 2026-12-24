# Prints the tables of the metadata and completion benchmarks (docs/ARCHITECTURE.md §14, 9.cassandra and 5.cassandra): 600 of 15
# columns in querithm_600, and the first 15 of them again in querithm_15, for what depends on the number of tables.
columns="c1 text, c2 bigint, c3 timestamp"
for c in {4..15}; do case $((c % 3)) in 0) columns+=", c$c text" ;; 1) columns+=", c$c bigint" ;; 2) columns+=", c$c decimal" ;; esac; done
for n in 15 600; do
  echo "DROP KEYSPACE IF EXISTS querithm_$n;"
  echo "CREATE KEYSPACE querithm_$n WITH replication = {'class': 'SimpleStrategy', 'replication_factor': 1};"
  for ((t = 1; t <= n; t++)); do
    printf 'CREATE TABLE querithm_%d.t%03d (%s, PRIMARY KEY ((c1, c2), c3)) WITH CLUSTERING ORDER BY (c3 DESC);\n' "$n" "$t" "$columns"
  done
done
