"""Local operator only. Never dispatched by SSH or MCP."""

from pathlib import Path
import sys, sqlite3, os, re, hashlib, json


def check(ok):
    if not ok:
        raise ValueError("group precondition failed")


def manage(path, action, group, value=None):
    check(re.fullmatch(r"[A-Za-z0-9][A-Za-z0-9_.-]{0,63}", group))

    check(
        path.is_file()
        and not path.is_symlink()
        and path.stat().st_uid == os.getuid()
        and not path.stat().st_mode & 0o077
    )
    db = sqlite3.connect(
        path.as_uri() + "?mode=rw", uri=True, timeout=5, isolation_level=None
    )
    try:
        db.execute("PRAGMA trusted_schema=OFF")
        db.execute("PRAGMA foreign_keys=ON")
        db.execute("PRAGMA synchronous=FULL")
        db.execute("BEGIN IMMEDIATE")
        check(
            not db.execute(
                "SELECT 1 FROM sqlite_schema WHERE name='switchboard_snapshot'"
            ).fetchone()
        )
        existing = {
            a: (s, r)
            for a, s, r in db.execute(
                "SELECT alias,session_id,role FROM project_members WHERE project_group=?",
                (group,),
            )
        }
        if action in ("create", "add"):
            check(action == "create" or existing)
            spec = value
            check(
                set(spec) == {"project", "members"}
                and type(spec["members"]) is list
                and 1 <= len(spec["members"]) <= 32
            )
            wanted = {}
            for m in spec["members"]:
                check(set(m) == {"name", "session", "role", "workspace", "harness"})
                name = m["name"]
                s = m["session"]
                role = m["role"]
                check(
                    name not in wanted
                    and re.fullmatch("[a-z][a-z0-9_-]{0,31}", name)
                    and role in ("orchestrator", "member")
                )
                row = db.execute(
                    """SELECT project,harness,workspace FROM sessions WHERE id=? AND expires_at=9223372036854775807
                   AND closed=0 AND revoked=0 AND successor_id IS NULL""",
                    (s,),
                ).fetchone()
                check(row == (spec["project"], m["harness"], m["workspace"]))
                check(
                    not db.execute(
                        "SELECT 1 FROM session_profiles WHERE session_id=?", (s,)
                    ).fetchone()
                )
                wanted[name] = (s, role)
            if existing and action == "create":
                check(existing == wanted)
                return "unchanged"
            check(
                not existing.keys() & wanted.keys()
                and len(existing) + len(wanted) <= 32
            )
            allmembers = existing | wanted
            check(len({s for s, r in allmembers.values()}) == len(allmembers))
            check(sum(r == "orchestrator" for s, r in allmembers.values()) <= 1)
            for s, _ in existing.values():
                check(
                    db.execute(
                        "SELECT 1 FROM sessions WHERE id=? AND project=? AND revoked=0 AND closed=0 AND expires_at=9223372036854775807",
                        (s, spec["project"]),
                    ).fetchone()
                )
            for name, (s, role) in wanted.items():
                db.execute(
                    "INSERT INTO project_members VALUES(?,?,?,?)",
                    (group, name, s, role),
                )
            for n, (s, _) in allmembers.items():
                for k, (t, _) in allmembers.items():
                    if s == t or (n not in wanted and k not in wanted):
                        continue
                    check(
                        not db.execute(
                            "SELECT 1 FROM managed_routes WHERE sender=? AND recipient=?",
                            (s, t),
                        ).fetchone()
                    )
                    present = db.execute(
                        "SELECT 1 FROM routes WHERE sender=? AND recipient=?", (s, t)
                    ).fetchone()
                    owned = db.execute(
                        "SELECT 1 FROM project_edges WHERE sender=? AND recipient=?",
                        (s, t),
                    ).fetchone()
                    if not present:
                        check(not owned)
                        db.execute("INSERT INTO routes VALUES(?,?)", (s, t))
                    if not present or owned:
                        db.execute(
                            "INSERT INTO project_edges VALUES(?,?,?)", (group, s, t)
                        )
        elif action in ("remove", "drop"):
            targets = list(existing) if action == "drop" else [value]
            if action == "remove":
                check(value in existing)
            if not targets:
                return "unchanged"
            for name in targets:
                s = existing[name][0]
                # Cancel only group-scoped work, never pre-existing independent traffic.
                prefix = (
                    "\x1f" + hashlib.sha256(group.encode()).hexdigest().upper() + ":"
                )
                db.execute(
                    """UPDATE messages SET state='revoked',lease_receipt=NULL,lease_until=NULL
                    WHERE (sender=? OR recipient=?) AND substr(dedupe_key,1,66)=? AND state IN ('pending','leased','dead')""",
                    (s, s, prefix),
                )
                db.execute(
                    """UPDATE outbox SET state='cancelled',lease_receipt=NULL,lease_until=NULL WHERE
                    state IN ('pending','leased') AND message_id IN
                    (SELECT id FROM messages WHERE state='revoked' AND substr(dedupe_key,1,66)=? AND (sender=? OR recipient=?))""",
                    (prefix, s, s),
                )
                edges = db.execute(
                    "SELECT sender,recipient FROM project_edges WHERE project_group=? AND (sender=? OR recipient=?)",
                    (group, s, s),
                ).fetchall()
                db.execute(
                    "DELETE FROM project_edges WHERE project_group=? AND (sender=? OR recipient=?)",
                    (group, s, s),
                )
                for x, y in edges:
                    db.execute(
                        "DELETE FROM routes WHERE sender=? AND recipient=? AND NOT EXISTS(SELECT 1 FROM project_edges WHERE sender=? AND recipient=?)",
                        (x, y, x, y),
                    )
                db.execute(
                    "DELETE FROM project_members WHERE project_group=? AND alias=?",
                    (group, name),
                )
        else:
            raise ValueError()
        db.execute(
            "INSERT INTO audit(at,action,subject,detail) VALUES(unixepoch(),?,?,?)",
            (
                "project_group." + action,
                group,
                ",".join(wanted) if action in ("create", "add") else ",".join(targets),
            ),
        )
        db.commit()
        return "applied"
    finally:
        db.close()


if __name__ == "__main__":
    os.umask(0o077)
    try:
        database, action, group, *args = sys.argv[1:]
        check(len(args) == (0 if action == "drop" else 1))
        v = args[0] if args else None
        if action in ("create", "add"):
            p = Path(v)
            check(
                p.is_file()
                and not p.is_symlink()
                and p.stat().st_uid == os.getuid()
                and not p.stat().st_mode & 0o077
                and p.stat().st_size <= 65536
            )
            v = json.loads(p.read_bytes())
        print(manage(Path(database).absolute(), action, group, v))
    except Exception as e:
        print("refused", type(e).__name__)
        sys.exit(1)
