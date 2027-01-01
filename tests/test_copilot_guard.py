#!/usr/bin/env python3
"""Synthetic safety checks: never read a real key or contact a real provider."""
import copy
import io
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
import json
import multiprocessing
import os
from pathlib import Path
import signal
import subprocess
import sys
import tempfile
import threading
import time
import unittest
from unittest.mock import Mock, patch
import urllib.request

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / "scripts"))
import copilot_guarded_probe as probe


def race_claim(directory, gate, results):
    admission = probe.Admission(directory)
    try:
        gate.wait(5)
        try:
            admission.claim()
            results.put("admitted")
        except probe.Rejected:
            results.put("blocked")
    finally:
        admission.close()


class PolicyTests(unittest.TestCase):
    def setUp(self):
        self.body = probe.shape_request()
        self.policy = probe.Policy(probe.discover_tool(self.body))

    def prepare(self, body=None, active=True):
        return probe.strict_json(self.policy.prepare(probe.encoded(self.body if body is None else body), active))

    def test_exact_minimal_fixed_envelope_and_price_forcing(self):
        self.body["messages"].insert(0, {"role": "system", "content": "LOCAL_ONLY_CANARY_PATH_AND_CONTEXT"})
        self.body["max_tokens"] = 120
        output = self.prepare()
        self.assertEqual(output["model"], probe.MODEL)
        self.assertEqual(output["max_tokens"], 128)
        self.assertEqual(output["provider"], probe.PROVIDER)
        self.assertFalse(output["provider"]["allow_fallbacks"])
        self.assertTrue(output["provider"]["require_parameters"])
        self.assertNotIn("parallel_tool_calls", output)
        self.assertNotIn("stream_options", output)
        self.assertEqual(output["tool_choice"]["function"]["name"], probe.TOOL)
        self.assertNotIn("LOCAL_ONLY_CANARY", json.dumps(output))
        self.assertEqual(output["messages"][-1]["content"], probe.PROMPT)

    def test_optional_schema_metadata_cannot_forward_context(self):
        for field in ("strict", "$schema", "additionalProperties"):
            body = copy.deepcopy(self.body)
            function = body["tools"][0]["function"]
            target = function if field == "strict" else function["parameters"]
            target[field] = "PRIVATE_CANARY_CONTEXT"
            with self.subTest(field=field), self.assertRaises(probe.Rejected):
                probe.Policy(probe.discover_tool(body))
        body = copy.deepcopy(self.body)
        function = body["tools"][0]["function"]
        function["strict"] = False
        function["parameters"].update({"$schema": "https://json-schema.org/draft/2020-12/schema", "additionalProperties": True})
        policy = probe.Policy(probe.discover_tool(body))
        output = probe.strict_json(policy.prepare(probe.encoded(body), True))
        outgoing = output["tools"][0]["function"]
        self.assertNotIn("strict", outgoing)
        self.assertNotIn("$schema", outgoing["parameters"])
        self.assertFalse(outgoing["parameters"]["additionalProperties"])
        self.assertEqual(outgoing["parameters"]["properties"], {})

    def test_public_metadata_does_not_require_unsupported_optional_parameters(self):
        catalog = {"data": [{"id": probe.MODEL, "supported_parameters": ["tools", "tool_choice", "max_tokens"], "pricing": {"prompt": "0", "completion": "0"}}]}
        probe.validate_catalog(catalog)
        prepared = self.prepare()
        # This matches the observed public parameter set. Optional knobs must not
        # make require_parameters routing reject an otherwise eligible endpoint.
        self.assertNotIn("parallel_tool_calls", prepared)
        self.assertNotIn("stream_options", prepared)
        self.assertTrue(prepared["provider"]["require_parameters"])
        for required in ("tools", "tool_choice", "max_tokens"):
            changed = copy.deepcopy(catalog)
            changed["data"][0]["supported_parameters"].remove(required)
            with self.assertRaises(probe.Rejected): probe.validate_catalog(changed)

    def test_wrong_model_prompt_tools_rejected(self):
        changes = [
            ("model", "openrouter/free"), ("model", "paid/model"),
            ("model", [probe.MODEL]), ("tools", []),
            ("tools", self.body["tools"] * 2),
            ("messages", [{"role": "user", "content": probe.PROMPT + " and do something else"}]),
            ("messages", [{"role": "user", "content": "Background refinement: " + probe.MARKER}]),
            ("messages", [{"role": "tool", "content": "synthetic result"}]),
            ("stream", False), ("n", 2), ("max_tokens", 129), ("max_completion_tokens", 1000),
            ("provider", {"allow_fallbacks": True}),
        ]
        for key, value in changes:
            body = copy.deepcopy(self.body)
            body[key] = value
            with self.subTest(key=key, value=value), self.assertRaises(probe.Rejected):
                self.prepare(body)
        for key in ("models", "route", "plugins", "fallbacks", "user", "metadata", "reasoning"):
            body = copy.deepcopy(self.body)
            body[key] = [probe.MODEL]
            with self.subTest(key=key), self.assertRaises(probe.Rejected):
                self.prepare(body)

    def test_exact_tool_schema_not_just_name(self):
        for mutate in (
            lambda f: f.update(name="switchboard_send"),
            lambda f: f.update(description="Extra untrusted instructions"),
            lambda f: f["parameters"].update(properties={"recipient": {"type": "string"}}),
        ):
            body = copy.deepcopy(self.body)
            mutate(body["tools"][0]["function"])
            with self.assertRaises(probe.Rejected):
                self.prepare(body)

    def test_oversize_duplicate_keys_and_wrong_phase(self):
        with self.assertRaises(probe.Rejected):
            self.policy.prepare(b"x" * (probe.LIMIT + 1), True)
        with self.assertRaises(probe.Rejected):
            probe.strict_json(b'{"model":"a","model":"b"}')
        with self.assertRaises(probe.Rejected):
            probe.strict_json(b'{"x":NaN}')
        with self.assertRaises(probe.Rejected):
            self.prepare(active=False)

    def test_catalog_requires_unique_free_tool_model(self):
        good = {"data": [{"id": probe.MODEL, "supported_parameters": ["tools", "tool_choice", "max_tokens"], "pricing": {"prompt": "0", "completion": "0"}}]}
        self.assertEqual(probe.validate_catalog(good)["model"], probe.MODEL)
        for bad in ({"data": []}, {"data": good["data"] * 2}):
            with self.assertRaises(probe.Rejected):
                probe.validate_catalog(bad)
        for field, value in (("prompt", "0.01"), ("completion", "NaN"), ("request", "0.1")):
            bad = copy.deepcopy(good)
            bad["data"][0]["pricing"][field] = value
            with self.assertRaises(probe.Rejected):
                probe.validate_catalog(bad)
        bad = copy.deepcopy(good)
        bad["data"][0]["supported_parameters"] = []
        with self.assertRaises(probe.Rejected):
            probe.validate_catalog(bad)


