#!/usr/bin/env python3
"""Fail-closed, one-shot synthetic Copilot/OpenRouter probe. Default is offline validation."""
import argparse
import copy
import datetime
import hashlib
import http.client
import errno
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import os
from pathlib import Path
import queue
import re
import secrets
import shutil
import signal
import socket
import ssl
import stat
import subprocess
import tempfile
import threading
import time
import urllib.error
import urllib.request

from copilot_synthetic import Acp

MODEL = "qwen/qwen3.8-27b:free"
ORIGIN = "https://openrouter.ai/api/v1/chat/completions"
CATALOG = "https://openrouter.ai/api/v1/models"
MARKER = "SWITCHBOARD_GUARDED_PROBE_V1"
PROMPT = MARKER + " Call switchboard_session_info exactly once with empty arguments. This is an isolated synthetic session. Do not call anything else."
SYSTEM = "This is a synthetic integration probe. Call the supplied read-only session-info tool once with empty arguments."
TOOL = "switchboard_session_info"
DESCRIPTION = "Read your authenticated session ID, its trusted project/workspace binding, expiry and currently permitted recipient IDs. This does not create identities or grant routes."
LIMIT = 256 * 1024
RESPONSE_LIMIT = 512 * 1024
PROVIDER = {"max_price": {"prompt": 0, "completion": 0, "request": 0}, "allow_fallbacks": False, "require_parameters": True}
LEDGER = "copilot-openrouter-one-shot.admission.json"


class Rejected(Exception):
    """Only fixed labels may be used; never wrap provider or credential exceptions."""


def require(condition, label):
    if not condition:
        raise Rejected(label)


def strict_json(raw):
    def unique(pairs):
        obj = {}
        for key, value in pairs:
            require(key not in obj, "duplicate_json_key")
            obj[key] = value
        return obj
    try:
        return json.loads(raw, object_pairs_hook=unique,
                          parse_constant=lambda _: (_ for _ in ()).throw(Rejected("nonfinite_json")))
    except (ValueError, UnicodeError, TypeError):
        raise Rejected("invalid_json") from None


def encoded(value):
    return json.dumps(value, separators=(",", ":"), allow_nan=False).encode()


class NoRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, *args, **kwargs):
        raise Rejected("redirect_refused")


def https_opener():
    # Default ProxyHandler retains the environment-managed HTTPS route. Never read,
    # copy, replace, print, or persist proxy variables. TLS verification stays on.
    return urllib.request.build_opener(urllib.request.HTTPSHandler(context=ssl.create_default_context()), NoRedirect())


def alarm_timeout(seconds):
    """POSIX main-thread whole-operation deadline, not a resettable socket timeout."""
    class Alarm:
        def __enter__(self):
            require(threading.current_thread() is threading.main_thread(), "transport_requires_main_thread")
            self.previous = signal.getsignal(signal.SIGALRM)
            def expired(*_):
                raise Rejected("transport_deadline")
            signal.signal(signal.SIGALRM, expired)
            signal.setitimer(signal.ITIMER_REAL, max(.001, seconds))
        def __exit__(self, *args):
            signal.setitimer(signal.ITIMER_REAL, 0)
            signal.signal(signal.SIGALRM, self.previous)
    return Alarm()


class TransportFailure(Rejected):
    def __init__(self, code, diagnostic):
        super().__init__(code)
        self.diagnostic = diagnostic


def safe_request_id(headers):
    if headers is None:
        return None
    # Only recognized opaque ID formats, never arbitrary header text/URLs/tokens.
    for name in ("x-request-id", "x-openrouter-request-id"):
        value = headers.get(name)
        if isinstance(value, str) and len(value) <= 100 and re.fullmatch(
                r"(?:[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}|req_[0-9a-fA-F]{16,64}|gen-[0-9]{6,20}-[A-Za-z0-9]{6,64})", value):
            return value
    return None


