import http.client, json, os, secrets, socket, ssl, subprocess as sp, sys, tempfile, time
from pathlib import Path
from contextlib import ExitStack
import runpy

endpoints = runpy.run_path(str(Path(__file__).with_name("https_settings.py")))[
    "endpoints"
]
root = Path(__file__).resolve().parent
bridge = str(root / "stdio.py")
os.umask(0o077)
env = {
    "PATH": "/usr/local/bin:/usr/bin:/bin",
    "DOTNET_PROCESSOR_COUNT": "2",
    "DOTNET_CLI_TELEMETRY_OPTOUT": "1",
}


def port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def run(*args, extra={}):
    p = sp.run(args, cwd=d, env=env | extra, capture_output=True, timeout=20)
    assert p.returncode == 0, "fixture command failed"


def stop(p):
    if p.poll() is None:
        p.terminate()
        try:
            p.wait(6)
        except sp.TimeoutExpired:
            p.kill()
            p.wait()


def launch(args, extra={}):
    p = sp.Popen(args, env=env | extra, cwd=d, stdin=-1, stdout=-1, stderr=sp.DEVNULL)
    stack.callback(stop, p)
    return p


def rpc(p, method, params, n):
    p.stdin.write(
        json.dumps(dict(jsonrpc="2.0", id=n, method=method, params=params)).encode()
        + b"\n"
    )
    p.stdin.flush()
    for _ in range(30):
        raw = p.stdout.readline()
        assert raw, "client exited"
        v = json.loads(raw)
        if v.get("id") == n:
            return v
    raise AssertionError


init = dict(
    protocolVersion="2025-06-18",
    capabilities={},
    clientInfo=dict(name="synthetic", version="1"),
)


def check_stdio(args):
    p = launch(args)
    assert "result" in rpc(p, "initialize", init, 1)
    assert len(rpc(p, "tools/list", {}, 2)["result"]["tools"]) == (11 if files else 10)
    if files:
        result = rpc(
            p,
            "tools/call",
            dict(
                name="switchboard_read_attachment",
                arguments=dict(messageId=sample, format="text"),
            ),
            10,
        )
        assert result["result"]["content"][1]["text"] == "fixture for SSH"
        print("PASS restricted attachment retrieval", flush=True)

    def call(name, a={}):
        return rpc(p, "tools/call", dict(name="switchboard_" + name, arguments=a), 3)

    assert (
        json.loads(call("session_info")["result"]["content"][0]["text"])["session"]
        == "a"
    )
    assert "result" in call("set_friendly_name", dict(name="Fixture A"))
    assert (
        json.loads(call("session_info")["result"]["content"][0]["text"])[
            "friendlyNames"
        ]["a"]
        == "Fixture A"
    )
    assert "result" in call("set_friendly_name", dict(name=""))
    assert "error" in call("read_message")
    assert "error" in call("send", dict(body="a", dedupeKey="x", op="ack"))
    assert "error" in call("management_scopes")
    assert "error" in call("ack", dict(messageId="msg_" + "0" * 32))
    mid = json.loads(
        call("send", dict(body="disposable example", dedupeKey=secrets.token_hex(8)))[
            "result"
        ]["content"][0]["text"]
    )["messageId"]
    recipient = launch(
        [
            "/usr/bin/python3",
            "-IB",
            bridge,
            "--session",
            "b",
            "--local-adapter",
            str(adapter),
        ]
    )
    assert "result" in rpc(recipient, "initialize", init, 1)

    def receive(name, **fields):
        v = rpc(
            recipient,
            "tools/call",
            dict(name="switchboard_" + name, arguments=fields),
            2,
        )
        return json.loads(v["result"]["content"][0]["text"])

    (item,) = receive("read_message", messageId=mid)
    assert (
        item["messageId"] == mid
        and item["sender"] == "a"
        and item["body"] == "disposable example"
    )
    assert "leaseReceipt" not in item
    assert receive("ack", messageId=mid, attempt=item["attempt"])["processed"]
    assert json.loads(
        call("message_status", dict(messageId=mid))["result"]["content"][0]["text"]
    )["processed"]
    stop(recipient)
    print(
        "PASS synthetic send, targeted read, explicit ACK and sender status", flush=True
    )
    stop(p)