class ReplyTests(unittest.TestCase):
    def setUp(self):
        self.tool = probe.shape_request()["tools"][0]
        self.reply = probe.fake_reply(self.tool)

    def test_only_valid_expected_tool_semantics_returned(self):
        self.assertEqual(probe.safe_tool_reply(self.reply, self.tool), self.reply)
        with_text = self.reply.replace(b'"role":"assistant"', b'"role":"assistant","content":"NEVER_FORWARD_PROVIDER_TEXT","reasoning":"NEVER_FORWARD_REASONING"')
        clean = probe.safe_tool_reply(with_text, self.tool)
        self.assertNotIn(b"NEVER_FORWARD", clean)
        self.assertEqual(clean, self.reply)

    def test_fragmented_function_validates(self):
        chunks = [
            {"choices": [{"index": 0, "delta": {"tool_calls": [{"index": 0, "function": {"name": "switchboard_", "arguments": "{"}}]}}]},
            {"choices": [{"index": 0, "delta": {"tool_calls": [{"index": 0, "function": {"name": "session_info", "arguments": "}"}}]}, "finish_reason": "tool_calls"}]},
        ]
        reply = b"".join(b"data: " + probe.encoded(c) + b"\n\n" for c in chunks) + b"data: [DONE]\n\n"
        self.assertEqual(probe.safe_tool_reply(reply, self.tool), self.reply)

    def test_wrong_tool_arguments_truncation_multiple_calls_rejected(self):
        wrongs = [
            self.reply.replace(b"switchboard_session_info", b"switchboard_send"),
            self.reply.replace(b'"arguments":"{}"', b'"arguments":"{\\"extra\\":1}"'),
            self.reply.replace(b"data: [DONE]\n\n", b""),
            self.reply.replace(b'"finish_reason":"tool_calls"', b'"finish_reason":"length"'),
            self.reply.replace(b'"index":0,"id"', b'"index":1,"id"'),
            b"data: {\"error\":\"REDACT_ME\"}\n\ndata: [DONE]\n\n",
        ]
        for raw in wrongs:
            with self.subTest(raw=raw), self.assertRaises(probe.Rejected):
                probe.safe_tool_reply(raw, self.tool)

    def test_timestamp_wrapper_exact_and_fresh(self):
        stamp = probe.datetime.datetime.now(probe.datetime.timezone.utc).isoformat(timespec="milliseconds")
        valid = "<current_datetime>" + stamp + "</current_datetime>\n\n" + probe.PROMPT
        self.assertTrue(probe.exact_synthetic_prompt(valid))
        self.assertFalse(probe.exact_synthetic_prompt(valid + "extra"))
        self.assertFalse(probe.exact_synthetic_prompt(valid.replace(stamp, "2000-01-01T00:00:00.000+00:00")))
        self.assertFalse(probe.exact_synthetic_prompt("<current_datetime>arbitrary</current_datetime>\n\n" + probe.PROMPT))


