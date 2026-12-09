#!/bin/bash
# ClickHouse fixture TLS (Phase D5): a self-signed certificate made inside the container on its first start, for the
# names the tests dial — localhost and 127.0.0.1 from the host, clickhouse from the SSH bastion on the compose network —
# so no private key is ever committed. Tests read the certificate from the HTTPS handshake itself and pin it as the CA
# file (Querithm's "CA file" setting); a later start reuses it. Then the image's own entrypoint runs as usual.
set -e
dir=/var/lib/clickhouse/querithm-tls
if [ ! -s "$dir/server.crt" ]; then
  mkdir -p "$dir"
  openssl req -x509 -newkey rsa:2048 -nodes -days 3650 -subj "/CN=localhost" \
    -addext "subjectAltName=DNS:localhost,DNS:clickhouse,IP:127.0.0.1" \
    -addext "extendedKeyUsage=serverAuth" \
    -keyout "$dir/server.key" -out "$dir/server.crt" 2>/dev/null
  chown -R clickhouse:clickhouse "$dir"
  chmod 600 "$dir/server.key"
fi
exec /entrypoint.sh "$@"
