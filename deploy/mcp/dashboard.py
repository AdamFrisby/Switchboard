"""Render a private, read-only operator snapshot. No server or agent actions."""

import argparse
import html
import os
from pathlib import Path
import re
import sqlite3
import time


def render(database, scratch=None):
    db = sqlite3.connect(database.absolute().as_uri() + "?mode=ro", uri=True)
    db.execute("PRAGMA trusted_schema=OFF")
    db.execute("BEGIN")
    parts = [
        """<!doctype html><html lang=en><meta charset=utf-8>
<meta http-equiv="Content-Security-Policy" content="default-src 'none';style-src 'unsafe-inline'">
<meta name=viewport content="width=device-width,initial-scale=1">
<title>Switchboard operations</title><style>
body{background:#f3f6f9;color:#163342;max-width:1100px;margin:auto;padding:3vw;font:16px system-ui}
h1{letter-spacing:-1px}h2{margin-top:2em;font-size:1.12em}section{overflow:auto}
table{background:white;border-collapse:collapse;width:100%;font-size:.9em}
td,th{padding:.65em;text-align:left;border-bottom:1px solid #dae3ea}th{background:#164859;color:white}
tr:hover{background:#e6f4f2}small{color:#416171}</style><h1>Switchboard</h1>""",
        "<small>Operator snapshot · "
        + time.strftime("%Y-%m-%d %H:%M UTC", time.gmtime())
        + "</small>",
    ]

    def table(title, columns, rows):
        parts.append(
            "<h2>"
            + title
            + "</h2><section><table><tr>"
            + "".join("<th>" + x + "</th>" for x in columns.split())
            + "</tr>"
        )
        count = 0
        for row in rows:
            parts.append(
                "<tr>"
                + "".join(
                    "<td>" + html.escape(str(x) if x is not None else "—") + "</td>"
                    for x in row
                )
                + "</tr>"
            )
            count += 1
        parts.append("</table>" + ("" if count else "<p>None</p>") + "</section>")

    try:
        table(
            "Registered agents",
            "Session Name Project Harness Registration",
            db.execute("""
          SELECT s.id,n.name,s.project,s.harness,CASE WHEN revoked THEN 'revoked' WHEN closed THEN 'closed'
          WHEN expires_at<=unixepoch() THEN 'expired' WHEN expires_at=9223372036854775807 THEN 'persistent'
          ELSE datetime(expires_at,'unixepoch') END FROM sessions s LEFT JOIN friendly_names n ON n.session_id=s.id ORDER BY s.id"""),
        )
        if db.execute(
            "SELECT 1 FROM sqlite_schema WHERE name='project_members'"
        ).fetchone():
            table(
                "Groups",
                "Group Alias Session Role",
                db.execute(
                    "SELECT project_group,alias,session_id,role FROM project_members ORDER BY 1,2"
                ),
            )
        table(
            "Configured routes · subject to current policy",
            "From To Managed-expiry",
            db.execute("""
          SELECT sender,recipient,datetime(expires_at,'unixepoch') FROM routes LEFT JOIN managed_routes USING(sender,recipient) ORDER BY 1,2"""),
        )
        table(
            "Recent messages · processed means acknowledged",
            "ID From To State Attempts",
            db.execute("""
          SELECT id,sender,recipient,state,attempts FROM messages ORDER BY created_at DESC,id LIMIT 100"""),
        )
        table(
            "Subscriptions",
            "Owner Event Status",
            db.execute("""
          SELECT owner,event_name,CASE WHEN active=0 THEN 'disabled' WHEN expires_at<=unixepoch() THEN 'expired'
          WHEN expires_at=9223372036854775807 THEN 'persistent' ELSE datetime(expires_at,'unixepoch') END FROM subscriptions ORDER BY 1"""),
        )
        table(
            "Event delivery",
            "Owner State HTTP Count",
            db.execute("""
          SELECT owner,state,last_status,count(*) FROM outbox o JOIN subscriptions s ON s.id=o.subscription_id GROUP BY 1,2,3"""),
        )
        if scratch:
            items = [
                p.stat()
                for p in scratch.iterdir()
                if re.fullmatch("[A-F0-9]{64}-[a-f0-9]{64}.bin", p.name)
                and not p.is_symlink()
                and p.is_file()
            ]
            table(
                "Attachment scratch",
                "Objects Bytes Expired Retention",
                [
                    (
                        len(items),
                        sum(f.st_size for f in items),
                        sum(f.st_mtime <= time.time() - 86400 for f in items),
                        "24 hours",
                    )
                ],
            )
    finally:
        db.close()
    return "".join(parts) + "</html>"


if __name__ == "__main__":
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument("database", type=Path)
    p.add_argument("output", type=Path)
    p.add_argument("--scratch", type=Path)
    args = p.parse_args()
    os.umask(0o077)
    report = render(args.database, args.scratch)
    with args.output.open("x", encoding="utf-8") as f:
        f.write(report)