def transport_diagnostic(error, stage, phase, status=None, request_id=None):
    allowed_types = {"HTTPError", "URLError", "SSLError", "SSLCertVerificationError", "gaierror",
                     "TimeoutError", "ConnectionError", "ConnectionRefusedError", "ConnectionResetError",
                     "BrokenPipeError", "OSError", "RemoteDisconnected", "IncompleteRead", "Rejected"}
    chain = []
    current = error
    for _ in range(4):
        if not isinstance(current, BaseException) or current in chain:
            break
        chain.append(current)
        reason = getattr(current, "reason", None)
        current = reason if isinstance(reason, BaseException) else current.__cause__
    category = "transport_uncertain"
    http_error = next((e for e in chain if isinstance(e, urllib.error.HTTPError)), None)
    if http_error is not None:
        status = http_error.code if type(http_error.code) is int and 100 <= http_error.code <= 599 else None
        request_id = safe_request_id(http_error.headers)
        category = "http_rejection"
    elif any(isinstance(e, ssl.SSLCertVerificationError) for e in chain):
        category = "tls_validation_failed"
    elif any(isinstance(e, ssl.SSLError) for e in chain):
        category = "tls_failed"
    elif any(isinstance(e, socket.gaierror) for e in chain):
        category = "dns_failed"
    elif any(isinstance(e, ConnectionRefusedError) for e in chain):
        category = "connection_refused"
    elif any(isinstance(e, TimeoutError) for e in chain):
        category = "timeout_uncertain"
    elif any(isinstance(e, OSError) and e.errno in (errno.ENETUNREACH, errno.EHOSTUNREACH) for e in chain):
        category = "network_unreachable"
    elif any(isinstance(e, (ConnectionResetError, http.client.RemoteDisconnected, http.client.IncompleteRead)) for e in chain):
        category = "connection_interrupted_uncertain"
    elif isinstance(error, Rejected):
        category = "guard_transport_refusal"
    numbers = [e.errno for e in chain if isinstance(e, OSError) and type(e.errno) is int and abs(e.errno) < 100000]
    return {"stage": stage, "phase": phase, "category": category,
            "exceptionTypes": [type(e).__name__ if type(e).__name__ in allowed_types else "OtherTransportError" for e in chain],
            "errno": numbers[0] if numbers else None, "httpStatus": status,
            "requestId": request_id, "processingConfirmed": False, "retryAllowed": False}


def fetch(request, limit, timeout=30, opener=None):
    # Exactly one open call. No retry, redirect, alternate endpoint or fallback.
    require(0 < timeout <= 30, "transport_timeout_limit")
    stage = "public_catalog" if request.full_url == CATALOG else "inference" if request.full_url == ORIGIN else "synthetic_transport"
    phase, status, request_id = "open_or_response_headers", None, None
    try:
        with alarm_timeout(timeout):
            with (opener or https_opener()).open(request, timeout=timeout) as response:
                status = response.status if type(response.status) is int and 100 <= response.status <= 599 else None
                request_id = safe_request_id(response.headers)
                require(status == 200, "upstream_http_status")
                phase = "read_body"
                raw = response.read(limit + 1)
                require(len(raw) <= limit, "upstream_response_size")
                return raw
    except BaseException as exc:
        if isinstance(exc, (KeyboardInterrupt, SystemExit)):
            raise
        labels = {"redirect_refused", "transport_deadline", "upstream_http_status", "upstream_response_size", "operator_interrupted"}
        code = str(exc) if isinstance(exc, Rejected) and str(exc) in labels else "upstream_transport_failed"
        diagnostic = transport_diagnostic(exc, stage, phase, status, request_id)
        authorization = request.get_header("Authorization")
        if isinstance(authorization, str) and authorization.startswith("Bearer "):
            credential = authorization[7:]
            if credential and diagnostic["requestId"] and credential in diagnostic["requestId"]:
                diagnostic["requestId"] = None
        raise TransportFailure(code, diagnostic) from None


def validate_catalog(data):
    require(isinstance(data, dict) and isinstance(data.get("data"), list), "catalog_shape")
    entries = [m for m in data["data"] if isinstance(m, dict) and m.get("id") == MODEL]
    require(len(entries) == 1, "fixed_model_unavailable")
    model = entries[0]
    require(all(p in model.get("supported_parameters", []) for p in ("tools", "tool_choice", "max_tokens")), "fixed_model_lacks_required_parameters")
    pricing = model.get("pricing", {})
    require(isinstance(pricing, dict), "catalog_pricing")
    from decimal import Decimal, InvalidOperation
    try:
        require(all(Decimal(str(pricing[key])) == 0 for key in ("prompt", "completion")), "catalog_not_free")
        require("request" not in pricing or Decimal(str(pricing["request"])) == 0, "catalog_request_not_free")
    except (KeyError, InvalidOperation, ValueError):
        raise Rejected("catalog_price_missing_or_invalid") from None
    return {"model": MODEL, "tools": True, "promptPrice": "0", "completionPrice": "0", "tlsVerified": True, "redirects": "refused", "environmentHttpsRoute": True}


def public_catalog(timeout=20):
    return validate_catalog(strict_json(fetch(urllib.request.Request(CATALOG, headers={"Accept": "application/json"}), 8 * 1024 * 1024, timeout)))


