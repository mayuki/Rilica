"""Drive a self-executing CIL Git using disposable local repositories."""
import json
import os
from pathlib import Path
import re
import subprocess
import tempfile

build = Path(os.environ.get("GITLAB_BUILD", "work/git")).resolve()
image = build / "bin/git"


def check(base, log):
    original = base / "original"
    copy = base / "copy"
    empty = base / "empty"
    original.mkdir()
    empty.mkdir()
    environment = base / "env.json"
    environment.write_text(json.dumps({
        "PATH": str(image.parent), "GIT_EXEC_PATH": str(image.parent),
        "GIT_CONFIG_NOSYSTEM": "1", "GIT_CONFIG_GLOBAL": "/dev/null",
        "GIT_TEMPLATE_DIR": str(empty), "HOME": str(base),
        "GIT_AUTHOR_NAME": "Test", "GIT_AUTHOR_EMAIL": "test@example.invalid",
        "GIT_COMMITTER_NAME": "Test", "GIT_COMMITTER_EMAIL": "test@example.invalid",
        "GIT_TERMINAL_PROMPT": "0", "GIT_PAGER": "cat", "LC_ALL": "C",
    }))
    env = dict(os.environ, FORKLAB_DIR="/", FORKLAB_EXEC_SELF="1", FORKLAB_ENV=str(environment),
               FORKLAB_MIB="64", FORKLAB_TRACE="1")
    total = 0
    detached = 0
    commands = 0

    def cil(repo, *args, expected=(), detach=False):
        nonlocal total, commands, detached
        command = ["./lab", "run", str(image), "-C", str(repo), *args]
        result = subprocess.run(command, env=env, capture_output=True, text=True, timeout=60)
        commands += 1
        trace = result.stderr
        print("$ git", *args, file=log)
        print(trace, result.stdout, sep="", file=log, flush=True)
        if result.returncode or re.search(r"fatal:|Exception|exec denied|ENOSYS|^error:", trace, re.M):
            raise RuntimeError((args, result.returncode, trace[-1600:]))
        forks = re.findall(r"^fork parent=(\d+) child=(\d+) entry=(\S+)", trace, re.M)
        execs = re.findall(r"^exec pid=(\d+) ppid=(\d+) argc=\d+ command=(.*)$", trace, re.M)
        waits = re.findall(r"^wait pid=(\d+) exit=(\d+)$", trace, re.M)
        drains = re.findall(r"^drain pid=(\d+) exit=(\d+)$", trace, re.M)
        background = [(p, c) for p, c, e in forks if e == "poc_main_resume"]
        launched = [(p, c) for p, c, e in forks if e.startswith("poc_auto_")]
        assert len(forks) == len(background) + len(launched), args
        assert sorted(launched) == sorted((parent, pid) for pid, parent, _ in execs), args
        assert sorted(pid for _, pid in launched) == sorted(pid for pid, _ in waits), args
        assert sorted(pid for _, pid in background) == sorted(pid for pid, _ in drains), args
        assert all(status == "0" for _, status in waits + drains), (args, waits, drains)
        # Git may continue in the foreground after a failed detach. Require
        # the actual maintenance process to fork and the child to complete.
        parents = [pid for pid, _, name in execs if name == "maintenance"]
        if detach:
            root, = {p for p, _, _ in forks} - {c for _, c, _ in forks}
            parents.append(root)
            child, = [c for p, c in background if p == root]
            task = "repack" if args[0] == "gc" else "pack-refs"
            assert any(p == child and name == task for _, p, name in execs), (args, execs)
        assert sorted(parents) == sorted(parent for parent, _ in background), (args, parents, background)
        assert set(expected) <= {name for _, _, name in execs}, (args, execs)
        total += len(execs)
        detached += len(background)
        return result.stdout.strip()

    def native(repo, *args):
        # Only an independent reader. No guest command has access to this Git.
        options = {"PATH": os.environ["PATH"], "HOME": str(base), "GIT_CONFIG_NOSYSTEM": "1",
                   "GIT_CONFIG_GLOBAL": "/dev/null", "GIT_OPTIONAL_LOCKS": "0"}
        return subprocess.check_output(["git", "-C", str(repo), *args], env=options, text=True).strip()

    def commit(repo, name, value):
        (repo / name).write_text(value)
        cil(repo, "add", name)
        cil(repo, "commit", "-m", name, expected=["maintenance"])

    def validate(repo):
        native(repo, "fsck", "--full")
        assert native(repo, "rev-parse", "HEAD") == cil(repo, "rev-parse", "HEAD")
        assert not native(repo, "status", "--porcelain")
        print("native fsck and HEAD PASS", repo.name, file=log)

    assert cil(original, "--version") == "git version 2.50.0"
    cil(original, "init", "-b", "main")
    commit(original, "first", "first version\n")
    commit(original, "second", "second version\n")
    assert cil(original, "log", "--format=%s") == "second\nfirst"
    cil(original, "maintenance", "run", "--detach", "--task=pack-refs", expected=["pack-refs"], detach=True)
    head = native(original, "rev-parse", "HEAD")
    assert f"{head} refs/heads/main" in (original / ".git/packed-refs").read_text().splitlines()
    cil(original, "gc", "--detach", expected=["repack", "pack-objects"], detach=True)
    assert list((original / ".git/objects/pack").glob("*.idx"))
    assert not (original / ".git/gc.pid").exists()
    validate(original)
    print("default auto-maintenance, detached pack-refs and detached gc PASS", flush=True)
    cil(original, "repack", "-ad", expected=["pack-objects"])
    indexes = list((original / ".git/objects/pack").glob("*.idx"))
    assert indexes
    for index in indexes:
        native(original, "verify-pack", str(index))
    cil(original, "gc", expected=["repack", "pack-objects"])
    validate(original)
    print("init, add, commit, log, repack, gc, verify-pack PASS", flush=True)

    cil(original, "switch", "-c", "topic")
    commit(original, "topic", "topic\n")
    cil(original, "switch", "main")
    commit(original, "main", "main\n")
    cil(original, "merge", "--no-edit", "topic")
    assert len(native(original, "rev-list", "--parents", "-1", "HEAD").split()) == 3
    first = original / "first"
    first.write_text("pending\n")
    cil(original, "stash", "push", "-m", "keep", expected=["update-index"])
    assert first.read_text() == "first version\n"
    cil(original, "stash", "pop", expected=["status"])
    assert first.read_text() == "pending\n"
    cil(original, "restore", "first")
    validate(original)
    print("two-parent merge and stash round trip PASS", flush=True)

    # A bare path uses /bin/sh. This one trusted test URL instead requests
    # Git's built-in remote-ext helper and dispatches via the guest PATH.
    transport = ["-c", "protocol.ext.allow=always"]
    url = f"ext::git %s {original}/.git"
    cil(base, *transport, "clone", url, str(copy),
        expected=["remote-ext", "upload-pack", "pack-objects", "index-pack"])
    assert native(copy, "rev-parse", "HEAD") == native(original, "rev-parse", "HEAD")
    commit(copy, "pushed", "from copy\n")
    cil(copy, *transport, "push", "origin", "HEAD:refs/heads/from-copy",
        expected=["remote-ext", "receive-pack", "pack-objects"])
    assert native(original, "rev-parse", "from-copy") == native(copy, "rev-parse", "HEAD")
    assert native(original, "show", "from-copy:pushed") == "from copy"
    commit(original, "fetched", "from original\n")
    cil(copy, *transport, "fetch", "origin", expected=["remote-ext", "upload-pack", "pack-objects"])
    assert native(copy, "rev-parse", "origin/main") == native(original, "rev-parse", "main")
    assert native(copy, "show", "origin/main:fetched") == "from original"
    validate(original)
    validate(copy)
    print("local remote-ext clone, push, fetch and native fsck PASS", flush=True)
    print(f"{commands} commands, {total} fork/exec/wait sequences, {detached} detached children PASS", flush=True)


if not __debug__:
    raise RuntimeError("run with Python assertions enabled")
with tempfile.TemporaryDirectory(prefix="git-exec.", dir=build) as tmp:
    with (build / "run.log").open("w") as output:
        check(Path(tmp), output)
