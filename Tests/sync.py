"""Swift / .NET sync using two disposable Codex homes and a local stand-in for a drive."""
import json
import os
from pathlib import Path
import subprocess
import tempfile
import uuid
from history import SWIFT, NET, server, fixture


def sync(binary, home, cloud, fail=False, **env):
    result = subprocess.run(binary+["--sync", home, cloud], capture_output=True, text=True, env=dict(os.environ, **env))
    if fail:
        assert result.returncode != 0
        return
    assert result.returncode == 0, (result.stderr[:800], result.stdout)
    print(home.name, result.stdout.strip(), flush=True)
    return tuple(map(int, result.stdout.strip().split()[1:]))


def rollout(home, tid):
    return next((home/"sessions").rglob("*"+tid+".jsonl"))


def extend(home, tid, prompt):
    # Simulate another completed turn, without starting a model or contacting a provider.
    path = rollout(home, tid)
    records = [json.loads(line) for line in path.read_text().splitlines()]
    turn = str(uuid.uuid4())
    with path.open("a") as out:
        for record in records[1:]:
            payload = record["payload"]
            if "turn_id" in payload:
                payload["turn_id"] = turn
            if payload["type"] == "user_message":
                payload["message"] = prompt
            if payload["type"] == "message" and payload["role"] == "user":
                payload["content"][0]["text"] = prompt
            out.write(json.dumps(record)+"\n")
            if payload["type"] == "task_complete":
                break


def snapshot(folder):
    return {f.name: (f.stat().st_mtime_ns, f.read_bytes()) for f in folder.iterdir()}


def check(source, dest):
    with tempfile.TemporaryDirectory() as temp:
        root = Path(temp).resolve()
        (root/".prism-history-test").touch()
        a,b,folder,workspace = [root/n for n in ("A","B","cloud","destination")]
        for d in (a,b,folder,workspace):
            d.mkdir()
        tid, archived = fixture(a, root)
        assert sync(source,a,folder) == (0,0,0,0)
        baseline = snapshot(folder)
        assert len(baseline) == 2 and all(n.endswith(".prismchat") and tid not in n for n in baseline)
        first = next(folder.glob("*.prismchat"))
        data = first.read_bytes()
        assert data.startswith(b"PRCH02") and tid.encode() not in data and str(root).encode() not in data
        assert sync(source,a,folder) == (0,0,0,0) and snapshot(folder) == baseline
        sync(dest,b,folder,True,PRISM_TEST_PASSWORD="wrong password for test")
        first.write_bytes(data[:-1]+bytes([data[-1]^1]))
        sync(dest,b,folder,True)
        assert len(list(folder.iterdir())) == 2 and not (b/"sessions").exists()
        first.write_bytes(data)
        baseline = snapshot(folder)
        assert sync(dest,b,folder,PRISM_TEST_BUSY="1") == (0,0,0,2)
        assert not (b/"sessions").exists()
        assert sync(dest,b,folder) == (2,0,0,0)
        assert sync(dest,b,folder) == (0,0,0,0)
        with server(b) as rpc:
            assert [r["id"] for r in rpc("thread/list",archived=True,modelProviders=[])["data"]] == [archived]
        with server(b) as rpc:
            rpc("thread/resume",threadId=tid,excludeTurns=False)
        assert snapshot(folder) == baseline, "imported chats echoed back"
        extend(a,tid,"Next turn")
        assert sync(source,a,folder) == (0,0,0,0)
        updated = snapshot(folder)
        assert updated.keys() == baseline.keys()
        assert sum(updated[n] != baseline[n] for n in baseline) == 1
        previous = rollout(b,tid).read_bytes()
        assert sync(dest,b,folder) == (0,1,0,0)
        assert rollout(b,tid).read_bytes().startswith(previous)
        assert sync(dest,b,folder) == (0,0,0,0)
        with server(b) as rpc:
            turns = rpc("thread/resume",threadId=tid,excludeTurns=False)["thread"]["turns"]
            assert len(turns) == 4 and turns[-1]["items"][0]["content"][0]["text"] == "Next turn"
        assert snapshot(folder) == updated
        extend(a,tid,"From A")
        extend(b,tid,"From B")
        original = [rollout(h,tid).read_bytes() for h in (a,b)]
        assert sync(source,a,folder) == (0,0,0,0)
        assert sync(dest,b,folder) == (0,0,1,0)
        assert sync(source,a,folder) == (0,0,1,0)
        branches = snapshot(folder)
        assert len(branches) == 3
        for binary,home in [(dest,b),(source,a),(dest,b)]:
            assert sync(binary,home,folder) == (0,0,0,0)
            with server(home) as rpc:
                threads = rpc("thread/list",archived=False,modelProviders=[])["data"]
                assert len(threads)==2 and len({t["name"] for t in threads})==2, threads
                assert all(" · Prism [" in t["name"] for t in threads)
                assert {rpc("thread/resume",threadId=t["id"],excludeTurns=False)["thread"]["turns"][-1]
                        ["items"][0]["content"][0]["text"] for t in threads} == {"From A","From B"}
        assert snapshot(folder) == branches, "conflict copies echoed back"
        for h,old in zip((a,b),original):
            current = rollout(h,tid).read_bytes()
            assert current.startswith(old)
            assert all(json.loads(row)["payload"]["type"] == "thread_settings_applied"
                       for row in current[len(old):].splitlines())
        print("PASS encrypted per-chat updates, no-op, bad password, busy, archive, append, conflict, repeat", source)


