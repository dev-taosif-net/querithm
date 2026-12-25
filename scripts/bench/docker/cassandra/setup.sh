#!/bin/bash
# Cassandra fixture roles and seed data (Phase D8), run by start.sh beside the server on every start. The passwords come
# from compose.yml (fixture-only, never valid elsewhere):
#   querithm      superuser: the integration tests' sign-in. The image's default superuser is dropped.
#   querithm_ro   SELECT on the keyspaces querithm, querithm_bench and "QuerithmMixed", and on nothing else: not on
#                 querithm_private, no EXECUTE on functions.
# The seed has three parts, each loaded once per data volume and again when it is not complete (`due` below): the 600 tables of
# the benchmarks, in a start of their own (QUERITHM_SEEDING, see start.sh), then the objects and the 1,000,000 rows. The ready
# marker is written last (compose.yml's health check), never in that first start.
#
# In the three-node cluster (QUERITHM_CLUSTER) there is no seed, only the roles. The first node makes them while it is alone and
# then gives system_auth three replicas; the others copy them when they join, and just wait until the sign-in works.
set -euo pipefail
umask 077
seed=/opt/querithm/seed
work=/tmp/querithm
marks=/var/lib/cassandra/querithm-seed
mkdir -p "$work" "$marks"
say() { echo "querithm: $* (${SECONDS}s)"; }
fail() { echo "querithm: $*" >&2; exit 1; }
quoted() { printf %s "${1//\'/\'\'}"; }

# cqlsh's settings, and one credentials file per role, so no password is on a command line. `validate` does nothing in these
# versions of cqlsh: their driver accepts any certificate. check.sh checks the certificate. The precision shows every digit, so a
# changed number changes the text of `objects_state`.
{
  printf '[ui]\nfloat_precision = 9\ndouble_precision = 17\n[connection]\nhostname = 127.0.0.1\nport = 9042\nrequest_timeout = 120\ntimeout = 20\n'
  [ -z "${QUERITHM_TLS_SAN:-}" ] || printf 'ssl = true\n[ssl]\ncertfile = /var/lib/cassandra/querithm-tls/ca.crt\nvalidate = true\n'
} > "$work/cqlshrc"
credentials() { printf '[plain_text_auth]\nusername = %s\npassword = %s\n' "$2" "$3" > "$work/$1.credentials"; }
credentials default cassandra cassandra
credentials admin querithm "$CASSANDRA_PASSWORD"
credentials ro querithm_ro "$QUERITHM_RO_PASSWORD"
cql() { cqlsh --cqlshrc="$work/cqlshrc" --credentials="$work/$1.credentials" "${@:2}" < /dev/null; }
signs_in() { cql "$1" -e 'SELECT key FROM system.local' > /dev/null 2> "$work/$1.error"; }

until (exec 3<> /dev/tcp/127.0.0.1/9042) 2> /dev/null; do [ "$SECONDS" -lt 600 ] || fail "port 9042 did not open in 600 s"; sleep 1; done
say "port open"
# The default superuser comes after the port: up to 10 s later without compose.yml's start options.
cat > "$work/admin.cql" <<CQL
CREATE ROLE IF NOT EXISTS querithm WITH PASSWORD = '$(quoted "$CASSANDRA_PASSWORD")' AND LOGIN = true AND SUPERUSER = true;
CQL
opened=$SECONDS
until signs_in admin; do
  if [ $((SECONDS - opened)) -gt 120 ]; then
    cat "$work/admin.error" >&2
    fail "no sign-in works. If the password in compose.yml changed, remove this service's data volume"
  fi
  { [ "${QUERITHM_CLUSTER:-first}" = first ] && signs_in default && cql default -f "$work/admin.cql"; } || sleep 1
done
cat > "$work/roles.cql" <<CQL
DROP ROLE IF EXISTS cassandra;
DROP ROLE IF EXISTS querithm_ro; -- made again, so a right that a test gave it and left behind is gone
CREATE ROLE querithm_ro WITH PASSWORD = '$(quoted "$QUERITHM_RO_PASSWORD")' AND LOGIN = true;
CQL
if [ -n "${QUERITHM_CLUSTER:-}" ]; then
  # Once: a node that starts again may be the only one up, and a role is written only when two replicas of three take it.
  if [ "$QUERITHM_CLUSTER" = first ]; then
    until auth=$(cql admin -e "DESCRIBE KEYSPACE system_auth"); do [ "$SECONDS" -lt 600 ] || fail "system_auth cannot be read"; sleep 1; done
    if [[ $auth != *NetworkTopologyStrategy* ]]; then
      cql admin -f "$work/roles.cql"
      cql admin -e "ALTER KEYSPACE system_auth WITH replication = {'class': 'NetworkTopologyStrategy', 'datacenter1': 3}"
    fi
  fi
  touch /tmp/querithm-ready
  say "ready"
  exit 0
fi
if [ -z "${QUERITHM_SEEDING:-}" ]; then
  cql admin -f "$work/roles.cql"
  say "roles ready"
fi

