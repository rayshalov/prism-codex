"""Cross-platform round trip with isolated app-servers and synthetic history only.
Run on macOS after ./test-app.sh and dotnet build Desktop/Checks -c Release.
"""
import json
import os
from pathlib import Path
import subprocess
import time
import tempfile
import uuid
from contextlib import contextmanager

BINARY = "/Applications/ChatGPT.app/Contents/Resources/codex-cli/CodexCLI.app/Contents/MacOS/codex"
SWIFT = [".build/checks/PrismChecks"]
NET = ["dotnet", "Desktop/Checks/bin/Release/net10.0/Checks.dll"]


@contextmanager
def server(home):
    env = dict(CODEX_HOME=str(home), HOME=str(home), PATH="/usr/bin:/bin")
    proc = subprocess.Popen([BINARY, "app-server", "--listen", "stdio://"], text=True, cwd=home, env=env,
                            stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
    seq = 0

    def request(method, **params):
        nonlocal seq
        seq += 1
        proc.stdin.write(json.dumps(dict(id=seq, method=method, params=params)) + "\n")
        proc.stdin.flush()
        while True:
            msg = json.loads(proc.stdout.readline())
            if msg.get("id") == seq and not msg.get("method"):
                assert "result" in msg, (method, msg.get("error"))
                return msg["result"]

    try:
        request("initialize", clientInfo=dict(name="prism_switch", version="1.9.0"), capabilities=dict(experimentalApi=True))
        proc.stdin.write('{"method":"initialized"}\n')
        proc.stdin.flush()
        yield request
    finally:
        proc.stdin.close()
        proc.wait(timeout=12)


def fixture(home, project):
    stamp = "2026-10-12T10:00:00.000Z"
    folder = home / "sessions/2026/10/12"
    folder.mkdir(parents=True)
    ids = []
    for n in range(2):
        tid = str(uuid.uuid4())
        ids.append(tid)
        rows = []

        def add(kind, **payload):
            rows.append(json.dumps(dict(timestamp=stamp, type=kind, payload=payload)))
        add("session_meta", id=tid, timestamp=stamp, cwd=str(project), originator="prism_switch", source="vscode",
            cli_version="0.0.0", model_provider="openai", history_mode="legacy")
        for i in range(3):
            turn = str(uuid.uuid4())
            prompt, reply = f"Вопрос {i} 🚀", f"Ответ {i} — \"код\"\nновая строка"
            add("event_msg", type="task_started", turn_id=turn, collaboration_mode_kind="default")
            add("response_item", type="message", role="user", content=[dict(type="input_text", text=prompt)])
            add("event_msg", type="user_message", message=prompt, images=[], local_images=[], text_elements=[])
            add("event_msg", type="agent_reasoning", text="PRIVATE-TEST-SENTINEL")
            add("response_item", type="message", role="assistant", content=[dict(type="output_text", text=reply)])
            add("event_msg", type="agent_message", message=reply, phase="final_answer")
            add("event_msg", type="task_complete", turn_id=turn)
        (folder / f"rollout-2026-10-12T10-00-00-{tid}.jsonl").write_text("\n".join(rows)+"\n")
    with server(home) as rpc:
        for tid in ids:
            rpc("thread/read", threadId=tid)
        rpc("project/import", idempotencyKey="prism-test", name="Проект", roots=[dict(path=str(project))], threads=ids)
        rpc("project/create", idempotencyKey="prism-empty", name="Empty", roots=[])
        for n,tid in enumerate(ids):
            rpc("thread/name/set", threadId=tid, name=f"Тест {n}")
        rpc("thread/archive", threadId=ids[1])
    return ids


def verify(home, ids, destination):
    with server(home) as rpc:
        projects = rpc("project/list")["data"]
        assert len(projects) == 2, projects
        project = next(x for x in projects if x["name"]=="Проект")
        assert Path(project["roots"][0]["path"]).resolve() == destination.resolve()
        for n,tid in enumerate(ids):
            chats = rpc("thread/list", archived=bool(n), currentAccountOnly=True, modelProviders=[])["data"]
            assert len(chats)==1 and chats[0]["id"]==tid and chats[0]["name"]==f"Тест {n}", chats
            assert chats[0]["projectId"]==project["id"] and Path(chats[0]["cwd"]).resolve()==destination.resolve()
            thread = rpc("thread/read", threadId=tid, includeTurns=True)["thread"]
            turns=thread["turns"]
            assert len(turns)==3, turns
            for i,turn in enumerate(turns):
                user,agent=turn["items"]
                assert user["content"][0]["text"]==f"Вопрос {i} 🚀"
                assert agent["text"]==f"Ответ {i} — \"код\"\nновая строка"
            assert "PRIVATE-TEST-SENTINEL" not in Path(thread["path"]).read_text()
        resumed = rpc("thread/resume", threadId=ids[0], excludeTurns=False)
        assert len(resumed["thread"]["turns"]) == 3


def paginated(home):
    # Local, intentionally unavailable provider records a user item without sending a real turn.
    (home / "config.toml").write_text("""
model_provider="fixture"
model="mock"
[model_providers.fixture]
name="Fixture"
base_url="http://127.0.0.1:1/v1"
request_max_retries=0
stream_max_retries=0
wire_api="responses"
""")
    with server(home) as rpc:
        chat = rpc("thread/start", cwd=str(home), historyMode="paginated")["thread"]
        rpc("turn/start", threadId=chat["id"], input=[dict(type="text",text="Проверка новой истории")])
        time.sleep(0.7)
    return chat["id"]


def main():
    with tempfile.TemporaryDirectory() as tmp:
        root = Path(tmp).resolve()
        (root / ".prism-history-test").touch()
        source, dest, first, second = [root / p for p in ("source","destination","first","second")]
        for d in (source,dest,first,second):
            d.mkdir()
        ids = fixture(source, root)
        for i,(write,read,out) in enumerate([(SWIFT,NET,first),(NET,SWIFT,second)]):
            file = root / f"{i}.prismhistory"
            subprocess.run(write+["--history-export",source,file],check=True)
            data = file.read_bytes()
            assert data.startswith(b"PRHST\x01") and b"PRIVATE-TEST-SENTINEL" not in data and str(root).encode() not in data
            file.write_bytes(data[:-1]+bytes([data[-1]^1]))
            assert subprocess.run(read+["--history-import",out,file],capture_output=True).returncode != 0
            assert not list(out.iterdir())
            file.write_bytes(data)
            for _ in range(2):
                subprocess.run(read+["--history-import",out,file],check=True)
            verify(out,ids,dest)
            print("PASS archive, remap, duplicate, project, restart and resume", i)
            for mode, expected in [("current", ids), (ids[1], ids[1:])]:
                target = root / f"scoped-{i}-{mode}"
                target.mkdir()
                archive = target.with_suffix(".prismhistory")
                subprocess.run(write+["--history-export",source,archive], check=True,
                               env=dict(os.environ, PRISM_TEST_SELECTION=mode))
                subprocess.run(read+["--history-import",target,archive], check=True)
                with server(target) as rpc:
                    projects = rpc("project/list")["data"]
                    assert [p["name"] for p in projects] == ["Проект"]
                    chats = [t["id"] for archived in (False, True) for t in
                             rpc("thread/list", archived=archived, modelProviders=[])["data"]]
                    assert chats == expected, chats
            for invalid in ["", ids[0]+","+str(uuid.uuid4())]:
                archive = root / "invalid.prismhistory"
                result = subprocess.run(write+["--history-export",source,archive], capture_output=True,
                                        env=dict(os.environ, PRISM_TEST_SELECTION=invalid))
                assert result.returncode != 0 and not archive.exists()
            print("PASS current, selected archive, related projects and stale selection", i)
        paged = root / "paged"
        paged.mkdir()
        tid = paginated(paged)
        for i, (write, read) in enumerate([(SWIFT, NET), (NET, SWIFT)]):
            out = root / f"modern-{i}"
            out.mkdir()
            file = root / f"modern-{i}.prismhistory"
            subprocess.run(write+["--history-export",paged,file],check=True)
            subprocess.run(read+["--history-import",out,file],check=True)
            with server(out) as rpc:
                thread = rpc("thread/resume", threadId=tid, excludeTurns=False)["thread"]
                assert thread["turns"][0]["items"][0]["content"][0]["text"]=="Проверка новой истории"
            print("PASS paginated chat with remapped working folder", i)


if __name__ == "__main__":
    main()
