#!/bin/bash
# The primary's first start (monitor-extra): a standby may connect for replication. Development fixture only.
echo "host replication postgres all scram-sha-256" >> "$PGDATA/pg_hba.conf"
