#!/bin/bash
# Activity monitor fixture (compose profile `monitor-extra`, MonitorExtraTests HE6 for SQL Server): starts this SQL Server
# (mssql-ag-2) and joins it, with mssql-ag-1, to a CLUSTER_TYPE = NONE availability group `qag` holding `qag_db`
# (asynchronous commit, automatic seeding, no cluster manager). Both servers run with MSSQL_ENABLE_HADR=1. The endpoints
# authenticate with one certificate made on mssql-ag-1 and copied here as binary through T-SQL (no shared files).
# Idempotent: a restarted container that already holds the group only starts SQL Server. Development credentials only.
set -u -o pipefail
SQLCMD=$(ls /opt/mssql-tools18/bin/sqlcmd /opt/mssql-tools/bin/sqlcmd 2>/dev/null | head -1)
PRIMARY=mssql-ag-1
# The certificate's private key travels encrypted by this password; the fixture's own, never used outside Docker.
CERT_PASSWORD="$MSSQL_SA_PASSWORD"

/opt/mssql/bin/sqlservr &
server=$!
# bash is PID 1 here and ignores SIGTERM: pass `docker compose stop` on to SQL Server, so it shuts down cleanly.
trap 'kill -TERM "$server" 2> /dev/null' TERM INT

sql() { # host, statement: one value per line (-y 0: no headers, and no cut at 256 characters)
  "$SQLCMD" -C -b -S "$1" -U sa -P "$MSSQL_SA_PASSWORD" -y 0 -Q "SET NOCOUNT ON; $2" | tr -d ' \r'
}

up() {
  for _ in $(seq 1 120); do sql "$1" "SELECT 1" > /dev/null 2>&1 && return 0; sleep 2; done
  echo "secondary.sh: $1 did not take a login in 240 s" >&2
  return 1
}

principal() { # host: the master key, the endpoint login and the user that owns the certificate
  sql "$1" "IF NOT EXISTS (SELECT 1 FROM sys.symmetric_keys WHERE name = '##MS_DatabaseMasterKey##') CREATE MASTER KEY ENCRYPTION BY PASSWORD = '$CERT_PASSWORD';
    IF NOT EXISTS (SELECT 1 FROM sys.sql_logins WHERE name = 'qag_login') CREATE LOGIN qag_login WITH PASSWORD = '$CERT_PASSWORD';
    IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE name = 'qag_user') CREATE USER qag_user FOR LOGIN qag_login;"
}

endpoint() { # host
  sql "$1" "IF NOT EXISTS (SELECT 1 FROM sys.endpoints WHERE name = 'qag_endpoint')
      CREATE ENDPOINT qag_endpoint STATE = STARTED AS TCP (LISTENER_PORT = 5022)
      FOR DATABASE_MIRRORING (ROLE = ALL, AUTHENTICATION = CERTIFICATE qag_cert, ENCRYPTION = REQUIRED ALGORITHM AES);
    GRANT CONNECT ON ENDPOINT::qag_endpoint TO qag_login;"
}

join() {
  up localhost && up "$PRIMARY" || return 1
  [ "$(sql localhost "SELECT COUNT(*) FROM sys.availability_groups WHERE name = 'qag'")" = "1" ] && return 0
  principal "$PRIMARY" && principal localhost || return 1
  sql "$PRIMARY" "IF NOT EXISTS (SELECT 1 FROM sys.certificates WHERE name = 'qag_cert')
    CREATE CERTIFICATE qag_cert AUTHORIZATION qag_user WITH SUBJECT = 'querithm fixture availability group', EXPIRY_DATE = '2099-12-31';" || return 1
  local cert key
  cert=$(sql "$PRIMARY" "SELECT CONVERT(varchar(max), CERTENCODED(CERT_ID('qag_cert')), 1)") || return 1
  key=$(sql "$PRIMARY" "SELECT CONVERT(varchar(max), CERTPRIVATEKEY(CERT_ID('qag_cert'), '$CERT_PASSWORD'), 1)") || return 1
  sql localhost "IF NOT EXISTS (SELECT 1 FROM sys.certificates WHERE name = 'qag_cert')
    CREATE CERTIFICATE qag_cert AUTHORIZATION qag_user FROM BINARY = $cert
    WITH PRIVATE KEY (BINARY = $key, DECRYPTION BY PASSWORD = '$CERT_PASSWORD');" || return 1
  endpoint "$PRIMARY" && endpoint localhost || return 1
  sql "$PRIMARY" "IF DB_ID('qag_db') IS NULL BEGIN CREATE DATABASE qag_db; ALTER DATABASE qag_db SET RECOVERY FULL; END;
    IF NOT EXISTS (SELECT 1 FROM sys.availability_groups WHERE name = 'qag')
    BEGIN
      BACKUP DATABASE qag_db TO DISK = N'/var/opt/mssql/data/qag_db.bak' WITH INIT;
      CREATE AVAILABILITY GROUP qag WITH (CLUSTER_TYPE = NONE) FOR DATABASE qag_db REPLICA ON
        N'mssql-ag-1' WITH (ENDPOINT_URL = N'tcp://mssql-ag-1:5022', AVAILABILITY_MODE = ASYNCHRONOUS_COMMIT, FAILOVER_MODE = MANUAL,
          SEEDING_MODE = AUTOMATIC, SECONDARY_ROLE (ALLOW_CONNECTIONS = ALL)),
        N'mssql-ag-2' WITH (ENDPOINT_URL = N'tcp://mssql-ag-2:5022', AVAILABILITY_MODE = ASYNCHRONOUS_COMMIT, FAILOVER_MODE = MANUAL,
          SEEDING_MODE = AUTOMATIC, SECONDARY_ROLE (ALLOW_CONNECTIONS = ALL));
    END;" || return 1
  sql localhost "ALTER AVAILABILITY GROUP qag JOIN WITH (CLUSTER_TYPE = NONE); ALTER AVAILABILITY GROUP qag GRANT CREATE ANY DATABASE;" || return 1
  echo "secondary.sh: joined availability group qag"
}

# A failed join leaves the server running: its health check (the local copy of qag_db) then never passes, and
# `docker compose up --wait` reports the container unhealthy with this script's lines in its log.
join || echo "secondary.sh: the availability group could not be set up" >&2
wait "$server"
wait "$server" # a trapped TERM ends the first wait early: wait again for SQL Server's own shutdown
