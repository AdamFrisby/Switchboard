"""One request per forced SSH command. Operator pins the session in argv, never in stdin."""

import fcntl
import json
import os
from pathlib import Path
import re
import resource
import signal
import stat
import subprocess
import sys
import time

ROOT = Path(__file__).resolve().parent
BROKER = "http://127.0.0.1:5080/mcp"
NAME = r"[a-zA-Z0-9][a-zA-Z0-9_.:-]{0,127}"
MID = r"msg_[0-9a-f]{32}"
FIELDS = {
    "groups": set(),
    "members": {"group"},
    "info": set(),
    "label": {"name"},
    "read": {"messageId"},
    "attachment": {"messageId", "offset", "length", "format"},
    "send": {"dedupeKey", "body", "ttlSeconds", "group", "to"},
    "ack": {"messageId", "attempt"},
    "status": {"messageId"},
}


class Denied(Exception):
    pass


def require(ok, code="invalid_request"):
    if not ok:
        raise Denied(code)


def unique(pairs):
    obj = dict(pairs)
    require(len(pairs) == len(obj))
    return obj


def parse(raw):
    try:
        return json.loads(
            raw.decode("utf-8"),
            object_pairs_hook=unique,
            parse_constant=lambda _: require(False),
        )
    except (ValueError, RecursionError):
        raise Denied("invalid_request") from None


def matches(value, regex):
    return type(value) is str and re.fullmatch(regex, value) is not None


def request():
    require(
        not os.getenv("SSH_ORIGINAL_COMMAND")
        and not os.getenv("SSH_TTY")
        and not sys.stdin.isatty(),
        "command_denied",
    )
    signal.alarm(8)
    raw = sys.stdin.buffer.read(32769)
    signal.alarm(0)
    require(len(raw) <= 32768)
    q = parse(raw)
    require(type(q) is dict and type(q.get("op")) is str)
    op = q["op"]
    require(op in FIELDS and q.keys() - {"op"} <= FIELDS[op])
    if op == "members" or "group" in q or "to" in q:
        require(matches(q.get("group"), r"[A-Za-z0-9][A-Za-z0-9_.-]{0,63}"))
        if op == "send":
            require(
                q.get("to") == "*" or matches(q.get("to"), r"[a-z][a-z0-9_-]{0,31}")
            )
    if op == "send":
        require(matches(q.get("dedupeKey"), NAME))
        require(type(q.get("body")) is str and "\0" not in q["body"])
        try:
            require(0 < len(q["body"].encode("utf-8")) <= 16384)
        except UnicodeError:
            raise Denied("invalid_request") from None
        ttl = q.setdefault("ttlSeconds", 3600)
        require(type(ttl) is int and 1 <= ttl <= 86400)
    if op in ("ack", "status") or (op == "read" and "messageId" in q):
        require(matches(q.get("messageId"), MID))
    if op == "attachment":
        require(matches(q.get("messageId"), MID))
        require(
            q.get("format", "info") in ("info", "resource", "base64", "text", "image")
        )
        require(
            type(q.get("offset", 0)) is int and 0 <= q.get("offset", 0) <= 1073741824
        )
        require(
            type(q.get("length", 32768)) is int
            and 1 <= q.get("length", 32768) <= 262144
        )
    if op == "ack":
        attempt = q.get("attempt")
        require(type(attempt) is int and 1 <= attempt <= 2147483647)
    return q


def private(path, directory=False):
    st = path.lstat()
    require(
        st.st_uid == os.getuid()
        and not st.st_mode & 0o077
        and (
            stat.S_ISDIR(st.st_mode)
            if directory
            else stat.S_ISREG(st.st_mode) and st.st_nlink == 1
        ),
        "unsafe_state",
    )