class AdmissionTests(unittest.TestCase):
    def test_replay_after_restart_truncated_or_symlink_marker_always_blocks(self):
        for marker in ("normal", "truncated", "symlink"):
            with self.subTest(marker=marker), tempfile.TemporaryDirectory() as directory:
                if marker == "normal":
                    first = probe.Admission(directory)
                    first.claim()
                    first.close()
                elif marker == "truncated":
                    Path(directory, probe.LEDGER).touch()
                else:
                    Path(directory, probe.LEDGER).symlink_to(Path(directory, "missing"))
                again = probe.Admission(directory)
                try:
                    with self.assertRaises(probe.Rejected):
                        again.claim()
                finally:
                    again.close()

    def test_marker_is_durable_ambiguous_and_contains_no_key_path(self):
        with tempfile.TemporaryDirectory() as directory:
            admission = probe.Admission(directory)
            try:
                with patch.object(probe.os, "fsync", wraps=os.fsync) as fsync:
                    admission.claim()
                    self.assertEqual(fsync.call_count, 2)
                marker = Path(directory, probe.LEDGER)
                data = json.loads(marker.read_text())
                self.assertEqual(data["state"], "AMBIGUOUS")
                self.assertEqual(data["retry"], "forbidden")
                self.assertEqual(marker.stat().st_mode & 0o777, 0o600)
                self.assertNotIn("credential", marker.read_text())
            finally:
                admission.close()

    def test_cross_process_concurrent_admission_exactly_one(self):
        with tempfile.TemporaryDirectory() as directory:
            ctx = multiprocessing.get_context("fork")
            gate, results = ctx.Event(), ctx.Queue()
            workers = [ctx.Process(target=race_claim, args=(directory, gate, results)) for _ in range(6)]
            try:
                for worker in workers:
                    worker.start()
                gate.set()
                outcomes = [results.get(timeout=5) for _ in workers]
                self.assertEqual(outcomes.count("admitted"), 1)
                self.assertEqual(outcomes.count("blocked"), 5)
            finally:
                for worker in workers:
                    worker.join(timeout=2)
                    if worker.is_alive():
                        worker.kill()
                        worker.join()
                results.close()

    def test_private_existing_directory_required_no_auto_create(self):
        with tempfile.TemporaryDirectory() as directory:
            missing = Path(directory, "not-created")
            with self.assertRaises(probe.Rejected):
                probe.Admission(missing)
            self.assertFalse(missing.exists())
            public = Path(directory, "public")
            public.mkdir(mode=0o755)
            public.chmod(0o755)  # Keep the negative fixture public under a restrictive umask.
            with self.assertRaises(probe.Rejected):
                probe.Admission(public)
            linked = Path(directory, "linked")
            linked.symlink_to(directory)
            with self.assertRaises(probe.Rejected):
                probe.Admission(linked)


