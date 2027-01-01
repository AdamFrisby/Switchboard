"""Prepare explicit Kestrel endpoints for a future operator-approved deployment."""

import ipaddress
from pathlib import Path
import os, stat


def endpoints(ip, port, certificate, key, loopback_port=5080):
    host = ipaddress.IPv4Address(ip)
    nets = ("10.0.0.0/8", "172.16.0.0/12", "192.168.0.0/16", "127.0.0.1/32")
    if not any(host in ipaddress.ip_network(n) for n in nets):
        raise ValueError("Choose one RFC1918 address or IPv4 loopback")
    if (
        not all(type(p) == int and 1024 <= p <= 65535 for p in (port, loopback_port))
        or port == loopback_port
    ):
        raise ValueError("Choose distinct unprivileged ports")
    for f in (certificate, key):
        path = Path(f)
        if not path.is_absolute() or not stat.S_ISREG(path.lstat().st_mode):
            raise ValueError("Expected absolute regular PEM paths")
    st = Path(key).stat()
    if st.st_uid != os.getuid() or st.st_mode & 0o077:
        raise ValueError("Private key must be user-owned and owner-only")
    return {
        "ASPNETCORE_URLS": f"http://127.0.0.1:{loopback_port};https://{host}:{port}",
        "Switchboard__AllowedHosts": f"localhost;127.0.0.1;{host}",
        "Kestrel__Certificates__Default__Path": str(certificate),
        "Kestrel__Certificates__Default__KeyPath": str(key),
    }
