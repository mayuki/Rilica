"""Package the small guests on Linux and run them on a .NET 10 host."""
import os
from pathlib import Path
import platform
import subprocess
import sys
import tempfile
import zipfile

here = Path(__file__).resolve().parent
cases = ("basic", "nested", "tree", "returns", "threads", "workers", "busy", "workerfork",
         "waiters", "blocked", "events", "watches", "signalfiles", "notify", "files")


def pack():
    work = here / "work"
    name = work / "fork-isolated-smoke.zip"
    with zipfile.ZipFile(name, "w", compression=zipfile.ZIP_DEFLATED) as bundle:
        bundle.write(here / "portable.py", "portable.py")
        bundle.write(here.parents[2] / "LICENSE", "Rilica-LICENSE")
        bundle.write(here.parents[1] / "musl" / "COPYRIGHT", "musl-COPYRIGHT")
        for file in (work / "runner").iterdir():
            if file.suffix in (".json", ".dll"):
                bundle.write(file, file.name)
        for case in cases:
            bundle.write(work / f"{case}-O2-default.dll", f"{case}.dll")
            bundle.write(work / f"{case}.expected", f"{case}.expected")
        bundle.writestr("README.txt", "Run python portable.py in this folder with Python 3 and "
                        "a 64-bit .NET 10 runtime (10.0.16 or newer).\n"
                        "Only run binaries from a trusted source. These tests are not a sandbox.\n")
    print(name)


def run():
    bad = []
    print(platform.platform(), platform.machine())
    for case in cases:
        with tempfile.TemporaryDirectory() as tmp:
            env = dict(os.environ, FORKLAB_PORTABLE="1", FORKLAB_DIR=tmp)
            command = ["dotnet", str(here / "ForkLab.dll"), "run", str(here / f"{case}.dll"), "token"]
            try:
                result = subprocess.run(command, cwd=tmp, env=env, timeout=25, capture_output=True, text=True)
            except subprocess.TimeoutExpired:
                print(case, "timeout")
                bad.append(case)
                continue
            if result.returncode or result.stdout != (here / f"{case}.expected").read_text():
                print(case, "FAIL", result.returncode, result.stdout, result.stderr)
                bad.append(case)
            else:
                print(case, "PASS")
    if bad:
        raise SystemExit("Failed cases: " + ", ".join(bad))


if sys.argv[1:] == ["--pack"]:
    pack()
elif len(sys.argv) == 1:
    run()
else:
    raise SystemExit("Usage: python portable.py [--pack]")