class GuardTests(unittest.TestCase):
    def setUp(self):
        self.directory = tempfile.TemporaryDirectory()
        self.admission = probe.Admission(self.directory.name)
        self.body = probe.shape_request()
        self.loader = Mock(return_value="synthetic-not-a-real-credential")
        self.catalog = Mock(return_value={"synthetic": True})
        self.transport = Mock(return_value=b"synthetic response")
        self.guard = probe.Guard(probe.Policy(probe.discover_tool(self.body)), self.admission, self.loader, self.catalog, self.transport)
        self.guard.active = True

    def tearDown(self):
        self.admission.close()
        self.directory.cleanup()

    def test_background_and_refinement_before_admission_or_credential(self):
        for content in ("Summarize session title", "Refine request", probe.PROMPT + " follow-up"):
            bad = copy.deepcopy(self.body)
            bad["messages"][0]["content"] = content
            with self.assertRaises(probe.Rejected):
                self.guard.handle(probe.encoded(bad))
        self.loader.assert_not_called()
        self.catalog.assert_not_called()
        self.transport.assert_not_called()
        self.assertFalse(Path(self.directory.name, probe.LEDGER).exists())

    def test_catalog_failure_never_spends_marker_or_loads_key(self):
        self.catalog.side_effect = probe.Rejected("fixed_model_unavailable")
        with self.assertRaises(probe.Rejected):
            self.guard.handle(probe.encoded(self.body))
        self.loader.assert_not_called()
        self.transport.assert_not_called()
        self.assertFalse(Path(self.directory.name, probe.LEDGER).exists())

    def test_order_admission_then_key_then_exactly_one_transport_no_retry(self):
        order = []
        self.catalog.side_effect = lambda: order.append("catalog")
        def credential():
            self.assertTrue(Path(self.directory.name, probe.LEDGER).exists())
            order.append("credential")
            return "synthetic-only"
        self.loader.side_effect = credential
        self.transport.side_effect = lambda *args: order.append("transport") or b"synthetic"
        self.assertEqual(self.guard.handle(probe.encoded(self.body)), b"synthetic")
        self.assertEqual(order, ["catalog", "credential", "transport"])
        with self.assertRaises(probe.Rejected):
            self.guard.handle(probe.encoded(self.body))
        self.assertEqual(self.loader.call_count, 1)
        self.assertEqual(self.transport.call_count, 1)
        self.assertEqual(self.catalog.call_count, 1)

    def test_uncertain_transport_preserves_marker_and_never_reloads(self):
        self.transport.side_effect = TimeoutError("MUST_NOT_APPEAR_SYNTHETIC_SECRET")
        with self.assertRaisesRegex(probe.Rejected, "^inference_ambiguous_do_not_retry$"):
            self.guard.handle(probe.encoded(self.body))
        self.assertEqual(json.loads(Path(self.directory.name, probe.LEDGER).read_text())["state"], "AMBIGUOUS")
        with self.assertRaises(probe.Rejected):
            self.guard.handle(probe.encoded(self.body))
        self.assertEqual(self.loader.call_count, 1)
        self.assertEqual(self.transport.call_count, 1)

    def test_restart_replay_blocks_before_credential(self):
        self.admission.claim()
        with self.assertRaises(probe.Rejected):
            self.guard.handle(probe.encoded(self.body))
        self.loader.assert_not_called()
        self.transport.assert_not_called()

    def test_tool_result_request_never_admitted(self):
        self.guard.handle(probe.encoded(self.body))
        self.body["messages"].append({"role": "tool", "content": "synthetic result"})
        with self.assertRaises(probe.Rejected):
            self.guard.handle(probe.encoded(self.body))
        self.assertEqual(self.loader.call_count, 1)
        self.assertEqual(self.transport.call_count, 1)

    def test_credentials_never_consumed_in_default_or_shape_option_validation(self):
        with patch.object(probe, "consume_credential") as consume, patch.object(probe, "run_fixture") as fixture:
            for args in (["--credential-file", "/not-opened"], ["--test-shape", "--credential-file", "/not-opened"], ["--live"]):
                with self.assertRaises(probe.Rejected):
                    probe.main(args)
            with patch("sys.stdout", new_callable=io.StringIO):
                probe.main([])
            consume.assert_not_called()
            fixture.assert_not_called()

    def test_zero_key_reads_after_durability_failure(self):
        with patch.object(probe.os, "fsync", side_effect=OSError("private information")):
            with self.assertRaises(probe.Rejected):
                self.guard.handle(probe.encoded(self.body))
        self.loader.assert_not_called()
        self.transport.assert_not_called()
        self.assertTrue(Path(self.directory.name, probe.LEDGER).exists())