def discover_tool(body):
    """Discovery is keyless, from this isolated CLI and synthetic broker only."""
    tools = body.get("tools")
    require(isinstance(tools, list) and len(tools) == 1, "one_tool_required")
    tool = tools[0]
    require(isinstance(tool, dict) and set(tool) == {"type", "function"} and tool["type"] == "function", "tool_shape")
    function = tool["function"]
    require(isinstance(function, dict) and set(function) <= {"name", "description", "parameters", "strict"}, "function_shape")
    require(function.get("name") in (TOOL, "switchboard-" + TOOL, "switchboard__" + TOOL), "tool_name")
    require(function.get("description") == DESCRIPTION, "tool_description")
    params = function.get("parameters")
    require(isinstance(params, dict) and params.get("type") == "object" and params.get("properties", {}) == {}, "empty_tool_parameters")
    require(set(params) <= {"type", "properties", "required", "additionalProperties", "$schema"} and params.get("required", []) == [], "tool_parameter_shape")
    require("strict" not in function or type(function["strict"]) is bool, "strict_boolean_required")
    require("additionalProperties" not in params or type(params["additionalProperties"]) is bool, "additional_properties_boolean_required")
    require("$schema" not in params or params["$schema"] in (
        "https://json-schema.org/draft/2020-12/schema", "http://json-schema.org/draft-07/schema#"), "schema_identifier_not_allowed")
    return copy.deepcopy(tool)


def user_text(message):
    content = message.get("content")
    if isinstance(content, str):
        return content
    require(isinstance(content, list) and all(isinstance(x, dict) and set(x) <= {"type", "text"} and x.get("type") == "text" and isinstance(x.get("text"), str) for x in content), "user_content_shape")
    return "\n".join(x["text"] for x in content)


def exact_synthetic_prompt(text):
    if text == PROMPT:
        return True
    # Copilot 1.0.89 prepends its own current_datetime element. Accept only this
    # precisely bounded generated wrapper, never arbitrary marker-containing text.
    match = re.fullmatch(r"<current_datetime>([0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{3}[+-][0-9]{2}:[0-9]{2})</current_datetime>\n\n" + re.escape(PROMPT), text)
    if not match:
        return False
    try:
        stamp = datetime.datetime.fromisoformat(match[1]).timestamp()
        return abs(stamp - time.time()) <= 120
    except (ValueError, OverflowError):
        return False


class Policy:
    def __init__(self, tool):
        self.tool = copy.deepcopy(tool)
        # Independently validate discovery, rather than trusting arbitrary caller data.
        discover_tool({"tools": [self.tool]})

    def prepare(self, raw, active):
        require(active, "unexpected_session_phase")
        require(isinstance(raw, bytes) and 0 < len(raw) <= LIMIT, "request_size")
        body = strict_json(raw)
        require(isinstance(body, dict), "request_object")
        allowed = {"model", "messages", "tools", "stream", "stream_options", "max_tokens", "max_completion_tokens", "temperature", "top_p", "frequency_penalty", "presence_penalty", "stop", "n", "parallel_tool_calls", "tool_choice", "provider"}
        require(set(body) <= allowed, "unknown_or_routing_fields")
        require(body.get("model") == MODEL, "fixed_model_required")
        require(body.get("stream") is True, "stream_required")
        require(body.get("tools") == [self.tool], "exact_discovered_tool_required")
        require("provider" not in body or body["provider"] == PROVIDER, "unsafe_provider_options")
        require(body.get("n", 1) == 1, "one_completion_required")
        for field in ("max_tokens", "max_completion_tokens"):
            require(field not in body or type(body[field]) is int and 0 < body[field] <= 128, "output_limit")
        messages = body.get("messages")
        require(isinstance(messages, list) and 1 <= len(messages) <= 8, "message_shape")
        require(all(isinstance(m, dict) and m.get("role") in ("system", "user") and set(m) <= {"role", "content"} for m in messages), "first_request_only")
        users = [m for m in messages if m["role"] == "user"]
        require(len(users) == 1 and exact_synthetic_prompt(user_text(users[0])), "fixed_synthetic_prompt_required")
        # Reconstruct rather than forwarding CLI context/paths/metadata. No real data
        # or system context can leave via this guard, even if discovery changes.
        return encoded({"model": MODEL, "messages": [{"role": "system", "content": SYSTEM}, {"role": "user", "content": PROMPT}], "tools": [{"type": "function", "function": {"name": self.tool["function"]["name"], "description": DESCRIPTION, "parameters": {"type": "object", "properties": {}, "required": [], "additionalProperties": False}}}], "tool_choice": {"type": "function", "function": {"name": self.tool["function"]["name"]}}, "parallel_tool_calls": False, "stream": True, "stream_options": {"include_usage": True}, "max_tokens": 128, "provider": copy.deepcopy(PROVIDER)})


