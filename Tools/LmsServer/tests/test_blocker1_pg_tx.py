"""Blocker #1 TDD verification on real PostgreSQL (both DB_USE_POOL=true and false):
- Conditional UPDATE on attempts exposes real cursor rowcount even in pooled mode.
- Concurrent sync-result requests never double-insert task_results or double-count mastery.
- Failure mid-way through task_results rolls back the entire sync-result transaction (status stays in_progress, 0 partial tasks).
- Failure while writing idempotency_keys rolls back the entire sync-result transaction and leaves connection usable (no 25P02 poison).
- Clearly SKIPs when TEST_POSTGRES_URL is absent (never silently passes on SQLite).
"""
from __future__ import annotations

from concurrent.futures import ThreadPoolExecutor
from datetime import datetime, timezone
import os
from pathlib import Path
import sys
import tempfile

import psycopg
import pytest

SERVER_DIR = Path(__file__).resolve().parents[1]
if str(SERVER_DIR) not in sys.path:
    sys.path.insert(0, str(SERVER_DIR))

PG_URL = os.environ.get("TEST_POSTGRES_URL", "").strip()
if not PG_URL:
    pytest.skip(
        "SKIP: TEST_POSTGRES_URL is not set — real PostgreSQL is required for Blocker #1.",
        allow_module_level=True,
    )


def _reset_pg_public_schema() -> None:
    with psycopg.connect(PG_URL, autocommit=True) as conn:
        with conn.cursor() as cur:
            cur.execute("SET lock_timeout = '5s'")
            # Terminate any lingering idle-in-transaction test sessions from aborted unfixed code
            cur.execute(
                "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname = current_database() AND pid <> pg_backend_pid()"
            )
            cur.execute("DROP SCHEMA IF EXISTS public CASCADE")
            cur.execute("CREATE SCHEMA public")


@pytest.fixture(scope="module", params=["true", "false"], ids=["pool_on", "pool_off"])
def pg_env(request):
    use_pool = request.param
    _reset_pg_public_schema()
    tmp_dir = Path(tempfile.mkdtemp(prefix=f"certilab_b1_pool_{use_pool}_"))

    os.environ["LMS_DATA"] = str(tmp_dir)
    os.environ["DATABASE_URL"] = PG_URL
    os.environ.pop("DATABASE_POOLED_URL", None)
    os.environ["DB_USE_POOL"] = use_pool
    os.environ["STORAGE_BACKEND"] = "local"
    os.environ["JWT_SECRET"] = "blocker1-pg-tx-test-secret-32chars!!"

    import db as db_mod
    import server
    from auth import hash_password, issue_token
    from fastapi.testclient import TestClient

    db_mod.reset_db_cache()
    v2_db = server.init_runtime()
    server._v2_db = v2_db
    server.db = v2_db
    assert v2_db.backend == "postgres"
    if use_pool == "true":
        assert v2_db._pool is not None
    else:
        assert v2_db._pool is None

    now = datetime.now(timezone.utc).isoformat()
    v2_db.execute(
        "INSERT INTO users(id, username, password_hash, role, display_name, student_code, avatar_json, created_at) VALUES(?,?,?,?,?,?,?,?)",
        ("u_b1", "stu_b1", hash_password("Pass123!"), "student", "Student B1", "SV001", "{}", now),
    )
    v2_db.commit()
    token = issue_token({"id": "u_b1", "username": "stu_b1", "role": "student", "displayName": "Student B1"})
    hdr = {"Authorization": f"Bearer {token}"}
    client = TestClient(server.app, raise_server_exceptions=False)

    yield v2_db, client, hdr

    db_mod.reset_db_cache()


def _seed_attempt(db, attempt_id: str) -> None:
    now = datetime.now(timezone.utc).isoformat()
    db.execute(
        """INSERT INTO attempts(
               id, user_id, app, exam_id, exam_title, mode, status,
               pass_threshold, started_at, updated_at, submitted_at
           ) VALUES(?, 'u_b1', 'excel', 'mo210-sample-1', 'MO-210 Sample', 'testing', 'in_progress', 700, ?, ?, '')""",
        (attempt_id, now, now),
    )
    db.commit()


def test_conditional_update_exposes_real_rowcount(pg_env):
    db, _, _ = pg_env
    _seed_attempt(db, "att_rc_1")

    cur1 = db.execute("UPDATE attempts SET status = 'submitted' WHERE id = ? AND status != 'submitted'", ("att_rc_1",))
    db.commit()
    assert hasattr(cur1, "rowcount"), "_PooledResult / cursor must expose real .rowcount"
    assert cur1.rowcount == 1

    cur2 = db.execute("UPDATE attempts SET status = 'submitted' WHERE id = ? AND status != 'submitted'", ("att_rc_1",))
    db.commit()
    assert cur2.rowcount == 0


