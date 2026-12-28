#!/usr/bin/env bash
# Spike S0 (docs/plans/redis.md §10): three throwaway servers on 127.0.0.1. Never merged, never used by the app.
#   servers.sh up <work folder>     servers.sh down
# The work folder gets the certificate, the ACL files and env.txt with passwords made for this run; it stays out of git.
#   qrm-s0-redis8    redis:8.12.2         16379  TLS only, default user off, ACL users admin and ro
#   qrm-s0-redis62   redis:6.2.24         16380  plain, default user with a password, ACL user ro
#   qrm-s0-valkey    valkey/valkey:9.2.2  16381  plain, default user without a password, ACL user ro
set -euo pipefail
export MSYS_NO_PATHCONV=1
names="qrm-s0-redis8 qrm-s0-redis62 qrm-s0-valkey"

down() {
  for n in $names; do docker rm -f -v "$n" >/dev/null 2>&1 || true; done
  docker network rm qrm-s0 >/dev/null 2>&1 || true
}

if [ "${1:-}" = down ]; then down; echo "removed"; exit 0; fi
[ "${1:-}" = up ] && [ -n "${2:-}" ] || { echo "usage: servers.sh up <work folder> | down"; exit 2; }
down
mkdir -p "$2"; cd "$2"
admin=$(openssl rand -hex 16); ro=$(openssl rand -hex 16)
printf 'ADMIN=%s\nRO=%s\n' "$admin" "$ro" > env.txt

openssl req -x509 -newkey rsa:2048 -nodes -days 30 -subj "/CN=qrm s0 ca" -keyout ca.key -out ca.crt 2>/dev/null
openssl req -newkey rsa:2048 -nodes -subj "/CN=localhost" -keyout server.key -out server.csr 2>/dev/null
printf 'subjectAltName=DNS:localhost,DNS:qrm-s0-redis8,IP:127.0.0.1\n' > san.txt
openssl x509 -req -in server.csr -CA ca.crt -CAkey ca.key -CAcreateserial -days 30 -extfile san.txt -out server.crt 2>/dev/null

rouser="user ro on >$ro ~app:* +@read"
printf 'user default off\nuser admin on >%s ~* &* +@all\n%s\n' "$admin" "$rouser" > redis8.acl
printf 'user default on >%s ~* &* +@all\n%s\n' "$admin" "$rouser" > redis62.acl
printf 'user default on nopass ~* &* +@all\n%s\n' "$rouser" > valkey.acl

common='bind 0.0.0.0
protected-mode no
save ""
appendonly no
databases 16
aclfile /etc/s0/users.acl
'
printf '%sport 0\ntls-port 6379\ntls-cert-file /etc/s0/server.crt\ntls-key-file /etc/s0/server.key\ntls-ca-cert-file /etc/s0/ca.crt\ntls-auth-clients no\nenable-debug-command yes\n' "$common" > redis8.conf
printf '%sport 6379\n' "$common" > redis62.conf
printf '%sport 6379\nenable-debug-command yes\n' "$common" > valkey.conf

docker network create qrm-s0 >/dev/null
run() { # name image port server memory
  local short=${1#qrm-s0-}
  docker create --name "$1" --network qrm-s0 --memory "$5" -p "127.0.0.1:$3:6379" --entrypoint "$4" "$2" /etc/s0/server.conf >/dev/null
  rm -rf "cp-$short"; mkdir -p "cp-$short/s0"
  cp "$short.conf" "cp-$short/s0/server.conf"; cp "$short.acl" "cp-$short/s0/users.acl"
  [ "$short" = redis8 ] && cp server.crt server.key ca.crt "cp-$short/s0/"
  docker cp -q "cp-$short/s0" "$1:/etc/" 2>/dev/null || docker cp "cp-$short/s0" "$1:/etc/" >/dev/null
  docker start "$1" >/dev/null
}
run qrm-s0-redis8  redis:8.12.2        16379 redis-server  2g &
run qrm-s0-redis62 redis:6.2.24        16380 redis-server  2g &
run qrm-s0-valkey  valkey/valkey:9.2.2 16381 valkey-server 3g &
wait
echo "up"
