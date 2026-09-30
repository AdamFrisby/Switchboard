#!/usr/bin/env python3
"""Probe the installed native Copilot CLI lifecycle with a deterministic local provider."""
import argparse
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import signal
import subprocess
import sys
import tempfile
import threading
import time
import uuid


class Failure(Exception):
    pass


class Provider(ThreadingHTTPServer):
    daemon_threads = True
    def __init__(self):
        super().__init__(("127.0.0.1", 0), Handler)
        self.calls = 0
        self.unexpected = False
        threading.Thread(target=self.serve_forever, daemon=True).start()


class Handler(BaseHTTPRequestHandler):
    def log_message(self, *_): pass
    def do_POST(self):
        try:
            n = int(self.headers.get("Content-Length", "0"))
            if self.path != "/v1/chat/completions" or not 0 < n <= 262144: raise Failure("request scope")
            data = json.loads(self.rfile.read(n))
            self.server.calls += 1
            if self.server.calls > 32: raise Failure("local request budget")
            if data.get("tools"): self.server.unexpected = True; raise Failure("unexpected tool exposure")
            if data.get("stream"):
                base = {"id": "chatcmpl-native-synthetic", "object": "chat.completion.chunk", "created": 0, "model": "synthetic-native"}
                parts = [{**base, "choices": [{"index": 0, "delta": {"role": "assistant", "content": "Synthetic lifecycle check complete."}, "finish_reason": None}]},
                         {**base, "choices": [{"index": 0, "delta": {}, "finish_reason": "stop"}]}]
                body = ("".join("data: " + json.dumps(p) + "\n\n" for p in parts) + "data: [DONE]\n\n").encode()
                kind = "text/event-stream"
            else:
                body = json.dumps({"id": "chatcmpl-native-synthetic", "object": "chat.completion", "created": 0, "model": "synthetic-native", "choices": [{"index": 0, "message": {"role": "assistant", "content": "Synthetic lifecycle check complete."}, "finish_reason": "stop"}], "usage": {"prompt_tokens": 1, "completion_tokens": 1, "total_tokens": 2}}).encode()
                kind = "application/json"
            self.send_response(200); self.send_header("Content-Type", kind); self.send_header("Content-Length", str(len(body))); self.end_headers(); self.wfile.write(body)
        except Exception:
            self.send_error(400, "Synthetic request rejected")


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--copilot", required=True)
    args = parser.parse_args()
    root = Path(tempfile.mkdtemp(prefix="switchboard-native-lifecycle-"))
    home = root / "home"; home.mkdir()
    log = root / "hooks.jsonl"
    hook = root / "hook.py"
    hook.write_text('''import json,sys\nfrom pathlib import Path\npayload=json.load(sys.stdin)\nrecord={k:payload.get(k) for k in ("sessionId","cwd","source","reason")}\nrecord["event"]=sys.argv[1]\nwith open(sys.argv[2],"a") as stream: stream.write(json.dumps(record)+"\\n")\nprint("{}")\n''')
    hooks = home / "hooks"; hooks.mkdir()
    import shlex
    config = {"version": 1, "hooks": {event: [{"type": "command", "bash": " ".join(shlex.quote(s) for s in [sys.executable, str(hook), event, str(log)]), "timeoutSec": 5}] for event in ("sessionStart", "sessionEnd")}}
    (hooks / "lifecycle.json").write_text(json.dumps(config))
    env = {"PATH": os.environ.get("PATH", "/usr/bin:/bin"), "HOME": str(home), "COPILOT_HOME": str(home), "COPILOT_OFFLINE": "true", "COPILOT_PROVIDER_TYPE": "openai", "COPILOT_PROVIDER_WIRE_API": "completions", "COPILOT_MODEL": "synthetic-native", "COPILOT_PROVIDER_MAX_PROMPT_TOKENS": "32768", "COPILOT_PROVIDER_MAX_OUTPUT_TOKENS": "128", "NO_COLOR": "1"}
    workspaces = []
    for name in ("a", "b"):
        workspace = root / ("workspace-" + name); workspace.mkdir(); workspaces.append(workspace)
        subprocess.run(["git", "-c", "init.templateDir=", "-c", "core.hooksPath=/dev/null", "init", "--quiet", str(workspace)], env={"PATH":env["PATH"],"HOME":str(home),"GIT_CONFIG_NOSYSTEM":"1"}, check=True, capture_output=True, timeout=10)
    provider = Provider()
    env["COPILOT_PROVIDER_BASE_URL"] = "http://127.0.0.1:%d/v1" % provider.server_port
    binary = str(Path(args.copilot).resolve())
    common = [binary, "--disable-builtin-mcps", "--no-custom-instructions", "--no-auto-update", "--available-tools=switchboard/*", "--output-format=json"]
    results = []
    ids = [str(uuid.uuid4()), str(uuid.uuid4())]
    def run(label, cwd, options, prompt):
        before = len(log.read_text().splitlines()) if log.exists() else 0
        completed = subprocess.run([*common, *options, "-p", prompt], env=env, cwd=cwd, capture_output=True, timeout=30)
        events = [json.loads(line) for line in log.read_text().splitlines()][before:] if log.exists() else []
        types = []
        for line in completed.stdout.splitlines():
            try:
                row = json.loads(line)
                if isinstance(row, dict): types.append(row.get("type"))
            except ValueError: pass
        result = {"case": label, "exitCode": completed.returncode, "hookEvents": events, "stdoutTypes": types}
        results.append(result)
        print(json.dumps(result), flush=True)
        if completed.returncode != 0: raise Failure("native CLI case failed: " + label)
        expected_id=ids[1] if label=="fresh-second-id" else ids[0]
        expected_source="new" if label.startswith("fresh-") else "resume"
        begin=[e for e in events if e["event"]=="sessionStart"]
        end=[e for e in events if e["event"]=="sessionEnd"]
        if len(begin)!=1 or len(end)!=1 or begin[0]["sessionId"]!=expected_id or end[0]["sessionId"]!=expected_id or begin[0]["source"]!=expected_source or begin[0]["cwd"]!=str(workspaces[0]):
            raise Failure("native identity/workspace lifecycle changed: "+label)
    try:
        run("fresh-specified-id", workspaces[0], ["--session-id=" + ids[0]], "SWITCHBOARD_NATIVE_SYNTHETIC Start one harmless lifecycle check.")
        run("resume-same-id", workspaces[0], ["--resume=" + ids[0]], "SWITCHBOARD_NATIVE_SYNTHETIC Resume this synthetic check.")
        run("fresh-second-id", workspaces[0], ["--session-id=" + ids[1]], "SWITCHBOARD_NATIVE_SYNTHETIC Start another isolated check.")
        run("resume-requested-other-cwd", workspaces[1], ["--resume=" + ids[0]], "SWITCHBOARD_NATIVE_SYNTHETIC Check the resumed workspace binding.")
        run("prompt-mode-fork-command", workspaces[0], ["--resume=" + ids[0]], "/fork synthetic-fork")
        if provider.unexpected: raise Failure("unexpected tools reached fake provider")
    finally:
        signal.signal(signal.SIGTERM,signal.SIG_IGN)
        signal.signal(signal.SIGINT,signal.SIG_IGN)
        try: provider.shutdown()
        finally: provider.server_close()
    print(json.dumps({"outcome": "native_lifecycle_cases_verified", "cases": len(results), "localProviderCalls": provider.calls, "externalModelCalls": 0, "credentialsLoaded": False, "fixture": str(root)}))


if __name__ == "__main__":
    def interrupted(*_): raise Failure("operator_interrupted")
    signal.signal(signal.SIGTERM,interrupted)
    try: main()
    except Exception as error:
        print(json.dumps({"outcome":"blocked", "exceptionType":type(error).__name__, "reason":str(error) if isinstance(error,Failure) else "bounded fixture failure", "externalModelCalls":0}))
        raise SystemExit(1)
