#!/bin/bash
# ClickHouse fixture users (Phase D5), run by the image's entrypoint on every start, signed in as the admin user
# (querithm). Development credentials only, read from compose.yml; they never work outside the local fixture.
# querithm_ro: read-only (readonly = 1: reads only and may change no setting) with SELECT on the test database, for the
# read-only and least-privilege tests.
set -e
ch() { clickhouse-client --host 127.0.0.1 --port "${NATIVE_PORT:-9000}" -u "$CLICKHOUSE_USER" --password "$CLICKHOUSE_PASSWORD" -q "$1"; }
ch "CREATE USER IF NOT EXISTS querithm_ro IDENTIFIED WITH sha256_password BY '${QUERITHM_RO_PASSWORD}' SETTINGS readonly = 1"
ch "GRANT SELECT ON querithm.* TO querithm_ro"
