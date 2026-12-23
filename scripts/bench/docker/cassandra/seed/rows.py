"""Loads querithm_bench.rows_1m (Phase D8): 1,000,000 rows, the same on every run, over the Python driver that cqlsh brings.

Usage: rows.py <port> <credentials file> [CA file]. Two processes, each with some unlogged batches under way; a batch stays in
one partition and under the server's 5 KiB warning. A batch that times out on a busy machine is sent again (the same rows
again change nothing); a batch that fails ten times ends the load with an error.
"""
import configparser
import glob
import multiprocessing
import os
import re
import socket
import ssl
import sys
import threading
from decimal import Decimal

for path in glob.glob("/opt/cassandra/lib/*.zip"):
    driver = re.fullmatch(r"cassandra-driver-internal-only-(.+)\.zip", os.path.basename(path))
    sys.path.insert(0, f"{path}/cassandra-driver-{driver[1]}" if driver else path)

from cassandra import ConsistencyLevel  # noqa: E402
from cassandra.auth import PlainTextAuthProvider  # noqa: E402
from cassandra.cluster import Cluster  # noqa: E402
from cassandra.query import BatchStatement, BatchType  # noqa: E402

PARTITIONS, ROWS, BATCH, UNDER_WAY, PROCESSES = 1000, 1000, 40, 16, 2


def load(part, port, user, password, ca):
    tls = dict(ca_certs=ca, cert_reqs=ssl.CERT_REQUIRED, ssl_version=ssl.PROTOCOL_TLS_CLIENT) if ca else None
    # Without TCP_NODELAY each batch waits about 50 ms for the server's delayed ACK: 42 s for the load instead of 13 s.
    cluster = Cluster(["127.0.0.1"], port=port, auth_provider=PlainTextAuthProvider(user, password), ssl_options=tls, protocol_version=4,
                      sockopts=[(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)], connect_timeout=20, control_connection_timeout=20)
    session = cluster.connect("querithm_bench")
    insert = session.prepare("INSERT INTO rows_1m (bucket, id, amount, price, label) VALUES (?, ?, ?, ?, ?)")
    slots, failures = threading.Semaphore(UNDER_WAY), []

    def send(batch, tries):
        def failed(error):
            if tries < 10 and not failures:
                threading.Timer(tries, send, (batch, tries + 1)).start()
            else:
                failures.append(error)
                slots.release()

        session.execute_async(batch).add_callbacks(lambda _: slots.release(), failed)

    for bucket in range(part, PARTITIONS, PROCESSES):
        for first in range(bucket * ROWS, (bucket + 1) * ROWS, BATCH):
            batch = BatchStatement(BatchType.UNLOGGED, consistency_level=ConsistencyLevel.ONE)
            for i in range(first, first + BATCH):
                batch.add(insert, (bucket, i, i * 7919 % 1000003, Decimal(i % 100000).scaleb(-2), f"row {i:07d} of the Querithm benchmark table"))
            slots.acquire()
            if failures:
                raise failures[0]
            send(batch, 1)
    for _ in range(UNDER_WAY):
        slots.acquire()
    if failures:
        raise failures[0]
    cluster.shutdown()


if __name__ == "__main__":
    file = configparser.RawConfigParser()
    file.read(sys.argv[2])
    login = file["plain_text_auth"]
    args = (int(sys.argv[1]), login["username"], login["password"], sys.argv[3] if len(sys.argv) > 3 else None)
    workers = [multiprocessing.get_context("spawn").Process(target=load, args=(part, *args)) for part in range(PROCESSES)]
    for worker in workers:
        worker.start()
    for worker in workers:
        worker.join()
    sys.exit(0 if all(worker.exitcode == 0 for worker in workers) else 1)
