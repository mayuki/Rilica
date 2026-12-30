"""Exercise the CIL server twice on a private Unix socket, with TCP disabled."""
import os
from pathlib import Path
import socket
import subprocess
import tempfile
import time

guest = Path(os.environ.get("V", "work/valkey-8.0.2")).resolve() / "valkey-server.dll"


def command(stream, *args):
    stream.write((" ".join(args) + "\r\n").encode())
    line = stream.readline()
    if not line or line.startswith(b"-"):
        raise RuntimeError((args, line))
    if line.startswith(b"$"):
        length = int(line[1:])
        if length < 0:
            return None
        return stream.read(length + 2)[:-2].decode()
    return line[1:-2].decode()


def run(directory, saving):
    path = directory / "s"
    log = Path("work") / ("valkey-save.log" if saving else "valkey-load.log")
    args = ["./lab", "run", str(guest), "--port", "0", "--unixsocket", str(path),
            "--dir", str(directory), "--save", "", "--io-threads", "4"]
    env = dict(os.environ, FORKLAB_DIR="/", FORKLAB_MIB="96", FORKLAB_TRACE="1")
    with log.open("wb") as out:
        server = subprocess.Popen(args, env=env, stdout=out, stderr=out)
        try:
            with socket.socket(socket.AF_UNIX) as client:
                client.settimeout(10)
                for _ in range(200):
                    if server.poll() is not None:
                        raise RuntimeError("server exited during startup")
                    try:
                        client.connect(str(path))
                        break
                    except (FileNotFoundError, ConnectionRefusedError):
                        time.sleep(.05)
                else:
                    raise TimeoutError("startup")
                with client.makefile("rwb", buffering=0) as stream:
                    assert command(stream, "PING") == "PONG"
                    if saving:
                        assert command(stream, "SET", "saved", "before") == "OK"
                        assert command(stream, "BGSAVE") == "Background saving started"
                        assert command(stream, "SET", "saved", "after") == "OK"
                        for _ in range(200):
                            info = command(stream, "INFO", "persistence")
                            if "rdb_bgsave_in_progress:0" in info:
                                break
                            time.sleep(.05)
                        else:
                            raise TimeoutError("BGSAVE")
                        assert "rdb_last_bgsave_status:ok" in info
                        assert command(stream, "GET", "saved") == "after"
                        assert (directory / "dump.rdb").stat().st_size > 0
                    else:
                        assert command(stream, "GET", "saved") == "before"
                    stream.write(b"SHUTDOWN NOSAVE\r\n")
                    assert stream.readline() == b""
            assert server.wait(timeout=7) == 0
            trace = log.read_text()
            assert "Failed to test the kernel" not in trace
            if saving:
                assert "fork parent=" in trace and "wait pid=" in trace and "exit=0" in trace
        finally:
            if server.poll() is None:
                server.kill()
                server.wait()
            print(log, "exit", server.returncode)


with tempfile.TemporaryDirectory(prefix="rilica-v.", dir="/tmp") as temp:
    run(Path(temp), True)
    run(Path(temp), False)
    print("BGSAVE PASS: parent saw after, restarted server loaded before")
