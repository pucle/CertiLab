"""Prompt 5 Security & Reliability Tests (TDD: red before hardening, green after).
Covers:
1. Consistent JSON error responses with request_id (preserving existing 'detail' field).
2. Structured logging redaction (never logs password, token, authorization, pin, secret).
3. Classroom-safe rate limiting: 40 students on the SAME IP join/login/submit simultaneously
   with ZERO false 429s and ZERO lost submissions, while brute-forcing is blocked with 429 + Retry-After.
4. Atomic Idempotency-Key table (reversible migration 014) for /api/attempts/start, /finish, and /sync-result.
5. Account deletion purges user storage files cleanly (fixes QA6 bug).
6. Local SQLite + LocalStorage backup & full disaster restore drill.
"""
from __future__ import annotations

import concurrent.futures
import hashlib
import os
import shutil
import sqlite3
import sys
import tarfile
import tempfile
from pathlib import Path

import pytest

SERVER_DIR = Path(__file__).resolve().parent.parent
if str(SERVER_DIR) not in sys.path:
    sys.path.insert(0, str(SERVER_DIR))


@pytest.fixture(scope="module")
def p5_app():
    tmp = tempfile.mkdtemp(prefix="certilab_p5_sec_")
    os.environ["DATABASE_URL"] = ""
    os.environ["STORAGE_BACKEND"] = "local"
    os.environ["LMS_DATA"] = tmp
    os.environ["JWT_SECRET"] = "p5-security-test-secret-0123456789abcdef"
    os.environ["ADMIN_TOKEN"] = "p5-security-admin-token-0123456789"
    os.environ["ENABLE_LMS_V2"] = "true"
    os.environ["ENABLE_LIVE_GAME"] = "true"
    os.environ["RATE_LIMIT_AUTH_FAIL_PER_MIN"] = "5"
    os.environ["RATE_LIMIT_PIN_FAIL_PER_MIN"] = "6"
    # Blocker #5: distinct client IPs are simulated via the trusted proxy header, never X-Forwarded-For.
    os.environ["CLIENT_IP_HEADER"] = "cf-connecting-ip"

    import db as db_mod
    db_mod._DB_SINGLETON = None

    import server
    from fastapi.testclient import TestClient

    server.init_runtime()
    with TestClient(server.app) as c:
        yield c, server, Path(tmp)


def test_error_responses_include_request_id_and_preserve_detail(p5_app):
    c, _, _ = p5_app
    # 401 unauthorized
    r401 = c.get("/api/attempts/saved", headers={"X-Request-ID": "req-p5-401"})
    assert r401.status_code == 401
    b401 = r401.json()
    assert "detail" in b401
    assert b401.get("request_id") == "req-p5-401"
    assert r401.headers.get("X-Request-ID") == "req-p5-401"

    # 404 not found
    adm = {"Authorization": f"Bearer {os.environ['ADMIN_TOKEN']}"}
    r404 = c.get("/api/storage/attempts/nonexistent_att/snapshot-url", headers=adm)
    assert r404.status_code == 404
    b404 = r404.json()
    assert "detail" in b404 and b404.get("request_id")

    # 422 validation error
    r422 = c.post("/api/attempts/start", headers=adm, json={"app": "excel"})
    assert r422.status_code == 422
    b422 = r422.json()
    assert "detail" in b422 and b422.get("request_id")


def test_structured_log_redacts_sensitive_fields(p5_app):
    from security_utils import sanitize_for_log

    sample = {
        "path": "/api/lms/auth/login",
        "authorization": "Bearer eyJ_super_secret_jwt",
        "password": "MySecretPassword123!",
        "pin": "482910",
        "token": "tok_sensitive",
        "nested": {"client_secret": "GOCSPX-fake", "safe": "ok"},
    }
    clean = sanitize_for_log(sample)
    serialized = str(clean)
    for forbidden in ("eyJ_super_secret_jwt", "MySecretPassword123!", "482910", "tok_sensitive", "GOCSPX-fake"):
        assert forbidden not in serialized
    assert clean["nested"]["safe"] == "ok"