def test_concurrent_sync_result_inserts_tasks_only_once(pg_env):
    db, _, hdr = pg_env
    _seed_attempt(db, "att_race_1")

    payload = {
        "score1000": 800,
        "earnedPoints": 4.0,
        "maxPoints": 5.0,
        "elapsedSeconds": 600,
        "tasks": [
            {"projectId": "p1", "taskId": f"t{i}", "objectiveId": "MO210.1.1", "earned": 1.0, "maxPoints": 1.0, "passed": True, "activeSeconds": 30}
            for i in range(1, 6)
        ],
    }

    import server
    from fastapi.testclient import TestClient

    def _fire(idx: int):
        with TestClient(server.app, raise_server_exceptions=False) as local_client:
            # Distinct Idempotency-Keys simulate duplicate sync submissions racing on the same attempt_id
            r = local_client.post(
                "/api/sessions/att_race_1/sync-result",
                json=payload,
                headers={**hdr, "Idempotency-Key": f"race-key-{idx}"},
            )
            return r.status_code, r.json()

    with ThreadPoolExecutor(max_workers=4) as ex:
        results = list(ex.map(_fire, range(4)))

    assert all(code == 200 for code, _ in results), f"Unexpected status codes: {results}"
    non_idempotent = [body for _, body in results if body.get("idempotent") is False]
    assert len(non_idempotent) == 1, f"Expected exactly 1 primary winner, got: {results}"

    cnt = db.fetchone("SELECT COUNT(*) AS n FROM task_results WHERE attempt_id = ?", ("att_race_1",))
    assert int(cnt["n"]) == 5, f"Expected 5 task_results, got {cnt['n']} (duplicate inserts!)"

    m = db.fetchone(
        "SELECT task_count, passed_count FROM user_objective_mastery WHERE user_id = 'u_b1' AND app = 'excel' AND objective_id = 'MO210.1.1'"
    )
    assert m is not None and int(m["task_count"]) == 5 and int(m["passed_count"]) == 5


def test_midway_task_error_rolls_back_entire_sync_result(pg_env):
    db, client, hdr = pg_env
    _seed_attempt(db, "att_midfail_1")

    with psycopg.connect(PG_URL, autocommit=True) as raw_conn:
        with raw_conn.cursor() as cur:
            cur.execute("SET lock_timeout = '3s'")
            cur.execute("ALTER TABLE task_results DROP CONSTRAINT IF EXISTS chk_b1_midfail")
            cur.execute("ALTER TABLE task_results ADD CONSTRAINT chk_b1_midfail CHECK (task_id <> 'BOOM_TASK_2')")

    try:
        bad_payload = {
            "score1000": 750,
            "earnedPoints": 2.0,
            "maxPoints": 3.0,
            "elapsedSeconds": 300,
            "tasks": [
                {"projectId": "p1", "taskId": "t1_ok", "objectiveId": "MO210.2.1", "earned": 1.0, "maxPoints": 1.0, "passed": True},
                {"projectId": "p1", "taskId": "BOOM_TASK_2", "objectiveId": "MO210.2.1", "earned": 1.0, "maxPoints": 1.0, "passed": True},
                {"projectId": "p1", "taskId": "t3_ok", "objectiveId": "MO210.2.1", "earned": 0.0, "maxPoints": 1.0, "passed": False},
            ],
        }
        r_fail = client.post(
            "/api/sessions/att_midfail_1/sync-result",
            json=bad_payload,
            headers={**hdr, "Idempotency-Key": "idem-midfail-1"},
        )
        assert r_fail.status_code >= 500

        # Entire transaction MUST have rolled back (and single connection MUST NOT remain stuck in 25P02 holding table locks!)
        att = db.fetchone("SELECT status FROM attempts WHERE id = ?", ("att_midfail_1",))
        assert att is not None and att["status"] == "in_progress", f"Attempt status leaked as {att}"
        tr_cnt = db.fetchone("SELECT COUNT(*) AS n FROM task_results WHERE attempt_id = ?", ("att_midfail_1",))
        assert int(tr_cnt["n"]) == 0, f"Partial task_results were committed ({tr_cnt['n']}) instead of rolling back!"
        idem_cnt = db.fetchone(
            "SELECT COUNT(*) AS n FROM idempotency_keys WHERE route = ?",
            ("/api/sessions/att_midfail_1/sync-result",),
        )
        assert int(idem_cnt["n"]) == 0
    finally:
        if db.conn is not None:
            try:
                db.conn.rollback()
            except Exception:
                pass
        with psycopg.connect(PG_URL, autocommit=True) as raw_conn:
            with raw_conn.cursor() as cur:
                cur.execute("SET lock_timeout = '3s'")
                cur.execute("ALTER TABLE task_results DROP CONSTRAINT IF EXISTS chk_b1_midfail")

    good_payload = {
        "score1000": 750,
        "earnedPoints": 2.0,
        "maxPoints": 3.0,
        "elapsedSeconds": 300,
        "tasks": [
            {"projectId": "p1", "taskId": "t1_ok", "objectiveId": "MO210.2.1", "earned": 1.0, "maxPoints": 1.0, "passed": True},
            {"projectId": "p1", "taskId": "t2_ok", "objectiveId": "MO210.2.1", "earned": 1.0, "maxPoints": 1.0, "passed": True},
            {"projectId": "p1", "taskId": "t3_ok", "objectiveId": "MO210.2.1", "earned": 0.0, "maxPoints": 1.0, "passed": False},
        ],
    }
    r_ok = client.post(
        "/api/sessions/att_midfail_1/sync-result",
        json=good_payload,
        headers={**hdr, "Idempotency-Key": "idem-midfail-1"},
    )
    assert r_ok.status_code == 200 and r_ok.json()["idempotent"] is False
    tr_after = db.fetchone("SELECT COUNT(*) AS n FROM task_results WHERE attempt_id = ?", ("att_midfail_1",))
    assert int(tr_after["n"]) == 3


