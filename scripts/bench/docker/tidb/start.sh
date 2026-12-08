#!/bin/bash
# Phase D7 TiDB fixture entrypoint (development only). Mints a throwaway self-signed server certificate inside the container
# on every start (CN=localhost; SANs localhost, the compose service names and 127.0.0.1), so no key is ever committed: tests
# read the certificate from the TLS handshake and use it as the profile's CA file. Then runs tidb-server with the given
# store. The first bootstrap sets root's password from TIDB_ROOT_PASSWORD (compose.yml holds the fixture's credentials,
# CLAUDE.md §3) and creates the test database.
set -euo pipefail
tls=/tmp/querithm-tls
mkdir -p "$tls"
if [ ! -s "$tls/server.pem" ]; then
  openssl req -x509 -newkey rsa:2048 -nodes -days 3650 -subj "/CN=localhost" \
    -addext "subjectAltName=DNS:localhost,DNS:tidb,DNS:tidb-cluster,DNS:tidb-cluster-2,IP:127.0.0.1" \
    -addext "basicConstraints=critical,CA:TRUE" -addext "keyUsage=critical,digitalSignature,keyEncipherment,keyCertSign" \
    -addext "extendedKeyUsage=serverAuth" -keyout "$tls/server-key.pem" -out "$tls/server.pem" 2>/dev/null
fi
init=/tmp/querithm-init.sql
printf "ALTER USER 'root'@'%%' IDENTIFIED BY '%s';\nCREATE DATABASE IF NOT EXISTS querithm;\n" "${TIDB_ROOT_PASSWORD:?TIDB_ROOT_PASSWORD is not set}" > "$init"
exec /tidb-server --config=/opt/querithm/tidb.toml --initialize-sql-file="$init" "$@"
