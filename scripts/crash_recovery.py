#!/usr/bin/env python3
"""Synthetic abrupt-process recovery check. Uses loopback only; never real agents or callbacks."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import re
import secrets
import selectors
import subprocess
import tempfile
import time
import urllib.request

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--dotnet", default="dotnet")
parser.add_argument("--server-dll", default="src/Switchboard/bin/Release/net10.0/Switchboard.dll")
args = parser.parse_args()
dll = Path(args.server_dll).resolve()
if not dll.is_file():
    raise SystemExit("Build the Release server first; --server-dll must identify its assembly")
artifacts = Path("artifacts").resolve()
artifacts.mkdir(exist_ok=True)
fixture = Path(tempfile.mkdtemp(prefix="crash-recovery-", dir=artifacts))
tokens = {s: "synthetic-only-" + secrets.token_hex(32) for s in ("a", "b")}
policy = {
    "sessions": [{"id": s, "harness": "synthetic-process", "project": "fixture-project",
                  "workspace": str(fixture), "tokenHash": hashlib.sha256(tokens[s].encode()).hexdigest(),
                  "expiresAt": int(time.time()) + 900} for s in tokens],
    "routes": [{"sender": "a", "recipient": "b"}], "revoke": []
}
(fixture / "synthetic.policy.json").write_text(json.dumps(policy))
env = dict(os.environ)
env.update({"ASPNETCORE_URLS": "http://127.0.0.1:0", "ASPNETCORE_ENVIRONMENT": "Production",
            "Switchboard__Database": str(fixture / "queue.db"),
            "Switchboard__Policy": str(fixture / "synthetic.policy.json"),
            "Switchboard__EventsEnabled": "false", "DOTNET_PROCESSOR_COUNT": "2",
            "DOTNET_GCHeapHardLimit": "0x20000000"})
process = None
address = None
checks = 0
http = urllib.request.build_opener(urllib.request.ProxyHandler({}))


def check(condition, label):
    global checks
    if not condition:
        raise AssertionError(label)
    checks += 1
    print("PASS " + label, flush=True)


def start():
    global process, address
    process = subprocess.Popen([args.dotnet, str(dll)], cwd=fixture, env=env,
                               stdout=subprocess.PIPE, stderr=subprocess.STDOUT, bufsize=0)
    output = b""
    deadline = time.monotonic() + 20
    with selectors.DefaultSelector() as selector:
        selector.register(process.stdout, selectors.EVENT_READ)
        while time.monotonic() < deadline:
            if process.poll() is not None:
                raise RuntimeError("Synthetic server stopped before readiness: " + output.decode(errors="replace"))
            if selector.select(timeout=0.25):
                output += os.read(process.stdout.fileno(), 65536)
                match = re.search(rb"Now listening on: (http://127\.0\.0\.1:\d+)", output)
                if match:
                    address = match.group(1).decode()
                    return
    raise TimeoutError("Synthetic server did not report its loopback address")


def crash():
    global process
    if process is not None:
        process.kill()  # Only this harness's child server, never a pre-existing process.
        process.wait(timeout=10)
        process.stdout.close()
        process = None


def rpc(session, method, parameters):
    metadata = {"io.modelcontextprotocol/protocolVersion": "2026-07-28",
                "io.modelcontextprotocol/clientInfo": {"name": "synthetic-crash-test", "version": "1"},
                "io.modelcontextprotocol/clientCapabilities": {}}
    payload = {"jsonrpc": "2.0", "id": 1, "method": method,
               "params": {**parameters, "_meta": metadata}}
    headers = {"Authorization": "Bearer " + tokens[session], "Content-Type": "application/json",
               "Accept": "application/json, text/event-stream", "MCP-Protocol-Version": "2026-07-28",
               "Mcp-Method": method}
    if "name" in parameters:
        headers["Mcp-Name"] = parameters["name"]
    request = urllib.request.Request(address + "/mcp", json.dumps(payload).encode(), headers)
    with http.open(request, timeout=10) as response:
        body = response.read(65536).decode()
    if body.startswith(("event:", "data:")):
        body = next(line[5:].strip() for line in body.splitlines() if line.startswith("data:"))
    result = json.loads(body)
    if "error" in result:
        raise RuntimeError("Synthetic RPC failed: " + json.dumps(result["error"]))
    return result["result"]


def tool(session, name, arguments, expected_error=None):
    result = rpc(session, "tools/call", {"name": name, "arguments": arguments})
    data = json.loads(result["content"][0]["text"])
    if expected_error is not None:
        check(result.get("isError") is True and data.get("code") == expected_error,
              "old processing receipt remains fenced across process loss")
    elif result.get("isError"):
        raise RuntimeError("Synthetic tool failed: " + json.dumps(data))
    return data


try:
    start()
    send = {"recipient": "b", "dedupe_key": "crash-send", "body": "Synthetic durable message"}
    first = tool("a", "switchboard_send", send)
    crash()
    start()
    second = tool("a", "switchboard_send", send)
    check(second["duplicate"] and second["messageId"] == first["messageId"],
          "acknowledged send and dedupe survive abrupt server termination")
    leased = tool("b", "switchboard_read_inbox", {"limit": 1})
    check(len(leased) == 1 and leased[0]["attempt"] == 1,
          "committed message is readable after a new process starts")
    lease_started = time.monotonic()
    crash()
    start()
    check(tool("b", "switchboard_read_inbox", {"limit": 1}) == [],
          "unexpired processing lease survives abrupt termination")
    print("Waiting for the production 60-second processing lease to expire", flush=True)
    time.sleep(max(0, 61 - (time.monotonic() - lease_started)))
    recovered = tool("b", "switchboard_read_inbox", {"limit": 1})
    check(len(recovered) == 1 and recovered[0]["attempt"] == 2 and
          recovered[0]["leaseReceipt"] != leased[0]["leaseReceipt"],
          "new process redelivers expired processing lease with a new receipt")
    tool("b", "switchboard_ack", {"message_id": first["messageId"],
         "lease_receipt": leased[0]["leaseReceipt"]}, expected_error="stale_lease")
    tool("b", "switchboard_ack", {"message_id": first["messageId"],
         "lease_receipt": recovered[0]["leaseReceipt"]})
    crash()
    start()
    status = tool("a", "switchboard_message_status", {"message_id": first["messageId"]})
    check(status["processed"] and tool("b", "switchboard_read_inbox", {"limit": 1}) == [],
          "processing acknowledgement survives a further abrupt restart")
    print(f"{checks} abrupt-process recovery checks passed; synthetic database: {fixture}", flush=True)
finally:
    crash()