def test_idempotency_write_failure_rolls_back_sync_result(pg_env):
    db, client, hdr = pg_env
    _seed_attempt(db, "att_idemfail_1")

    with psycopg.connect(PG_URL, autocommit=True) as raw_conn:
        with raw_conn.cursor() as cur:
            cur.execute("SET lock_timeout = '3s'")
            cur.execute("ALTER TABLE idempotency_keys DROP CONSTRAINT IF EXISTS chk_b1_idem_fail")
            cur.execute("ALTER TABLE idempotency_keys ADD CONSTRAINT chk_b1_idem_fail CHECK (status_code < 0) NOT VALID")

    payload = {
        "score1000": 900,
        "earnedPoints": 2.0,
        "maxPoints": 2.0,
        "elapsedSeconds": 250,
        "tasks": [
            {"projectId": "p1", "taskId": "t1", "objectiveId": "MO210.3.1", "earned": 1.0, "maxPoints": 1.0, "passed": True},
            {"projectId": "p1", "taskId": "t2", "objectiveId": "MO210.3.1", "earned": 1.0, "maxPoints": 1.0, "passed": True},
        ],
    }
    try:
        r_fail = client.post(
            "/api/sessions/att_idemfail_1/sync-result",
            json=payload,
            headers={**hdr, "Idempotency-Key": "idem-rollback-check"},
        )
        assert r_fail.status_code >= 500, "Idempotency write failure must not be silently swallowed!"

        att = db.fetchone("SELECT status FROM attempts WHERE id = ?", ("att_idemfail_1",))
        assert att is not None and att["status"] == "in_progress", f"Attempt committed despite idempotency failure: {att}"
        tr_cnt = db.fetchone("SELECT COUNT(*) AS n FROM task_results WHERE attempt_id = ?", ("att_idemfail_1",))
        assert int(tr_cnt["n"]) == 0
    finally:
        if db.conn is not None:
            try:
                db.conn.rollback()
            except Exception:
                pass
        with psycopg.connect(PG_URL, autocommit=True) as raw_conn:
            with raw_conn.cursor() as cur:
                cur.execute("SET lock_timeout = '3s'")
                cur.execute("ALTER TABLE idempotency_keys DROP CONSTRAINT IF EXISTS chk_b1_idem_fail")

    r_ok = client.post(
        "/api/sessions/att_idemfail_1/sync-result",
        json=payload,
        headers={**hdr, "Idempotency-Key": "idem-rollback-check"},
    )
    assert r_ok.status_code == 200 and r_ok.json()["idempotent"] is False
    att_ok = db.fetchone("SELECT status, score_1000 FROM attempts WHERE id = ?", ("att_idemfail_1",))
    assert att_ok["status"] == "submitted" and int(att_ok["score_1000"]) == 900
