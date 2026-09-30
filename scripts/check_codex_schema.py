#!/usr/bin/env python3
"""Check an already-exported Codex app-server schema; never starts Codex or a model."""
import argparse
import hashlib
import json
from pathlib import Path

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--schema-dir", required=True)
parser.add_argument("--cli-version", default="not supplied")
args = parser.parse_args()
root = Path(args.schema_dir)
checks = []
hashes = {}


def load(name):
    data = (root / name).read_bytes()
    hashes[name] = hashlib.sha256(data).hexdigest()
    return json.loads(data)


def check(condition, description):
    if not condition:
        raise SystemExit("INCOMPATIBLE: " + description)
    checks.append(description)


def enum_values(value):
    found = set()
    if isinstance(value, dict):
        found.update(v for v in value.get("enum", []) if isinstance(v, str))
        for item in value.values():
            found.update(enum_values(item))
    elif isinstance(value, list):
        for item in value:
            found.update(enum_values(item))
    return found


start = load("v2/ThreadStartParams.json")
response = load("v2/ThreadStartResponse.json")
call = load("DynamicToolCallParams.json")
result = load("DynamicToolCallResponse.json")
definitions = start.get("definitions", {})
check("dynamicTools" in start.get("properties", {}), "thread/start exposes dynamicTools")
variants = definitions.get("DynamicToolSpec", {}).get("oneOf", [])
function = next((v for v in variants if v.get("properties", {}).get("type", {}).get("enum") == ["function"]), None)
check(function is not None, "dynamic tools include the canonical function union")
check({"type", "name", "description", "inputSchema"}.issubset(function.get("required", [])), "function tool declarations require identity and schema")
check("read-only" in enum_values(definitions.get("SandboxMode", {})), "read-only pilot sandbox is represented")
check("untrusted" in enum_values(definitions.get("AskForApproval", {})), "untrusted approval policy is represented")
check({"cwd", "thread"}.issubset(response.get("required", [])), "thread/start response requires workspace and thread")
thread = response.get("definitions", {}).get("Thread", {})
check("id" in thread.get("required", []) and thread.get("properties", {}).get("id", {}).get("type") == "string", "host thread ID is a required string")
check({"threadId", "turnId", "callId", "tool", "arguments"}.issubset(call.get("required", [])), "tool callbacks require exact thread/turn/call attribution")
check({"contentItems", "success"}.issubset(result.get("required", [])), "dynamic tool responses require content and success")
check("inputText" in enum_values(result.get("definitions", {}).get("DynamicToolCallOutputContentItem", {})), "text tool result shape is represented")
print(json.dumps({"cliVersion": args.cli_version, "schemaCompatible": True, "checks": checks,
                  "schemaSha256": hashes, "runtimeTested": False, "modelTurns": 0}, indent=2))
