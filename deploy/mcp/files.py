"""Upload a local file and return a small Switchboard message body, or save a received attachment."""

import argparse, hashlib, http.client, json, os, re, ssl, stat, sys, tempfile
from pathlib import Path
from urllib.parse import urlsplit

MAX = 1 << 30


def transfer(url, token, path, mid=None, ca=None):
    target = urlsplit(url)
    if (
        target.scheme != "https"
        or not target.hostname
        or target.username is not None
        or target.query
        or target.fragment
        or target.path != "/mcp"
        or not token
    ):
        raise ValueError("Expected authenticated HTTPS /mcp")
    conn = http.client.HTTPSConnection(
        target.hostname,
        target.port,
        timeout=120,
        context=ssl.create_default_context(cafile=ca),
    )
    headers = {"Authorization": "Bearer " + token}
    try:
        if mid is None:
            if not stat.S_ISREG(path.lstat().st_mode):
                raise ValueError
            with path.open("rb") as f:
                size = os.fstat(f.fileno()).st_size
                if size > MAX:
                    raise ValueError
                digest = hashlib.file_digest(f, "sha256").hexdigest()
                f.seek(0)
                headers.update(
                    {
                        "Content-Type": "application/octet-stream",
                        "Content-Length": str(size),
                    }
                )
                conn.request("PUT", "/mcp/files/" + digest, f, headers)
                response = conn.getresponse()
                if response.status != 200:
                    raise ValueError
                info = json.loads(response.read(2048))
                if info != {"switchboardFile": digest, "bytes": size}:
                    raise ValueError
                return dict(info, name=path.name)
        if (
            not re.fullmatch("msg_[a-f0-9]{32}", mid)
            or path.exists()
            or path.is_symlink()
        ):
            raise ValueError
        conn.request("GET", "/mcp/files/" + mid, headers=headers)
        response = conn.getresponse()
        if response.status != 200:
            raise ValueError
        expected = int(response.getheader("Content-Length", "-1"))
        if not 0 <= expected <= MAX:
            raise ValueError
        h = hashlib.sha256()
        with tempfile.NamedTemporaryFile(dir=path.parent, delete=False) as tmp:
            tmpname = tmp.name
            try:
                total = 0
                while block := response.read(65536):
                    total += len(block)
                    if total > expected:
                        raise ValueError
                    h.update(block)
                    tmp.write(block)
                if total != expected or h.hexdigest() != response.getheader(
                    "X-Switchboard-SHA256"
                ):
                    raise ValueError
                tmp.flush()
                os.fsync(tmp.fileno())
                tmp.close()
                os.link(tmpname, path)
            finally:
                tmp.close()
                os.unlink(tmpname)
        return dict(bytes=total, sha256=h.hexdigest())
    finally:
        conn.close()


if __name__ == "__main__":
    p = argparse.ArgumentParser()
    p.add_argument("--url", required=True)
    p.add_argument("--ca")
    p.add_argument("--receive", metavar="MESSAGE_ID")
    p.add_argument("path", type=Path)
    args = p.parse_args()
    try:
        print(
            json.dumps(
                transfer(
                    args.url,
                    os.environ["SWITCHBOARD_SESSION_TOKEN"],
                    args.path,
                    args.receive,
                    args.ca,
                )
            )
        )
    except (ValueError, OSError, http.client.HTTPException, KeyError):
        sys.exit(
            "Transfer failed. Check credentials, file, quotas, message lifetime and route."
        )
