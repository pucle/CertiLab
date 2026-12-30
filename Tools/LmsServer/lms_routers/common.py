"""Shared helpers, constants, and formatters for LMS v2 domain routers."""
import json
import os
import uuid
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from fastapi import HTTPException
from db import get_db

VALID_ROLES = {"admin", "teacher", "student"}
VALID_QTYPES = {"mcq_single", "mcq_multi", "true_false", "short_text", "order", "excel_task", "word_task", "powerpoint_task"}
VALID_DIFFICULTIES = {"easy", "medium", "hard"}
VALID_EXAM_MODES = {"practice", "assignment", "exam", "live"}
VALID_SCORING_POLICIES = {"highest", "latest", "average"}


def _now() -> datetime:
    return datetime.now(timezone.utc)


def _now_iso() -> str:
    return _now().isoformat()


def _parse_iso(val: str) -> datetime | None:
    if not val:
        return None
    s = val.strip()
    if s.endswith("Z"):
        s = s[:-1] + "+00:00"
    dt = datetime.fromisoformat(s)
    if dt.tzinfo is None:
        dt = dt.replace(tzinfo=timezone.utc)
    return dt


def _data_dir() -> Path:
    return Path(os.environ.get("LMS_DATA", "data"))


def _audit(actor_id: str, action: str, target_type: str, target_id: str, detail: Any = None):
    db = get_db()
    db.execute(
        "INSERT INTO audit_logs(id, actor_id, action, target_type, target_id, detail_json, created_at) VALUES(?,?,?,?,?,?,?)",
        ("log_" + uuid.uuid4().hex[:12], actor_id, action, target_type, target_id, json.dumps(detail or {}, ensure_ascii=False), _now_iso()),
    )
    db.commit()



def _require_class_access(db, class_id: str, user: dict) -> dict:
    cls = db.fetchone("SELECT * FROM classes WHERE id = ?", (class_id,))
    if not cls:
        raise HTTPException(404, "Không tìm thấy lớp")
    if user["role"] != "admin" and cls["teacher_id"] != user["id"]:
        raise HTTPException(403, "Bạn không quản lý lớp này")
    return cls



def _infer_question_kind(q_type: str) -> str:
    return "practice" if q_type in ("excel_task", "word_task", "powerpoint_task", "docx_task", "ppt_task", "pptx_task") else "quiz"


def _infer_exam_set_kind(db, question_ids: list[str], requested_kind: str = "") -> str:
    if requested_kind and requested_kind not in ("quiz", "practice", "mixed"):
        raise HTTPException(400, "contentKind phải là quiz | practice")
    if not question_ids:
        return requested_kind if requested_kind in ("quiz", "practice") else "quiz"
    placeholders = ",".join("?" for _ in question_ids)
    rows = db.fetchall(f"SELECT id, q_type FROM questions WHERE id IN ({placeholders})", tuple(question_ids))
    kinds = {_infer_question_kind(r["q_type"]) for r in rows}
    if requested_kind in ("quiz", "practice"):
        if kinds and kinds != {requested_kind}:
            label = "Quiz" if requested_kind == "quiz" else "Thực hành Excel"
            raise HTTPException(400, f"Bộ đề {label} không được chứa câu hỏi thuộc loại khác.")
        return requested_kind
    if len(kinds) == 1:
        return next(iter(kinds))
    return "mixed" if len(kinds) > 1 else "quiz"


def _format_question(r: dict) -> dict:
    q_kind = r.get("question_kind") or _infer_question_kind(r["q_type"])
    return {
        "id": r["id"],
        "ownerId": r["owner_id"],
        "title": r["title"],
        "qType": r["q_type"],
        "questionKind": q_kind,
        "topicTag": r["topic_tag"],
        "difficulty": r["difficulty"],
        "points": r["points"],
        "payload": json.loads(r["payload_json"] or "{}"),
        "graderSpec": json.loads(r["grader_spec_json"] or "{}"),
        "templateKey": r["template_key"],
        "createdAt": r["created_at"],
        "updatedAt": r["updated_at"],
    }



def _format_exam_set(db, row: dict) -> dict:
    items = db.fetchall(
        "SELECT i.*, q.title, q.q_type, q.topic_tag, q.difficulty, q.points FROM exam_set_items i JOIN questions q ON q.id = i.question_id WHERE i.exam_set_id = ? ORDER BY i.order_index ASC",
        (row["id"],),
    )
    inferred_kind = row.get("content_kind") or ""
    if not inferred_kind or inferred_kind == "quiz":
        kinds = {_infer_question_kind(it["q_type"]) for it in items}
        if kinds == {"practice"}:
            inferred_kind = "practice"
        elif len(kinds) > 1:
            inferred_kind = "mixed"
        else:
            inferred_kind = "quiz"
    return {
        "id": row["id"],
        "ownerId": row["owner_id"],
        "title": row["title"],
        "description": row["description"],
        "mode": row["mode"],
        "contentKind": inferred_kind,
        "durationMinutes": row["duration_minutes"],
        "maxAttempts": row["max_attempts"],
        "scoringPolicy": row["scoring_policy"],
        "sourceExamId": row["source_exam_id"],
        "examJsonKey": row["exam_json_key"],
        "settings": json.loads(row["settings_json"] or "{}"),
        "items": items,
        "createdAt": row["created_at"],
    }



def compute_policy_score(scores: list[int], policy: str) -> int | None:
    if not scores:
        return None
    if policy == "latest":
        return scores[-1]
    if policy == "average":
        return round(sum(scores) / len(scores))
    return max(scores)