# What a part left in the database, as text: the schema, and the rows or what tells of a change in them.
schema() {
  local kind
  for kind in keyspaces tables columns views indexes types functions aggregates; do echo "SELECT * FROM system_schema.$kind WHERE keyspace_name IN ($1);"; done
}
objects_state() {
  local table tables=(querithm.{all_types,out_of_range,sensor_readings,page_hits,customers} querithm_private.payroll '"QuerithmMixed"."OrderItems"' '"QuerithmMixed".orderitems')
  [[ $CASSANDRA_VERSION == 4.* ]] || tables+=(querithm.documents)
  {
    schema "'querithm', 'querithm_private', 'QuerithmMixed'"
    for table in "${tables[@]}"; do echo "SELECT * FROM $table;"; done
    # As JSON from the server: cqlsh's driver cannot read vectors of text or lists.
    [[ $CASSANDRA_VERSION == 4.* ]] || echo "SELECT JSON * FROM querithm.vector_types;"
  } > "$work/objects_state.cql"
  cql admin -f "$work/objects_state.cql"
}
# 9,225 columns: cqlsh reads 100 rows at a time unless told otherwise.
tables_state() {
  { echo 'PAGING 5000;'; schema "'querithm_15', 'querithm_600'"; } > "$work/tables_state.cql"
  cql admin -f "$work/tables_state.cql"
}
rows_state() {
  schema "'querithm_bench'" > "$work/rows_state.cql"
  cql admin -f "$work/rows_state.cql" && rows_summary
}
# How many rows and values, and the newest write of each column, which any later write moves. In 16 token ranges: the server
# gives a statement about 10 s; with every CPU busy one count over all rows failed 16 times of 16, the ranges 0 of 16. It
# counts in pieces of the client's page size, so cqlsh's 100 would be slow. check.sh runs the same file.
{
  echo 'PAGING 5000;'
  for ((i = -8; i < 8; i++)); do
    echo "SELECT COUNT(*), COUNT(amount), COUNT(price), COUNT(label), MAX(WRITETIME(amount)), MAX(WRITETIME(price)), MAX(WRITETIME(label)) FROM querithm_bench.rows_1m WHERE token(bucket) >= $((i << 60)) AND token(bucket) <= $(((i << 60) + (1 << 60) - 1));"
  done
} > "$work/rows_summary.cql"
rows_summary() {
  local out try
  for try in 1 2 3; do # one range that runs out of time must not cost a good seed
    if out=$(cql admin -f "$work/rows_summary.cql"); then
      grep -E '^ +[0-9]+ \|' <<< "$out"
      return
    fi
  done
  return 1
}

# due <part> <its files>: true when the part must be loaded: not yet on this volume, its files changed, its last load was cut
# short, or a test changed what it left. The part is loaded from copies in $work/<part>, so a file edited meanwhile cannot get
# under the mark. The old mark goes before anything is dropped.
due() {
  local part=$1
  rm -rf "${work:?}/$part"
  mkdir "$work/$part"
  cp "${@:2}" "$work/$part/" || fail "cannot copy the seed files of $part" # `set -e` is off here: due runs in an `if`
  if [ -f "$marks/$part" ] && "${part}_state" > "$work/$part.state" 2> "$work/$part.error" && [ "$(mark "$part")" = "$(cat "$marks/$part")" ]; then return 1; fi
  if [ -f "$marks/$part" ]; then
    say "$part are not as they were loaded: loading them again"
    head -n 5 "$work/$part.error"
  fi
  rm -f "$marks/$part" || fail "cannot remove the mark of $part"
}
mark() { cat "$work/$1"/* "$work/$1.state" | sha256sum; }
loaded() {
  "${1}_state" > "$work/$1.state"
  mark "$1" > "$marks/$1.new"
  mv "$marks/$1.new" "$marks/$1"
}

if due tables "$seed/tables.sh"; then
  if [ -n "${QUERITHM_SEEDING:-}" ]; then
    bash "$work/tables/tables.sh" > "$work/tables.cql"
    cql admin -f "$work/tables.cql"
    nodetool flush
    loaded tables
    say "600 tables made"
  fi
  # Made here they would take 5 minutes: `due` has removed the mark, so the next start is the one that makes them.
  exit 75
fi

objects=("$seed/objects.cql")
[[ $CASSANDRA_VERSION == 4.* ]] || objects+=("$seed/objects-5.0.cql")
if due objects "${objects[@]}"; then
  cql admin -e 'DROP KEYSPACE IF EXISTS querithm; DROP KEYSPACE IF EXISTS querithm_private; DROP KEYSPACE IF EXISTS "QuerithmMixed";'
  for file in "${objects[@]}"; do cql admin -f "$work/objects/${file##*/}"; done
  nodetool flush
  loaded objects
  say "objects loaded"
fi

if due rows "$seed/rows.cql" "$seed/rows.py"; then
  cql admin -e 'DROP KEYSPACE IF EXISTS querithm_bench'
  cql admin -f "$work/rows/rows.cql"
  python3 "$work/rows/rows.py" 9042 "$work/admin.credentials" ${QUERITHM_TLS_SAN:+/var/lib/cassandra/querithm-tls/ca.crt}
  count=$(rows_summary | awk '{ n += $1 } END { print n }') || true
  [ "$count" = 1000000 ] || fail "rows_1m has ${count:-unreadable} rows, not 1000000"
  nodetool flush
  loaded rows
  say "1,000,000 rows loaded"
fi

cat > "$work/grants.cql" <<CQL
GRANT SELECT ON KEYSPACE querithm TO querithm_ro;
GRANT SELECT ON KEYSPACE querithm_bench TO querithm_ro;
GRANT SELECT ON KEYSPACE "QuerithmMixed" TO querithm_ro;
CQL
cql admin -f "$work/grants.cql"
signs_in ro || { cat "$work/ro.error" >&2; fail "querithm_ro cannot sign in"; }
# The server estimates the sizes of tables 30 s after its start and then every 5 minutes: until then rows_1m has no estimate, or
# one of 0 bytes from when its rows were still in memory. Querithm chooses the page of an aggregate by them.
nodetool refreshsizeestimates
touch /tmp/querithm-ready
say "ready"
