#!/usr/bin/env python3
"""Fresh trusted-profile/manager/native approval walkthrough. Linux, synthetic local processes only."""
import argparse
from datetime import datetime, timedelta, timezone
import json
import os
from pathlib import Path
import re
import secrets
import selectors
import signal
import socket
import shutil
import subprocess
import tempfile
import time
import uuid


def run(dotnet, root, bundle=None, use_runner=False):
    if not sys_platform_linux():
        raise RuntimeError('This native inherited-descriptor fixture requires Linux')
    checks = 0
    processes = []
    names = ('worker', 'recipient', 'manager')
    tokens = {name: 'synthetic-only-' + secrets.token_hex(32) for name in names}
    ids = {name: str(uuid.uuid4()) for name in names}
    env = {name: os.environ[name] for name in ('PATH', 'DOTNET_ROOT', 'TMPDIR') if name in os.environ}
    env.update(DOTNET_PROCESSOR_COUNT='2', DOTNET_GCHeapHardLimit='0x20000000', DOTNET_NOLOGO='1', DOTNET_CLI_TELEMETRY_OPTOUT='1')
    env['DOTNET'] = dotnet
    with tempfile.TemporaryDirectory(prefix='switchboard-approval-') as temporary:
        fixture = Path(temporary)
        binaries = {}
        bundle_copy = fixture / 'bundle' if bundle else None
        if bundle:
            shutil.copytree(bundle, bundle_copy)
            # The wrapper must strip these before starting even its runtime preflight.
            env.update(DOTNET_STARTUP_HOOKS='/synthetic-must-not-load', Switchboard__Policy='/synthetic-must-not-load')
        else:
            for project in ('Switchboard', 'Switchboard.Standalone'):
                source = root / 'src' / project / 'bin' / 'Release' / 'net10.0'
                if not (source / (project + '.dll')).is_file():
                    raise RuntimeError('Build Release first; no fixture binaries found')
                target = fixture / project
                shutil.copytree(source, target)
                binaries[project] = target / (project + '.dll')
        def executable_arguments(project, arguments):
            if bundle_copy:
                name = 'switchboard' if project == 'Switchboard' else 'switchboard-standalone'
                return [str(bundle_copy / 'bin' / name), *arguments]
            return [dotnet, str(binaries[project]), *arguments]
        fake = fixture / 'fake-copilot'
        shutil.copyfile(root / 'scripts' / 'fixtures' / 'fake_approval_copilot.py', fake)
        fake.chmod(0o700)
        workspaces = {name: fixture / ('workspace-' + name) for name in names}
        for workspace in workspaces.values():
            workspace.mkdir()
        db = fixture / 'operator' / 'state.db'
        runner_state = fixture / 'operator' / 'runner'
        with socket.socket() as reservation:
            reservation.bind(('127.0.0.1', 0))
            fixed_port = reservation.getsockname()[1]
        expires = (datetime.now(timezone.utc) + timedelta(minutes=10)).isoformat()
        route_expires = (datetime.now(timezone.utc) + timedelta(minutes=5)).isoformat()

        def check(condition, label):
            nonlocal checks
            if not condition:
                raise RuntimeError(label)
            checks += 1
            print('PASS ' + label, flush=True)

        def invoke(project, arguments, session=None, additions=None):
            child_env = dict(env, **(additions or {}))
            if session:
                child_env['SYNTHETIC_SESSION_CREDENTIAL'] = tokens[session]
            child = subprocess.Popen(executable_arguments(project, arguments), env=child_env,
                                     cwd=fixture, stdout=subprocess.PIPE, stderr=subprocess.PIPE, text=True, start_new_session=True)
            try:
                stdout, stderr = child.communicate(timeout=40)
            except BaseException:
                try:
                    os.killpg(child.pid, signal.SIGKILL)  # Only this owned fixture process group.
                except ProcessLookupError:
                    pass
                child.communicate(timeout=10)
                raise
            result = subprocess.CompletedProcess([], child.returncode, stdout, stderr)
            if any(token in result.stdout or token in result.stderr for token in tokens.values()):
                raise RuntimeError('Command exposed a synthetic credential')
            return result

        def command(project, arguments, session=None, expected_error=None):
            result = invoke(project, arguments, session)
            try:
                payload = json.loads(result.stderr if expected_error else result.stdout)
            except (ValueError, TypeError):
                raise RuntimeError('CLI returned unexpected output; raw output withheld') from None
            if expected_error:
                check(result.returncode != 0 and payload.get('code') == expected_error, 'CLI reports expected ' + expected_error)
            elif result.returncode != 0:
                raise RuntimeError('CLI command failed; raw output withheld')
            return payload

        def admin(*arguments, **kwargs):
            return command('Switchboard', ['admin', str(db), *arguments], **kwargs)

        def revision():
            return str(admin('policy')['revision'])

        def start():
            broker_env = dict(env, Switchboard__Database=str(db), ASPNETCORE_URLS='http://127.0.0.1:0',
                              ASPNETCORE_ENVIRONMENT='Production', Switchboard__EventsEnabled='false')
            broker_env['Logging__LogLevel__Default'] = 'Warning'
            broker_env['Logging__LogLevel__Microsoft.Hosting.Lifetime'] = 'Information'
            start_arguments = ['serve', '--database', str(db), '--port', str(fixed_port)] if bundle_copy else ['serve']
            process = subprocess.Popen(executable_arguments('Switchboard', start_arguments), cwd=fixture,
                env=broker_env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, bufsize=0)
            processes.append(process)
            output = b''
            with selectors.DefaultSelector() as selector:
                selector.register(process.stdout, selectors.EVENT_READ)
                deadline = time.monotonic() + 20
                while time.monotonic() < deadline and process.poll() is None:
                    if selector.select(timeout=0.2):
                        output += os.read(process.stdout.fileno(), 65536)
                        if len(output) > 131072:
                            raise RuntimeError('Broker startup exceeded fixture log bound')
                        found = re.search(rb'Now listening on: (http://127\.0\.0\.1:\d+)', output)
                        if found:
                            return process, found.group(1).decode() + '/mcp'
            raise RuntimeError('Owned broker did not become ready; raw logs withheld')

        def stop(process):
            if process.poll() is None:
                process.kill()
                process.wait(timeout=10)
            process.stdout.close()

        endpoint = ''
        def mcp(name, operation, *arguments, **kwargs):
            return command('Switchboard.Standalone', ['mcp', operation, '--broker', endpoint,
                '--token-env', 'SYNTHETIC_SESSION_CREDENTIAL', *arguments], session=name, **kwargs)

        def native(name, proof=None, expected_error=None):
            arguments = ['copilot', '--database', str(db), '--copilot', str(fake), '--session', ids[name],
                '--project', 'synthetic-' + name, '--workspace', str(workspaces[name]), '--broker', endpoint,
                '--token-env', 'SYNTHETIC_SESSION_CREDENTIAL', '--prompt', json.dumps({'mode': name}), '--timeout-seconds', '10']
            if name == 'manager':
                arguments += ['--management-tools', 'true']
            if proof:
                arguments += ['--approval-request', proof['id'], '--approval-fingerprint', proof['fingerprint']]
            if use_runner and name == 'worker':
                prompt_file = fixture / 'worker-prompt.json'
                prompt_file.write_text(json.dumps({'mode': name}), encoding='utf-8')
                arguments = ['runner', 'launch', '--state', str(runner_state), '--request', proof['id'],
                             '--token-env', 'SYNTHETIC_SESSION_CREDENTIAL', '--prompt-file', str(prompt_file)]
            result = invoke('Switchboard.Standalone', arguments, session=name, additions={
                'COPILOT_PROVIDER_BASE_URL': 'http://127.0.0.1:1/v1', 'COPILOT_PROVIDER_TYPE': 'openai',
                'COPILOT_PROVIDER_WIRE_API': 'completions', 'COPILOT_MODEL': 'synthetic-never-call-provider',
                'COPILOT_PROVIDER_MAX_PROMPT_TOKENS': '4096', 'COPILOT_PROVIDER_MAX_OUTPUT_TOKENS': '64'})
            try:
                outcome = json.loads(result.stderr)
            except (ValueError, TypeError):
                raise RuntimeError('Native CLI returned unexpected output; raw output withheld') from None
            if expected_error:
                check(result.returncode != 0 and outcome.get('code') == expected_error and result.stdout == '',
                      'CLI refuses native invocation: ' + expected_error)
            else:
                check(result.returncode == 0 and outcome['closed'] and outcome['sameInstanceConfirmed'] and
                      ('SYNTHETIC_' + name.upper()) in result.stdout, 'synthetic native ' + name + ' completes actual MCP tools and normal Close')

        try:
            check(admin('init')['status']['activeSessions'] == 0, 'fresh registry has no access')
            for name in ('worker', 'recipient'):
                admin('profile', '--id', name, '--harness', 'copilot-native' if name == 'worker' else 'synthetic-terminal',
                      '--project', 'synthetic-' + name, '--workspace', str(workspaces[name]), '--revision', revision())
            admin('profile-route', 'worker', 'recipient', 'allow', '--revision', revision())
            for name in ('recipient', 'manager'):
                admin('register', '--id', ids[name], '--harness', 'copilot-native' if name == 'manager' else 'synthetic-terminal',
                      '--project', 'synthetic-' + name, '--workspace', str(workspaces[name]), '--token-env', 'SYNTHETIC_SESSION_CREDENTIAL',
                      '--expires-at', expires, session=name)
            admin('profile-bind', ids['recipient'], 'recipient', '--revision', revision())
            admin('manager-grant', '--id', 'synthetic-manager-scope', '--session', ids['manager'], '--principal', 'synthetic-owner-fixed-manager',
                  '--sender-profile', 'worker', '--recipient-profiles', 'recipient', '--expires-at', expires,
                  '--max-route-seconds', '600', '--revision', revision())
            broker, endpoint = start()
            preparation = ['worker-prepare', '--profile', 'worker', '--session', ids['worker'], '--token-env', 'SYNTHETIC_SESSION_CREDENTIAL',
                           '--session-expires-at', expires, '--request', 'synthetic-request', '--recipients', ids['recipient'],
                           '--expires-at', route_expires, '--revision', revision()]
            if use_runner:
                configure = ['runner', 'configure', '--state', str(runner_state), '--database', str(db), '--broker', endpoint,
                             '--copilot', str(fake), '--profile', 'worker', '--timeout-seconds', '10']
                configured = command('Switchboard.Standalone', configure)
                check(configured['configured'] and command('Switchboard.Standalone', configure) == configured,
                      'saved runner configuration is exact and restart-safe')
                preparation = ['runner', 'prepare', '--state', str(runner_state), '--session', ids['worker'],
                               '--token-env', 'SYNTHETIC_SESSION_CREDENTIAL', '--session-expires-at', expires,
                               '--request', 'synthetic-request', '--recipients', ids['recipient'], '--expires-at', route_expires]
                proof = command('Switchboard.Standalone', preparation, session='worker')['request']
                check(command('Switchboard.Standalone', preparation, session='worker')['request'] == proof and admin('routes') == [],
                      'saved preparation retries retain exact pending receipt without routes')
            else:
                proof = admin(*preparation, session='worker')
                check(admin(*preparation, session='worker') == proof and admin('routes') == [], 'atomic preparation retries retain exact pending receipt without routes')
            check(not admin('worker-status', proof['id'], '--fingerprint', proof['fingerprint'])['ready'], 'saved receipt reports pending readiness')
            native('worker', proof, expected_error='native_approval_unavailable')
            check(mcp('worker', 'info')['session']['status'] == 'active', 'unadopted pending worker remains available for manager review')
            native('manager')
            check(admin('worker-status', proof['id'], '--fingerprint', proof['fingerprint'])['ready'], 'manager normal Close preserves approved worker readiness')
            native('worker', proof)
            if use_runner:
                status = command('Switchboard.Standalone', ['runner', 'status', '--state', str(runner_state), '--request', proof['id']])
                check(status['launch'] == 'completed' and status['preparation'] == 'prepared', 'actual native completion is retained across runner process exits')
                native('worker', proof, expected_error='runner_launch_already_admitted')
                check(all(not any(token in p.read_text() for token in tokens.values()) and 'Synthetic approved worker message' not in p.read_text()
                          for p in runner_state.rglob('*.json')), 'runner state contains no synthetic credential or message body')
            mcp('worker', 'info', expected_error='broker_unauthorized')
            pending = admin('messages')[0]
            check(pending['state'] == 'pending' and pending['body'] is None and pending['expiresAt'] == proof['expiresAt'],
                  'native exit retains offline work at the original approval deadline')
            stop(broker)
            broker, endpoint = start()
            inbox = mcp('recipient', 'read')
            check(len(inbox) == 1 and inbox[0]['body'] == 'Synthetic approved worker message' and inbox[0]['expiresAt'] == proof['expiresAt'],
                  'broker restart delivers the same approved work after manager and worker exits')
            inbox_file = fixture / 'inbox.json'
            inbox_file.write_text(json.dumps(inbox), encoding='utf-8')
            check(mcp('recipient', 'ack', '--inbox-file', str(inbox_file))['processed'], 'recipient explicitly acknowledges synthetic processing')
            check(mcp('recipient', 'ack', '--inbox-file', str(inbox_file))['processed'], 'processing ACK retry is idempotent')
            admin('manager-revoke', 'synthetic-manager-scope')
            check(admin('routes') == [] and not admin('worker-status', proof['id'], '--fingerprint', proof['fingerprint'])['ready'],
                  'security scope revoke removes retained route and launch readiness')
            for name in names:
                admin('revoke', ids[name])
            check(admin('status')['activeSessions'] == 0, 'all synthetic session authority is ended')
        finally:
            for process in processes:
                if process.stdout and not process.stdout.closed:
                    stop(process)
    check(not fixture.exists(), 'owned processes and temporary data are removed')
    print(f'{checks} approval walkthrough checks passed; deterministic fake clients, no model/provider or external callback calls', flush=True)


def sys_platform_linux():
    import sys
    return sys.platform.startswith('linux')


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--dotnet', default='dotnet')
    parser.add_argument('--bundle', type=Path)
    parser.add_argument('--runner', action='store_true')
    args = parser.parse_args()
    executable = shutil.which(args.dotnet)
    if not executable:
        parser.error('--dotnet must identify an installed SDK/runtime')
    try:
        run(executable, Path(__file__).resolve().parents[1], args.bundle.absolute() if args.bundle else None, args.runner)
    except Exception as error:
        print('FAIL: ' + (str(error) if isinstance(error, RuntimeError) else type(error).__name__), flush=True)
        raise SystemExit(1)
