#!/usr/bin/env python3
"""Stopped-broker upgrade and quarantined recovery; synthetic local data and approved local binaries only."""
import argparse
from datetime import datetime, timedelta, timezone
import hashlib
import json
import os
from pathlib import Path
import re
import secrets
import selectors
import shutil
import subprocess
import tempfile
import time
import urllib.request


def digest(path):
    with open(path, 'rb') as source:
        return hashlib.file_digest(source, 'sha256').hexdigest()


def run(dotnet, root, old_binary, expected_digest):
    if old_binary.name != 'Switchboard.dll' or digest(old_binary) != expected_digest.lower():
        raise RuntimeError('The old broker must match the supplied SHA256')
    checks = 0
    processes = []
    tokens = {name: 'synthetic-upgrade-only-' + secrets.token_hex(32) for name in ('a', 'b', 'closed', 'manager')}
    env = {name: os.environ[name] for name in ('PATH', 'DOTNET_ROOT', 'SYSTEMROOT', 'WINDIR', 'TMPDIR') if name in os.environ}
    env.update(DOTNET_PROCESSOR_COUNT='2', DOTNET_GCHeapHardLimit='0x20000000', DOTNET_NOLOGO='1', DOTNET_CLI_TELEMETRY_OPTOUT='1')
    with tempfile.TemporaryDirectory(prefix='switchboard-upgrade-') as temporary:
        fixture = Path(temporary)
        binaries = {}
        sources = {'old': old_binary, 'current': root / 'src/Switchboard/bin/Release/net10.0/Switchboard.dll',
                   'mcp': root / 'src/Switchboard.Standalone/bin/Release/net10.0/Switchboard.Standalone.dll'}
        for label, source in sources.items():
            if not source.is_file() or any(source.parent.glob('appsettings*.json')):
                raise RuntimeError('Require clean built artifacts without installed application configuration')
            target = fixture / label
            shutil.copytree(source.parent, target)
            binaries[label] = target / source.name
        if digest(binaries['old']) != expected_digest.lower() or digest(binaries['old']) == digest(binaries['current']):
            raise RuntimeError('Require a pinned older artifact and a different current artifact')
        print('Old broker SHA256: ' + digest(binaries['old']), flush=True)
        print('Current broker SHA256: ' + digest(binaries['current']), flush=True)
        db = fixture / 'operator/state.db'
        snapshot = fixture / 'before-upgrade.db'
        recovered = fixture / 'quarantined.db'
        body = fixture / 'body.txt'; body.write_text('Synthetic upgrade message', encoding='utf-8')
        inbox_file = fixture / 'lease.json'
        expiry = (datetime.now(timezone.utc) + timedelta(minutes=30)).isoformat()
        route_expiry = (datetime.now(timezone.utc) + timedelta(minutes=10)).isoformat()
        active = 'old'
        endpoint = ''

        def check(condition, label):
            nonlocal checks
            if not condition:
                raise RuntimeError(label)
            checks += 1; print('PASS ' + label, flush=True)

        def command(version, arguments, session=None, expected_error=None):
            child_env = dict(env)
            if session:
                child_env['SYNTHETIC_SESSION_CREDENTIAL'] = tokens[session]
            result = subprocess.run([dotnet, str(binaries[version]), *arguments], env=child_env, cwd=fixture,
                                    capture_output=True, text=True, timeout=40)
            if any(token in result.stdout or token in result.stderr for token in tokens.values()):
                raise RuntimeError('Command exposed a synthetic credential')
            try:
                payload = json.loads(result.stderr if expected_error else result.stdout)
            except (ValueError, TypeError):
                raise RuntimeError('Unexpected CLI output; raw content withheld') from None
            if expected_error:
                check(result.returncode != 0 and payload.get('code') == expected_error, 'Expected denial: ' + expected_error)
            elif result.returncode != 0:
                raise RuntimeError('Synthetic CLI failed; raw content withheld')
            return payload

        def admin(*arguments, database=None, **kwargs):
            return command(active, ['admin', str(database or db), *arguments], **kwargs)

        def mcp(session, operation, *arguments, **kwargs):
            return command('mcp', ['mcp', operation, '--broker', endpoint, '--token-env', 'SYNTHETIC_SESSION_CREDENTIAL', *arguments], session=session, **kwargs)

        def manager(name, arguments):
            parameters = {'name': name, 'arguments': arguments, '_meta': {
                'io.modelcontextprotocol/protocolVersion': '2026-07-28',
                'io.modelcontextprotocol/clientInfo': {'name': 'synthetic-upgrade-manager', 'version': '1'},
                'io.modelcontextprotocol/clientCapabilities': {}}}
            request = urllib.request.Request(endpoint, data=json.dumps({'jsonrpc': '2.0', 'id': 1, 'method': 'tools/call', 'params': parameters}).encode(),
                headers={'Authorization': 'Bearer ' + tokens['manager'], 'Content-Type': 'application/json', 'Accept': 'application/json, text/event-stream',
                         'MCP-Protocol-Version': '2026-07-28', 'Mcp-Method': 'tools/call', 'Mcp-Name': name})
            class NoRedirect(urllib.request.HTTPRedirectHandler):
                def redirect_request(self, req, fp, code, msg, headers, newurl):
                    return None
            with urllib.request.build_opener(urllib.request.ProxyHandler({}), NoRedirect()).open(request, timeout=10) as response:
                raw = response.read(131073)
                if len(raw) > 131072:
                    raise RuntimeError('Synthetic MCP response exceeded bound')
                text = raw.decode()
                if response.headers.get_content_type() == 'text/event-stream':
                    text = next(line[5:].strip() for line in text.splitlines() if line.startswith('data:'))
            result = json.loads(text)['result']
            if result.get('isError', False):
                raise RuntimeError('Synthetic scoped manager call failed')
            return json.loads(result['content'][0]['text'])

        def start(database=None):
            config = dict(env, Switchboard__Database=str(database or db), ASPNETCORE_URLS='http://127.0.0.1:0',
                          ASPNETCORE_ENVIRONMENT='Production', Switchboard__EventsEnabled='false')
            process = subprocess.Popen([dotnet, str(binaries[active]), 'serve'], cwd=fixture, env=config,
                                       stdout=subprocess.PIPE, stderr=subprocess.STDOUT, bufsize=0)
            processes.append(process); output = b''
            with selectors.DefaultSelector() as selector:
                selector.register(process.stdout, selectors.EVENT_READ)
                until = time.monotonic() + 20
                while time.monotonic() < until and process.poll() is None:
                    if selector.select(timeout=0.2):
                        output += os.read(process.stdout.fileno(), 65536)
                        if len(output) > 131072:
                            raise RuntimeError('Broker startup log exceeded bound')
                        address = re.search(rb'Now listening on: (http://127\.0\.0\.1:\d+)', output)
                        if address:
                            return process, address.group(1).decode() + '/mcp'
            raise RuntimeError('Owned broker did not start')

        def stop(process):
            if process.poll() is None:
                process.kill(); process.wait(timeout=10)
            process.stdout.close()

        send = ('--recipient', 'b', '--dedupe-key', 'leased-before-upgrade', '--body-file', str(body), '--ttl-seconds', '600')
        try:
            check(admin('init')['status']['activeSessions'] == 0, 'old executable initializes fresh synthetic storage')
            for name in ('a', 'b', 'closed', 'manager'):
                admin('register', '--id', name, '--harness', 'synthetic-upgrade', '--project', 'synthetic', '--workspace', '/synthetic/' + name,
                      '--token-env', 'SYNTHETIC_SESSION_CREDENTIAL', '--expires-at', expiry, session=name)
            for name in ('a', 'b'):
                admin('profile', '--id', name, '--harness', 'synthetic-upgrade', '--project', 'synthetic', '--workspace', '/synthetic/' + name,
                      '--revision', str(admin('policy')['revision']))
                admin('profile-bind', name, name, '--revision', str(admin('policy')['revision']))
            admin('profile-route', 'a', 'b', 'allow', '--revision', str(admin('policy')['revision']))
            admin('manager-grant', '--id', 'scope', '--session', 'manager', '--principal', 'synthetic-owner-fixed', '--sender-profile', 'a',
                  '--recipient-profiles', 'b', '--expires-at', expiry, '--revision', str(admin('policy')['revision']))
            proof = admin('connections-request', '--id', 'upgrade-request', '--sender', 'a', '--recipients', 'b', '--expires-at', route_expiry,
                          '--revision', str(admin('policy')['revision']))
            broker, endpoint = start()
            scopes = manager('switchboard_management_scopes', {})
            manager('switchboard_decide_connection', {'scope_id': 'scope', 'request_id': proof['id'], 'fingerprint': proof['fingerprint'],
                                                     'policy_revision': proof['policyRevision'], 'approve': True})
            check(len(admin('routes')) == 1, 'old broker accepts exact scoped manager approval')
            original_info = mcp('a', 'info')
            first = mcp('a', 'send', *send)
            leased = mcp('b', 'read'); inbox_file.write_text(json.dumps(leased), encoding='utf-8')
            check(len(leased) == 1 and leased[0]['messageId'] == first['messageId'], 'old broker issues a real processing lease')
            pending = mcp('a', 'send', '--recipient', 'b', '--dedupe-key', 'pending-before-upgrade', '--body-file', str(body), '--ttl-seconds', '600')
            admin('route', 'closed', 'b', 'allow')
            offline = mcp('closed', 'send', '--recipient', 'b', '--dedupe-key', 'closed-sender', '--body-file', str(body), '--ttl-seconds', '600')
            admin('close', 'closed')
            before = admin('messages', '--limit', '10')
            backup = admin('backup', str(snapshot))
            check(backup['requiresQuarantinedRestore'] and digest(snapshot).upper() == backup['sha256'], 'old version captures its checked immutable pre-upgrade snapshot')
            stop(broker)
            active = 'current'; broker, endpoint = start()
            check(mcp('a', 'info') == original_info and manager('switchboard_management_scopes', {}) == scopes,
                  'stopped-broker upgrade preserves exact session, routes and delegated scope')
            check(admin('messages', '--limit', '10') == before, 'upgrade preserves message IDs, states, provenance, lease attempts and original deadlines')
            check(admin('recovery-info')['recovery'] is None, 'ordinary schema upgrade does not become quarantined recovery')
            check(mcp('b', 'ack', '--inbox-file', str(inbox_file))['processed'], 'original pre-upgrade receipt acknowledges under the new executable')
            check(mcp('b', 'ack', '--inbox-file', str(inbox_file))['processed'], 'receipt retry remains idempotent after upgrade')
            duplicate = mcp('a', 'send', *send)
            check(duplicate['duplicate'] and duplicate['messageId'] == first['messageId'] and mcp('a', 'status', '--message-id', first['messageId'])['processed'],
                  'dedupe returns original processed work without re-enqueue')
            remaining = mcp('b', 'read', '--limit', '10')
            check({item['messageId'] for item in remaining} == {pending['messageId'], offline['messageId']} and all(item['body'] == body.read_text() for item in remaining),
                  'new executable delivers both active and normally closed senders pending work')
            for item in remaining:
                inbox_file.write_text(json.dumps([item]), encoding='utf-8'); mcp('b', 'ack', '--inbox-file', str(inbox_file))
            admin('manager-revoke', 'scope')
            mcp('a', 'send', '--recipient', 'b', '--dedupe-key', 'after-revoke', '--body-file', str(body), expected_error='route_denied')
            check(admin('routes') == [{'sender': 'closed', 'recipient': 'b'}], 'post-upgrade scope revocation preserves the independent owner route')
            recovery = admin('restore-quarantined', str(recovered), '--sha256', backup['sha256'], database=snapshot)
            check(recovery['sourceSha256'] == backup['sha256'] and recovery['requiresFreshRegistration'] and digest(snapshot).upper() == backup['sha256'],
                  'new executable accepts the old backup format without modifying its source')
            check(all(item['status'] == 'revoked' for item in admin('sessions', database=recovered)) and admin('routes', database=recovered) == [],
                  'historical snapshot credentials and routes are quarantined instead of rolled back into service')
            check(all(item['state'] == 'revoked' for item in admin('messages', database=recovered)), 'snapshot work predating later processing ACKs is never replayed automatically')
            check(admin('recovery-info', database=recovered)['recovery']['recoveryId'] == recovery['recoveryId'], 'saved recovery result reconciles through its durable receipt')
            admin('status', database=snapshot, expected_error='snapshot_requires_recovery')
            stop(broker); broker, endpoint = start(recovered)
            for name in tokens:
                mcp(name, 'info', expected_error='broker_unauthorized')
            check(admin('status', database=recovered)['activeSessions'] == 0, 'actual recovered server starts with no historical access')
        finally:
            for process in processes:
                if process.stdout and not process.stdout.closed:
                    stop(process)
    check(not fixture.exists(), 'owned processes and temporary upgrade data are removed')
    print(f'{checks} upgrade/recovery checks passed; no live service, credentials, provider or callback', flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--dotnet', default='dotnet')
    parser.add_argument('--from-broker', type=Path, required=True)
    parser.add_argument('--from-sha256', required=True)
    options = parser.parse_args(); runtime = shutil.which(options.dotnet)
    if not runtime or not re.fullmatch(r'[0-9a-fA-F]{64}', options.from_sha256):
        parser.error('Require an installed runtime and exact older-broker SHA256')
    try:
        run(runtime, Path(__file__).resolve().parents[1], options.from_broker.resolve(), options.from_sha256)
    except Exception as error:
        print('FAIL: ' + (str(error) if isinstance(error, RuntimeError) else type(error).__name__), flush=True)
        raise SystemExit(1)
