"""Exercise nginx in ForkLab on a private loopback port, without OS signals."""
from concurrent.futures import ThreadPoolExecutor
import http.client
import os
from pathlib import Path
import re
import socket
import subprocess
import sys
import tempfile
import time

build = Path(os.environ.get("NGX", "work/nginx")).resolve()
server = build / "nginx.dll"


def check(mode, root):
    daemon = mode == "daemon"
    workers = {"single": 0, "worker": 1, "multi": 2, "daemon": 2}[mode]
    (root / "logs").mkdir()
    (root / "index.html").write_text("hello from nginx")
    with socket.socket() as available:
        available.bind(("127.0.0.1", 0))
        port = available.getsockname()[1]
    config = root / "test.conf"
    stop = root / "stop"
    log = build / f"{mode}.log"

    def configure(generation):
        config.write_text(f"""daemon {"on" if daemon else "off"};
master_process {"on" if workers else "off"};
worker_processes {workers or 1};
error_log stderr notice;
events {{ worker_connections 128; use epoll; }}
http {{
    access_log off;
    server {{
        listen 127.0.0.1:{port};
        root {root};
        add_header X-Pid $pid;
        add_header X-Generation {generation};
    }}
}}
""")

    def request():
        client = http.client.HTTPConnection("127.0.0.1", port, timeout=4)
        try:
            client.request("GET", "/")
            response = client.getresponse()
            assert response.status == 200 and response.read() == b"hello from nginx"
            return int(response.getheader("X-Pid")), response.getheader("X-Generation")
        finally:
            client.close()

    def trace():
        return log.read_text(errors="replace")

    def until(condition):
        for _ in range(200):
            if condition():
                return
            if proc.poll() is not None:
                raise RuntimeError(f"server exited early with {proc.returncode}")
            time.sleep(.04)
        raise TimeoutError(mode)

    def signal(pid, number):
        inbox = root / "stop.signal"
        (root / "next").write_text(f"{pid} {number}")
        (root / "next").replace(inbox)
        until(lambda: not inbox.exists())
        assert f"signal pid={pid} signo={number} result=0" in trace()

    def exercise(expected, generation):
        observed = set()
        with ThreadPoolExecutor(8) as pool:
            for i in range(50):
                for pid, version in pool.map(lambda _: request(), range(16)):
                    assert pid in expected and version == generation, (pid, version)
                    observed.add(pid)
                if observed == expected:
                    print(mode, generation, sorted(observed), (i + 1) * 16, "HTTP 200", flush=True)
                    return
        raise RuntimeError(f"expected {expected}, got {observed}")

    def started():
        return [int(p) for p in re.findall(r"start worker process (\d+)", trace())]

    configure("before")
    env = dict(os.environ, FORKLAB_NET="1", FORKLAB_CHANNELS="1", FORKLAB_DIR="/",
               FORKLAB_WAIT_CHILDREN="1" if daemon else "0",
               FORKLAB_MIB="32", FORKLAB_STOP=str(stop), FORKLAB_TRACE="1")
    args = ["./lab", "run", str(server), "-p", str(root) + "/", "-c", str(config), "-e", "stderr"]
    with log.open("wb") as output:
        proc = subprocess.Popen(args, env=env, stdout=output, stderr=output)
        try:
            pidfile = root / "logs/nginx.pid"
            until(lambda: pidfile.exists() and pidfile.stat().st_size and
                  len(started()) >= workers and "using the \"epoll\"" in trace())
            master = int(pidfile.read_text())
            if daemon:
                assert f"fork parent=100 child={master} entry=poc_main_resume " in trace()
                # Outlive the runner's normal six-second drain deadline.
                time.sleep(7)
            initial = set(started())
            assert len(initial) == workers
            exercise(initial or {master}, "before")
            if workers >= 2:
                victim = min(initial)
                signal(victim, 15)
                until(lambda: len(started()) > workers and f"wait pid={victim} exit=0" in trace())
                replaced = (initial - {victim}) | {started()[-1]}
                exercise(replaced, "before")
                configure("after")
                signal(master, 1)
                until(lambda: len(started()) >= workers * 2 + 1 and
                      all(f"wait pid={pid} exit=0" in trace() for pid in replaced))
                exercise(set(started()[-workers:]), "after")
                assert len(started()) == workers * 2 + 1
            signal(master, 3)
            assert proc.wait(timeout=8) == 0
            text = trace()
            assert all(f"wait pid={pid} exit=0" in text for pid in started())
            if daemon:
                assert f"drain pid={master} exit=0" in text
            if workers >= 2:
                sent, received = text.count("syscall=211 fd="), text.count("syscall=212 fd=")
                assert sent == received == 7, (sent, received)
                print(mode, "descriptor transfers", received)
            assert not re.search(r"\[(?:emerg|alert|crit|error)\]|Exception|ENOSYS", text)
            print(mode, "PASS", log)
        except BaseException:
            print(trace()[-2200:], file=sys.stderr)
            raise
        finally:
            if proc.poll() is None:
                proc.kill()
                proc.wait()


if not __debug__:
    raise RuntimeError("run with Python assertions enabled")
for test in sys.argv[1:] or ["single", "worker", "multi", "daemon"]:
    with tempfile.TemporaryDirectory(prefix="ngx.", dir=build) as folder:
        check(test, Path(folder))
