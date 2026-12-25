#!/bin/bash
# Cassandra fixture entrypoint (Phase D8, development only). The official image has no init folder and no variables for
# users or TLS, so this script, as the container's first process:
#   1. writes the fixture's settings into cassandra.yaml: password sign-in, the authorizer, materialized views, Java
#      functions and SASI indexes on, no snapshot on DROP or TRUNCATE, and role caches of 0.2 s instead of 2 s: a test sees its
#      GRANT soon. Not 0: the server then reads the roles again for every statement of a batch;
#   2. with QUERITHM_TLS_SAN set, makes a CA and a server certificate for those names (once, kept in the data volume) and
#      lets port 9042 accept TLS only. Nothing is committed; tests read the CA with `docker exec … cat $tls/ca.crt`;
#   3. has 4.1 collect its garbage as 5.0 does, with G1 (below);
#   4. starts the image's own entrypoint, and setup.sh beside it: roles, seed data, then the ready marker. The 600 tables of the
#      benchmarks are made in a start of their own before that one, with an option that must never stay on (below).
# With QUERITHM_CLUSTER set the container is one node of the three-node cluster, and signs users in with the other two down.
# It stays the first process on purpose. Cassandra answers an out-of-memory error with `kill -9` on itself, and Linux ignores
# that signal for a container's first process: the broken node would stay up. This way the container ends when Java ends.
# Safe to run again (container restart, or a new container on the same volume).
set -euo pipefail
: "${CASSANDRA_PASSWORD:?CASSANDRA_PASSWORD is not set}" "${QUERITHM_RO_PASSWORD:?QUERITHM_RO_PASSWORD is not set}"
data=/var/lib/cassandra
tls=$data/querithm-tls
yaml=$CASSANDRA_CONF/cassandra.yaml
trap 'exit 143' TERM INT # until the server runs: Linux ignores a signal the first process has no handler for
rm -f /tmp/querithm-ready /tmp/querithm-failed /tmp/querithm-again
# Always from the image's own file: the image's entrypoint rewrites the yaml in place, and a kill meanwhile leaves it empty.
[ -f "$yaml.image" ] || { cp "$yaml" "$yaml.new"; mv "$yaml.new" "$yaml.image"; }
cp "$yaml.image" "$yaml"

# Replaces a top-level `key: value` line. The key must be there: a renamed setting stops the fixture instead of being lost.
set_key() {
  grep -q "^$1:" "$yaml" || { echo "querithm: cassandra.yaml has no $1" >&2; exit 1; }
  sed -i "s|^$1:.*|$1: $2|" "$yaml"
}

make_certificate() {
  local tmp pass
  [ "$(cat "$tls/names" 2>/dev/null)" = "$QUERITHM_TLS_SAN" ] && return
  rm -f "$tls/names" # first: without it the folder does not count as complete
  rm -rf "$tls" "$data"/.querithm-tls.*
  tmp=$(mktemp -d "$data/.querithm-tls.XXXXXX")
  pass=$tmp/store.pass
  od -An -N24 -tx1 /dev/urandom | tr -d ' \n' > "$pass"
  # The image has no openssl command, only Java's keytool.
  local ca=(-keystore "$tmp/ca.p12" -storetype PKCS12 -storepass:file "$pass") node=(-keystore "$tmp/server.p12" -storetype PKCS12 -storepass:file "$pass")
  keytool -genkeypair -alias ca "${ca[@]}" -keyalg RSA -keysize 2048 -validity 3650 -dname "CN=Querithm Cassandra fixture CA" \
    -ext bc:critical=ca:true -ext ku:critical=keyCertSign,cRLSign
  keytool -exportcert -rfc -alias ca "${ca[@]}" -file "$tmp/ca.crt"
  keytool -genkeypair -alias node "${node[@]}" -keyalg RSA -keysize 2048 -validity 3650 -dname "CN=localhost"
  keytool -certreq -alias node "${node[@]}" -file "$tmp/node.csr"
  keytool -gencert -rfc -alias ca "${ca[@]}" -infile "$tmp/node.csr" -outfile "$tmp/node.crt" -validity 3650 -ext "san=$QUERITHM_TLS_SAN" -ext eku=serverAuth
  keytool -importcert -noprompt -alias ca "${node[@]}" -file "$tmp/ca.crt"
  keytool -importcert -noprompt -alias node "${node[@]}" -file "$tmp/node.crt"
  rm "$tmp/ca.p12" "$tmp/node.csr" "$tmp/node.crt" # the CA's key is not needed again
  printf %s "$QUERITHM_TLS_SAN" > "$tmp/names"
  chmod 755 "$tmp"
  chmod 600 "$pass" "$tmp/server.p12"
  mv "$tmp" "$tls"
}