class LocalHandler(BaseHTTPRequestHandler):
    requests = 0
    def log_message(self, *args):
        pass
    def do_GET(self):
        type(self).requests += 1
        if self.path == "/redirect":
            self.send_response(302)
            self.send_header("Location", "/destination")
            self.end_headers()
        elif self.path == "/slow":
            time.sleep(.3)
            try:
                self.send_response(200)
                self.end_headers()
                self.wfile.write(b"slow")
            except OSError:
                pass
        else:
            self.send_response(200)
            self.end_headers()
            self.wfile.write(b"ok")


class TransportTests(unittest.TestCase):
    def setUp(self):
        LocalHandler.requests = 0
        self.server = ThreadingHTTPServer(("127.0.0.1", 0), LocalHandler)
        self.server.daemon_threads = True
        self.thread = threading.Thread(target=self.server.serve_forever, daemon=True)
        self.thread.start()
        self.opener = urllib.request.build_opener(urllib.request.ProxyHandler({}), probe.NoRedirect())

    def tearDown(self):
        self.server.shutdown()
        self.server.server_close()
        self.thread.join(timeout=2)
        self.assertFalse(self.thread.is_alive())

    def fetch(self, path, timeout=1):
        return probe.fetch(urllib.request.Request("http://127.0.0.1:%d%s" % (self.server.server_port, path)), 1024, timeout, self.opener)

    def test_redirect_refused_without_followup_request(self):
        with self.assertRaisesRegex(probe.Rejected, "redirect_refused"):
            self.fetch("/redirect")
        self.assertEqual(LocalHandler.requests, 1)

    def test_whole_transport_timeout_no_retry(self):
        begin = time.monotonic()
        with self.assertRaises(probe.Rejected):
            self.fetch("/slow", .05)
        self.assertLess(time.monotonic() - begin, .25)
        self.assertEqual(LocalHandler.requests, 1)
        self.assertEqual(signal.getitimer(signal.ITIMER_REAL), (0.0, 0.0))

    def test_tls_verification_and_fixed_inference_origin(self):
        with patch.object(probe.ssl, "create_default_context", wraps=probe.ssl.create_default_context) as factory:
            opener = probe.https_opener()
            context = next(h._context for h in opener.handlers if isinstance(h, urllib.request.HTTPSHandler))
            factory.assert_called_once_with()
            self.assertTrue(context.check_hostname)
            self.assertEqual(context.verify_mode, probe.ssl.CERT_REQUIRED)
        with patch.object(probe, "fetch", return_value=b"ok") as fetch:
            probe.inference(b"{}", "synthetic-token", 1)
            request = fetch.call_args.args[0]
            self.assertEqual(request.full_url, probe.ORIGIN)
            self.assertEqual(request.method, "POST")
            self.assertIsNone(request.get_header("Authorization"))


