#!/usr/bin/env python3
"""Real C# launcher + official native Copilot + real MCP; deterministic local provider only."""
import argparse
import hashlib
import http.client
import json
import os
import queue
import re
from pathlib import Path
import signal
import subprocess
import threading
import time
import uuid
from datetime import datetime, timedelta, timezone
from urllib.parse import urlsplit

import copilot_guarded_probe as f
from copilot_native_mcp import final_reply


def tool_reply(tool, arguments):
    base = {"id": "chatcmpl-native-send", "object": "chat.completion.chunk", "created": 0, "model": f.MODEL}
    choice = {"index": 0, "delta": {"role": "assistant", "tool_calls": [{"index": 0, "id": "call_native_send", "type": "function",
        "function": {"name": tool["function"]["name"], "arguments": json.dumps(arguments)}}]}, "finish_reason": None}
    return b"".join(b"data: " + f.encoded({**base, "choices": [item]}) + b"\n\n" for item in
                    (choice, {"index": 0, "delta": {}, "finish_reason": "tool_calls"})) + b"data: [DONE]\n\n"


def call_mcp(address, token, name, arguments):
    target = urlsplit(address)
    f.require(target.scheme == "http" and target.hostname == "127.0.0.1", "fixture_literal_loopback_required")
    connection = http.client.HTTPConnection(target.hostname, target.port, timeout=8)
    metadata = {"io.modelcontextprotocol/protocolVersion": "2026-07-28", "io.modelcontextprotocol/clientCapabilities": {},
                "io.modelcontextprotocol/clientInfo": {"name": "synthetic-native-receiver", "version": "1"}}
    request = {"jsonrpc": "2.0", "id": 1, "method": "tools/call", "params": {"name": name, "arguments": arguments, "_meta": metadata}}
    try:
        connection.request("POST", "/mcp", f.encoded(request), {"Authorization": "Bearer " + token, "Content-Type": "application/json",
            "Accept": "application/json, text/event-stream", "MCP-Protocol-Version": "2026-07-28", "Mcp-Method": "tools/call", "Mcp-Name": name})
        response = connection.getresponse(); raw = response.read(1048577)
        f.require(response.status == 200 and len(raw) <= 1048576, "receiver_mcp_response")
        if response.getheader("Content-Type", "").startswith("text/event-stream"):
            raw = next(line[6:] for line in raw.splitlines() if line.startswith(b"data: "))
        result = f.strict_json(raw)["result"]
        f.require(not result.get("isError"), "receiver_tool_failed")
        return f.strict_json(result["content"][0]["text"])
    finally: connection.close()


