"""Exercise the linked CIL server with fresh data and private control sockets."""
import os
import re
import secrets
import socket
import subprocess
import sys
import tempfile
import time
from contextlib import contextmanager
from pathlib import Path

guest = Path(os.environ.get("V", "work/valkey-8.0.2")).resolve() / "valkey-server.dll"


def command(stream, *args):
    stream.write((" ".join(args) + "\r\n").encode())
    stream.flush()
    line = stream.readline()
    if not line or line.startswith(b"-"):
        raise RuntimeError((args[0], line))
    if line.startswith(b"$"):
        length = int(line[1:])
        if length < 0:
            return None
        data = stream.read(length + 2)
        if len(data) != length + 2:
            raise EOFError("truncated reply")
        return data[:-2].decode()
    return line[1:-2].decode()


def until(ready, label):
    for _ in range(300):
        if ready():
            return
        time.sleep(.05)
    raise TimeoutError(label)


@contextmanager
def run(directory, label, *extra, port=0, secret=None):
    directory.mkdir(exist_ok=True)
    path = directory / "s"
    log = Path("work") / f"valkey-{label}.log"
    args = ["./lab", "run", str(guest)]
    if secret:
        config = directory / "auth.conf"
        config.write_text(f"requirepass {secret}\nmasterauth {secret}\n")
        args.append(str(config))
    args += ["--bind", "127.0.0.1", "--port", str(port), "--unixsocket", str(path),
             "--dir", str(directory), "--save", "", "--io-threads", "4", *extra]
    env = dict(os.environ, FORKLAB_DIR="/", FORKLAB_NET="1", FORKLAB_MIB="96", FORKLAB_TRACE="1")
    with log.open("wb") as out:
        server = subprocess.Popen(args, env=env, stdout=out, stderr=out)
        try:
            with socket.socket(socket.AF_UNIX) as client:
                client.settimeout(10)
                for _ in range(200):
                    if server.poll() is not None:
                        raise RuntimeError(f"server exited during startup, see {log}")
                    if b"Ready to accept connections unix" not in log.read_bytes():
                        time.sleep(.05)
                        continue
                    try:
                        client.connect(str(path))
                        break
                    except (FileNotFoundError, ConnectionRefusedError):
                        time.sleep(.05)
                else:
                    raise TimeoutError("startup")
                with client.makefile("rwb") as stream:
                    if secret:
                        assert command(stream, "AUTH", secret) == "OK"
                    assert command(stream, "PING") == "PONG"
                    yield stream
                    stream.write(b"SHUTDOWN NOSAVE\r\n")
                    stream.flush()
                    assert stream.readline() == b""
            assert server.wait(timeout=8) == 0
            trace = log.read_text()
            assert "Failed to test the kernel" not in trace
            if label in ("save", "rewrite", "primary"):
                children = re.findall(r"^fork parent=\d+ child=(\d+) entry=poc_auto_\d+ ", trace, re.M)
                assert len(children) == 1
                assert f"wait pid={children[0]} exit=0" in trace.splitlines()
        finally:
            if server.poll() is None:
                server.kill()
                server.wait()
            print(log, "exit", server.returncode)


def persistence(directory, aof):
    options = ["--appendonly", "yes"] if aof else []
    action = "BGREWRITEAOF" if aof else "BGSAVE"
    prefix = "aof_rewrite" if aof else "rdb_bgsave"
    with run(directory, "rewrite" if aof else "save", *options) as stream:
        assert command(stream, "SET", "saved", "before") == "OK"
        assert command(stream, "SET", "unchanged", "base") == "OK"
        assert command(stream, action).startswith("Background")
        assert command(stream, "SET", "saved", "after") == "OK"
        info = lambda: command(stream, "INFO", "persistence")
        until(lambda: prefix + "_in_progress:0" in info(), action)
        status = "aof_last_bgrewrite_status:ok" if aof else "rdb_last_bgsave_status:ok"
        assert status in info()
        assert command(stream, "GET", "saved") == "after"
        if aof:
            manifest = (directory / "appendonlydir/appendonly.aof.manifest").read_text()
            assert "type b" in manifest and "type i" in manifest
        else:
            assert (directory / "dump.rdb").stat().st_size > 0
    with run(directory, "recover" if aof else "load", *options) as stream:
        assert command(stream, "GET", "unchanged") == "base"
        assert command(stream, "GET", "saved") == ("after" if aof else "before")
    if aof:
        recovery = Path("work/valkey-recover.log").read_text()
        assert "DB loaded from base file" in recovery and "DB loaded from incr file" in recovery
    print(action, "PASS")


def replication(directory):
    # Only the replica connects over TCP. Bind the primary to loopback and
    # require a new password for each temporary cluster.
    secret = secrets.token_hex(24)
    with socket.socket() as available:
        available.bind(("127.0.0.1", 0))
        port = available.getsockname()[1]
    with run(directory / "main", "primary", "--repl-diskless-sync", "yes",
             "--repl-diskless-sync-delay", "0", port=port, secret=secret) as primary:
        assert command(primary, "SET", "snapshot", "early") == "OK"
        with run(directory / "copy", "replica", "--replicaof", "127.0.0.1", str(port),
                 secret=secret) as replica:
            until(lambda: "master_link_status:up" in command(replica, "INFO", "replication"),
                  "full synchronization")
            assert command(replica, "GET", "snapshot") == "early"
            assert command(primary, "SET", "live", "later") == "OK"
            assert command(primary, "WAIT", "1", "5000") == "1"
            assert command(replica, "GET", "live") == "later"
    assert "target: replicas sockets" in Path("work/valkey-primary.log").read_text()
    print("diskless sync and live writes PASS")


if not __debug__:
    raise RuntimeError("run with Python assertions enabled")
for mode in sys.argv[1:] or ["rdb"]:
    with tempfile.TemporaryDirectory(prefix="rilica-v.", dir="/tmp") as temp:
        if mode in ("rdb", "aof"):
            persistence(Path(temp), mode == "aof")
        elif mode == "replica":
            replication(Path(temp))
        else:
            raise ValueError(mode)