def check_continuation(source, dest):
    with tempfile.TemporaryDirectory() as temp:
        root = Path(temp).resolve()
        (root/".prism-history-test").touch()
        a,b,folder,workspace = [root/n for n in ("A","B","cloud","destination")]
        for d in (a,b,folder,workspace):
            d.mkdir()
        tid = fixture(a, root)[0]
        sync(source,a,folder)
        sync(dest,b,folder)
        extend(b,tid,"Continue on B")
        original = rollout(a,tid).read_bytes()
        sync(dest,b,folder)
        assert sync(source,a,folder) == (0,1,0,0)
        assert original == rollout(a,tid).read_bytes()
        assert sync(source,a,folder) == (0,0,0,0)
        assert sync(dest,b,folder) == (0,0,0,0)
        extend(b,tid,"Continue again")
        sync(dest,b,folder)
        assert sync(source,a,folder) == (0,1,0,0)
        with server(a) as rpc:
            rows = rpc("thread/list",archived=False,modelProviders=[])["data"]
            assert len(rows)==2
            continuation = next(t for t in rows if t["id"] != tid)
            turns = rpc("thread/resume",threadId=continuation["id"],excludeTurns=False)["thread"]["turns"]
            assert len(turns)==5 and turns[-1]["items"][0]["content"][0]["text"]=="Continue again"
        assert original == rollout(a,tid).read_bytes()
        print("PASS native original preserved, one reusable continuation", source)


def check_passwords(source, dest, password):
    with tempfile.TemporaryDirectory() as temp:
        root = Path(temp).resolve()
        (root/".prism-history-test").touch()
        a,b,folder,workspace = [root/n for n in ("A","B","cloud","destination")]
        for d in (a,b,folder,workspace):
            d.mkdir()
        fixture(a, root)
        for invalid in ("", "   ", "a"*1025):
            sync(source,a,folder,True,PRISM_TEST_PASSWORD=invalid)
            assert not list(folder.iterdir())
        sync(source,a,folder,PRISM_TEST_PASSWORD=password)
        sync(dest,b,folder,True,PRISM_TEST_PASSWORD="x")
        assert not (b/"sessions").exists()
        assert sync(dest,b,folder,PRISM_TEST_PASSWORD=password) == (2,0,0,0)
        assert sync(source,a,folder,PRISM_TEST_PASSWORD=password) == (0,0,0,0)
        print("PASS one-character password, wrong, empty, blank and oversized password rejection", source)


def check_new_chat(source, dest):
    with tempfile.TemporaryDirectory() as temp:
        root = Path(temp).resolve()
        (root/".prism-history-test").touch()
        a,b,folder,workspace = [root/n for n in ("A","B","cloud","destination")]
        for d in (a,b,folder,workspace):
            d.mkdir()
        tid, archived = fixture(a, root)
        origin = rollout(a,tid)
        def add_chat():
            chat = str(uuid.uuid4())
            origin.with_name(origin.name.replace(tid,chat)).write_text(origin.read_text().replace(tid,chat))
            return chat
        chats = [add_chat() for i in range(34)]
        with server(a) as rpc:
            for chat in chats:
                rpc("thread/read",threadId=chat)
        sync(source,a,folder)
        baseline = snapshot(folder)
        assert len(baseline) == 36, len(baseline)
        assert sync(dest,b,folder,PRISM_TEST_BUSY="1") == (0,0,0,36)
        newchat = add_chat()
        with server(a) as rpc:
            rpc("thread/read",threadId=newchat)
        sync(source,a,folder)
        newfiles = snapshot(folder)
        assert len(newfiles) == 37 and baseline.items() <= newfiles.items()
        assert sync(dest,b,folder,PRISM_TEST_BUSY="1") == (0,0,0,37)
        print("PASS 36 + one new chat, all existing files intact", source)


if __name__ == "__main__":
    check_new_chat(SWIFT,NET)
    check_new_chat(NET,SWIFT)
    check(SWIFT,NET)
    check(NET,SWIFT)
    check_continuation(SWIFT,NET)
    check_continuation(NET,SWIFT)
    check_passwords(SWIFT,NET,"7")
    check_passwords(NET,SWIFT,"ё")
