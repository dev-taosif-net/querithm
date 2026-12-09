#!/bin/bash
# CockroachDB fixture setup (Phase D6). The image's entrypoint runs this once, after it created the database, the admin
# user and the dev certificates (COCKROACH_* in compose.yml), with the init node's URL in /cockroach/server.url. A
# bind-mounted file is executable on Docker Desktop, so the entrypoint runs it (not sources it) and its helpers are not
# here: the CLI is called directly. The marker at the end tells the healthcheck the setup finished. The passwords come
# from compose.yml (fixture-only, never valid elsewhere):
#   querithm      admin (COCKROACH_USER): the integration tests' sign-in.
#   querithm_ro   least privileged: CONNECT on querithm and SELECT on querithm.public.ro_t only (permission tests).
# Telemetry stays off (owner decision 2026-10-31: no license or telemetry key): COCKROACH_SKIP_ENABLING_DIAGNOSTIC_REPORTING
# keeps the node from turning it on, and the cluster setting below records it.
set -euo pipefail
/cockroach/cockroach sql --url="$(cat /cockroach/server.url)" --database=querithm \
  -e "SET CLUSTER SETTING diagnostics.reporting.enabled = false" \
  -e "CREATE USER IF NOT EXISTS querithm_ro WITH PASSWORD '${QUERITHM_RO_PASSWORD}'" \
  -e "CREATE TABLE IF NOT EXISTS querithm.public.ro_t (id INT8 PRIMARY KEY, label STRING)" \
  -e "UPSERT INTO querithm.public.ro_t VALUES (1, 'one'), (2, 'two')" \
  -e "GRANT CONNECT ON DATABASE querithm TO querithm_ro" \
  -e "GRANT SELECT ON TABLE querithm.public.ro_t TO querithm_ro"
touch /tmp/querithm-ready
