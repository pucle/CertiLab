"""Blocker #4 Backend TDD verification:
POST /api/sessions/{attempt_id}/sync-result MUST return 403 whenever:
1. The session belongs to a different user (even if caller is admin — sync-result writes caller uid into task_results!).
2. The session on the server is ownerless (attempts.user_id is empty / whitespace), regardless of caller role.
3. Only the exact owner (attempts.user_id == caller.uid and non-empty) receives 200 OK.
"""
from __future__ import annotations

from datetime import datetime, timezone
from pathlib import Path
import sys
import tempfile

from fastapi.testclient import TestClient

SERVER_DIR = Path(__file__).resolve().parents[1]
if str(SERVER_DIR) not in sys.path:
    sys.path.insert(0, str(SERVER_DIR))


def _boot_isolated(monkeypatch):
    tmp = Path(tempfile.mkdtemp(prefix="certilab_b4_"))
    monkeypatch.setenv("LMS_DATA", str(tmp))
    monkeypatch.setenv("DATABASE_URL", "")
    monkeypatch.delenv("DATABASE_POOLED_URL", raising=False)
    monkeypatch.setenv("STORAGE_BACKEND", "local")
    monkeypatch.setenv("JWT_SECRET", "blocker4-ownerless-secret-32chars!!")

    import db as db_mod
    import server
    from auth import hash_password, issue_token

    db_mod.reset_db_cache()
    v2_db = server.init_runtime()
    server._v2_db = v2_db
    server.db = v2_db

    now = datetime.now(timezone.utc).isoformat()
    for uid, uname, role in [("u_alice", "alice", "student"), ("u_bob", "bob", "student"), ("u_adm", "root_adm", "admin")]:
        v2_db.execute(
            "INSERT INTO users(id, username, password_hash, role, display_name, student_code, avatar_json, created_at) VALUES(?,?,?,?,?,?,?,?)",
            (uid, uname, hash_password("Pass123!"), role, uname, uid, "{}", now),
        )
    v2_db.execute(
        """INSERT INTO attempts(id, user_id, app, exam_id, mode, status, pass_threshold, started_at, updated_at, submitted_at)
           VALUES('att_owned_alice', 'u_alice', 'excel', 'mo210-sample-1', 'testing', 'in_progress', 700, ?, ?, '')""",
        (now, now),
    )
    v2_db.execute(
        """INSERT INTO attempts(id, user_id, app, exam_id, mode, status, pass_threshold, started_at, updated_at, submitted_at)
           VALUES('att_ownerless_empty', '', 'excel', 'mo210-sample-1', 'testing', 'in_progress', 700, ?, ?, '')""",
        (now, now),
    )
    v2_db.execute(
        """INSERT INTO attempts(id, user_id, app, exam_id, mode, status, pass_threshold, started_at, updated_at, submitted_at)
           VALUES('att_ownerless_ws', '   ', 'excel', 'mo210-sample-1', 'testing', 'in_progress', 700, ?, ?, '')""",
        (now, now),
    )
    v2_db.commit()

    def _hdr(uid: str, uname: str, role: str) -> dict[str, str]:
        tok = issue_token({"id": uid, "username": uname, "role": role, "displayName": uname})
        return {"Authorization": f"Bearer {tok}"}

    return (
        v2_db,
        TestClient(server.app, raise_server_exceptions=False),
        _hdr("u_alice", "alice", "student"),
        _hdr("u_bob", "bob", "student"),
        _hdr("u_adm", "root_adm", "admin"),
    )


def test_sync_result_returns_403_for_non_owner_and_ownerless_sessions(monkeypatch):
    db, client, hdr_alice, hdr_bob, hdr_admin = _boot_isolated(monkeypatch)
    body = {"score1000": 820, "earnedPoints": 4.1, "maxPoints": 5.0, "elapsedSeconds": 500, "tasks": []}

    # 1. Another student trying to sync Alice's session -> 403
    r_bob_on_alice = client.post("/api/sessions/att_owned_alice/sync-result", json=body, headers=hdr_bob)
    assert r_bob_on_alice.status_code == 403, r_bob_on_alice.text

    # 2. Even admin calling Option-A sync-result on Alice's session MUST receive 403 (never attribute Alice's attempt to admin!)
    r_adm_on_alice = client.post("/api/sessions/att_owned_alice/sync-result", json=body, headers=hdr_admin)
    assert r_adm_on_alice.status_code == 403, f"Admin must get 403 on another user's sync-result, got {r_adm_on_alice.status_code}: {r_adm_on_alice.text}"

    # 3. Ownerless session (user_id == '' or '   ') MUST return 403 for BOTH student AND admin!
    for aid in ("att_ownerless_empty", "att_ownerless_ws"):
        r_stu = client.post(f"/api/sessions/{aid}/sync-result", json=body, headers=hdr_bob)
        assert r_stu.status_code == 403, f"Student on {aid} expected 403, got {r_stu.status_code}"
        r_adm = client.post(f"/api/sessions/{aid}/sync-result", json=body, headers=hdr_admin)
        assert r_adm.status_code == 403, f"Admin on ownerless {aid} expected 403, got {r_adm.status_code}"
        row = db.fetchone("SELECT status FROM attempts WHERE id = ?", (aid,))
        assert row["status"] == "in_progress"

    # 4. Exact owner Alice gets 200 OK
    r_alice = client.post("/api/sessions/att_owned_alice/sync-result", json=body, headers=hdr_alice)
    assert r_alice.status_code == 200 and r_alice.json()["ok"] is True
