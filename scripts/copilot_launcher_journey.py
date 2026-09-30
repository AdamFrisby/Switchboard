#!/usr/bin/env python3
"""Real C# launcher + official native Copilot + real MCP; deterministic local provider only."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import signal
import subprocess
import threading
import time
import uuid

import copilot_guarded_probe as f
from copilot_native_mcp import final_reply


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
        for cancel in (False, True):
            identity = str(uuid.uuid4()); token = "synthetic-native-" + uuid.uuid4().hex
            admin("register", "--id", identity, "--harness", "copilot-native", "--project", "synthetic-project",
                  "--workspace", str(fixture.workspace), "--token-hash", hashlib.sha256(token.encode()).hexdigest(), "--ttl-minutes", "10")
            bridge = f.Bridge(); fixture.bridges.append(bridge)
            env = dict(clean, APPROVED_SYNTHETIC_CREDENTIAL=token, COPILOT_PROVIDER_BASE_URL=bridge.url,
                       COPILOT_PROVIDER_TYPE="openai", COPILOT_PROVIDER_WIRE_API="completions", COPILOT_MODEL=f.MODEL,
                       COPILOT_PROVIDER_MAX_PROMPT_TOKENS="32768", COPILOT_PROVIDER_MAX_OUTPUT_TOKENS="128")
            child = Child([args.dotnet, str(launcher), "copilot", "--database", str(database), "--copilot", str(Path(args.copilot).resolve()),
                           "--session", identity, "--project", "synthetic-project", "--workspace", str(fixture.workspace), "--broker", fixture.address + "/mcp",
                           "--token-env", "APPROVED_SYNTHETIC_CREDENTIAL", "--prompt", f.PROMPT, "--timeout-seconds", "30"], env, fixture.root)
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
                f.require(all(profile["session"].get(k) == v for k, v in expected.items()) and profile["recipients"] == [], "native_binding_mismatch")
                f.complete(second, final_reply())
                child.process.wait(timeout=fixture.remaining(12))
                f.require(child.process.returncode == 0, "native_exit_failed")
            child.close()
            f.require(not child.exceeded and token.encode() not in child.output and token.encode() not in child.errors, "native_credential_echo")
            f.require(next(s for s in admin("sessions") if s["id"] == identity)["status"] == "revoked", "native_revoke_not_confirmed")
            f.require(bridge.pending.empty(), "unexpected_provider_request")
        result = {"outcome": "native_launcher_journey_verified", "normalToolCycle": True, "sigtermRevocation": True,
                  "exactBindingVerified": True, "switchboardToolsOnly": 5, "fakeProviderRequests": 3,
                  "externalModelCalls": 0, "providerCredentialsLoaded": False}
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
