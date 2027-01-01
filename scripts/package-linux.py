#!/usr/bin/env python3
"""Build a fresh Linux x64 framework-dependent operator bundle. No install or activation."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import platform
import shutil
import subprocess
import tarfile
import tempfile
import sys


def package(root, output, dotnet, allow_dirty=False):
    if sys.platform != 'linux' or platform.machine() not in ('x86_64', 'AMD64'):
        raise RuntimeError('This package target is Linux x64')
    output = output.absolute()
    if output.exists() or output.is_symlink() or not output.parent.is_dir():
        raise RuntimeError('Choose a new archive path in an existing operator-owned directory')
    if any(p.is_symlink() for p in (output.parent, *output.parent.parents)):
        raise RuntimeError('Symbolic-link output paths are unsupported')
    def git(*args):
        return subprocess.check_output(['git', '-C', str(root), *args], text=True).strip()
    dirty = bool(git('status', '--porcelain'))
    if dirty and not allow_dirty:
        raise RuntimeError('Commit reviewed source first; dirty packaging is available only with explicit --allow-dirty-for-tests')
    head = git('rev-parse', 'HEAD')
    env = {k: os.environ[k] for k in ('PATH', 'DOTNET_ROOT', 'DOTNET_PROCESSOR_COUNT', 'DOTNET_GCHeapHardLimit', 'NUGET_PACKAGES', 'DOTNET_CLI_HOME') if k in os.environ}
    env.update(DOTNET_NOLOGO='1', DOTNET_CLI_TELEMETRY_OPTOUT='1')
    with tempfile.TemporaryDirectory(prefix='.switchboard-package-', dir=output.parent) as temporary:
        stage = Path(temporary); bundle = stage / 'switchboard-linux-x64'
        app = bundle / 'app'; app.mkdir(parents=True)
        for project in ('Switchboard', 'Switchboard.Standalone'):
            publish = stage / project
            result = subprocess.run([dotnet, 'publish', str(root / 'src' / project / (project + '.csproj')),
                '--configuration', 'Release', '--no-restore', '--disable-build-servers', '-m:1',
                '-p:UseSharedCompilation=false', '-p:DebugType=None', '-p:DebugSymbols=false',
                f'-p:PathMap={root}=/_/src', '-p:PublishRepositoryUrl=false', '-p:BuildInParallel=false', '--output', str(publish)],
                cwd=root, env=env, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, timeout=300)
            if result.returncode:
                raise RuntimeError('Release publish failed; run the documented locked restore/build before packaging')
            for source in publish.rglob('*'):
                if source.is_symlink():
                    raise RuntimeError('Unexpected symbolic link in publish output')
                if not source.is_file():
                    continue
                relative = source.relative_to(publish)
                if source.name.lower().startswith('appsettings'):
                    raise RuntimeError('Installed application configuration must not be embedded in the bundle')
                include = (len(relative.parts) == 1 and (source.suffix == '.dll' or source.name.endswith(('.deps.json', '.runtimeconfig.json'))))
                include |= relative.as_posix() == 'runtimes/linux-x64/native/libe_sqlite3.so'
                if not include:
                    continue
                target = app / relative; target.parent.mkdir(parents=True, exist_ok=True)
                if target.exists() and target.read_bytes() != source.read_bytes():
                    raise RuntimeError('Published applications disagree on a shared dependency')
                shutil.copyfile(source, target)
        required = ['Switchboard.dll', 'Switchboard.Standalone.dll', 'Switchboard.runtimeconfig.json',
                    'Switchboard.Standalone.runtimeconfig.json', 'runtimes/linux-x64/native/libe_sqlite3.so']
        if any(not (app / name).is_file() for name in required):
            raise RuntimeError('Publish did not produce the complete required Linux runtime files')
        (bundle / 'bin').mkdir(); (bundle / 'docs').mkdir()
        for name in ('switchboard', 'switchboard-standalone'):
            target = bundle / 'bin' / name; shutil.copyfile(root / 'deploy/linux/launch.py', target); target.chmod(0o700)
        # Never sweep ignored/untracked operator notes or secrets into an archive. The one explicit
        # new setup document is also permitted for the labeled development packaging path.
        for relative in sorted(set(git('ls-files', '--', 'docs').splitlines()) | {'docs/linux-bundle.md'}):
            if relative.startswith('docs/evidence/') or not relative.endswith('.md'):
                continue
            source = root / relative
            if source.is_symlink() or not source.is_file():
                raise RuntimeError('Tracked documentation must be regular files')
            target = bundle / relative; target.parent.mkdir(parents=True, exist_ok=True)
            shutil.copyfile(source, target)
        (bundle / 'scripts' / 'fixtures').mkdir(parents=True)
        shutil.copyfile(root / 'scripts/approval_walkthrough.py', bundle / 'scripts/approval_walkthrough.py')
        shutil.copyfile(root / 'scripts/check-linux-bundle.py', bundle / 'scripts/check-linux-bundle.py')
        shutil.copyfile(root / 'scripts/fixtures/fake_approval_copilot.py', bundle / 'scripts/fixtures/fake_approval_copilot.py')
        (bundle / 'mcp').mkdir()
        for name in ('dashboard.py','files.py','groupctl.py','https_settings.py','install.py','message.py',
                     'stdio.py','wake.py','README.md','ATTACHMENTS.md','CLIENT.md'):
            source = root / 'deploy/mcp' / name
            if source.is_symlink() or not source.is_file():
                raise RuntimeError('Expected regular MCP distribution files')
            shutil.copyfile(source, bundle / 'mcp' / name)
        shutil.copyfile(root / 'LICENSE', bundle / 'LICENSE')
        shutil.copyfile(root / 'docs/linux-bundle.md', bundle / 'README.md')
        hashes = {p.relative_to(bundle).as_posix(): hashlib.sha256(p.read_bytes()).hexdigest()
                  for p in sorted(bundle.rglob('*')) if p.is_file()}
        manifest = {'format': 1, 'platform': 'linux-x64', 'frameworkDependent': True, 'sourceCommit': head,
                    'sourceDirty': dirty, 'scope': 'foreground loopback operator/runner; no credentials or automatic grants', 'sha256': hashes}
        (bundle / 'manifest.json').write_text(json.dumps(manifest, indent=2) + '\n', encoding='utf-8')
        if git('rev-parse', 'HEAD') != head or bool(git('status', '--porcelain')) != dirty:
            raise RuntimeError('Source checkout changed while packaging')
        archive = stage / 'bundle.tar.gz'
        def public_metadata(entry):
            entry.uid = entry.gid = entry.mtime = 0
            entry.uname = entry.gname = ''
            entry.pax_headers.clear()
            return entry
        with tarfile.open(archive, 'w:gz') as tar:
            tar.add(bundle, arcname='switchboard-linux-x64', filter=public_metadata)
        with archive.open('rb') as stream:
            os.fsync(stream.fileno())
        # Same-filesystem hard link is an atomic no-overwrite publication of the completed archive.
        os.link(archive, output)
    return {'path': str(output), 'sourceCommit': head, 'sourceDirty': dirty,
            'bytes': output.stat().st_size, 'sha256': hashlib.sha256(output.read_bytes()).hexdigest()}


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--output', type=Path, required=True)
    parser.add_argument('--dotnet', default=os.environ.get('DOTNET', 'dotnet'))
    parser.add_argument('--allow-dirty-for-tests', action='store_true')
    args = parser.parse_args()
    try:
        print(json.dumps(package(Path(__file__).resolve().parents[1], args.output, args.dotnet, args.allow_dirty_for_tests)))
    except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as error:
        # Only our fixed RuntimeError messages are eligible for display; no raw process output.
        print('Packaging failed: ' + (str(error) if type(error) is RuntimeError else 'local build/file operation failed'), file=sys.stderr)
        raise SystemExit(1) from None
