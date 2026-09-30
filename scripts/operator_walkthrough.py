#!/usr/bin/env python3
"""Fresh-operator acceptance using documented CLI commands; local synthetic data only."""
import argparse
from datetime import datetime, timedelta, timezone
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


def run(dotnet, root):
    checks = 0
    processes = []
    tokens = {name: 'synthetic-only-' + secrets.token_hex(32) for name in ('a', 'b', 'successor')}
    # Never inherit application configuration, proxy settings or account/provider credentials.
    env = {name: os.environ[name] for name in ('PATH', 'DOTNET_ROOT', 'SYSTEMROOT', 'WINDIR', 'TMPDIR') if name in os.environ}
    env.update(DOTNET_PROCESSOR_COUNT='2', DOTNET_GCHeapHardLimit='0x20000000', DOTNET_NOLOGO='1', DOTNET_CLI_TELEMETRY_OPTOUT='1')
    with tempfile.TemporaryDirectory(prefix='switchboard-operator-') as temporary:
        fixture = Path(temporary)
        binaries = {}
        for project in ('Switchboard', 'Switchboard.Standalone'):
            source = root / 'src' / project / 'bin' / 'Release' / 'net10.0'
            if not (source / (project + '.dll')).is_file():
                raise RuntimeError('Build Release first: bash scripts/check.sh')
            target = fixture / project
            shutil.copytree(source, target)
            binaries[project] = target / (project + '.dll')
        db = fixture / 'operator' / 'state.db'
        expiry = (datetime.now(timezone.utc) + timedelta(minutes=30)).isoformat()
        workspaces = {name: fixture / ('workspace-' + name) for name in ('a', 'b')}
        for workspace in workspaces.values():
            workspace.mkdir()
        body = fixture / 'body.txt'
        body.write_text('Synthetic operator acceptance message', encoding='utf-8')
        inbox_file = fixture / 'inbox.json'

        def check(condition, label):
            nonlocal checks
            if not condition:
                raise RuntimeError(label)
            checks += 1
            print('PASS ' + label, flush=True)

        def command(project, arguments, session=None, expected_error=None):
            child_env = dict(env)
            if session:
                child_env['SYNTHETIC_SESSION_CREDENTIAL'] = tokens[session]
            result = subprocess.run([dotnet, str(binaries[project]), *arguments], env=child_env,
                                    cwd=fixture, capture_output=True, text=True, timeout=40)
            if any(token in result.stdout or token in result.stderr for token in tokens.values()):
                raise RuntimeError('Command exposed a synthetic credential')
            try:
                payload = json.loads(result.stderr if expected_error else result.stdout)
            except (ValueError, TypeError):
                raise RuntimeError('CLI returned unexpected output; raw output withheld') from None
            if expected_error:
                check(result.returncode != 0 and payload.get('code') == expected_error,
                      'CLI reports expected ' + expected_error)
            elif result.returncode != 0:
                raise RuntimeError('CLI command failed; raw output withheld')
            return payload

        def admin(*arguments, **kwargs):
            return command('Switchboard', ['admin', str(db), *arguments], **kwargs)

        def register(name, workspace):
            return admin('register', '--id', 'walkthrough-' + name, '--harness', 'synthetic-operator',
                         '--project', 'synthetic-project-' + ('a' if name == 'a' else 'b'),
                         '--workspace', str(workspace), '--token-env', 'SYNTHETIC_SESSION_CREDENTIAL',
                         '--expires-at', expiry, session=name)

        def start():
            broker_env = dict(env, Switchboard__Database=str(db), ASPNETCORE_URLS='http://127.0.0.1:0',
                              ASPNETCORE_ENVIRONMENT='Production', Switchboard__EventsEnabled='false')
            proc = subprocess.Popen([dotnet, str(binaries['Switchboard']), 'serve'], cwd=fixture,
                                    env=broker_env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, bufsize=0)
            processes.append(proc)
            output = b''
            with selectors.DefaultSelector() as selector:
                selector.register(proc.stdout, selectors.EVENT_READ)
                deadline = time.monotonic() + 20
                while time.monotonic() < deadline and proc.poll() is None:
                    if selector.select(timeout=0.2):
                        output += os.read(proc.stdout.fileno(), 65536)
                        found = re.search(rb'Now listening on: (http://127\.0\.0\.1:\d+)', output)
                        if found:
                            return proc, found.group(1).decode() + '/mcp'
            raise RuntimeError('Owned broker did not become ready; raw logs withheld')

        def stop(proc):
            if proc.poll() is None:
                proc.kill()  # Only the process returned by this fixture, never an existing service.
                proc.wait(timeout=10)
            proc.stdout.close()

        endpoint = ''
        def mcp(session, operation, *arguments, **kwargs):
            return command('Switchboard.Standalone', ['mcp', operation, '--broker', endpoint,
                           '--token-env', 'SYNTHETIC_SESSION_CREDENTIAL', *arguments], session=session, **kwargs)

        try:
            initialized = admin('init')
            check(initialized['status']['activeSessions'] == 0, 'fresh init creates no access')
            a = register('a', workspaces['a']); b = register('b', workspaces['b'])
            check(register('a', workspaces['a']) == a, 'fixed absolute session expiry makes registration retry idempotent')
            check(len(admin('sessions')) == 2 and admin('routes') == [], 'two exact sessions start with no routes')
            broker, endpoint = start()
            for name, binding in (('a', a), ('b', b)):
                info = mcp(name, 'info')
                check(info['session']['id'] == binding['id'] and info['session']['workspace'] == binding['workspace']
                      and info['recipients'] == [], 'actual MCP info matches trusted ' + name + ' binding')
            send = ('--recipient', 'walkthrough-b', '--dedupe-key', 'offline-work', '--body-file', str(body), '--ttl-seconds', '600')
            mcp('a', 'send', *send, expected_error='route_denied')
            admin('route', 'walkthrough-a', 'walkthrough-b', 'allow')
            check([r['id'] for r in mcp('a', 'info')['recipients']] == ['walkthrough-b'], 'only intended outgoing route is discoverable')
            mcp('b', 'send', '--recipient', 'walkthrough-a', '--dedupe-key', 'denied-reply', '--body-file', str(body), expected_error='route_denied')
            first = mcp('a', 'send', *send)
            duplicate = mcp('a', 'send', *send)
            check(duplicate['duplicate'] and duplicate['messageId'] == first['messageId'], 'retry with identical arguments returns the durable message ID')
            second = mcp('a', 'send', '--recipient', 'walkthrough-b', '--dedupe-key', 'later-cancel', '--body-file', str(body), '--ttl-seconds', '600')
            check(mcp('a', 'status', '--message-id', first['messageId'])['state'] == 'pending', 'send accepts work while no recipient is reading')
            pending = admin('messages', '--id', first['messageId'])[0]
            check(pending['body'] is None and pending['state'] == 'pending', 'operator inspection does not lease or reveal body by default')
            deadline = pending['expiresAt']
            check(admin('close', 'walkthrough-a')['status'] == 'closed', 'normal sender exit closes credentials and preserves accepted work')
            mcp('a', 'info', expected_error='broker_unauthorized')
            stop(broker); broker, endpoint = start()
            pending = admin('messages', '--id', first['messageId'])[0]
            check(pending['state'] == 'pending' and pending['expiresAt'] == deadline, 'offline work and its original deadline survive broker restart')
            admin('route', 'walkthrough-a', 'walkthrough-b', 'deny')
            check(admin('messages', '--id', first['messageId'])[0]['blockedBy'] == 'route_denied'
                  and mcp('b', 'read') == [], 'diagnostics explain blocked work without delivering it')
            admin('requeue', first['messageId'], expected_error='not_retryable')
            admin('route', 'walkthrough-a', 'walkthrough-b', 'allow')
            leased = mcp('b', 'read')
            check(len(leased) == 1 and leased[0]['messageId'] in (first['messageId'], second['messageId']), 'route repair lets the later recipient lease accepted work')
            inbox_file.write_text(json.dumps(leased), encoding='utf-8')
            admin('close', 'walkthrough-b')
            register('successor', workspaces['b'])
            transfer = admin('handover', 'walkthrough-b', 'walkthrough-successor')
            check(transfer['moved'] == 2 and not transfer['routesInherited'], 'explicit successor recovers pending and leased inbox without grants')
            check(mcp('successor', 'read') == [], 'handover does not silently authorize successor delivery')
            admin('route', 'walkthrough-a', 'walkthrough-successor', 'allow')
            mcp('successor', 'ack', '--inbox-file', str(inbox_file), expected_error='stale_lease')
            recovered = mcp('successor', 'read')
            check(len(recovered) == 1 and recovered[0]['originalRecipient'] == 'walkthrough-b'
                  and recovered[0]['body'] == body.read_text(), 'successor reads original body and acceptance provenance')
            # Harmless synthetic processing is complete; production consumers need a durable effect ledger.
            inbox_file.write_text(json.dumps(recovered), encoding='utf-8')
            check(mcp('successor', 'ack', '--inbox-file', str(inbox_file))['processed'], 'explicit ACK follows synthetic processing')
            check(mcp('successor', 'ack', '--inbox-file', str(inbox_file))['processed'], 'exact ACK retry is idempotent')
            processed_id = recovered[0]['messageId']
            check(admin('messages', '--id', processed_id)[0]['state'] == 'processed', 'operator observes durable processing after sender closure')
            admin('revoke', 'walkthrough-a')
            other_id = second['messageId'] if processed_id == first['messageId'] else first['messageId']
            check(admin('messages', '--id', other_id)[0]['state'] == 'revoked', 'security revoke cancels remaining accepted outgoing work')
            admin('revoke', 'walkthrough-b'); admin('revoke', 'walkthrough-successor')
            mcp('successor', 'info', expected_error='broker_unauthorized')
            status = admin('status')
            check(status['activeSessions'] == 0 and status['revokedSessions'] == 3 and admin('routes') == [], 'all synthetic sessions revoked and routes removed')
        finally:
            for proc in processes:
                if proc.stdout and not proc.stdout.closed:
                    stop(proc)
    check(not fixture.exists(), 'owned broker processes stopped and temporary data removed')
    print(f'{checks} operator acceptance checks passed; no provider, model, real credentials or external HTTP requests', flush=True)


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--dotnet', default='dotnet')
    args = parser.parse_args()
    dotnet = shutil.which(args.dotnet)
    if not dotnet:
        parser.error('--dotnet must identify an installed SDK/runtime executable')
    try:
        run(dotnet, Path(__file__).resolve().parents[1])
    except Exception as error:
        # No raw subprocess/HTTP output, arguments, headers or credentials.
        print('FAIL: ' + (str(error) if isinstance(error, RuntimeError) else type(error).__name__), flush=True)
        return 1
    return 0


if __name__ == '__main__':
    raise SystemExit(main())