class DiagnosticTests(unittest.TestCase):
    def test_http_status_without_provider_ids_or_response_text(self):
        body = io.BytesIO(b"PRIVATE_BODY_CANARY")
        error = probe.urllib.error.HTTPError("https://bad.invalid/PRIVATE_URL", 401, "PRIVATE_REASON", {"x-request-id": "req_0123456789abcdef", "Authorization": "PRIVATE_HEADER"}, body)
        value = probe.transport_diagnostic(error, "inference", "open_or_response_headers")
        self.assertEqual(value["category"], "http_rejection")
        self.assertEqual(value["httpStatus"], 401)
        self.assertNotIn("requestId", value)
        self.assertFalse(value["processingConfirmed"])
        self.assertFalse(value["retryAllowed"])
        self.assertEqual(body.tell(), 0)
        self.assertNotIn("PRIVATE", json.dumps(value))
        body.close()

    def test_realistic_prefixed_key_suffix_echo_is_never_retained(self):
        suffix = "abcdef0123456789" * 4
        credential = "sk-or-v1-" + suffix
        opener = Mock()
        opener.open.side_effect = probe.urllib.error.HTTPError(probe.ORIGIN, 403, "private", {"x-request-id": "req_" + suffix}, None)
        request = urllib.request.Request(probe.ORIGIN, headers={"Authorization": "Bearer " + credential})
        with self.assertRaises(probe.TransportFailure) as caught:
            probe.fetch(request, 32, 1, opener)
        self.assertNotIn("requestId", caught.exception.diagnostic)
        self.assertNotIn(credential, json.dumps(caught.exception.diagnostic))
        self.assertNotIn(suffix, json.dumps(caught.exception.diagnostic))

    def test_nested_tls_exception_is_typed_not_stringified(self):
        error = probe.urllib.error.URLError(probe.ssl.SSLCertVerificationError(1, "PRIVATE_TLS_REASON"))
        value = probe.transport_diagnostic(error, "public_catalog", "open_or_response_headers")
        self.assertEqual(value["category"], "tls_validation_failed")
        self.assertEqual(value["exceptionTypes"], ["URLError", "SSLCertVerificationError"])
        self.assertEqual(value["errno"], 1)
        self.assertNotIn("PRIVATE", json.dumps(value))

    def test_connection_and_dns_codes_are_bounded(self):
        cases = [(ConnectionRefusedError(111, "PRIVATE"), "connection_refused"),
                 (probe.socket.gaierror(-2, "PRIVATE"), "dns_failed"),
                 (OSError(probe.errno.ENETUNREACH, "PRIVATE"), "network_unreachable")]
        for error, category in cases:
            value = probe.transport_diagnostic(probe.urllib.error.URLError(error), "inference", "open_or_response_headers")
            self.assertEqual(value["category"], category)
            self.assertIsInstance(value["errno"], int)
            self.assertNotIn("PRIVATE", json.dumps(value))

    def test_untrusted_request_id_and_exception_class_are_not_copied(self):
        for text in ("sk-or-PRIVATE", "https://host/PRIVATE", "req_PRIVATE", "req_" + "a" * 64):
            error = probe.urllib.error.HTTPError(probe.ORIGIN, 403, "private", {"x-request-id": text}, None)
            value = probe.transport_diagnostic(error, "inference", "open_or_response_headers")
            self.assertNotIn("requestId", value)
            self.assertNotIn(text, json.dumps(value))
        secret_named = type("PRIVATE_CANARY", (Exception,), {})
        value = probe.transport_diagnostic(secret_named("PRIVATE_MESSAGE"), "inference", "read_body")
        self.assertEqual(value["exceptionTypes"], ["OtherTransportError"])
        self.assertNotIn("PRIVATE", json.dumps(value))

    def test_read_failure_retains_phase_status_without_body(self):
        response = Mock(status=200, headers={"x-request-id": "req_0123456789abcdef"})
        response.__enter__ = Mock(return_value=response)
        response.__exit__ = Mock(return_value=False)
        response.read.side_effect = TimeoutError("PRIVATE_READ_REASON")
        opener = Mock()
        opener.open.return_value = response
        with self.assertRaises(probe.TransportFailure) as caught:
            probe.fetch(urllib.request.Request(probe.ORIGIN), 32, 1, opener)
        value = caught.exception.diagnostic
        self.assertEqual(value["phase"], "read_body")
        self.assertEqual(value["httpStatus"], 200)
        self.assertEqual(value["category"], "timeout_uncertain")
        self.assertNotIn("PRIVATE", json.dumps(value))
        opener.open.assert_called_once()

    def test_new_diagnostic_record_never_changes_admission_or_enables_retry(self):
        with tempfile.TemporaryDirectory() as directory:
            admission = probe.Admission(directory)
            try:
                body = probe.shape_request()
                loader = Mock(return_value="synthetic-only")
                value = probe.transport_diagnostic(ConnectionResetError(104, "PRIVATE"), "inference", "read_body", 200)
                transport = Mock(side_effect=probe.TransportFailure("upstream_transport_failed", value))
                guard = probe.Guard(probe.Policy(probe.discover_tool(body)), admission, loader, Mock(), transport)
                guard.active = True
                with self.assertRaises(probe.TransportFailure): guard.handle(probe.encoded(body))
                marker = Path(directory, probe.LEDGER).read_bytes()
                record = Path(directory, "copilot-openrouter-one-shot.transport.json")
                evidence = record.read_bytes()
                self.assertNotIn(b"PRIVATE", evidence)
                self.assertNotIn(b"synthetic-only", evidence)
                self.assertEqual(json.loads(evidence)["category"], "connection_interrupted_uncertain")
                with self.assertRaises(probe.Rejected): guard.handle(probe.encoded(body))
                self.assertEqual(Path(directory, probe.LEDGER).read_bytes(), marker)
                self.assertEqual(record.read_bytes(), evidence)
                self.assertTrue(value["evidencePersisted"])
                self.assertEqual(loader.call_count, 1)
                self.assertEqual(transport.call_count, 1)
            finally: admission.close()

    def test_reopened_admission_cannot_add_diagnostics_to_an_old_run(self):
        with tempfile.TemporaryDirectory() as directory:
            old = probe.Admission(directory)
            old.claim(); old.close()
            reopened = probe.Admission(directory)
            try:
                before = Path(directory, probe.LEDGER).read_bytes()
                self.assertFalse(reopened.record_transport({"stage": "inference"}))
                self.assertFalse(Path(directory, "copilot-openrouter-one-shot.transport.json").exists())
                self.assertEqual(Path(directory, probe.LEDGER).read_bytes(), before)
            finally: reopened.close()

    def test_diagnostic_write_failure_does_not_mask_transport_or_allow_retry(self):
        with tempfile.TemporaryDirectory() as directory:
            admission = probe.Admission(directory)
            try:
                body = probe.shape_request()
                value = probe.transport_diagnostic(TimeoutError("PRIVATE"), "inference", "read_body")
                guard = probe.Guard(probe.Policy(probe.discover_tool(body)), admission, Mock(return_value="synthetic-only"), Mock(), Mock(side_effect=probe.TransportFailure("upstream_transport_failed", value)))
                guard.active = True
                with patch.object(admission, "record_transport", return_value=False), self.assertRaises(probe.TransportFailure):
                    guard.handle(probe.encoded(body))
                self.assertFalse(value["evidencePersisted"])
                with self.assertRaises(probe.Rejected): guard.handle(probe.encoded(body))
            finally: admission.close()


