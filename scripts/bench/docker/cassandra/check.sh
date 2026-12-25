#!/bin/bash
# Checks a healthy Cassandra fixture with cqlsh, from inside its container (Phase D8): sign-in, TLS, what the read-only role
# may do, the seed. It leaves the data as it is, so it can run before and after a restart:
#   f="docker compose -p querithm-fixture -f scripts/bench/docker/compose.yml --profile cassandra"
#   $f exec -T cassandra50 bash /opt/querithm/check.sh
#   $f restart cassandra50 && $f up -d --wait cassandra50 && $f exec -T cassandra50 bash /opt/querithm/check.sh
# On a node of the three-node cluster (--profile cassandra-cluster, cassandra-n1 to cassandra-n3) it checks the cluster instead of the seed.
set -uo pipefail
work=/tmp/querithm
failed=0
cql() { cqlsh --cqlshrc="${rc:-$work/cqlshrc}" --credentials="$work/$1.credentials" "${@:2}" < /dev/null 2>&1; }
# check <what> <text the output must hold> <command…>
check() {
  local out; out=$("${@:3}")
  if [[ $out == *"$2"* ]]; then echo "ok    $1"; else failed=1; printf 'FAIL  %s\n      wanted: %s\n      got: %s\n' "$1" "$2" "$out"; fi
}

check "querithm signs in" "$CASSANDRA_VERSION" cql admin -e 'SELECT release_version FROM system.local'
check "querithm is a superuser" "True" cql admin -e "SELECT is_superuser FROM system_auth.roles WHERE role = 'querithm'"
check "the default superuser is gone" "0 rows" cql admin -e "SELECT role FROM system_auth.roles WHERE role = 'cassandra'"
check "the default superuser cannot sign in" "Provided username cassandra and/or password are incorrect" cql default -e 'SELECT key FROM system.local'

if [ -n "${QUERITHM_CLUSTER:-}" ]; then
  check "three nodes are up" "[3 of 3]" bash -c "nodetool status -r | awk '/^[UD][NLJM] / { all++ } /^UN / { up++ } END { print \"[\" up+0 \" of \" all+0 \"]\" }'"
  check "they agree on the schema" "[1]" bash -c "nodetool describecluster | awk '/Schema versions:/ { on = 1; next } on && /\[/ { n++ } /^Stats for all nodes/ { exit } END { print \"[\" n+0 \"]\" }'"
  check "system_auth has three replicas" "'datacenter1': '3'" cql admin -e "DESCRIBE KEYSPACE system_auth"
  check "all three have the roles" "querithm_ro" cql admin -e "CONSISTENCY ALL; SELECT role FROM system_auth.roles WHERE role = 'querithm_ro'"
  [ "$failed" = 0 ] && echo "all checks passed"
  exit "$failed"
fi

check "querithm_ro reads querithm" "ordinary values" cql ro -e 'SELECT about FROM querithm.all_types WHERE id = 1'
check "querithm_ro reads \"QuerithmMixed\"" "a reserved word" cql ro -e 'SELECT "select" FROM "QuerithmMixed"."OrderItems"'
# Both statements would change nothing if the role had the right by mistake.
check "querithm_ro is refused a write" "has no MODIFY permission" cql ro -e 'DELETE FROM querithm.customers WHERE id = -1'
check "querithm_ro is refused DDL" "has no CREATE permission" cql ro -e 'CREATE TABLE IF NOT EXISTS querithm.customers (id int PRIMARY KEY)'
check "querithm_ro is refused a function" "has no EXECUTE permission" cql ro -e 'SELECT querithm.total_of(id) FROM querithm.customers'
check "querithm_ro is refused querithm_private" "has no SELECT permission" cql ro -e 'SELECT * FROM querithm_private.payroll'

