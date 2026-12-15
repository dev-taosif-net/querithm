#!/bin/bash
# A streaming standby of postgres-many (activity monitor health: replication lag). Copied fresh on the container's first
# start; the password is the fixture's, from the container's environment.
set -e
export PGPASSWORD="$POSTGRES_PASSWORD"
if [ ! -s "$PGDATA/PG_VERSION" ]; then
  install -d -o postgres -g postgres -m 700 "$PGDATA"
  until gosu postgres pg_basebackup -h postgres-many -U postgres -D "$PGDATA" -R -X stream -d "host=postgres-many user=postgres application_name=it_standby"; do
    find "$PGDATA" -mindepth 1 -delete; sleep 1
  done
fi
exec gosu postgres postgres -c max_connections=1300 -c shared_buffers=64MB