class Admission:
    """Immutable fail-closed marker. ANY existing entry, even truncated, blocks."""
    def __init__(self, directory):
        self.claimed_here = False
        path = Path(directory)
        require(path.is_absolute() and path == path.resolve(), "state_directory_must_be_absolute_without_symlinks")
        try:
            self.fd = os.open(path, os.O_RDONLY | os.O_DIRECTORY | os.O_NOFOLLOW | os.O_CLOEXEC)
            st = os.fstat(self.fd)
            require(st.st_uid == os.getuid() and stat.S_IMODE(st.st_mode) & 0o077 == 0, "private_owned_state_directory_required")
        except Rejected:
            if hasattr(self, "fd"):
                os.close(self.fd)
            raise
        except OSError:
            raise Rejected("existing_private_state_directory_required") from None

    def claim(self):
        descriptor = None
        try:
            descriptor = os.open(LEDGER, os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW | os.O_CLOEXEC, 0o600, dir_fd=self.fd)
            payload = encoded({"state": "AMBIGUOUS", "model": MODEL, "origin": ORIGIN, "maximumOutboundInferences": 1, "retry": "forbidden"}) + b"\n"
            while payload:
                written = os.write(descriptor, payload)
                require(written > 0, "admission_write_failed")
                payload = payload[written:]
            os.fsync(descriptor)
            os.fsync(self.fd)
            self.claimed_here = True
        except FileExistsError:
            raise Rejected("admission_already_exists_do_not_retry") from None
        except OSError:
            raise Rejected("admission_durability_failed_do_not_retry") from None
        finally:
            if descriptor is not None:
                os.close(descriptor)

    def record_transport(self, diagnostic):
        # Separate evidence for THIS new claim only; never changes the admission.
        if not self.claimed_here:
            return False
        fd = None
        try:
            fd = os.open("copilot-openrouter-one-shot.transport.json", os.O_WRONLY | os.O_CREAT | os.O_EXCL | os.O_NOFOLLOW | os.O_CLOEXEC, 0o600, dir_fd=self.fd)
            payload = encoded(diagnostic) + b"\n"
            while payload:
                written = os.write(fd, payload)
                require(written > 0, "diagnostic_write_failed")
                payload = payload[written:]
            os.fsync(fd); os.fsync(self.fd)
            return True
        except (OSError, Rejected):
            return False
        finally:
            if fd is not None: os.close(fd)

    def close(self):
        os.close(self.fd)


def consume_credential(path):
    """The only credential-file read. Called after durable admission, never discovery."""
    fd = None
    try:
        fd = os.open(path, os.O_RDONLY | os.O_NOFOLLOW | os.O_CLOEXEC)
        st = os.fstat(fd)
        require(stat.S_ISREG(st.st_mode) and st.st_uid == os.getuid() and st.st_mode & 0o077 == 0 and 0 < st.st_size <= 16384, "credential_file_requirements")
        value = os.read(fd, 16385).strip()
        require(0 < len(value) <= 16384 and all(33 <= c <= 126 for c in value), "credential_format")
        return value.decode("ascii")
    except Rejected:
        raise
    except (OSError, ValueError, UnicodeError):
        raise Rejected("credential_unavailable") from None
    finally:
        if fd is not None:
            os.close(fd)


def inference(payload, credential, timeout):
    request = urllib.request.Request(ORIGIN, data=payload, method="POST", headers={"Content-Type": "application/json", "Accept": "text/event-stream", "Authorization": "Bearer " + credential})
    try:
        return fetch(request, RESPONSE_LIMIT, timeout)
    finally:
        request.remove_header("Authorization")


class Guard:
    def __init__(self, policy, admission, credential_loader, catalogue=public_catalog, transport=inference):
        self.policy, self.admission, self.credential_loader = policy, admission, credential_loader
        self.catalogue, self.transport = catalogue, transport
        self.active = False
        self.attempts = 0
        self.received = False
        self.catalogue_verified = False
        self.lock = threading.Lock()

    def handle(self, raw, timeout=30):
        payload = self.policy.prepare(raw, self.active)
        with self.lock:
            require(self.attempts == 0, "second_inference_refused")
            # Revalidate immediately before the durable claim and key read.
            self.catalogue()
            self.catalogue_verified = True
            self.admission.claim()
            self.attempts = 1
            credential = self.credential_loader()
            try:
                reply = self.transport(payload, credential, timeout)
                self.received = True
                return reply
            except TransportFailure as error:
                error.diagnostic["evidencePersisted"] = self.admission.record_transport(error.diagnostic)
                raise
            except Rejected:
                raise
            except Exception:
                raise Rejected("inference_ambiguous_do_not_retry") from None
            finally:
                credential = None