count_rows() { cql admin -f /tmp/querithm/rows_summary.cql | awk '/[Ee]rr/ { print } $2 == "|" && $1 ~ /^[0-9]+$/ { n += $1 } END { print "[" n "]" }'; } # setup.sh wrote the file
check "the 1,000,000-row table is complete" "[1000000]" count_rows
estimated() { cql admin -e "SELECT mean_partition_size, partitions_count FROM system.size_estimates WHERE keyspace_name = 'querithm_bench' AND table_name = 'rows_1m'" | awk '$2 == "|" && $1 ~ /^[1-9][0-9]*$/ && $3 ~ /^[1-9]/ { n = 1 } /[Ee]rr/ { print } END { print "[" n+0 "]" }'; }
check "the server has estimated its size" "[1]" estimated
check "the 600 tables of 15 columns" "9000" cql admin -e "SELECT COUNT(*) FROM system_schema.columns WHERE keyspace_name = 'querithm_600'"
# The option that makes them quickly belongs to the start that makes them: with it a server forgets its schema when it is killed.
# [another option was seen, this one was seen]
server_options() { tr '\0' '\n' < "$(grep -l 'CassandraDaemo[n]' /proc/[0-9]*/cmdline)" | awk '/superuser_setup_delay_ms/ { s = 1 } /flush_local_schema_changes/ { f = 1 } END { print "[" s+0 " " f+0 "]" }'; }
check "the server writes schema changes to disk" "[1 0]" server_options
collectors() { tr '\0' '\n' < "$(grep -l 'CassandraDaemo[n]' /proc/[0-9]*/cmdline)" | awk '/^-XX:.Use(G1|ConcMarkSweep|Parallel|Par.*)GC$/ { print "[" $0 "]" }'; }
check "it collects its garbage with G1" "[-XX:+UseG1GC]" collectors # 4.1's own choice stands still for up to a minute (start.sh)
check "seven rows of every type" "(7 rows)" cql admin -e 'SELECT id FROM querithm.all_types'
check "counters" "-7" cql admin -e "SELECT hits FROM querithm.page_hits WHERE page = '/home'"
check "the materialized view" "(2 rows)" cql admin -e "SELECT name FROM querithm.customers_by_city WHERE city = 'Dhaka'"
check "a secondary index" "Bob" cql admin -e "SELECT name FROM querithm.customers WHERE email = 'bob@example.com'"
check "the SASI index" "Chen" cql admin -e "SELECT name FROM querithm.customers WHERE name LIKE '%he%'"
check "the aggregate" "6" cql admin -e 'SELECT querithm.total_of(id) FROM querithm.customers'
if [[ $CASSANDRA_VERSION != 4.* ]]; then
  check "an SAI index" "(2 rows)" cql admin -e "SELECT title FROM querithm.documents WHERE category = 'guide'"
  check "the vector index" "(2 rows)" cql admin -e 'SELECT title FROM querithm.documents ORDER BY embedding ANN OF [1, 2, 0] LIMIT 2'
fi

if [ -n "${QUERITHM_TLS_SAN:-}" ]; then
  ca=/var/lib/cassandra/querithm-tls/ca.crt
  # cqlsh signs in over TLS here (every check above), but the driver inside it never verifies the certificate, whatever
  # cqlshrc says (3.29.0 writes cert_reqs into the wrong field of Python's SSLContext). So Python verifies it: CA, then name.
  handshake() { python3 -c 'import socket, ssl, sys
try: print(ssl.create_default_context(cafile=sys.argv[1]).wrap_socket(socket.create_connection(("127.0.0.1", 9042), 10), server_hostname=sys.argv[2]).version())
except ssl.SSLError as e: print(e)' "$1" "$2"; }
  for name in ${QUERITHM_TLS_SAN//,/ }; do check "the certificate is valid for ${name#*:}" "TLSv1.3" handshake "$ca" "${name#*:}"; done
  check "the certificate is refused for another name" "Hostname mismatch" handshake "$ca" example.com
  rm -f "$work/other.p12"
  keytool -genkeypair -alias other -keyalg EC -keystore "$work/other.p12" -storetype PKCS12 -storepass:file "${ca%/*}/store.pass" -dname "CN=Another CA" -ext bc:c 2> /dev/null
  keytool -exportcert -rfc -alias other -keystore "$work/other.p12" -storepass:file "${ca%/*}/store.pass" > "$work/other-ca.crt" 2> /dev/null
  check "the certificate is refused with another CA" "certificate verify failed" handshake "$work/other-ca.crt" localhost
  sed 's|^ssl = true|ssl = false|' "$work/cqlshrc" > "$work/plain.cqlshrc"
  rc=$work/plain.cqlshrc check "a connection without TLS is refused" "Connection error" cql admin -e 'SELECT key FROM system.local'
  check "the CA's private key was not kept" "[ca.crt names server.p12 store.pass]" bash -c "echo [\$(ls -A ${ca%/*} | xargs)]"
fi
[ "$failed" = 0 ] && echo "all checks passed"
exit "$failed"