def load_binding():
    require(len(sys.argv) == 2 and matches(sys.argv[1], NAME), "unavailable")
    folder = ROOT / sys.argv[1]
    private(ROOT, True)
    private(folder, True)
    path = folder / "binding.json"
    private(path)
    with path.open("rb") as f:
        raw = f.read(4097)
    require(len(raw) <= 4096, "binding_invalid")
    b = parse(raw)
    persistent = b.get("persistent") is True and b.get("expiresAt") is None
    require(
        set(b)
        == (
            {"session", "peer", "token", "issuedAt", "expiresAt"}
            | ({"persistent"} if persistent else set())
        )
        and b["session"] == sys.argv[1]
        and (b["peer"] is None or matches(b["peer"], NAME))
        and b["peer"] != b["session"]
        and matches(b["token"], r"[A-Za-z0-9_-]{32,128}"),
        "binding_invalid",
    )
    require(
        type(b["issuedAt"]) is int
        and b["issuedAt"] <= time.time()
        and (
            persistent
            or (
                type(b["expiresAt"]) is int
                and time.time() < b["expiresAt"] <= b["issuedAt"] + 86400
            )
        ),
        "expired",
    )
    return folder, b


def grouped(b, q):
    tools = {
        "groups": "switchboard_groups",
        "members": "switchboard_members",
        "send": "switchboard_group_send",
    }
    tool = tools[q["op"]]
    args = {} if q["op"] == "groups" else {"group": q["group"]}
    if q["op"] == "send":
        args.update(
            to=q["to"],
            body=q["body"],
            dedupe_key=q["dedupeKey"],
            ttl_seconds=q["ttlSeconds"],
        )
    return local_tool(b, tool, args)


def local_tool(b, tool, args):
    import http.client

    meta = {
        "io.modelcontextprotocol/protocolVersion": "2026-07-28",
        "io.modelcontextprotocol/clientInfo": {
            "name": "restricted-local",
            "version": "1",
        },
        "io.modelcontextprotocol/clientCapabilities": {},
    }
    v = {
        "jsonrpc": "2.0",
        "id": 1,
        "method": "tools/call",
        "params": {"name": tool, "arguments": args, "_meta": meta},
    }
    headers = {
        "Content-Type": "application/json",
        "Accept": "application/json, text/event-stream",
        "MCP-Protocol-Version": "2026-07-28",
        "Mcp-Method": "tools/call",
        "Mcp-Name": tool,
        "Authorization": "Bearer " + b["token"],
    }
    maximum = 2097152 if tool == "switchboard_read_attachment" else 131072
    conn = http.client.HTTPConnection(
        "127.0.0.1", int(BROKER.split(":")[-1].split("/")[0]), timeout=12
    )
    try:
        conn.request(
            "POST", "/mcp", json.dumps(v, ensure_ascii=False).encode(), headers
        )
        r = conn.getresponse()
        require(r.status == 200, "broker_error")
        data = r.read(maximum + 1)
        require(len(data) <= maximum, "invalid_result")
    except (OSError, http.client.HTTPException):
        raise Denied("transport_unconfirmed") from None
    finally:
        conn.close()
    if data.startswith((b"data:", b"event:")):
        data = next(l[5:].strip() for l in data.splitlines() if l.startswith(b"data:"))
    obj = parse(data)
    require(obj.get("id") == 1 and "result" in obj, "broker_error")
    result = obj["result"]
    if tool == "switchboard_read_attachment":
        require(
            not result.get("isError")
            and type(result.get("content")) is list
            and b["token"] not in json.dumps(result),
            "unavailable",
        )
        return result["content"]
    value = parse(result["content"][0]["text"].encode())
    if result.get("isError"):
        code = value.get("code")
        raise Denied(
            code
            if code
            in {
                "group_denied",
                "backpressure",
                "dedupe_conflict",
                "route_denied",
                "invalid_argument",
            }
            else "broker_error"
        )
    require(b["token"] not in json.dumps(value), "invalid_result")
    return value


