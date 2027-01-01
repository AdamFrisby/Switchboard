"""Optional Linux client config test. Writes only to disposable homes."""

import json
import os
from pathlib import Path
import shutil
import subprocess
import sys
import tempfile
import tomllib

root = Path(__file__).resolve().parent
for name, path in {
    "codex": ".codex/config.toml",
    "claude": ".claude.json",
    "agy": ".gemini/config/mcp_config.json",
}.items():
    if not shutil.which(name):
        print("SKIP", name)
        continue
    with tempfile.TemporaryDirectory() as tmp:
        d = Path(tmp)
        (d / ".codex").mkdir()
        adapter = d / "synthetic.py"
        adapter.write_text("raise SystemExit(1)")
        env = dict(
            HOME=tmp,
            PATH=os.environ["PATH"],
            CODEX_HOME=str(d / ".codex"),
            XDG_CONFIG_HOME=str(d / ".config"),
            DISABLE_TELEMETRY="1",
            CLAUDE_CODE_DISABLE_NONESSENTIAL_TRAFFIC="1",
        )
        args = [
            sys.executable,
            "-IB",
            root / "install.py",
            "--runner",
            name,
            "--session",
            "fixture",
            "--local-adapter",
            adapter,
        ]
        subprocess.run(
            args, cwd=d, env=env, check=True, capture_output=True, timeout=30
        )
        assert not (d / path).exists()
        subprocess.run(
            args + ["--apply"],
            cwd=d,
            env=env,
            check=True,
            capture_output=True,
            timeout=70,
        )
        config = (tomllib if name == "codex" else json).loads((d / path).read_text())
        server = config["mcp_servers" if name == "codex" else "mcpServers"][
            "switchboard"
        ]
        assert server["command"] == sys.executable
        assert server["args"] == [
            "-IB",
            str(root / "stdio.py"),
            "--session",
            "fixture",
            "--local-adapter",
            str(adapter),
        ]
        print("PASS", name, "isolated config")