def test_migration_014_idempotency_keys_reversible(p5_app):
    from db import DbConn
    from migrate import applied_versions, downgrade, upgrade

    tmp = Path(tempfile.mkdtemp(prefix="certilab_mig014_"))
    try:
        raw_conn = sqlite3.connect(str(tmp / "mig.db"), check_same_thread=False)
        raw_conn.row_factory = sqlite3.Row
        db = DbConn("sqlite", conn=raw_conn, sqlite_path=tmp / "mig.db")
        upgrade(db)
        assert "014_idempotency_keys" in applied_versions(db)
        # Table must exist after upgrade
        db.execute(
            "INSERT INTO idempotency_keys(key_hash, user_id, route, status_code, response_json, created_at) VALUES(?,?,?,?,?,?)",
            ("h1", "u1", "/api/attempts/start", 200, "{}", "2026-12-27T00:00:00Z"),
        )
        db.commit()
        # Roll back to remove 014_idempotency_keys (handles newer migrations like 015+)
        rolled = []
        while "014_idempotency_keys" in applied_versions(db):
            step = downgrade(db, steps=1)
            assert step, "Expected downgrade to roll back at least one migration"
            rolled.extend(step)
        assert "014_idempotency_keys" in rolled
        assert "014_idempotency_keys" not in applied_versions(db)
        # Upgrade again must succeed cleanly
        reup = upgrade(db)
        assert "014_idempotency_keys" in reup
        assert set(rolled).issubset(set(reup))
    finally:
        shutil.rmtree(tmp, ignore_errors=True)


def test_idempotency_key_prevents_duplicate_start_and_sync(p5_app):
    c, _, tmp = p5_app
    adm = {"Authorization": f"Bearer {os.environ['ADMIN_TOKEN']}"}
    c.post("/api/lms/users", headers=adm, json={"username": "stu_p5_id", "password": "Password123!", "role": "student", "displayName": "Stu Idem"})
    tok = c.post("/api/lms/auth/login", json={"username": "stu_p5_id", "password": "Password123!"}).json()["token"]

    hdr_start = {"Authorization": f"Bearer {tok}", "Idempotency-Key": "p5-start-unique-001"}
    s1 = c.post("/api/attempts/start", headers=hdr_start, json={"app": "excel", "examId": "mo210-sample-1", "mode": "testing"})
    s2 = c.post("/api/attempts/start", headers=hdr_start, json={"app": "excel", "examId": "mo210-sample-1", "mode": "testing"})
    assert s1.status_code == 200 and s2.status_code == 200
    assert s1.json()["attemptId"] == s2.json()["attemptId"], "Duplicate Idempotency-Key created two attempts!"

    aid = s1.json()["attemptId"]
    hdr_sync = {"Authorization": f"Bearer {tok}", "Idempotency-Key": "p5-sync-unique-001"}
    payload = {
        "score1000": 850,
        "earnedPoints": 8.5,
        "maxPoints": 10.0,
        "elapsedSeconds": 90,
        "tasks": [{"taskId": "t1", "projectId": "p1", "objectiveId": "MO210.1.1", "earned": 8.5, "maxPoints": 10.0, "passed": True, "activeSeconds": 90}],
    }
    r1 = c.post(f"/api/sessions/{aid}/sync-result", headers=hdr_sync, json=payload)
    r2 = c.post(f"/api/sessions/{aid}/sync-result", headers=hdr_sync, json=payload)
    assert r1.status_code == 200 and r2.status_code == 200

    from db import get_db
    db = get_db(tmp)
    n_att = db.fetchone("SELECT COUNT(*) AS n FROM attempts WHERE id = ?", (aid,))["n"]
    n_tr = db.fetchone("SELECT COUNT(*) AS n FROM task_results WHERE attempt_id = ?", (aid,))["n"]
    assert int(n_att) == 1 and int(n_tr) == 1


