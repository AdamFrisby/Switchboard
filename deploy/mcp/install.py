"""Register the restricted MCP client in one isolated runner. Preview by default."""

import argparse
import ipaddress
from pathlib import Path
import re
import shutil
import subprocess
import sys

RUNNERS = {"codex": [], "claude": ["--scope", "user"], "agy": []}


def command(executable, runner, session, transport):
    return [
        executable,
        "mcp",
        "add",
        *RUNNERS[runner],
        "switchboard",
        "--",
        sys.executable,
        "-IB",
        str(Path(__file__).with_name("stdio.py").resolve()),
        "--session",
        session,
        *transport,
    ]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--runner", choices=RUNNERS)
    parser.add_argument("--apply", action="store_true")
    parser.add_argument("--session", required=True)
    parser.add_argument("--attachments", action="store_true")
    mode = parser.add_mutually_exclusive_group(required=True)
    mode.add_argument("--local-adapter", type=Path)
    mode.add_argument("--host", type=ipaddress.IPv4Address)
    parser.add_argument("--user")
    parser.add_argument("--identity", type=Path)
    parser.add_argument("--known-hosts", type=Path)
    a = parser.parse_args()
    if not re.fullmatch("[A-Za-z0-9][A-Za-z0-9_.:-]{0,127}", a.session):
        parser.error("invalid session")
    if a.apply and not a.runner:
        parser.error("choose one isolated runner for --apply")
    if a.host:
        if not (
            re.fullmatch("[a-z_][a-z0-9_-]*", a.user or "")
            and a.identity
            and a.known_hosts
            and shutil.which("ssh")
        ):
            parser.error("SSH requires --user, --identity and --known-hosts")
        transport = [
            "--host",
            str(a.host),
            "--user",
            a.user,
            "--identity",
            str(a.identity.resolve(strict=True)),
            "--known-hosts",
            str(a.known_hosts.resolve(strict=True)),
        ]
    else:
        transport = ["--local-adapter", str(a.local_adapter.resolve(strict=True))]
    if a.attachments:
        transport.append("--attachments")
    found = False
    for name in RUNNERS:
        exe = shutil.which(name)
        if not exe or (a.runner and a.runner != name):
            continue
        found = True
        print(name, "registering" if a.apply else "detected · preview only")
        if a.apply:
            if Path(exe).suffix.lower() in (".bat", ".cmd"):
                parser.error("choose a native executable")
            subprocess.run(
                command(exe, name, a.session, transport), check=True, timeout=60
            )
    if not found:
        parser.error("no matching client in PATH")


if __name__ == "__main__":
    main()