def fake_reply(tool):
    base = {"id": "chatcmpl-synthetic-guard", "object": "chat.completion.chunk", "created": 0, "model": MODEL}
    choice = {"index": 0, "delta": {"role": "assistant", "tool_calls": [{"index": 0, "id": "call_synthetic_guard", "type": "function", "function": {"name": tool["function"]["name"], "arguments": "{}"}}]}, "finish_reason": None}
    last = {"index": 0, "delta": {}, "finish_reason": "tool_calls"}
    return b"".join(b"data: " + encoded({**base, "choices": [c]}) + b"\n\n" for c in (choice, last)) + b"data: [DONE]\n\n"


class Bridge(ThreadingHTTPServer):
    daemon_threads = True
    def __init__(self):
        self.pending = queue.Queue()
        self.path = "/" + secrets.token_hex(16) + "/v1/chat/completions"
        super().__init__(("127.0.0.1", 0), BridgeHandler)
        self.thread = threading.Thread(target=self.serve_forever, daemon=True)
        self.thread.start()

    @property
    def url(self):
        return "http://127.0.0.1:%d%s" % (self.server_port, self.path[:-len("/chat/completions")])

    def close(self):
        self.shutdown()
        while True:
            try:
                complete(self.pending.get_nowait())
            except queue.Empty:
                break
        self.server_close()
        self.thread.join(timeout=1)
        require(not self.thread.is_alive(), "bridge_listener_cleanup")


class BridgeHandler(BaseHTTPRequestHandler):
    def setup(self):
        super().setup()
        self.connection.settimeout(3)

    def log_message(self, *args):
        pass

    def do_POST(self):
        try:
            lengths = self.headers.get_all("Content-Length", [])
            require(self.path == self.server.path and len(lengths) == 1 and not self.headers.get("Transfer-Encoding"), "local_request_scope")
            length = int(lengths[0])
            require(0 < length <= LIMIT, "request_size")
            raw = self.rfile.read(length)
            require(len(raw) == length, "incomplete_request")
            item = {"raw": raw, "done": threading.Event(), "status": 403, "reply": b'{"error":"guard_rejected"}'}
            self.server.pending.put(item)
            require(item["done"].wait(55), "guard_response_deadline")
            self.send_response(item["status"])
            self.send_header("Content-Type", "text/event-stream" if item["status"] == 200 else "application/json")
            self.send_header("Content-Length", str(len(item["reply"])))
            self.end_headers()
            self.wfile.write(item["reply"])
        except Exception:
            # Never print raw request/header/exception data.
            try:
                self.send_error(403, "Guard rejected request")
            except Exception:
                pass


def complete(item, reply=None):
    if reply is not None:
        item.update(status=200, reply=reply)
    item["done"].set()


def tool_observed(raw, workspace, tool):
    try:
        body = strict_json(raw)
        messages = body.get("messages", [])
        calls = [c for m in messages if m.get("role") == "assistant" for c in m.get("tool_calls", [])]
        require(len(calls) == 1, "one_observed_tool_call")
        call = calls[0]
        require(call.get("type") == "function" and call["function"]["name"] == tool["function"]["name"] and strict_json(call["function"]["arguments"]) == {}, "observed_tool_scope")
        results = [m for m in messages if m.get("role") == "tool" and m.get("tool_call_id") == call.get("id")]
        require(len(results) == 1, "one_observed_tool_result")
        data = strict_json(results[0]["content"])
        session = data["session"]
        return all(session.get(k) == v for k, v in {"id": "synthetic-probe", "harness": "copilot-guarded-probe", "project": "synthetic-project", "workspace": str(workspace), "status": "active"}.items()) and data.get("recipients") == []
    except Exception:
        return False