def test_rate_limit_blocks_bruteforce_and_allows_40_students_same_ip(p5_app):
    c, server, tmp = p5_app
    adm = {"Authorization": f"Bearer {os.environ['ADMIN_TOKEN']}"}
    classroom_ip = "203.0.113.40"
    attacker_ip = "198.51.100.77"

    # A. Brute-force wrong password on 1 account MUST trigger 429 + Retry-After + request_id
    statuses = []
    for _ in range(8):
        r = c.post(
            "/api/lms/auth/login",
            headers={"CF-Connecting-IP": attacker_ip},
            json={"username": "victim_user", "password": "wrong_password"},
        )
        statuses.append(r.status_code)
    assert 429 in statuses, f"Auth brute force was not rate-limited: {statuses}"

    # B. Brute-force invalid PINs MUST trigger 429
    pin_statuses = []
    for i in range(9):
        r = c.post(
            "/api/live/rooms/join",
            headers={"CF-Connecting-IP": attacker_ip},
            json={"pin": f"99990{i}", "nickname": "scanner"},
        )
        pin_statuses.append(r.status_code)
    assert 429 in pin_statuses, f"PIN scanner was not rate-limited: {pin_statuses}"

    # C. 40 real students sharing ONE classroom NAT IP login + start + submit concurrently -> ZERO 429, ZERO lost!
    # Provision 40 students via admin first
    for i in range(40):
        u = f"lab40_stu_{i:02d}"
        res = c.post("/api/lms/users", headers=adm, json={"username": u, "password": "LabPass123!", "role": "student", "displayName": f"HS {i:02d}"})
        assert res.status_code in (200, 201), res.text

    # Create a live room so all 40 can join with valid PIN too
    c.post("/api/lms/users", headers=adm, json={"username": "lab40_teacher", "password": "LabPass123!", "role": "teacher", "displayName": "GV 40"})
    t_tok = c.post("/api/lms/auth/login", json={"username": "lab40_teacher", "password": "LabPass123!"}).json()["token"]
    t_hdr = {"Authorization": f"Bearer {t_tok}"}
    q = c.post("/api/lms/questions", headers=t_hdr, json={
        "title": "Lab40 Q1", "qType": "mcq_single", "points": 1000,
        "payload": {"prompt": "SUM dùng để làm gì?", "options": ["Tính tổng", "Đếm"], "correct": [0]}
    })
    assert q.status_code in (200, 201), q.text
    qid = q.json()["id"]
    es = c.post("/api/lms/exam-sets", headers=t_hdr, json={"title": "Lab40 Quiz", "app": "excel", "questionIds": [qid]})
    assert es.status_code in (200, 201), es.text
    room = c.post("/api/live/rooms", headers=t_hdr, json={"examSetId": es.json()["id"], "title": "Phòng 40 HS"})
    assert room.status_code in (200, 201), room.text
    valid_pin = room.json()["pin"]

    def student_flow(idx: int) -> tuple[int, str]:
        uname = f"lab40_stu_{idx:02d}"
        ip_hdr = {"CF-Connecting-IP": classroom_ip}
        lg = c.post("/api/lms/auth/login", headers=ip_hdr, json={"username": uname, "password": "LabPass123!"})
        if lg.status_code != 200:
            return lg.status_code, f"login:{lg.text}"
        tok = lg.json()["token"]
        ah = {"Authorization": f"Bearer {tok}", "CF-Connecting-IP": classroom_ip}

        jn = c.post("/api/live/rooms/join", headers=ip_hdr, json={"pin": valid_pin, "nickname": f"HS_{idx:02d}"})
        if jn.status_code != 200:
            return jn.status_code, f"join:{jn.text}"

        st = c.post("/api/attempts/start", headers={**ah, "Idempotency-Key": f"lab40-st-{idx}"}, json={"app": "excel", "examId": "mo210-sample-1", "mode": "testing"})
        if st.status_code != 200:
            return st.status_code, f"start:{st.text}"
        aid = st.json()["attemptId"]

        sy = c.post(
            f"/api/sessions/{aid}/sync-result",
            headers={**ah, "Idempotency-Key": f"lab40-sy-{idx}"},
            json={
                "score1000": 750, "earnedPoints": 7.5, "maxPoints": 10.0, "elapsedSeconds": 100,
                "tasks": [{"taskId": "t1", "projectId": "p1", "objectiveId": "MO210.1.1", "earned": 7.5, "maxPoints": 10.0, "passed": True, "activeSeconds": 100}],
            },
        )
        return sy.status_code, aid

    with concurrent.futures.ThreadPoolExecutor(max_workers=10) as ex:
        results = list(ex.map(student_flow, range(40)))

    non_ok = [r for r in results if r[0] != 200]
    assert not non_ok, f"Some of 40 classroom students were blocked or failed: {non_ok[:5]}"

    from db import get_db
    db = get_db(tmp)
    aids = [r[1] for r in results]
    ph = ",".join("?" for _ in aids)
    submitted_cnt = db.fetchone(f"SELECT COUNT(*) AS n FROM attempts WHERE id IN ({ph}) AND status = 'submitted'", tuple(aids))["n"]
    assert int(submitted_cnt) == 40, f"Expected 40 submitted attempts, got {submitted_cnt}"