set_key authenticator PasswordAuthenticator
set_key authorizer CassandraAuthorizer
set_key roles_validity 200ms
set_key permissions_validity 200ms
set_key credentials_validity 200ms
set_key auto_snapshot false
set_key materialized_views_enabled true
set_key user_defined_functions_enabled true
set_key sasi_indexes_enabled true
if [ -n "${QUERITHM_CLUSTER:-}" ]; then
  # No role changes there. Read again for nearly every statement, a role would keep all of them waiting for a node that is paused.
  set_key roles_validity 1h
  # Roles are read from two replicas of three by default: the last node standing would sign nobody in. The line is a comment there.
  grep -q '^# auth_read_consistency_level:' "$yaml" || { echo "querithm: cassandra.yaml has no auth_read_consistency_level" >&2; exit 1; }
  sed -i 's/^# auth_read_consistency_level:.*/auth_read_consistency_level: LOCAL_ONE/' "$yaml"
fi
if [ -n "${QUERITHM_TLS_SAN:-}" ]; then
  make_certificate
  # The whole block is replaced, up to its first empty line: server_encryption_options has keys of the same names.
  awk -v store="$tls/server.p12" -v passfile="$tls/store.pass" '
    BEGIN { getline pass < passfile }
    /^client_encryption_options:/ { print; print "  enabled: true\n  optional: false\n  keystore: " store "\n  keystore_password: " pass "\n  store_type: PKCS12\n  require_client_auth: false"; skip = 1; next }
    skip && /^$/ { skip = 0 }
    !skip { print }' "$yaml" > "$yaml.new"
  mv "$yaml.new" "$yaml"
fi

# 4.1 comes with Java's older collectors, and its options file holds the settings for G1 as comments. With the older ones this
# node stood still for 25 to 33 s ten times in one day of tests here ("ParNew GC in …ms" in its log), and for 58 s in CI on
# 2026-12-25, where a test met the 30 s connect timeout. 5.0, with G1, never logged a long one under the same tests.
if [[ "${CASSANDRA_VERSION:?}" == 4.* ]]; then
  gc=$CASSANDRA_CONF/jvm11-server.options
  sed -i -E 's/^-XX:(\+UseConcMarkSweepGC|[+]?CMS|\+UseCMS|SurvivorRatio|MaxTenuringThreshold)/#&/; s/^#(-XX:(\+UseG1GC|\+ParallelRefProcEnabled|G1HeapRegionSize=16m|G1RSetUpdatingPauseTimePercent=5|MaxGCPauseMillis=300))$/\1/' "$gc"
  grep -q '^-XX:+UseG1GC$' "$gc" && ! grep -q '^-XX:.*\(CMS\|ConcMark\)' "$gc" || { echo "querithm: jvm11-server.options has other collector settings than expected" >&2; exit 1; }
fi

# No heap dump on out-of-memory: 600 MB and more in the container's own layer, and nobody reads it.
options="${JVM_EXTRA_OPTS:-} -XX:-HeapDumpOnOutOfMemoryError"
server= stopping=
trap 'stopping=1; [ -z "$server" ] || kill -TERM "$server" 2>/dev/null || true' TERM INT

# Runs the server with setup.sh beside it, until the server ends. setup.sh ends with 75 when another start must follow, and any
# other failure ends the container, so `up --wait` reports it at once instead of waiting out the health check. A server that does
# not end within 30 s is killed.
run_server() {
  rm -f /tmp/querithm-again
  docker-entrypoint.sh cassandra -f &
  server=$!
  [ -z "$stopping" ] || kill -TERM "$server" # the stop came between two starts
  {
    result=0
    bash /opt/querithm/setup.sh || result=$?
    if [ "$result" != 0 ]; then
      if [ "$result" = 75 ]; then touch /tmp/querithm-again; else touch /tmp/querithm-failed; fi
      kill -TERM "$server"
      for ((i = 0; i < 30; i++)); do sleep 1; kill -0 "$server" 2>/dev/null || exit 0; done
      kill -KILL "$server"
    fi
  } &
  code=0
  wait "$server" || code=$?
  while kill -0 "$server" 2>/dev/null; do code=0; wait "$server" || code=$?; done # a trapped signal ends `wait` early
}

# A table takes about 0.5 s to make, since the server writes each schema change to disk; kept in memory it takes 0.02 s, but a
# server that ends before `nodetool flush` then forgets its whole schema. So the 600 tables get a start of their own: setup.sh
# makes them, flushes, writes their mark and asks for the start that serves. Killed at any moment, no mark is left without its
# tables, and a start that serves never has the option (check.sh looks). Three starts are the most: one that finds the tables
# changed, one that makes them, one that serves.
for starts in 1 2 3; do
  export JVM_EXTRA_OPTS=$options QUERITHM_SEEDING=
  if [ -z "${QUERITHM_CLUSTER:-}" ] && [ ! -f "$data/querithm-seed/tables" ]; then
    export JVM_EXTRA_OPTS="$options -Dcassandra.test.flush_local_schema_changes=false" QUERITHM_SEEDING=1
  fi
  run_server
  [ -f /tmp/querithm-again ] && [ -z "$stopping" ] || break
  [ "$starts" -lt 3 ] || { echo "querithm: the 600 tables are not as they were made, after three starts" >&2; touch /tmp/querithm-failed; }
done
[ ! -f /tmp/querithm-failed ] || [ -n "$stopping" ] || code=1 # a stop from outside makes a running setup fail too
echo "querithm: Cassandra ended with code $code"
exit "$code"
