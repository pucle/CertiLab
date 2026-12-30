"""Stage 3 tests for all 6 Live Quiz PIN modes + safety hardening."""
from __future__ import annotations

import asyncio
import sys
import tempfile
from pathlib import Path

import pytest
from fastapi import HTTPException

SERVER_DIR = Path(__file__).resolve().parent.parent
if str(SERVER_DIR) not in sys.path:
    sys.path.insert(0, str(SERVER_DIR))

import db as db_mod  # noqa: E402
import live_engine as le  # noqa: E402


SAMPLE_QUESTIONS = [
    {
        "id": "q1",
        "title": "Hàm tính tổng?",
        "qType": "mcq_single",
        "points": 1000,
        "payload": {"prompt": "Hàm tính tổng?", "options": ["SUM", "AVG", "MIN", "MAX"], "correctIndices": [0]},
    },
    {
        "id": "q2",
        "title": "Hàm tính trung bình?",
        "qType": "mcq_single",
        "points": 1000,
        "payload": {"prompt": "Hàm tính trung bình?", "options": ["SUM", "AVERAGE", "COUNT", "MAX"], "correctIndices": [1]},
    },
    {
        "id": "q3",
        "title": "Excel là phần mềm bảng tính?",
        "qType": "true_false",
        "points": 1000,
        "payload": {"prompt": "Excel là phần mềm bảng tính?", "options": ["Đúng", "Sai"], "correctIndices": [0]},
    },
]


@pytest.fixture()
def temp_db(monkeypatch):
    with tempfile.TemporaryDirectory() as td:
        root = Path(td)
        monkeypatch.setenv("LMS_DATA", str(root))
        monkeypatch.setenv("DATABASE_URL", "")
        monkeypatch.setenv("DATABASE_POOLED_URL", "")
        monkeypatch.setenv("STORAGE_BACKEND", "local")
        monkeypatch.setenv("JWT_SECRET", "live-pin-test-secret-0123456789abcdef")
        db_mod.reset_db_cache()
        import server as srv
        import importlib
        importlib.reload(srv)
        conn = db_mod.get_db(root)
        monkeypatch.setattr(le, "_db", lambda: conn)
        yield conn
        db_mod.reset_db_cache()


def _host_user(uid: str = "host_1"):
    return {"id": uid, "role": "teacher", "displayName": "Host"}


@pytest.mark.parametrize("mode", ["classic", "self_paced", "team_pk", "pvp_1v1", "race", "survival"])
def test_all_six_modes_host_and_three_players_with_anti_cheat_and_reconnect(temp_db, mode: str):
    room = le.create_room(
        host_user=_host_user(),
        title=f"Test {mode}",
        mode=mode,
        raw_settings={"questionTimeSec": 30, "countdownSec": 0, "introSec": 0, "teamCount": 2, "eliminatePerRound": 1},
        inline_questions=SAMPLE_QUESTIONS,
        room_type="live_quiz",
    )
    rid = room["roomId"]
    pin = room["pin"]

    p1 = le.join_room_by_pin(pin=pin, nickname="An", student_code="SV01", client_key="ip1")
    p2 = le.join_room_by_pin(pin=pin, nickname="Binh", student_code="SV02", client_key="ip2")
    p3 = le.join_room_by_pin(pin=pin, nickname="Chi", student_code="SV03", client_key="ip3")
    assert len({p1["playerId"], p2["playerId"], p3["playerId"]}) == 3

    async def run_flow():
        st = await le.start_or_advance_question(rid, "host_1")
        assert st["status"] == "question"

        # Anti-cheat: client question view must NOT leak correctIndices
        p1_state = le.build_room_state(rid, player_id=p1["playerId"])
        assert p1_state["question"] is not None
        assert "correctIndices" not in (p1_state["question"].get("payload") or {})

        # All 3 players submit answers
        await le.submit_player_answer(rid, p1["playerId"], 0, {"index": 0})
        await le.submit_player_answer(rid, p2["playerId"], 0, {"index": 1})
        await le.submit_player_answer(rid, p3["playerId"], 0, {"index": 0})

        # Simulate reconnect with same nickname + student_code preserving score
        rejoin = le.join_room_by_pin(pin=pin, nickname="An", student_code="SV01", client_key="ip1b")
        assert rejoin["playerId"] == p1["playerId"]
        if mode in ("self_paced", "race"):
            assert rejoin["player"]["score"] > 0

        if mode == "pvp_1v1":
            st_after = await le.advance_pvp_round(rid, "host_1")
            assert st_after["status"] in ("question", "reveal", "finished")
        elif mode == "survival":
            st_end = await le.lock_current_question(rid, q_index=0)
            assert st_end["status"] == "reveal"
        final = await le.finish_room(rid, "host_1")
        assert final["status"] == "finished"
        assert len(final["leaderboard"]) == 3

    asyncio.run(run_flow())