def test_account_deletion_purges_storage_under_custom_lms_data(p5_app):
    c, _, tmp = p5_app
    adm = {"Authorization": f"Bearer {os.environ['ADMIN_TOKEN']}"}
    cu = c.post("/api/lms/users", headers=adm, json={"username": "stu_p5_del", "password": "Password123!", "role": "student", "displayName": "Delete P5"})
    assert cu.status_code in (200, 201)
    uid = cu.json()["id"]
    tok = c.post("/api/lms/auth/login", json={"username": "stu_p5_del", "password": "Password123!"}).json()["token"]
    hdr = {"Authorization": f"Bearer {tok}"}

    from storage import get_storage
    from db import get_db
    store = get_storage(tmp)
    k1 = store.put_bytes(f"excel/submissions/{uid}/snap.xlsx", b"xlsx-bytes-p5")
    assert store.exists(k1)

    db = get_db(tmp)
    db.execute(
        """INSERT INTO attempts(id, user_id, app, exam_id, mode, status, score_1000, snapshot_key, started_at, updated_at, submitted_at)
           VALUES('att_p5_del', ?, 'excel', 'mo210-sample-1', 'testing', 'submitted', 800, ?, '2026-12-27T00:00:00Z', '2026-12-27T00:00:00Z', '2026-12-27T00:00:00Z')""",
        (uid, k1),
    )
    db.commit()

    r = c.request("DELETE", "/api/account/me", json={"confirm": "XOA TAI KHOAN"}, headers=hdr)
    assert r.status_code == 200, r.text
    assert not store.exists(k1), "User storage artifact survived DELETE /api/account/me!"


def test_local_backup_and_restore_drill(p5_app):
    """Backup SQLite DB + LocalStorage, wipe working dir, restore, and verify 100% integrity."""
    _, _, tmp = p5_app
    from storage import get_storage

    src_db = tmp / "lms.db"
    assert src_db.exists()
    store = get_storage(tmp)
    sample_bytes = b"CertiLab-Submission-Snapshot-Bytes-2026"
    sample_key = store.put_bytes("excel/submissions/drill_u/attempt1.xlsx", sample_bytes)
    orig_sha = hashlib.sha256(sample_bytes).hexdigest()

    backup_dir = Path(tempfile.mkdtemp(prefix="certilab_backup_drill_"))
    restore_dir = Path(tempfile.mkdtemp(prefix="certilab_restore_drill_"))
    try:
        # 1. Consistent online SQLite backup
        bak_db = backup_dir / "lms_backup.db"
        with sqlite3.connect(str(src_db)) as s_conn, sqlite3.connect(str(bak_db)) as d_conn:
            s_conn.backup(d_conn)

        # 2. Archive LocalStorage
        bak_tar = backup_dir / "storage.tar.gz"
        with tarfile.open(bak_tar, "w:gz") as tf:
            tf.add(tmp / "storage", arcname="storage")

        # Count rows in original DB
        with sqlite3.connect(str(src_db)) as s_conn:
            orig_attempts = s_conn.execute("SELECT COUNT(*) FROM attempts").fetchone()[0]
            orig_users = s_conn.execute("SELECT COUNT(*) FROM users").fetchone()[0]

        # 3. Restore into brand-new clean directory
        restored_db = restore_dir / "lms.db"
        shutil.copy2(bak_db, restored_db)
        with tarfile.open(bak_tar, "r:gz") as tf:
            tf.extractall(restore_dir)

        # 4. Verify DB row counts & file checksum match 100%
        with sqlite3.connect(str(restored_db)) as r_conn:
            res_attempts = r_conn.execute("SELECT COUNT(*) FROM attempts").fetchone()[0]
            res_users = r_conn.execute("SELECT COUNT(*) FROM users").fetchone()[0]
        assert res_attempts == orig_attempts and res_attempts >= 40
        assert res_users == orig_users and res_users >= 40

        restored_file = restore_dir / "storage" / sample_key
        assert restored_file.exists()
        assert hashlib.sha256(restored_file.read_bytes()).hexdigest() == orig_sha
    finally:
        shutil.rmtree(backup_dir, ignore_errors=True)
        shutil.rmtree(restore_dir, ignore_errors=True)
