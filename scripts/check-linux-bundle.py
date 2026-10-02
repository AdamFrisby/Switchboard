#!/usr/bin/env python3
"""Bounded local negative checks; no credentials, provider, registration or server activation."""
import argparse
import json
import os
from pathlib import Path
import shutil
import subprocess
import tempfile


def check_bundle(bundle, dotnet):
    passed = 0
    with tempfile.TemporaryDirectory(prefix='switchboard-bundle-guards-') as temporary:
        root = Path(temporary); copy = root / 'bundle'; shutil.copytree(bundle, copy)
        env = {k: os.environ[k] for k in ('PATH', 'DOTNET_ROOT') if k in os.environ}
        env.update(DOTNET=dotnet, DOTNET_STARTUP_HOOKS='/synthetic-invalid-hook', Switchboard__Policy='/synthetic-invalid-policy')
        def run(name, *args, success=False, extra=None):
            nonlocal passed
            result = subprocess.run([str(copy / 'bin' / name), *args], env=dict(env, **(extra or {})),
                                    cwd=root, capture_output=True, text=True, timeout=20)
            if (result.returncode == 0) != success:
                raise RuntimeError('Unexpected bundle guard outcome; raw process output suppressed')
            if 'Traceback' in result.stderr or '/synthetic-invalid' in result.stdout + result.stderr:
                raise RuntimeError('Raw inherited configuration leaked')
            passed += 1
            print('PASS bundled command ' + ('accepts' if success else 'rejects') + ' case ' + str(passed), flush=True)
        run('switchboard', '--help', success=True)
        run('switchboard-standalone', 'runner', '--help', success=True)
        run('switchboard', 'serve')
        run('switchboard', 'serve', '--database', str(root / 'missing.db'), '--port', '5080')
        if (root / 'missing.db').exists():
            raise RuntimeError('Missing serve database was silently initialized')
        empty = root / 'empty.db'; empty.write_bytes(b'')
        run('switchboard', 'serve', '--database', str(empty), '--port', '443')
        run('switchboard', 'admin', str(empty), 'register', '--token-env', 'DOTNET_STARTUP_HOOKS')
        run('switchboard', '--help', extra={'DOTNET': '/bin/false'})
        if empty.stat().st_size:
            raise RuntimeError('Denied startup touched database')
        config = copy / 'app' / 'appsettings.json'; config.write_text('{"Switchboard":{"Policy":"synthetic-secret-marker"}}')
        run('switchboard', '--help'); config.unlink()
        native = copy / 'app' / 'runtimes/linux-x64/native/libe_sqlite3.so'; original = native.read_bytes(); native.write_bytes(original + b'changed')
        run('switchboard', '--help'); native.write_bytes(original)
        manifest = copy / 'manifest.json'; saved = manifest.read_text(); value = json.loads(saved); value['sha256'] = {}; manifest.write_text(json.dumps(value))
        run('switchboard', '--help'); manifest.write_text(saved)
        symlink = copy / 'app' / 'foreign.dll'; symlink.symlink_to(empty)
        run('switchboard', '--help'); symlink.unlink()
        run('switchboard-standalone', 'runner', '--help', success=True)
    print(str(passed) + ' bundle guard checks passed; no live access or server started', flush=True)


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--bundle', type=Path, required=True)
    parser.add_argument('--dotnet', default=os.environ.get('DOTNET', 'dotnet'))
    args = parser.parse_args()
    executable = shutil.which(args.dotnet)
    if not executable:
        parser.error('Existing dotnet executable required')
    try:
        check_bundle(args.bundle.absolute(), executable)
    except Exception as error:
        print('FAIL: ' + (str(error) if isinstance(error, RuntimeError) else type(error).__name__))
        raise SystemExit(1) from None