class Child:
    def __init__(self, command, environment, workspace):
        self.process = subprocess.Popen(command, env=environment, cwd=workspace, stdin=subprocess.DEVNULL,
                                        stdout=subprocess.PIPE, stderr=subprocess.PIPE, start_new_session=True)
        self.output = bytearray(); self.errors = bytearray(); self.drains = []; self.exceeded = False
        for stream, target in ((self.process.stdout, self.output), (self.process.stderr, self.errors)):
            def drain(stream=stream, target=target):
                while block := stream.read(8192):
                    if len(target) + len(block) > 1048576:
                        self.exceeded = True
                        self.kill_group()
                        return
                    target.extend(block)
            thread = threading.Thread(target=drain, daemon=True); thread.start(); self.drains.append(thread)

    def kill_group(self):
        try: os.killpg(self.process.pid, signal.SIGKILL)
        except ProcessLookupError: pass

    def close(self):
        if self.process.poll() is None:
            self.process.terminate()
            try: self.process.wait(timeout=8)
            except subprocess.TimeoutExpired: self.kill_group(); self.process.wait(timeout=3)
        # Catch any unexpectedly detached-from-parent process still in our own process group.
        self.kill_group()
        for thread in self.drains: thread.join(timeout=2)
        self.process.stdout.close(); self.process.stderr.close()


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--copilot", required=True)
    parser.add_argument("--dotnet", required=True)
    parser.add_argument("--server-dll", default="src/Switchboard/bin/Release/net10.0/Switchboard.dll")
    parser.add_argument("--launcher-dll", default="src/Switchboard.Standalone/bin/Release/net10.0/Switchboard.Standalone.dll")
    parser.add_argument("--saved-runner", action="store_true", help="Exercise durable configure/prepare/approval/launch receipts around the real native client")
    args = parser.parse_args()
    launcher = Path(args.launcher_dll).resolve()
    f.require(launcher.is_file(), "prebuilt_launcher_required")
    fixture = f.Fixture(args, time.monotonic() + 90)
    previous = {sig: signal.getsignal(sig) for sig in (signal.SIGINT, signal.SIGTERM)}
    def interrupted(*_): raise f.Rejected("operator_interrupted")
    for sig in previous: signal.signal(sig, interrupted)
    def hard_stop():
        for child in fixture.hosts: child.kill_group()
        if fixture.broker is not None: fixture.broker.kill()
        os._exit(124)
    watchdog = threading.Timer(105, hard_stop); watchdog.daemon = True; watchdog.start()
    result = None
    try:
        fixture.setup()
        clean = {k: os.environ[k] for k in ("PATH", "DOTNET_ROOT", "DOTNET_ROOT_X64") if k in os.environ}
        clean.update({"HOME": str(fixture.home), "DOTNET_PROCESSOR_COUNT": "2", "DOTNET_GCHeapHardLimit": "0x20000000"})
        database = fixture.root / "synthetic-broker.db"
        broker = fixture.root / "broker" / Path(args.server_dll).name
        def admin(*command):
            completed = subprocess.run([args.dotnet, str(broker), "admin", str(database), *command], env=clean,
                                       cwd=fixture.root, capture_output=True, timeout=fixture.remaining(10))
            f.require(completed.returncode == 0, "operator_command_failed")
            return json.loads(completed.stdout)
        def restart_broker():
            fixture.broker.kill(); fixture.broker.wait(timeout=3); fixture.broker.stdout.close()
            env = dict(clean, Switchboard__Database=str(database), Switchboard__EventsEnabled="false", ASPNETCORE_URLS="http://127.0.0.1:0",
                       Logging__LogLevel__Default="Warning", Logging__LogLevel__Microsoft_Hosting_Lifetime="Information")
            env["Logging__LogLevel__Microsoft.Hosting.Lifetime"] = "Information"
            fixture.broker = subprocess.Popen([args.dotnet, str(broker), "serve"], env=env, cwd=fixture.root, stdout=subprocess.PIPE,
                                              stderr=subprocess.STDOUT, text=True)
            ready = queue.Queue()
            def drain():
                for line in fixture.broker.stdout:
                    if match := re.search(r"Now listening on: (http://127\.0\.0\.1:\d+)", line): ready.put(match[1])
            threading.Thread(target=drain, daemon=True).start()
            fixture.address = ready.get(timeout=fixture.remaining(15))
        for cancel in (False, True):
            identity = str(uuid.uuid4()); token = "synthetic-native-" + uuid.uuid4().hex
            admin("register", "--id", identity, "--harness", "copilot-native", "--project", "synthetic-project",
                  "--workspace", str(fixture.workspace), "--token-hash", hashlib.sha256(token.encode()).hexdigest(), "--ttl-minutes", "10")
            recipient = str(uuid.uuid4()); recipient_token = "synthetic-receiver-" + uuid.uuid4().hex
            admin("register", "--id", recipient, "--harness", "synthetic-mcp-client", "--project", "synthetic-project",
                  "--workspace", str(fixture.workspace), "--token-hash", hashlib.sha256(recipient_token.encode()).hexdigest(), "--ttl-minutes", "10")
            if not args.saved_runner:
                admin("route", identity, recipient, "allow")
            bridge = f.Bridge(); fixture.bridges.append(bridge)
            env = dict(clean, APPROVED_SYNTHETIC_CREDENTIAL=token, COPILOT_PROVIDER_BASE_URL=bridge.url,
                       COPILOT_PROVIDER_TYPE="openai", COPILOT_PROVIDER_WIRE_API="completions", COPILOT_MODEL=f.MODEL,
                       COPILOT_PROVIDER_MAX_PROMPT_TOKENS="32768", COPILOT_PROVIDER_MAX_OUTPUT_TOKENS="128")
            launch_arguments = ["copilot", "--database", str(database), "--copilot", str(Path(args.copilot).resolve()),
                                "--session", identity, "--project", "synthetic-project", "--workspace", str(fixture.workspace), "--broker", fixture.address + "/mcp",
                                "--token-env", "APPROVED_SYNTHETIC_CREDENTIAL", "--prompt", f.PROMPT, "--timeout-seconds", "30"]
            if args.saved_runner:
                def revision(): return str(admin("policy")["revision"])
                admin("profile", "--id", "native-builders", "--harness", "copilot-native", "--project", "synthetic-project",
                      "--workspace", str(fixture.workspace), "--revision", revision())
                admin("profile", "--id", "native-receivers", "--harness", "synthetic-mcp-client", "--project", "synthetic-project",
                      "--workspace", str(fixture.workspace), "--revision", revision())
                admin("profile-route", "native-builders", "native-receivers", "allow", "--revision", revision())
                admin("profile-bind", recipient, "native-receivers", "--revision", revision())
                state = fixture.root / ("saved-runner-" + identity)
                request_id = "saved-native-" + identity
                def runner(*command):
                    completed = subprocess.run([args.dotnet, str(launcher), "runner", *command], env=env,
                                               cwd=fixture.root, capture_output=True, timeout=fixture.remaining(10))
                    f.require(completed.returncode == 0 and token.encode() not in completed.stdout + completed.stderr, "saved_runner_command_failed")
                    return f.strict_json(completed.stdout)
                runner("configure", "--state", str(state), "--database", str(database), "--copilot", str(Path(args.copilot).resolve()),
                       "--broker", fixture.address + "/mcp", "--profile", "native-builders", "--timeout-seconds", "30")
                session = next(value for value in admin("sessions") if value["id"] == identity)
                prepared = runner("prepare", "--state", str(state), "--session", identity, "--request", request_id,
                                  "--recipients", recipient, "--token-env", "APPROVED_SYNTHETIC_CREDENTIAL",
                                  "--session-expires-at", datetime.fromtimestamp(session["expiresAt"], timezone.utc).isoformat(),
                                  "--expires-at", (datetime.now(timezone.utc) + timedelta(minutes=3)).isoformat())["request"]
                f.require(not runner("status", "--state", str(state), "--request", request_id)["readiness"]["ready"], "saved_runner_starts_pending")
                admin("approval-approve", request_id, "--fingerprint", prepared["fingerprint"], "--revision", str(prepared["policyRevision"]))
                f.require(runner("status", "--state", str(state), "--request", request_id)["readiness"]["ready"], "saved_runner_requires_explicit_approval")
                prompt_file = fixture.root / ("prompt-" + identity + ".txt"); prompt_file.write_text(f.PROMPT, encoding="utf-8")
                launch_arguments = ["runner", "launch", "--state", str(state), "--request", request_id,
                                    "--token-env", "APPROVED_SYNTHETIC_CREDENTIAL", "--prompt-file", str(prompt_file)]
            child = Child([args.dotnet, str(launcher), *launch_arguments], env, fixture.root)
            fixture.hosts.append(child)
            first = bridge.pending.get(timeout=fixture.remaining(15))
            body = f.strict_json(first["raw"])
            tools = body.get("tools", [])
            f.require(len(tools) == 5 and all("switchboard" in t["function"]["name"] for t in tools), "native_tool_scope")
            if cancel:
                child.process.terminate()
                child.process.wait(timeout=fixture.remaining(12))
                f.complete(first, final_reply())  # Release only the synthetic local pending request.
                f.require(child.process.returncode == 130, "sigterm_exit_mismatch")
            else:
                selected = [t for t in tools if t["function"]["name"].endswith(f.TOOL)]
                f.require(len(selected) == 1, "session_info_tool_missing")
                tool = selected[0]
                f.complete(first, f.fake_reply(tool))
                second = bridge.pending.get(timeout=fixture.remaining(12))
                messages = f.strict_json(second["raw"])["messages"]
                replies = [m for m in messages if m.get("role") == "tool"]
                f.require(len(replies) == 1, "one_tool_result_required")
                profile = f.strict_json(replies[0]["content"])
                expected = {"id": identity, "harness": "copilot-native", "project": "synthetic-project", "workspace": str(fixture.workspace), "status": "active"}
                f.require(all(profile["session"].get(k) == v for k, v in expected.items()) and [r["id"] for r in profile["recipients"]] == [recipient], "native_binding_mismatch")
                send_tool = next(t for t in tools if t["function"]["name"].endswith("switchboard_send"))
                f.complete(second, tool_reply(send_tool, {"recipient": recipient, "dedupe_key": "native-async-proof", "body": "synthetic asynchronous message", "ttl_seconds": 90}))
                third = bridge.pending.get(timeout=fixture.remaining(12))
                receipts = [m for m in f.strict_json(third["raw"])["messages"] if m.get("role") == "tool" and m.get("tool_call_id") == "call_native_send"]
                f.require(len(receipts) == 1, "native_send_receipt_required")
                sent = f.strict_json(receipts[0]["content"])
                f.require(isinstance(sent.get("messageId"), str), "native_acceptance_not_verified")
                f.complete(third, final_reply())
                child.process.wait(timeout=fixture.remaining(12))
                f.require(child.process.returncode == 0, "native_exit_failed")
            child.close()
            f.require(not child.exceeded and token.encode() not in child.output and token.encode() not in child.errors, "native_credential_echo")
            f.require(next(s for s in admin("sessions") if s["id"] == identity)["status"] == ("revoked" if cancel else "closed"), "native_terminal_state_not_confirmed")
            if args.saved_runner:
                outcome = runner("status", "--state", str(state), "--request", request_id)
                f.require(outcome["launch"] == ("failed_or_unconfirmed" if cancel else "completed"), "saved_runner_terminal_outcome")
                repeat = subprocess.run([args.dotnet, str(launcher), *launch_arguments], env=env, cwd=fixture.root,
                                        capture_output=True, timeout=fixture.remaining(10))
                f.require(repeat.returncode != 0 and f.strict_json(repeat.stderr).get("code") == "runner_launch_already_admitted",
                          "saved_runner_duplicate_invocation_refused")
                f.require(all(token not in p.read_text() and f.PROMPT not in p.read_text() for p in state.rglob("*.json")), "saved_runner_secret_and_prompt_absent")
            if not cancel:
                restart_broker()
                received = call_mcp(fixture.address, recipient_token, "switchboard_read_inbox", {"limit": 10})
                f.require(len(received) == 1 and received[0]["messageId"] == sent["messageId"] and received[0]["sender"] == identity, "post_exit_async_delivery_failed")
                call_mcp(fixture.address, recipient_token, "switchboard_ack", {"message_id": sent["messageId"], "lease_receipt": received[0]["leaseReceipt"]})
                f.require(admin("messages", "--id", sent["messageId"])[0]["state"] == "processed", "post_exit_async_ack_failed")
            f.require(bridge.pending.empty(), "unexpected_provider_request")
        result = {"outcome": "native_launcher_journey_verified", "normalToolCycle": True, "sigtermRevocation": True,
                  "postExitRestartDeliveryAndAck": True, "exactBindingVerified": True, "switchboardToolsOnly": 5, "fakeProviderRequests": 4,
                  "externalModelCalls": 0, "providerCredentialsLoaded": False}
        result["savedRunnerVerified"] = args.saved_runner
        result["savedRunnerDuplicateRefused"] = args.saved_runner
    finally:
        for sig in previous: signal.signal(sig, signal.SIG_IGN)
        try: fixture.close()
        finally:
            watchdog.cancel()
            for sig, handler in previous.items(): signal.signal(sig, handler)
    f.require(result is not None, "result_missing")
    result["ownedResourcesCleaned"] = True
    print(json.dumps(result))


if __name__ == "__main__":
    try: main()
    except f.Rejected as error:
        print(json.dumps({"outcome": "blocked", "reason": str(error), "externalModelCalls": 0})); raise SystemExit(1)
    except Exception as error:
        print(json.dumps({"outcome": "blocked", "exceptionType": type(error).__name__, "externalModelCalls": 0})); raise SystemExit(1)