def safe_tool_reply(raw, tool):
    """Validate fragmented SSE tool semantics; never forward raw provider content."""
    require(isinstance(raw, bytes) and 0 < len(raw) <= RESPONSE_LIMIT, "provider_reply_size")
    try:
        text = raw.decode("utf-8")
    except UnicodeError:
        raise Rejected("provider_reply_encoding") from None
    name, arguments = "", ""
    done = False
    finish = False
    tool_seen = False
    for line in text.splitlines():
        if not line or line.startswith(":"):
            continue
        require(line.startswith("data: ") and not done, "provider_sse_shape")
        chunk = line[6:]
        if chunk == "[DONE]":
            done = True
            continue
        value = strict_json(chunk)
        require(isinstance(value, dict) and "error" not in value and isinstance(value.get("choices"), list), "provider_sse_shape")
        choices = value["choices"]
        if not choices:  # final usage chunk
            continue
        require(len(choices) == 1 and choices[0].get("index") == 0, "provider_one_choice")
        choice = choices[0]
        delta = choice.get("delta", {})
        require(isinstance(delta, dict) and delta.get("role", "assistant") == "assistant" and "function_call" not in delta, "provider_delta_scope")
        calls = delta.get("tool_calls", [])
        require(isinstance(calls, list) and len(calls) <= 1, "provider_one_tool_call")
        for call in calls:
            require(isinstance(call, dict) and call.get("index") == 0 and call.get("type", "function") == "function", "provider_tool_scope")
            function = call.get("function", {})
            require(isinstance(function, dict), "provider_function_scope")
            name_part, argument_part = function.get("name", ""), function.get("arguments", "")
            require(isinstance(name_part, str) and isinstance(argument_part, str), "provider_function_fragments")
            name += name_part
            arguments += argument_part
            require(len(name) <= 128 and len(arguments) <= 256, "provider_function_size")
            tool_seen = True
        if choice.get("finish_reason") is not None:
            require(choice["finish_reason"] == "tool_calls" and not finish, "provider_tool_call_incomplete")
            finish = True
    require(done and finish and tool_seen and name == tool["function"]["name"] and strict_json(arguments) == {}, "provider_expected_tool_call_missing")
    # This is a semantic equivalent of the validated call, with an owned call ID.
    # No provider text, identifiers, errors or reasoning enter CLI logs.
    return fake_reply(tool)


class Fixture:
    def __init__(self, args, deadline):
        self.root = Path(tempfile.mkdtemp(prefix="switchboard-guarded-probe-"))
        self.deadline = deadline
        self.broker = None
        self.hosts = []
        self.bridges = []
        self.args = args

    def remaining(self, maximum=30):
        value = self.deadline - time.monotonic()
        require(value > 0, "total_deadline")
        return min(maximum, value)

    def setup(self):
        dll = Path(self.args.server_dll).resolve()
        require(dll.is_file(), "prebuilt_broker_required")
        frozen = self.root / "broker"
        shutil.copytree(dll.parent, frozen)
        self.workspace = self.root / "synthetic-workspace"
        self.workspace.mkdir()
        self.home = self.root / "isolated-home"
        self.home.mkdir()
        env = {k: os.environ[k] for k in ("PATH", "DOTNET_ROOT", "DOTNET_ROOT_X64", "SystemRoot", "WINDIR") if k in os.environ}
        env.update({"HOME": str(self.home), "DOTNET_PROCESSOR_COUNT": "2", "DOTNET_GCHeapHardLimit": "0x20000000", "DOTNET_CLI_TELEMETRY_OPTOUT": "1"})
        git_env = {"PATH": env.get("PATH", "/usr/bin:/bin"), "HOME": str(self.home), "GIT_CONFIG_NOSYSTEM": "1"}
        subprocess.run(["git", "-c", "init.templateDir=", "-c", "core.hooksPath=/dev/null", "init", "--quiet", str(self.workspace)], env=git_env, capture_output=True, check=True, timeout=self.remaining(5))
        self.token = "synthetic-only-" + secrets.token_hex(32)
        db = self.root / "synthetic-broker.db"
        def admin(*command):
            result = subprocess.run([self.args.dotnet, str(frozen / dll.name), "admin", str(db), *command], env=env, cwd=self.root, capture_output=True, timeout=self.remaining(10))
            require(result.returncode == 0, "synthetic_broker_setup_failed")
        admin("init")
        admin("register", "--id", "synthetic-probe", "--harness", "copilot-guarded-probe", "--project", "synthetic-project", "--workspace", str(self.workspace), "--token-hash", hashlib.sha256(self.token.encode()).hexdigest(), "--ttl-minutes", "10")
        env.update({"Switchboard__Database": str(db), "Switchboard__EventsEnabled": "false", "ASPNETCORE_URLS": "http://127.0.0.1:0", "Logging__LogLevel__Default": "Warning", "Logging__LogLevel__Microsoft.Hosting.Lifetime": "Information"})
        self.broker = subprocess.Popen([self.args.dotnet, str(frozen / dll.name), "serve"], env=env, cwd=self.root, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True)
        ready = queue.Queue()
        def drain():
            for line in self.broker.stdout:
                match = re.search(r"Now listening on: (http://127\.0\.0\.1:\d+)", line)
                if match:
                    ready.put(match[1])
        threading.Thread(target=drain, daemon=True).start()
        self.address = ready.get(timeout=self.remaining(15))

    def start(self):
        bridge = Bridge()
        self.bridges.append(bridge)
        home = self.root / ("cli-home-" + str(len(self.hosts)))
        home.mkdir()
        host = Acp(str(Path(self.args.copilot).resolve()), self.workspace, home, bridge.url, available_tools="switchboard/" + TOOL, model=MODEL, max_output_tokens=128)
        self.hosts.append(host)
        init = host.request("initialize", {"protocolVersion": 1, "clientCapabilities": {}, "clientInfo": {"name": "switchboard-guarded-synthetic-probe", "version": "1"}}, timeout=self.remaining(10))
        require(init.get("protocolVersion") == 1 and init.get("agentCapabilities", {}).get("mcpCapabilities", {}).get("http") is True, "acp_http_mcp_required")
        session = host.request("session/new", {"cwd": str(self.workspace), "mcpServers": [{"type": "http", "name": "switchboard", "url": self.address + "/mcp", "headers": [{"name": "Authorization", "value": "Bearer " + self.token}]}]}, timeout=self.remaining(10))
        require(bridge.pending.empty(), "background_request_before_prompt")
        require(isinstance(session.get("sessionId"), str) and session["sessionId"], "acp_session_required")
        done = threading.Event()
        def prompt():
            try:
                host.request("session/prompt", {"sessionId": session["sessionId"], "prompt": [{"type": "text", "text": PROMPT}]}, timeout=self.remaining(50))
            except Exception:
                pass  # Expected: the second inference is denied. Never log raw CLI errors.
            finally:
                done.set()
        threading.Thread(target=prompt, daemon=True).start()
        return host, bridge, done

    def close(self):
        errors = []
        # All cleanup attempts are independent; no success report precedes these.
        for host in self.hosts:
            try:
                host.close()
            except Exception:
                errors.append("copilot_cleanup")
        for bridge in self.bridges:
            try:
                bridge.close()
            except Exception:
                errors.append("bridge_cleanup")
        if self.broker is not None:
            try:
                if self.broker.poll() is None:
                    self.broker.kill()
                self.broker.wait(timeout=3)
                self.broker.stdout.close()
            except Exception:
                errors.append("broker_cleanup")
        try:
            shutil.rmtree(self.root)
        except Exception:
            errors.append("synthetic_directory_cleanup")
        require(not errors, "owned_resource_cleanup_incomplete")