files = True
dll = root.parents[1] / "src/Switchboard/bin/Release/net10.0/Switchboard.dll"
env["PATH"] = os.environ["PATH"]
with tempfile.TemporaryDirectory() as tmp, ExitStack() as stack:
    d = Path(tmp)
    env["HOME"] = str(d)
    a = d / "adapter"
    a.mkdir()
    http_port, tls_port, ssh_port = port(), port(), port()
    assert len({http_port, tls_port, ssh_port, 5080}) == 4
    adapter = a / "message.py"
    adapter.write_text(
        (root / "message.py")
        .read_text()
        .replace("127.0.0.1:5080", f"127.0.0.1:{http_port}")
    )
    db = d / "test.db"

    def admin(*args, extra={}):
        run("dotnet", dll, "admin", db, *args, extra=extra)

    admin("init")
    import datetime

    expiry = int(time.time()) + 600
    tokens = {}
    for user, peer in [("b", "a"), ("a", "b")]:
        token = secrets.token_urlsafe(40)
        tokens[user] = token
        (a / user).mkdir()
        (a / user / "binding.json").write_text(
            json.dumps(
                dict(
                    session=user,
                    peer=peer,
                    token=token,
                    issuedAt=expiry - 600,
                    expiresAt=expiry,
                )
            )
        )
        admin(
            "register",
            "--id",
            user,
            "--harness",
            "codex",
            "--project",
            "mock",
            "--workspace",
            "synthetic",
            "--expires-at",
            datetime.datetime.fromtimestamp(expiry, datetime.timezone.utc).isoformat(),
            "--token-env",
            "FIXTURE",
            extra={"FIXTURE": token},
        )
    admin("route", "a", "b", "allow")
    admin("route", "b", "a", "allow")
    key, cert = d / "key.pem", d / "cert.pem"
    run(
        "openssl",
        "req",
        "-new",
        "-x509",
        "-newkey",
        "rsa:2048",
        "-nodes",
        "-days",
        "1",
        "-keyout",
        key,
        "-out",
        cert,
        "-subj",
        "/CN=127.0.0.1",
        "-addext",
        "subjectAltName=IP:127.0.0.1",
        "-addext",
        "basicConstraints=critical,CA:FALSE",
    )
    settings = endpoints("127.0.0.1", tls_port, cert, key, http_port)
    for bad in ["0.0.0.0", "8.8.8.8"]:
        try:
            endpoints(bad, tls_port, cert, key, http_port)
        except ValueError:
            pass
        else:
            raise AssertionError
    if files:
        scratch = d / "scratch"
        scratch.mkdir(mode=0o700)
        settings["Switchboard__AttachmentDirectory"] = str(scratch)
    import base64, uuid

    eventdir = d / "relay"
    eventdir.mkdir()
    thread = str(uuid.uuid4())
    secret = "whsec_" + base64.b64encode(os.urandom(32)).decode()
    (eventdir / "encryption.key").write_bytes(os.urandom(32))
    (eventdir / "destinations.json").write_text(
        json.dumps({"two": "https://local.invalid/two"})
    )
    (eventdir / "targets.json").write_text(
        json.dumps({"two": dict(thread=thread, secret=secret)})
    )
    fake = d / "fake-queue"
    fake.write_text(
        '#!/usr/bin/env python3\nimport sys,json\nwith open("calls","a") as f: print(json.dumps(sys.argv[1:]),file=f)\n'
    )
    fake.chmod(0o700)
    relay = launch([sys.executable, "-IB", root / "wake.py", eventdir, fake])
    settings.update(
        Switchboard__AgentDirectoryFile=str(d / "directory.json"),
        Switchboard__ProjectGroups="true",
        Switchboard__EventsEnabled="true",
        Switchboard__LocalEventsDirectory=str(eventdir),
    )
    p = launch(
        ["dotnet", dll, "serve"],
        settings
        | {"Switchboard__Database": str(db), "Logging__LogLevel__Default": "Warning"},
    )
    for _ in range(150):
        try:
            with socket.create_connection(("127.0.0.1", tls_port), timeout=0.2):
                break
        except OSError:
            time.sleep(0.1)
    assert p.poll() is None

    def web(method, params, auth=None, extra={}):
        c = http.client.HTTPSConnection(
            "127.0.0.1",
            tls_port,
            context=ssl.create_default_context(cafile=str(cert)),
            timeout=8,
        )
        headers = {
            "Content-Type": "application/json",
            "Accept": "application/json, text/event-stream",
        } | extra
        if auth:
            headers["Authorization"] = "Bearer " + auth
        c.request(
            "POST",
            "/mcp",
            json.dumps(dict(jsonrpc="2.0", id=1, method=method, params=params)),
            headers,
        )
        r = c.getresponse()
        raw = r.read()
        c.close()
        if r.status != 200:
            return r.status, None
        if raw.startswith((b"event:", b"data:")):
            raw = next(l[5:] for l in raw.splitlines() if l.startswith(b"data:"))
        return r.status, json.loads(raw)["result"]

    try:
        untrusted = http.client.HTTPSConnection("127.0.0.1", tls_port, timeout=4)
        untrusted.connect()
    except ssl.SSLCertVerificationError:
        pass
    else:
        raise AssertionError("Unknown certificate trusted")
    assert web("initialize", init)[0] == 401
    assert web("initialize", init, "bad")[0] == 401
    assert web("initialize", init, token, {"Origin": "https://other.invalid"})[0] == 403
    assert web("initialize", init, token, {"Host": "other.invalid"})[0] == 400
    assert web("initialize", init, token)[0] == 200
    assert "switchboard_read_attachment" in {
        x["name"] for x in web("tools/list", {}, token)[1]["tools"]
    }
    result = web(
        "tools/call", dict(name="switchboard_session_info", arguments={}), token
    )[1]
    assert json.loads(result["content"][0]["text"])["session"]["id"] == "a"
    print(
        "PASS TLS, HTTP discovery and identity, missing/invalid bearer, origin, host, wildcard refusal",
        flush=True,
    )
    if files:
        sample = runpy.run_path(
            str(root / "file_fixture.py"), init_globals=globals().copy()
        )["sample"]
    check_stdio(
        [
            sys.executable,
            "-IB",
            bridge,
            "--session",
            "a",
            "--local-adapter",
            str(adapter),
            "--attachments",
        ]
    )
    manage = runpy.run_path(str(root / "groupctl.py"))["manage"]
    members = []
    for sid in ["one", "two", "three"]:
        tokens[sid] = secrets.token_urlsafe(40)
        admin(
            "register-persistent",
            "--id",
            sid,
            "--harness",
            "test",
            "--project",
            "demo",
            "--workspace",
            "fixture",
            "--token-env",
            "FIXTURE",
            extra={"FIXTURE": tokens[sid]},
        )
        members.append(
            dict(
                name=sid,
                session=sid,
                harness="test",
                workspace="fixture",
                role="member",
            )
        )
    admin("local-inbox", "two", eventdir, extra={"SB_LOCAL_SIGNING_SECRET": secret})
    spec = dict(project="demo", members=members)
    assert manage(db, "create", "demo", spec) == "applied"
    assert manage(db, "create", "demo", spec) == "unchanged"

    def group_call(name, **params):
        return web(
            "tools/call",
            dict(name="switchboard_" + name, arguments=dict(group="demo", **params)),
            tokens["one"],
        )[1]

    profiles = {
        "one": dict(
            machine="station",
            capabilities=["review", "unsafe/path"],
            state="busy",
            until=int(time.time()) + 60,
        ),
        "two": dict(state="online", until=1),
        "outsider": dict(machine="hidden"),
    }
    (d / "directory.json").write_text(json.dumps(profiles))
    roster = json.loads(group_call("members")["content"][0]["text"])
    assert len(roster) == 3 and "hidden" not in str(roster)
    people = {m["session"]: m for m in roster}
    assert people["one"]["machine"] == "station" and people["one"]["state"] == "busy"
    assert (
        people["one"]["capabilities"] == ["review"]
        and people["two"]["state"] == "unknown"
    )

    def broadcast():
        return group_call("group_send", to="*", dedupe_key="demo", body="synthetic")

    assert len(json.loads(broadcast()["content"][0]["text"])["deliveries"]) == 2
    assert all(
        x["duplicate"]
        for x in json.loads(broadcast()["content"][0]["text"])["deliveries"]
    )
    for _ in range(100):
        if (d / "calls").exists():
            break
        time.sleep(0.1)
    time.sleep(0.15)
    (call,) = (d / "calls").read_text().splitlines()
    args = json.loads(call)
    assert (
        args[:4] == ["queue", "--thread", thread, "--message"]
        and len(args) == 5
        and "msg_" in args[4]
        and "synthetic" not in args[4]
    )
    print(
        "PASS signed local verification, single metadata-only wake to synthetic queue"
    )
    assert manage(db, "remove", "demo", "two") == "applied"
    assert broadcast()["isError"]
    assert web(
        "tools/call",
        dict(name="switchboard_members", arguments=dict(group="demo")),
        tokens["two"],
    )[1]["isError"]
    assert manage(db, "drop", "demo") == "applied"
    print("PASS group membership, idempotence, fan-out, changed audience and removal")
    render = runpy.run_path(str(root / "dashboard.py"))["render"]
    report = render(db, scratch)
    assert (
        "persistent" in report
        and sample in report
        and "disposable example" not in report
    )
    assert all(value not in report for value in tokens.values())
    print("PASS private operator dashboard")
