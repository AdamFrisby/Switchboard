# Executed inside smoke.py's disposable authenticated TLS fixture only.
import base64, hashlib

transfer = runpy.run_path(str(root / "files.py"))["transfer"]
recipient = tokens["b"]
url = f"https://127.0.0.1:{tls_port}/mcp"


def tool(auth, name, **args):
    status, v = web(
        "tools/call", dict(name="switchboard_" + name, arguments=args), auth
    )
    assert status == 200 and v
    return v


def send(manifest):
    v = tool(
        token,
        "send",
        recipient="b",
        body=json.dumps(manifest),
        dedupe_key=secrets.token_hex(10),
    )
    return json.loads(v["content"][0]["text"])["messageId"]


def read(mid, auth=recipient, **params):
    return tool(auth, "read_attachment", message_id=mid, **params)


def file(body, name):
    path = d / name
    path.write_bytes(body)
    manifest = transfer(url, token, path, ca=cert)
    return send(manifest), manifest


def denied(v):
    assert v.get("isError") is True


def put(payload, sha):
    c = http.client.HTTPSConnection(
        "127.0.0.1", tls_port, context=ssl.create_default_context(cafile=str(cert))
    )
    c.request(
        "PUT",
        "/mcp/files/" + sha,
        payload,
        {
            "Authorization": "Bearer " + token,
            "Content-Type": "application/octet-stream",
        },
    )
    status = c.getresponse().status
    c.close()
    return status


assert put(b"wrong", "0" * 64) == 400
assert not (scratch / ".partial").exists()
mid, manifest = file("A🌍B".encode(), "sample.txt")
assert read(mid, format="text", length=3)["content"][1]["text"] == "A"
assert read(mid, format="text", offset=1)["content"][1]["text"] == "🌍B"
denied(read(mid, token))
denied(read(mid, length=262145))
denied(read(mid, offset=-1))
denied(read("msg_" + "0" * 32))
denied(read(send(dict(manifest, switchboardFile="../forbidden"))))
denied(read(send(dict(manifest, bytes=999))))
assert put(b"x", "not-a-digest") == 400
img = base64.b64decode(
    "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII="
)
pic, _ = file(img, "pixel.png")
v = read(pic, format="image")["content"][1]
assert v["type"] == "image" and base64.b64decode(v["data"]) == img
v = read(pic, format="resource")["content"][1]["resource"]
assert base64.b64decode(v["blob"]) == img
print(
    "PASS UTF-8 boundary, PNG, embedded resource, unauthorized caller, invalid size, hash and traversal",
    flush=True,
)
data = os.urandom(11 * 1024 * 1024 + 17)
mid, manifest = file(data, "big.bin")
assert transfer(url, token, d / "big.bin", ca=cert) == manifest
c = http.client.HTTPSConnection(
    "127.0.0.1", tls_port, context=ssl.create_default_context(cafile=str(cert))
)
c.request(
    "GET",
    "/mcp/files/" + mid,
    headers={"Authorization": "Bearer " + recipient, "Range": "bytes=4096-8191"},
)
r = c.getresponse()
assert r.status == 206 and r.read() == data[4096:8192]
c.close()
out = d / "received"
assert transfer(url, recipient, out, mid, cert)["sha256"] == manifest["switchboardFile"]
assert out.read_bytes() == data
try:
    transfer(url, recipient, out, mid, cert)
except ValueError:
    pass
else:
    raise AssertionError
digest = hashlib.sha256()
pos = 0
while pos < len(data):
    parts = read(mid, format="base64", offset=pos, length=262144)["content"]
    info = json.loads(parts[0]["text"])
    chunk = base64.b64decode(parts[1]["text"], validate=True)
    assert (
        info["offset"] == pos
        and info["nextOffset"] == pos + len(chunk)
        and len(chunk) > 0
    )
    digest.update(chunk)
    pos = info["nextOffset"]
assert digest.hexdigest() == manifest["switchboardFile"] and info["eof"]
print(
    "PASS 11 MiB + 17 bytes, HTTPS stream + 45 independent MCP chunks matched SHA-256, no overwrite",
    flush=True,
)
admin("route", "a", "b", "deny")
denied(read(mid))
try:
    transfer(url, recipient, d / "denied", mid, cert)
except ValueError:
    pass
else:
    raise AssertionError
admin("route", "a", "b", "allow")
old = next(scratch.glob("*" + manifest["switchboardFile"] + ".bin"))
os.utime(old, (1, 1))
denied(read(mid))
file(b"cleanup", "cleanup.txt")
assert not old.exists()
print(
    "PASS route withdrawal, expired asset unavailable, garbage collection", flush=True
)


fixture = d / "fixture-ssh.txt"
fixture.write_bytes(b"fixture for SSH")
reference = transfer(url, recipient, fixture, ca=cert)
sample = json.loads(
    tool(
        recipient,
        "send",
        recipient="a",
        body=json.dumps(reference),
        dedupe_key="fixture-ssh",
    )["content"][0]["text"]
)["messageId"]