def test_nickname_filter_and_kick_player(temp_db):
    with pytest.raises(HTTPException) as exc:
        le.filter_nickname("   ")
    assert exc.value.status_code == 400
    with pytest.raises(HTTPException) as exc:
        le.filter_nickname("A" * 40)
    assert exc.value.status_code == 400
    with pytest.raises(HTTPException) as exc:
        le.filter_nickname("dm test")
    assert exc.value.status_code == 400
    assert le.filter_nickname("  Minh\x00Anh  ") == "MinhAnh"

    room = le.create_room(host_user=_host_user(), title="Kick Test", mode="classic", inline_questions=SAMPLE_QUESTIONS)
    p = le.join_room_by_pin(pin=room["pin"], nickname="GuestOne", client_key="ip_k")

    async def do_kick():
        st = await le.kick_player(room["roomId"], "host_1", p["playerId"])
        assert st["playerCount"] == 0

    asyncio.run(do_kick())
    with pytest.raises(HTTPException) as exc:
        le.join_room_by_pin(pin=room["pin"], nickname="GuestOne", client_key="ip_k")
    assert exc.value.status_code == 403


def test_max_active_rooms_and_shuffle_preserves_correct_answers(temp_db, monkeypatch):
    monkeypatch.setattr(le, "MAX_ACTIVE_ROOMS_PER_USER", 2)
    r1 = le.create_room(
        host_user=_host_user("host_cap"),
        title="R1",
        mode="classic",
        raw_settings={"shuffleQuestions": True, "shuffleOptions": True},
        inline_questions=SAMPLE_QUESTIONS,
    )
    le.create_room(host_user=_host_user("host_cap"), title="R2", mode="classic", inline_questions=SAMPLE_QUESTIONS)
    with pytest.raises(HTTPException) as exc:
        le.create_room(host_user=_host_user("host_cap"), title="R3", mode="classic", inline_questions=SAMPLE_QUESTIONS)
    assert exc.value.status_code == 429

    # Check shuffled questions preserved exact correct answer text mapping
    row = temp_db.fetchone("SELECT questions_json FROM rooms WHERE id = ?", (r1["roomId"],))
    import json
    qs = json.loads(row["questions_json"])
    expected_map = {
        "q1": "SUM",
        "q2": "AVERAGE",
        "q3": "Đúng",
    }
    for q in qs:
        p = q["payload"]
        idx = p["correctIndices"][0]
        assert p["options"][idx] == expected_map[q["id"]]


def test_pin_rate_limiter_blocks_brute_force():
    lim = le.PinRateLimiter(max_failures=3, window_sec=60)
    for _ in range(3):
        lim.record_failure("attacker_ip")
    with pytest.raises(HTTPException) as exc:
        lim.check("attacker_ip")
    assert exc.value.status_code == 429
    lim.reset("attacker_ip")
    lim.check("attacker_ip")