def execute(q):
    folder, b = load_binding()
    session, peer = b["session"], b["peer"]
    info = local_tool(b, "switchboard_session_info", {})
    require(
        info["session"]["id"] == session
        and info["session"]["expiresAt"] == b["expiresAt"],
        "binding_mismatch",
    )
    if q["op"] in ("groups", "members") or "group" in q:
        return grouped(b, q)
    op = q["op"]
    if op == "label":
        require(type(q.get("name")) is str and len(q["name"]) <= 64)
        return local_tool(b, "switchboard_set_friendly_name", {"name": q["name"]})
    if op == "attachment":
        return local_tool(
            b,
            "switchboard_read_attachment",
            dict(
                message_id=q["messageId"],
                format=q.get("format", "info"),
                offset=q.get("offset", 0),
                length=q.get("length", 32768),
            ),
        )
    if op == "info":
        return {
            "session": session,
            "peer": peer,
            "expiresAt": b["expiresAt"],
            "friendlyNames": info.get("friendlyNames", {}),
        } | ({"persistent": True} if b.get("persistent") else {})
    if op == "send":
        require(peer is not None, "peer_pending")
        result = local_tool(
            b,
            "switchboard_send",
            dict(
                recipient=peer,
                dedupe_key=q["dedupeKey"],
                body=q["body"],
                ttl_seconds=q["ttlSeconds"],
            ),
        )
        require(matches(result["messageId"], MID), "invalid_result")
        return {k: result[k] for k in ("messageId", "duplicate")}
    if op == "status":
        result = local_tool(
            b, "switchboard_message_status", dict(message_id=q["messageId"])
        )
        require(result["messageId"] == q["messageId"], "invalid_result")
        return {
            k: result[k]
            for k in ("messageId", "state", "deliveryAttempts", "processed")
        }
    # Serialize receipt replacement and ACK, including across concurrent SSH connections.
    lock = os.open(folder, os.O_DIRECTORY | os.O_RDONLY | os.O_NOFOLLOW)
    try:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX | fcntl.LOCK_NB)
        except BlockingIOError:
            raise Denied("busy") from None
        if op == "read":
            target = q.get("messageId")
            items = (
                local_tool(b, "switchboard_read_message", {"message_id": target})
                if target is not None
                else local_tool(b, "switchboard_read_inbox", dict(limit=1))
            )
            if items == []:
                return []
            require(type(items) is list and len(items) == 1, "invalid_result")
            item = items[0]
            require(
                (target is None or target == item["messageId"])
                and item["recipient"] == item["originalRecipient"] == session
                and matches(item["messageId"], MID)
                and matches(item["leaseReceipt"], r"[0-9a-f]{32}")
                and type(item["attempt"]) is int
                and item["attempt"] > 0,
                "peer_mismatch",
            )
            path = folder / item["messageId"]
            # Broker dead-letter requeue can reset attempt numbers. Never reuse
            # an adapter handle even when the underlying broker counter resets.
            if path.exists():
                private(path)
                previous, _ = parse(path.read_bytes())
                item["attempt"] = max(item["attempt"], previous + 1)
            tmp = folder / ".receipt.tmp"
            with os.fdopen(
                os.open(
                    tmp, os.O_WRONLY | os.O_CREAT | os.O_TRUNC | os.O_NOFOLLOW, 0o600
                ),
                "w",
            ) as f:
                json.dump([item["attempt"], item["leaseReceipt"]], f)
            tmp.replace(path)
            return [
                {
                    k: item[k]
                    for k in ("messageId", "sender", "body", "attempt", "expiresAt")
                }
            ]
        path = folder / q["messageId"]
        require(path.exists(), "stale_lease")
        private(path)
        attempt, receipt = parse(path.read_bytes())
        require(
            attempt == q["attempt"] and matches(receipt, r"[0-9a-f]{32}"), "stale_lease"
        )
        result = local_tool(
            b, "switchboard_ack", dict(message_id=q["messageId"], lease_receipt=receipt)
        )
        require(result["processed"] is True, "invalid_result")
        return {"processed": True}
    finally:
        os.close(lock)


if __name__ == "__main__":
    os.umask(0o077)
    resource.setrlimit(resource.RLIMIT_CORE, (0, 0))
    signal.signal(signal.SIGALRM, lambda *_: require(False, "input_timeout"))
    try:
        q = request()
        reply = {"ok": True, "result": execute(q)}
    except Denied as exc:
        reply = {"ok": False, "error": str(exc)}
    except subprocess.TimeoutExpired:
        reply = {"ok": False, "error": "transport_unconfirmed"}
    except Exception:
        reply = {"ok": False, "error": "unavailable"}
    print(json.dumps(reply, ensure_ascii=True, separators=(",", ":")))
    sys.exit(0 if reply["ok"] else 1)
