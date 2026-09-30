#!/usr/bin/env python3
"""Actual Copilot CLI ACP/MCP, deterministic loopback provider; no external models or keys."""
import argparse
import hashlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import queue
import re
import secrets
import shutil
import signal
import subprocess
import tempfile
import threading
import time


class Failure(Exception):
    pass


def need(value, label):
    if not value:
        raise Failure(label)


class FakeProvider(ThreadingHTTPServer):
    daemon_threads = True
    def __init__(self):
        super().__init__(("127.0.0.1", 0), FakeHandler)
        self.plan = None
        self.calls = 0
        self.unknown = 0
        self.error = None
        self.catalogs = []
        threading.Thread(target=self.serve_forever, daemon=True).start()


class FakeHandler(BaseHTTPRequestHandler):
    def log_message(self, *args):
        pass

    def do_POST(self):
        try:
            n = int(self.headers.get("Content-Length", "0"))
            need(self.path == "/v1/chat/completions" and 0 < n <= 262144, "fake provider request scope")
            body = json.loads(self.rfile.read(n))
            self.server.calls += 1
            need(self.server.calls <= 48, "fake provider request budget")
            plan = self.server.plan
            user_messages = [m.get("content", "") for m in body.get("messages", []) if m.get("role") == "user"]
            if plan is None or not any(plan["marker"] in json.dumps(m) for m in user_messages):
                self.server.unknown += 1
                self.send_error(400, "Only fixed synthetic prompts are supported")
                return
            need(body.get("stream") is True, "actual client must request streaming")
            names = [t.get("function", {}).get("name", "") for t in body.get("tools", [])]
            self.server.catalogs.append(names)
            need(names and all("switchboard" in n for n in names), "only Switchboard tools may be exposed")
            matches = [n for n in names if n.endswith(plan["tool"])]
            need(len(matches) == 1, "requested Switchboard tool must be present exactly once")
            if not plan["issued"]:
                plan["issued"] = True
                delta = {"role": "assistant", "tool_calls": [{"index": 0, "id": plan["call"], "type": "function", "function": {"name": matches[0], "arguments": json.dumps(plan["arguments"])}}]}
                finish = "tool_calls"
            else:
                results = [m for m in body["messages"] if m.get("role") == "tool" and m.get("tool_call_id") == plan["call"]]
                need(len(results) == 1, "actual CLI must return one MCP tool result")
                plan["result"] = results[0].get("content")
                delta = {"role": "assistant", "content": "Synthetic tool cycle finished."}
                finish = "stop"
            base = {"id": "chatcmpl-synthetic", "object": "chat.completion.chunk", "created": int(time.time()), "model": body.get("model", "synthetic")}
            chunks = [{**base, "choices": [{"index": 0, "delta": delta, "finish_reason": None}]},
                      {**base, "choices": [{"index": 0, "delta": {}, "finish_reason": finish}], "usage": {"prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2}}]
            payload = ("".join("data: " + json.dumps(c) + "\n\n" for c in chunks) + "data: [DONE]\n\n").encode()
            self.send_response(200)
            self.send_header("Content-Type", "text/event-stream")
            self.send_header("Content-Length", str(len(payload)))
            self.end_headers()
            self.wfile.write(payload)
        except Exception as exc:
            self.server.error = type(exc).__name__ + (": " + str(exc) if isinstance(exc, Failure) else "")
            self.send_error(400, "Synthetic request rejected")


class Acp:
    def __init__(self, executable, cwd, home, provider, available_tools="switchboard/*", model="synthetic-switchboard", max_output_tokens=256):
        self.requests = queue.Queue()
        self.id = 0
        self.notifications = []
        env = {"PATH": os.environ.get("PATH", "/usr/bin:/bin"), "HOME": str(home), "COPILOT_HOME": str(home),
               "COPILOT_OFFLINE": "true", "COPILOT_PROVIDER_BASE_URL": provider,
               "COPILOT_PROVIDER_TYPE": "openai", "COPILOT_PROVIDER_WIRE_API": "completions",
               "COPILOT_MODEL": model, "COPILOT_PROVIDER_MAX_PROMPT_TOKENS": "32768",
               "COPILOT_PROVIDER_MAX_OUTPUT_TOKENS": str(max_output_tokens), "NO_COLOR": "1"}
        self.process = subprocess.Popen([executable, "--acp", "--stdio", "--disable-builtin-mcps", "--no-custom-instructions", "--available-tools=" + available_tools, "--allow-tool=switchboard"],
                                        cwd=cwd, env=env, stdin=subprocess.PIPE, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, bufsize=1)
        self.errors = []
        def read():
            for line in self.process.stdout:
                if len(line) > 1048576:
                    self.requests.put(Failure("ACP response size")); return
                try: self.requests.put(json.loads(line))
                except ValueError: self.requests.put(Failure("Invalid ACP stdout")); return
            self.requests.put(Failure("Copilot process ended before response"))
        def stderr():
            for line in self.process.stderr:
                if len(self.errors) < 30: self.errors.append(line[:500])
        threading.Thread(target=read, daemon=True).start()
        threading.Thread(target=stderr, daemon=True).start()

    def send(self, value):
        self.process.stdin.write(json.dumps(value) + "\n"); self.process.stdin.flush()

    def request(self, method, params, timeout=30):
        self.id += 1
        expected = self.id
        self.send({"jsonrpc": "2.0", "id": expected, "method": method, "params": params})
        end = time.monotonic() + timeout
        while time.monotonic() < end:
            item = self.requests.get(timeout=max(.1, end - time.monotonic()))
            if isinstance(item, Exception): raise item
            if "method" in item:
                if "id" in item:
                    # The CLI gets prior permission only for the named synthetic Switchboard server.
                    # Never authorize ACP shell, file, unknown-tool or other permission requests.
                    if item["method"] == "session/request_permission":
                        self.send({"jsonrpc": "2.0", "id": item["id"], "result": {"outcome": {"outcome": "cancelled"}}})
                    else:
                        self.send({"jsonrpc": "2.0", "id": item["id"], "error": {"code": -32601, "message": "Unsupported fixture operation"}})
                else: self.notifications.append(item)
                continue
            need(item.get("id") == expected, "ACP response correlation")
            need("error" not in item, "ACP operation failed: " + method)
            return item["result"]
        raise Failure("ACP response deadline")

    def close(self):
        if self.process.poll() is None:
            try: self.process.stdin.close()
            except (BrokenPipeError, OSError): pass
            try: self.process.wait(timeout=5)
            except subprocess.TimeoutExpired: self.process.kill(); self.process.wait(timeout=5)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--copilot", required=True, help="Operator-installed official Copilot CLI executable; never downloaded by this harness")
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--server-dll", default="src/Switchboard/bin/Release/net10.0/Switchboard.dll")
    args = parser.parse_args()
    dll = Path(args.server_dll).resolve()
    need(dll.is_file(), "Build the Release broker first")
    root = Path(tempfile.mkdtemp(prefix="switchboard-copilot-synthetic-"))
    frozen = root / "broker"; shutil.copytree(dll.parent, frozen)
    db = root / "broker.db"
    env = {k: os.environ[k] for k in ("PATH", "DOTNET_ROOT", "DOTNET_ROOT_X64", "SystemRoot", "WINDIR") if k in os.environ}
    env.update({"DOTNET_PROCESSOR_COUNT": "2", "DOTNET_GCHeapHardLimit": "0x20000000", "DOTNET_CLI_TELEMETRY_OPTOUT": "1"})
    def admin(*cmd):
        run = subprocess.run([args.dotnet, str(frozen / dll.name), "admin", str(db), *cmd], env=env, cwd=root, capture_output=True, timeout=15)
        need(run.returncode == 0, "operator command failed: " + cmd[0])
        return json.loads(run.stdout)
    tokens = {s: "synthetic-only-" + secrets.token_hex(32) for s in ("a", "b")}
    broker = None; host = None; provider = None; checks = []; outcome = None
    home = root / "copilot-home"; home.mkdir()
    def check(condition, label):
        need(condition, label); checks.append(label); print("PASS " + label, flush=True)
    try:
        admin("init")
        for name in tokens:
            workspace = root / ("workspace-" + name); workspace.mkdir()
            # A fresh Git root prevents MCP/hooks config discovery from walking into any
            # ancestor repository. Empty templates and fresh HOME exclude user Git config.
            git_env = {"PATH": os.environ.get("PATH", "/usr/bin:/bin"), "HOME": str(home), "GIT_CONFIG_NOSYSTEM": "1"}
            subprocess.run(["git", "-c", "init.templateDir=", "-c", "core.hooksPath=/dev/null", "init", "--quiet", str(workspace)], env=git_env, capture_output=True, check=True, timeout=10)
            top = subprocess.run(["git", "-C", str(workspace), "rev-parse", "--show-toplevel"], env=git_env, capture_output=True, check=True, timeout=10)
            need(Path(top.stdout.decode().strip()).resolve() == workspace.resolve(), "Synthetic Git root must bound configuration discovery")
            admin("register", "--id", name, "--harness", "copilot-acp-synthetic", "--project", "project-" + name,
                  "--workspace", str(workspace), "--token-hash", hashlib.sha256(tokens[name].encode()).hexdigest(), "--ttl-minutes", "10")
        admin("route", "a", "b", "allow")
        broker_env = {**env, "Switchboard__Database": str(db), "Switchboard__EventsEnabled": "false", "ASPNETCORE_URLS": "http://127.0.0.1:0", "Logging__LogLevel__Default": "Warning", "Logging__LogLevel__Microsoft.Hosting.Lifetime": "Information"}
        broker = subprocess.Popen([args.dotnet, str(frozen / dll.name), "serve"], env=broker_env, cwd=root, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        ready = queue.Queue()
        def drain_broker():
            for line in broker.stdout:
                m = re.search(r"Now listening on: (http://127\.0\.0\.1:\d+)", line)
                if m: ready.put(m[1])
        threading.Thread(target=drain_broker, daemon=True).start()
        address = ready.get(timeout=20)
        provider = FakeProvider()
        host = Acp(str(Path(args.copilot).resolve()), root / "workspace-a", home, "http://127.0.0.1:%d/v1" % provider.server_port)
        init = host.request("initialize", {"protocolVersion": 1, "clientCapabilities": {}, "clientInfo": {"name": "switchboard-synthetic", "version": "1"}})
        check(init.get("protocolVersion") == 1 and init.get("agentCapabilities", {}).get("mcpCapabilities", {}).get("http") is True, "official Copilot ACP advertises HTTP MCP")
        sessions = {}
        for name in tokens:
            result = host.request("session/new", {"cwd": str(root / ("workspace-" + name)), "mcpServers": [{"type": "http", "name": "switchboard", "url": address + "/mcp", "headers": [{"name": "Authorization", "value": "Bearer " + tokens[name]}]}]})
            sessions[name] = result["sessionId"]
        check(sessions["a"] != sessions["b"], "same Copilot process returns distinct ACP session IDs")
        check(provider.calls == 0, "registration and MCP setup used no model requests")
        def tool(session, name, arguments):
            marker = "SWITCHBOARD_SYNTHETIC_" + secrets.token_hex(8)
            plan = {"marker": marker, "tool": "switchboard_" + name, "arguments": arguments, "issued": False, "call": "call_" + marker, "result": None}
            provider.plan = plan
            result = host.request("session/prompt", {"sessionId": sessions[session], "prompt": [{"type": "text", "text": marker + " Use only the specified synthetic Switchboard tool, then stop."}]}, timeout=40)
            need(provider.error is None, provider.error or "fake provider failed")
            need(result.get("stopReason") == "end_turn" and plan["result"] is not None, "Copilot tool turn did not complete")
            text = plan["result"]
            if isinstance(text, list): text = "\n".join(x.get("text", "") for x in text)
            # Copilot may wrap MCP text in a status envelope; preserve for fixture assertions only.
            return text
        a = tool("a", "session_info", {})
        b = tool("b", "session_info", {})
        check('"id":"a"' in a.replace(" ", "") and '"project":"project-a"' in a.replace(" ", ""), "session A uses its exact operator-bound principal")
        check('"id":"b"' in b.replace(" ", "") and '"project":"project-b"' in b.replace(" ", ""), "session B uses a different principal and project")
        sent = tool("a", "send", {"recipient": "b", "dedupe_key": "copilot-synthetic-one", "body": "Harmless synthetic greeting"})
        check('messageId' in sent and 'route_denied' not in sent, "real Copilot MCP client sends on explicit A to B route")
        denied = tool("b", "send", {"recipient": "a", "dedupe_key": "denied-reverse", "body": "Harmless denied reply"})
        check('route_denied' in denied, "same-process second session cannot borrow first session route")
        repeated = tool("a", "send", {"recipient": "b", "dedupe_key": "copilot-synthetic-one", "body": "Harmless synthetic greeting"})
        sent_data = json.loads(sent)
        repeated_data = json.loads(repeated)
        check(repeated_data["duplicate"] and repeated_data["messageId"] == sent_data["messageId"], "Copilot retry keeps durable dedupe identity")
        inbox = tool("b", "read_inbox", {"limit": 1})
        check('Harmless synthetic greeting' in inbox and 'leaseReceipt' in inbox, "real Copilot receiver leases the durable inbox")
        received = json.loads(inbox)
        need(len(received) == 1, "Expected one leased synthetic message")
        ack = tool("b", "ack", {"message_id": received[0]["messageId"], "lease_receipt": received[0]["leaseReceipt"]})
        check('processed' in ack, "Copilot receiver acknowledges its current processing lease")
        status = json.loads(tool("a", "message_status", {"message_id": sent_data["messageId"]}))
        check(status["processed"], "Copilot sender sees confirmed processing")
        admin("route", "b", "a", "allow")
        reply = tool("b", "send", {"recipient": "a", "dedupe_key": "allowed-reply", "body": "Harmless explicit reply", "parent_message_id": sent_data["messageId"]})
        check('messageId' in reply and 'route_denied' not in reply, "reverse reply succeeds only after explicit route grant")
        admin("route", "a", "b", "deny")
        denied_again = tool("a", "send", {"recipient": "b", "dedupe_key": "copilot-synthetic-one", "body": "Harmless synthetic greeting"})
        check('route_denied' in denied_again, "route revocation is enforced on an existing Copilot MCP connection and duplicate send")
        check(provider.calls <= 28 and provider.unknown == 0, "fixed fake-provider request budget and no background calls")
        outcome = {"outcome": "passed", "checks": len(checks), "provider": "loopback deterministic fake", "externalModelRequests": 0, "providerCredentialsLoaded": False, "fakeRequests": provider.calls, "artifactDirectory": str(root)}
    finally:
        cleanup_errors = []
        if host:
            try: host.close()
            except Exception as exc: cleanup_errors.append(type(exc).__name__)
        if provider:
            try: provider.shutdown()
            except Exception as exc: cleanup_errors.append(type(exc).__name__)
            try: provider.server_close()
            except Exception as exc: cleanup_errors.append(type(exc).__name__)
        if broker:
            try:
                if broker.poll() is None: broker.kill()
                broker.wait(timeout=10)
            except Exception as exc: cleanup_errors.append(type(exc).__name__)
        # Fixture files contain only synthetic data. Retain them for reproducible diagnostics.
        if cleanup_errors: raise Failure("Owned resource cleanup incomplete: " + ",".join(cleanup_errors))
    need(outcome is not None, "Fixture outcome missing")
    print(json.dumps(outcome))


if __name__ == "__main__":
    def interrupt(*_):
        raise KeyboardInterrupt()
    signal.signal(signal.SIGTERM, interrupt)
    try: main()
    except (Failure, queue.Empty, subprocess.TimeoutExpired, KeyboardInterrupt) as e:
        print(json.dumps({"outcome": "failed", "code": type(e).__name__, "detail": str(e) if isinstance(e, Failure) else "bounded fixture deadline", "externalModelRequests": 0}))
        raise SystemExit(1)