class CleanupTests(unittest.TestCase):
    def test_cleanup_continues_after_independent_failure(self):
        fixture = probe.Fixture(None, time.monotonic() + 5)
        broken = Mock()
        broken.close.side_effect = RuntimeError("synthetic")
        healthy = Mock()
        fixture.hosts = [broken, healthy]
        bridge = Mock()
        fixture.bridges = [bridge]
        broker = Mock()
        broker.poll.return_value = None
        fixture.broker = broker
        with self.assertRaisesRegex(probe.Rejected, "owned_resource_cleanup_incomplete"):
            fixture.close()
        healthy.close.assert_called_once()
        bridge.close.assert_called_once()
        broker.kill.assert_called_once()
        broker.wait.assert_called_once()
        self.assertFalse(fixture.root.exists())

    def test_sigterm_runs_cleanup_for_owned_subprocess(self):
        with tempfile.TemporaryDirectory() as root:
            ready = Path(root) / "owned-child.pid"
            source = r"""
import os, pathlib, subprocess, sys, time
from types import SimpleNamespace
sys.path.insert(0, sys.argv[1])
import copilot_guarded_probe as p

def setup(self):
    self.broker = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(60)'], stdout=subprocess.PIPE)
def start(self):
    pathlib.Path(sys.argv[2]).write_text(str(self.broker.pid))
    time.sleep(60)
p.Fixture.setup = setup
p.Fixture.start = start
try:
    p.run_fixture(SimpleNamespace(live=False))
except p.Rejected as error:
    print(str(error), flush=True)
"""
            process = subprocess.Popen([sys.executable, "-c", source, str(Path(probe.__file__).parent), str(ready)], stdout=subprocess.PIPE, stderr=subprocess.PIPE)
            child_pid = None
            try:
                deadline = time.monotonic() + 5
                while not ready.exists() and time.monotonic() < deadline:
                    time.sleep(.02)
                self.assertTrue(ready.exists())
                child_pid = int(ready.read_text())
                process.send_signal(signal.SIGTERM)
                output, _ = process.communicate(timeout=8)
                self.assertEqual(process.returncode, 0)
                self.assertEqual(output.strip(), b"operator_interrupted")
                with self.assertRaises(ProcessLookupError):
                    os.kill(child_pid, 0)
                child_pid = None
            finally:
                if process.poll() is None:
                    process.kill(); process.wait(timeout=5)
                if child_pid is not None:
                    try: os.kill(child_pid, signal.SIGKILL)
                    except ProcessLookupError: pass

    def test_sigterm_during_cleanup_does_not_leave_owned_child(self):
        with tempfile.TemporaryDirectory() as root:
            ready = Path(root) / "cleanup-child.pid"
            source = r"""
import pathlib, subprocess, sys, time
from types import SimpleNamespace
sys.path.insert(0, sys.argv[1])
import copilot_guarded_probe as p
class Host:
    def __init__(self):
        self.process = subprocess.Popen([sys.executable, '-c', 'import time; time.sleep(60)'])
    def close(self):
        pathlib.Path(sys.argv[2]).write_text(str(self.process.pid))
        time.sleep(.4)
        self.process.kill(); self.process.wait(timeout=3)
def setup(self):
    self.hosts.append(Host())
    raise p.Rejected('synthetic_setup_stop')
p.Fixture.setup = setup
try:
    p.run_fixture(SimpleNamespace(live=False))
except p.Rejected as error:
    print(str(error), flush=True)
"""
            process = subprocess.Popen([sys.executable, "-c", source, str(Path(probe.__file__).parent), str(ready)], stdout=subprocess.PIPE, stderr=subprocess.PIPE)
            child_pid = None
            try:
                deadline = time.monotonic() + 5
                while not ready.exists() and time.monotonic() < deadline:
                    time.sleep(.01)
                self.assertTrue(ready.exists())
                child_pid = int(ready.read_text())
                process.send_signal(signal.SIGTERM)
                output, _ = process.communicate(timeout=8)
                self.assertEqual(process.returncode, 0)
                self.assertEqual(output.strip(), b"synthetic_setup_stop")
                with self.assertRaises(ProcessLookupError):
                    os.kill(child_pid, 0)
                child_pid = None
            finally:
                if process.poll() is None:
                    process.kill(); process.wait(timeout=5)
                if child_pid is not None:
                    try: os.kill(child_pid, signal.SIGKILL)
                    except ProcessLookupError: pass

    def test_no_positive_result_when_cleanup_fails(self):
        with patch.object(probe, "Fixture") as cls:
            fixture = cls.return_value
            fixture.setup.side_effect = probe.Rejected("synthetic_setup_failed")
            fixture.close.side_effect = probe.Rejected("owned_resource_cleanup_incomplete")
            args = Mock(live=False)
            with self.assertRaisesRegex(probe.Rejected, "owned_resource_cleanup_incomplete"):
                probe.run_fixture(args)
            fixture.close.assert_called_once()


if __name__ == "__main__":
    unittest.main()