def shape_request():
    return {"model": MODEL, "stream": True, "messages": [{"role": "user", "content": PROMPT}], "tools": [{"type": "function", "function": {"name": TOOL, "description": DESCRIPTION, "parameters": {"type": "object", "properties": {}}}}]}


def run_fixture(args):
    previous_term = signal.getsignal(signal.SIGTERM)
    previous_int = signal.getsignal(signal.SIGINT)
    def cancelled(*_):
        raise Rejected("operator_interrupted")
    signal.signal(signal.SIGTERM, cancelled)
    started = time.monotonic()
    fixture = Fixture(args, started + 78)
    admission = None
    result = None
    def hard_stop():
        # Final backstop: do not survive the total 90-second budget or leave known
        # owned model/broker processes running. No success is emitted on this path.
        for process in [h.process for h in fixture.hosts] + [fixture.broker]:
            if process is not None:
                try:
                    process.kill()
                except Exception:
                    pass
        os._exit(124)
    watchdog = threading.Timer(90, hard_stop)
    watchdog.daemon = True
    watchdog.start()
    try:
        if args.live:
            admission = Admission(args.state_dir)
            # Refuse a spent run before spending time launching the synthetic fixture.
            try:
                os.stat(LEDGER, dir_fd=admission.fd, follow_symlinks=False)
            except FileNotFoundError:
                pass
            else:
                raise Rejected("admission_already_exists_do_not_retry")
        fixture.setup()
        host, bridge, done = fixture.start()
        item = bridge.pending.get(timeout=fixture.remaining(15))
        tool = discover_tool(strict_json(item["raw"]))
        policy = Policy(tool)
        policy.prepare(item["raw"], True)
        complete(item, fake_reply(tool))
        followup = bridge.pending.get(timeout=fixture.remaining(10))
        observed = tool_observed(followup["raw"], fixture.workspace, tool)
        complete(followup)
        require(observed, "synthetic_session_info_not_observed")
        host.close()
        if not args.live:
            result = {"outcome": "synthetic_shape_validated", "externalInferenceAttempts": 0, "credentialLoaded": False, "oneReadOnlyTool": True, "syntheticSessionInfoObserved": True}
        else:
            host, bridge, done = fixture.start()
            guard = Guard(policy, admission, lambda: consume_credential(args.credential_file), catalogue=lambda: public_catalog(fixture.remaining(20)))
            guard.active = True
            item = bridge.pending.get(timeout=fixture.remaining(15))
            try:
                reply = guard.handle(item["raw"], fixture.remaining(30))
                complete(item, safe_tool_reply(reply, tool))
            except Exception:
                complete(item)
                raise
            # Observe only the bounded next local request. Never allow a second
            # inference, even if Copilot retries, refines, or reports a tool result.
            tool_seen = False
            second_blocked = False
            until = time.monotonic() + fixture.remaining(8)
            while time.monotonic() < until:
                try:
                    item = bridge.pending.get(timeout=min(.2, max(.001, until - time.monotonic())))
                    tool_seen = tool_seen or tool_observed(item["raw"], fixture.workspace, tool)
                    second_blocked = True
                    complete(item)
                except queue.Empty:
                    if done.is_set():
                        break
            result = {"outcome": "one_inference_response_received", "externalInferenceAttempts": guard.attempts, "publicCatalogRevalidated": guard.catalogue_verified, "fixedOrigin": ORIGIN, "model": MODEL, "tlsVerified": True, "redirects": "refused", "maxOutputTokens": 128, "providerMaxPrice": PROVIDER["max_price"], "fallbacks": False, "secondInferenceBlocked": second_blocked, "syntheticSessionInfoObserved": tool_seen, "fullTurnProven": False, "admissionState": "AMBIGUOUS", "retry": "forbidden"}
    finally:
        # Ordinary cancellation must not interrupt a close halfway through and then
        # disable its watchdog. The hard deadline still kills known owned children.
        signal.signal(signal.SIGTERM, signal.SIG_IGN)
        signal.signal(signal.SIGINT, signal.SIG_IGN)
        try:
            fixture.close()
        finally:
            try:
                if admission is not None:
                    admission.close()
            finally:
                watchdog.cancel()
                signal.signal(signal.SIGTERM, previous_term)
                signal.signal(signal.SIGINT, previous_int)
    require(result is not None, "no_result")
    result["ownedResourcesCleaned"] = True
    return result


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__)
    mode = parser.add_mutually_exclusive_group()
    mode.add_argument("--live", action="store_true", help="Separately authorized one-shot inference; durable state is never reset")
    mode.add_argument("--test-shape", action="store_true", help="Actual CLI and broker with only a loopback fake provider, no credential")
    mode.add_argument("--check-catalog", action="store_true", help="Public metadata GET only; no credentials or inference")
    parser.add_argument("--credential-file", help="No default. Opaque existing private file, consumed only after admission")
    parser.add_argument("--state-dir", help="Existing absolute private directory; reuse exactly this directory forever for this probe")
    parser.add_argument("--copilot", help="Operator-installed official Copilot CLI executable")
    parser.add_argument("--dotnet", default="dotnet")
    parser.add_argument("--server-dll", default="src/Switchboard/bin/Release/net10.0/Switchboard.dll")
    args = parser.parse_args(argv)
    require(not (args.credential_file or args.state_dir) or args.live, "credential_and_state_options_require_explicit_live")
    if args.live:
        require(args.credential_file and args.state_dir, "live_requires_explicit_credential_file_and_state_dir")
    if args.live or args.test_shape:
        require(args.copilot, "explicit_copilot_executable_required")
        result = run_fixture(args)
    elif args.check_catalog:
        result = {"outcome": "public_catalog_verified", **public_catalog(), "fixedOrigin": ORIGIN, "externalInferenceAttempts": 0, "credentialLoaded": False}
    else:
        sample = shape_request()
        prepared = strict_json(Policy(discover_tool(sample)).prepare(encoded(sample), True))
        require(prepared["provider"] == PROVIDER and prepared["max_tokens"] == 128, "offline_validation_failed")
        result = {"outcome": "offline_policy_validated", "externalInferenceAttempts": 0, "credentialLoaded": False, "liveRunPerformed": False}
    print(json.dumps(result, sort_keys=True))
    return 0


if __name__ == "__main__":
    try:
        raise SystemExit(main())
    except Rejected as error:
        report = {"outcome": "blocked", "reason": str(error), "retry": "do_not_retry_if_admission_exists"}
        if isinstance(error, TransportFailure): report["transport"] = error.diagnostic
        print(json.dumps(report), flush=True)
        raise SystemExit(2)
    except Exception:
        print(json.dumps({"outcome": "blocked", "reason": "redacted_local_failure", "retry": "do_not_retry_if_admission_exists"}), flush=True)
        raise SystemExit(2)
