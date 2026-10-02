#!/usr/bin/env python3
"""Official native Copilot nine-tool compatibility; deterministic loopback provider only."""
import argparse
from datetime import datetime, timedelta, timezone
import hashlib
import json
import os
import queue
from pathlib import Path
import shutil
import signal
import subprocess
import threading
import time
import uuid

# Reuse only the already-reviewed local process/HTTP fixture helpers. No Guard, provider credential
# lookup, admission ledger or external-request function is instantiated by this synthetic test.
import copilot_guarded_probe as f
from copilot_launcher_journey import Child
from copilot_native_mcp import final_reply


TOOLS = ('switchboard_send', 'switchboard_read_inbox', 'switchboard_ack', 'switchboard_message_status',
         'switchboard_session_info', 'switchboard_management_scopes', 'switchboard_approval_requests',
         'switchboard_decide_connection', 'switchboard_revoke_connection')


def tool_reply(tool, arguments, call_id):
    base = {'id': 'chatcmpl-synthetic-manager', 'object': 'chat.completion.chunk', 'created': 0, 'model': f.MODEL}
    first = {'index': 0, 'delta': {'role': 'assistant', 'tool_calls': [{'index': 0, 'id': call_id,
             'type': 'function', 'function': {'name': tool['function']['name'], 'arguments': json.dumps(arguments)}}]}, 'finish_reason': None}
    return b''.join(b'data: ' + f.encoded({**base, 'choices': [item]}) + b'\n\n' for item in
                    (first, {'index': 0, 'delta': {}, 'finish_reason': 'tool_calls'})) + b'data: [DONE]\n\n'


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--copilot', required=True)
    parser.add_argument('--dotnet', required=True)
    parser.add_argument('--server-dll', default='src/Switchboard/bin/Release/net10.0/Switchboard.dll')
    parser.add_argument('--launcher-dll', default='src/Switchboard.Standalone/bin/Release/net10.0/Switchboard.Standalone.dll')
    args = parser.parse_args()
    f.require(Path(args.copilot).is_file() and Path(args.launcher_dll).is_file(), 'existing_official_client_and_launcher_required')
    fixture = f.Fixture(args, time.monotonic() + 110)
    previous = {sig: signal.getsignal(sig) for sig in (signal.SIGINT, signal.SIGTERM)}
    def interrupted(*_): raise f.Rejected('operator_interrupted')
    for sig in previous: signal.signal(sig, interrupted)
    def hard_stop():
        for child in fixture.hosts: child.kill_group()
        if fixture.broker is not None: fixture.broker.kill()
        os._exit(124)
    watchdog = threading.Timer(125, hard_stop); watchdog.daemon = True; watchdog.start()
    checks = 0; provider_requests = 0
    def check(value, label):
        nonlocal checks
        f.require(value, label); checks += 1; print('PASS ' + label, flush=True)
    try:
        fixture.setup()
        clean = {k: os.environ[k] for k in ('PATH', 'DOTNET_ROOT', 'DOTNET_ROOT_X64') if k in os.environ}
        clean.update(HOME=str(fixture.home), DOTNET_PROCESSOR_COUNT='2', DOTNET_GCHeapHardLimit='0x20000000', DOTNET_CLI_TELEMETRY_OPTOUT='1')
        database = fixture.root / 'synthetic-broker.db'; broker = fixture.root / 'broker' / Path(args.server_dll).name
        launcher_root = fixture.root / 'launcher'; shutil.copytree(Path(args.launcher_dll).resolve().parent, launcher_root)
        launcher = launcher_root / Path(args.launcher_dll).name
        def admin(*arguments):
            process = subprocess.run([args.dotnet, str(broker), 'admin', str(database), *arguments], env=clean,
                                     cwd=fixture.root, capture_output=True, timeout=fixture.remaining(10))
            f.require(process.returncode == 0, 'synthetic_operator_command_failed')
            return f.strict_json(process.stdout)
        def revision(): return str(admin('policy')['revision'])
        expiry = (datetime.now(timezone.utc) + timedelta(minutes=10)).isoformat()
        route_expiry = (datetime.now(timezone.utc) + timedelta(minutes=5)).isoformat()
        manager = str(uuid.uuid4()); credential = 'synthetic-manager-' + uuid.uuid4().hex
        admin('register', '--id', manager, '--harness', 'copilot-native', '--project', 'synthetic-manager',
              '--workspace', str(fixture.workspace), '--token-hash', hashlib.sha256(credential.encode()).hexdigest(), '--expires-at', expiry)
        for profile in ('builders', 'reviewers'):
            admin('profile', '--id', profile, '--harness', 'synthetic-worker', '--project', 'synthetic-' + profile,
                  '--workspace', str(fixture.workspace), '--revision', revision())
        admin('profile-route', 'builders', 'reviewers', 'allow', '--revision', revision())
        ids = {name: str(uuid.uuid4()) for name in ('a', 'b', 'recipient')}
        for name, identity in ids.items():
            profile = 'reviewers' if name == 'recipient' else 'builders'
            admin('register', '--id', identity, '--harness', 'synthetic-worker', '--project', 'synthetic-' + profile,
                  '--workspace', str(fixture.workspace), '--token-hash', hashlib.sha256(('synthetic-credential-' + identity).encode()).hexdigest(), '--expires-at', expiry)
            admin('profile-bind', identity, profile, '--revision', revision())
        scope = 'synthetic-native-manager'
        admin('manager-grant', '--id', scope, '--session', manager, '--principal', 'synthetic-owner-pinned-principal',
              '--sender-profile', 'builders', '--recipient-profiles', 'reviewers', '--max-route-seconds', '600',
              '--expires-at', expiry, '--revision', revision())
        requests = {name: admin('connections-request', '--id', 'synthetic-request-' + name, '--sender', ids[name],
                    '--recipients', ids['recipient'], '--expires-at', route_expiry, '--revision', revision()) for name in ('a', 'b')}
        check(admin('routes') == [], 'preparation_created_no_routes')
        bridge = f.Bridge(); fixture.bridges.append(bridge)
        env = dict(clean, APPROVED_SYNTHETIC_CREDENTIAL=credential, COPILOT_PROVIDER_BASE_URL=bridge.url,
                   COPILOT_PROVIDER_TYPE='openai', COPILOT_PROVIDER_WIRE_API='completions', COPILOT_MODEL=f.MODEL,
                   COPILOT_PROVIDER_MAX_PROMPT_TOKENS='32768', COPILOT_PROVIDER_MAX_OUTPUT_TOKENS='128')
        child = Child([args.dotnet, str(launcher), 'copilot', '--database', str(database), '--copilot', str(Path(args.copilot).resolve()),
                       '--session', manager, '--project', 'synthetic-manager', '--workspace', str(fixture.workspace), '--broker', fixture.address + '/mcp',
                       '--token-env', 'APPROVED_SYNTHETIC_CREDENTIAL', '--management-tools', 'true', '--prompt',
                       'Synthetic compatibility check: inspect your management scope and requests, make the scripted finite decisions, then finish.',
                       '--timeout-seconds', '60'], env, fixture.root)
        fixture.hosts.append(child)
        def pending():
            nonlocal provider_requests
            try: item = bridge.pending.get(timeout=fixture.remaining(20))
            except queue.Empty:
                known = ('native_start_failed', 'native_startup_timeout', 'native_launch_failed', 'native_workspace_configuration',
                         'invalid_catalog', 'native_binding_mismatch', 'native_management_unavailable', 'native_lifecycle_unsupported')
                print(json.dumps({'stage': 'awaiting_local_provider', 'providerRequests': provider_requests,
                      'launcherExitCode': child.process.poll(), 'stdoutBytes': len(child.output), 'stderrBytes': len(child.errors),
                      'knownLauncherCode': next((x for x in known if x.encode() in child.errors), None)}), flush=True)
                raise f.Rejected('local_provider_request_missing') from None
            provider_requests += 1
            f.require(provider_requests <= 7, 'provider_request_bound')
            body = f.strict_json(item['raw']); tools = body.get('tools', [])
            names = [t.get('function', {}).get('name', '') for t in tools]
            f.require(len(names) == 9 and all(sum(n.endswith(t) for n in names) == 1 for t in TOOLS), 'exact_nine_tool_catalog_required')
            return item, body, {t: next(value for value in tools if value['function']['name'].endswith(t)) for t in TOOLS}
        item, body, tools = pending()
        check(True, 'official_native_client_exposes_exact_nine_allowlisted_tools')
        sequence = 0
        def call(name, arguments):
            nonlocal item, body, tools, sequence
            sequence += 1; call_id = 'synthetic_manager_' + str(sequence)
            f.complete(item, tool_reply(tools[name], arguments, call_id))
            item, body, tools = pending()
            results = [m for m in body.get('messages', []) if m.get('role') == 'tool' and m.get('tool_call_id') == call_id]
            f.require(len(results) == 1, 'exact_tool_result_required')
            return f.strict_json(results[0]['content'])
        scopes = call('switchboard_management_scopes', {})
        check(len(scopes) == 1 and scopes[0]['scope']['id'] == scope and scopes[0]['scope']['managerSession'] == manager,
              'actual_scope_tool_matches_exact_authenticated_manager')
        inspected = call('switchboard_approval_requests', {'scope_id': scope, 'state': 'pending', 'limit': 10})
        check({x['id'] for x in inspected} == {x['id'] for x in requests.values()} and all(x['recipients'][0]['id'] == ids['recipient'] for x in inspected),
              'actual_request_tool_returns_only_frozen_intended_relationships')
        observed = {x['id']: x for x in inspected}
        def arguments(name):
            request = observed[requests[name]['id']]
            return {'scope_id': scope, 'request_id': request['id'], 'fingerprint': request['fingerprint'], 'policy_revision': request['policyRevision'], 'approve': True}
        approved = call('switchboard_decide_connection', arguments('a'))
        check(approved['state'] == 'approved' and len(admin('routes')) == 1, 'actual_manager_decision_grants_only_one_exact_route')
        duplicate = call('switchboard_decide_connection', arguments('a'))
        check(duplicate == approved and len(admin('routes')) == 1, 'actual_manager_decision_replay_is_idempotent')
        revoked = call('switchboard_revoke_connection', {'scope_id': scope, 'request_id': requests['a']['id']})
        check(revoked['revoked'] and admin('routes') == [], 'actual_manager_revoke_removes_its_connection')
        retained = call('switchboard_decide_connection', arguments('b'))
        check(retained['state'] == 'approved' and retained['expiresAt'] == requests['b']['expiresAt'], 'second_approval_retains_original_deadline')
        f.complete(item, final_reply()); child.process.wait(timeout=fixture.remaining(15)); child.close()
        check(child.process.returncode == 0 and not child.exceeded, 'actual_native_manager_completes_normally')
        check(credential.encode() not in child.output and credential.encode() not in child.errors, 'synthetic_manager_credential_absent_from_output')
        check(next(x for x in admin('sessions') if x['id'] == manager)['status'] == 'closed', 'normal_manager_exit_closes_exact_session')
        check(admin('worker-status', requests['b']['id'], '--fingerprint', requests['b']['fingerprint'])['ready'] and
              admin('routes') == [{'sender': ids['b'], 'recipient': ids['recipient']}], 'normal_manager_close_preserves_approved_bounded_worker_route')
        admin('manager-revoke', scope)
        check(admin('routes') == [] and not admin('worker-status', requests['b']['id'], '--fingerprint', requests['b']['fingerprint'])['ready'],
              'owner_delegation_revocation_remains_terminal_after_manager_exit')
        check(bridge.pending.empty() and provider_requests == 7, 'seven_scripted_loopback_requests_and_no_unhandled_provider_work')
    finally:
        for sig in previous: signal.signal(sig, signal.SIG_IGN)
        try: fixture.close()
        finally:
            watchdog.cancel()
            for sig, handler in previous.items(): signal.signal(sig, handler)
    print(json.dumps({'outcome': 'official_native_nine_tool_manager_verified', 'checks': checks,
                      'fakeProviderRequests': provider_requests, 'externalModelCalls': 0, 'providerCredentialsLoaded': False,
                      'hostedWakeVerified': False, 'ownedResourcesCleaned': True}), flush=True)


if __name__ == '__main__':
    try: main()
    except Exception as error:
        print(json.dumps({'outcome': 'failed', 'category': str(error) if isinstance(error, f.Rejected) else type(error).__name__}), flush=True)
        raise SystemExit(1) from None
