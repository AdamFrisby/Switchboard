#!/usr/bin/env python3
"""Foreground operator commands only. Does not install, grant, generate credentials or retry."""
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys


def fail(message):
    print('Switchboard: ' + message, file=sys.stderr)
    return 2


def main():
    root = Path(__file__).absolute().parent.parent
    standalone = Path(sys.argv[0]).name == 'switchboard-standalone'
    arguments = sys.argv[1:]
    dotnet = os.environ.get('DOTNET', 'dotnet')
    executable = shutil.which(dotnet)
    if not executable:
        return fail('Install the official .NET 10 and ASP.NET Core 10 runtimes, or set DOTNET to the existing executable')
    manifest = json.loads((root / 'manifest.json').read_text(encoding='utf-8'))
    if manifest.get('format') != 1 or manifest.get('platform') != 'linux-x64':
        return fail('Unsupported bundle manifest')
    expected = manifest.get('sha256')
    actual = {p.relative_to(root).as_posix() for p in root.rglob('*') if p.is_file() and p != root / 'manifest.json'}
    if not isinstance(expected, dict) or set(expected) != actual or not {'app/Switchboard.dll', 'app/Switchboard.Standalone.dll',
        'app/runtimes/linux-x64/native/libe_sqlite3.so', 'bin/switchboard', 'bin/switchboard-standalone'} <= set(expected):
        return fail('Bundle manifest does not describe the complete expected file set')
    for relative, digest in manifest['sha256'].items():
        name = Path(relative)
        if name.is_absolute() or '..' in name.parts or not isinstance(digest, str) or not re.fullmatch('[0-9a-f]{64}', digest):
            return fail('Invalid manifest path')
        path = root / name
        if not path.is_file() or any(p.is_symlink() for p in (path, *path.parents)) or hashlib.sha256(path.read_bytes()).hexdigest() != digest:
            return fail('Bundle integrity check failed; recover the original reviewed bundle')
    if any(p.name.lower().startswith('appsettings') for p in (root / 'app').rglob('*')):
        return fail('Application configuration files are unsupported in this explicit loopback bundle')
    # This process has no need for inherited startup hooks, global app configuration or other secrets.
    env = {k: os.environ[k] for k in ('PATH', 'DOTNET_ROOT', 'DOTNET_PROCESSOR_COUNT', 'DOTNET_GCHeapHardLimit') if k in os.environ}
    env.update(DOTNET_NOLOGO='1', DOTNET_CLI_TELEMETRY_OPTOUT='1')
    result = subprocess.run([executable, '--list-runtimes'], env=env, capture_output=True, text=True, timeout=10)
    if result.returncode or not all(re.search(r'^' + re.escape(name) + r' 10\.', result.stdout, re.M) for name in ('Microsoft.NETCore.App', 'Microsoft.AspNetCore.App')):
        return fail('Both Microsoft.NETCore.App 10 and Microsoft.AspNetCore.App 10 must be installed')
    if not standalone and arguments and arguments[0] == 'serve':
        if len(arguments) != 5 or arguments[1] != '--database' or arguments[3] != '--port':
            return fail('Use: switchboard serve --database ABSOLUTE_EXISTING_DB --port PORT')
        database = Path(arguments[2])
        if not database.is_absolute() or not database.is_file() or any(p.is_symlink() for p in (database, *database.parents)):
            return fail('Use an existing absolute operator-owned database without symbolic links; initialize it with admin first')
        if not arguments[4].isdigit() or not 1024 <= int(arguments[4]) <= 65535:
            return fail('Choose an unprivileged loopback port from 1024 through 65535')
        env.update(Switchboard__Database=str(database), Switchboard__EventsEnabled='false',
                   ASPNETCORE_URLS='http://127.0.0.1:' + str(int(arguments[4])), ASPNETCORE_ENVIRONMENT='Production')
        arguments = ['serve']
    else:
        # Values remain in process environment, never config/argv. The underlying CLI validates exact use.
        for i, value in enumerate(arguments[:-1]):
            if value == '--token-env' and re.fullmatch(r'[A-Za-z_][A-Za-z_0-9]{0,127}', arguments[i + 1]):
                key = arguments[i + 1]
                if key.startswith(('DOTNET_', 'ASPNETCORE_', 'Switchboard__', 'COPILOT_', 'NUGET_')) or key in ('PATH', 'HOME'):
                    return fail('Use a dedicated credential variable name, not runtime or application configuration')
                if key in os.environ:
                    env[key] = os.environ[key]
        if standalone:
            for key, value in os.environ.items():
                if key == 'COPILOT_MODEL' or key.startswith('COPILOT_PROVIDER_'):
                    env[key] = value  # Existing launcher rejects unsupported provider configuration.
    # Resolve local inputs before moving away from a caller directory that might contain app config.
    for i, value in enumerate(arguments[:-1]):
        if value in ('--state', '--database', '--workspace', '--copilot', '--prompt-file', '--body-file', '--inbox-file'):
            arguments[i + 1] = str(Path(arguments[i + 1]).absolute())
    if not standalone and len(arguments) >= 2 and arguments[0] == 'admin':
        arguments[1] = str(Path(arguments[1]).absolute())
        if len(arguments) >= 4 and arguments[2] in ('backup', 'bootstrap', 'restore-quarantined'):
            arguments[3] = str(Path(arguments[3]).absolute())
    assembly = 'Switchboard.Standalone.dll' if standalone else 'Switchboard.dll'
    os.chdir(root / 'app')
    os.execve(executable, [executable, str(root / 'app' / assembly), *arguments], env)


if __name__ == '__main__':
    try:
        raise SystemExit(main())
    except (OSError, ValueError, KeyError, subprocess.SubprocessError):
        raise SystemExit(fail('Unable to validate or start this local bundle; raw process/file details suppressed')) from None
