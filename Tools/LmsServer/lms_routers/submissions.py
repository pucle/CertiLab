"""Exam Mode Start & Submit LMS v2 endpoints."""
import csv
import hashlib
import io
import json
import os
import re
import tempfile
import unicodedata
import uuid
import zipfile
from datetime import datetime, timedelta, timezone
from pathlib import Path
from typing import Any

from fastapi import APIRouter, Depends, File, Form, HTTPException, Query, Request, UploadFile
from fastapi.responses import PlainTextResponse
from pydantic import BaseModel, Field

from auth import hash_password, issue_token, require_admin, require_teacher, require_user, verify_password
from db import get_db
from grader_bridge import regrade_submission_detailed
from storage import get_storage
from lms_routers.common import (
    VALID_DIFFICULTIES,
    VALID_EXAM_MODES,
    VALID_QTYPES,
    VALID_ROLES,
    VALID_SCORING_POLICIES,
    _audit,
    _data_dir,
    _format_exam_set,
    _format_question,
    _infer_exam_set_kind,
    _infer_question_kind,
    _now,
    _now_iso,
    _parse_iso,
    _require_class_access,
    compute_policy_score,
)

router = APIRouter()

# --------------------------------------------------------------------------- Exam Mode (Thi nghiêm túc)
class ExamStartIn(BaseModel):
    examId: str
    examTitle: str = ""
    studentId: str
    studentName: str
    className: str = ""
    durationMinutes: int = 30
    assignmentId: str | None = None


@router.post("/exams/start")
def start_exam_session(req: ExamStartIn):
    sid_code = req.studentId.strip()
    sname = req.studentName.strip()
    if not sid_code or not sname:
        raise HTTPException(400, "Bắt buộc điền Họ tên và MSSV trước khi vào thi")
    db = get_db()
    aid = (req.assignmentId or "").strip()

    # Enforce 1-attempt exam rule if student already submitted for this exam/assignment
    already = db.fetchone(
        "SELECT id, submitted_at, score_1000 FROM exam_sessions WHERE exam_id = ? AND lower(student_code) = lower(?) AND assignment_id = ? AND status = 'submitted'",
        (req.examId, sid_code, aid),
    )
    if already:
        raise HTTPException(403, f"MSSV {sid_code} đã nộp bài thi này (điểm {already['score_1000']}/1000). Chế độ Thi chỉ cho nộp 1 lần.")

    # Reuse active in-progress session if student reconnects / re-opens
    active = db.fetchone(
        "SELECT * FROM exam_sessions WHERE exam_id = ? AND lower(student_code) = lower(?) AND assignment_id = ? AND status = 'in_progress' ORDER BY created_at DESC LIMIT 1",
        (req.examId, sid_code, aid),
    )
    now = _now()
    if active:
        due = _parse_iso(active["due_at"]) or now
        if now <= due:
            return {
                "ok": True,
                "sessionId": active["id"],
                "serverNow": now.isoformat(),
                "dueAt": due.isoformat(),
                "durationSeconds": max(1, int((due - now).total_seconds())),
                "message": "Khôi phục phiên thi đang diễn ra",
            }

    dur_mins = max(1, req.durationMinutes)
    class_id = ""
    if aid:
        cfg = db.fetchone("SELECT * FROM assignment_configs WHERE assignment_id = ?", (aid,))
        if cfg:
            dur_mins = max(1, int(cfg["duration_minutes"] or dur_mins))
            class_id = cfg["class_id"] or ""
    if not class_id and req.className.strip():
        cls = db.fetchone("SELECT id FROM classes WHERE lower(code) = lower(?) OR lower(name) = lower(?)", (req.className.strip(), req.className.strip()))
        if cls:
            class_id = cls["id"]

    due = now + timedelta(minutes=dur_mins)
    session_id = "exs_" + uuid.uuid4().hex[:12]
    db.execute(
        """INSERT INTO exam_sessions(
            id, assignment_id, exam_id, exam_title, class_id, student_code, student_name, class_name,
            mode, status, started_at, due_at, created_at
        ) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?)""",
        (
            session_id,
            aid,
            req.examId,
            req.examTitle or req.examId,
            class_id,
            sid_code,
            sname,
            req.className.strip(),
            "exam",
            "in_progress",
            now.isoformat(),
            due.isoformat(),
            now.isoformat(),
        ),
    )
    db.commit()
    return {
        "ok": True,
        "sessionId": session_id,
        "serverNow": now.isoformat(),
        "dueAt": due.isoformat(),
        "durationSeconds": dur_mins * 60,
        "message": "Đã bắt đầu phiên thi theo đồng hồ server",
    }


@router.post("/exams/submit")
async def submit_exam_session(
    sessionId: str = Form(""),
    assignmentId: str = Form(""),
    examId: str = Form(...),
    examTitle: str = Form(""),
    studentId: str = Form(...),
    studentName: str = Form(...),
    className: str = Form(""),
    score1000: int = Form(0),
    earned: float = Form(0),
    maxPoints: float = Form(0),
    elapsedSeconds: float = Form(0),
    startedAt: str = Form(""),
    submittedAt: str = Form(""),
    tasksJson: str = Form("[]"),
    focusWarningsJson: str = Form("[]"),
    file: UploadFile | None = File(None),
):
    sid_code = studentId.strip()
    sname = studentName.strip()
    if not sid_code or not sname:
        raise HTTPException(400, "Thiếu Họ tên hoặc MSSV")

    db = get_db()
    now = _now()
    anomalies: list[str] = []

    try:
        tasks = json.loads(tasksJson or "[]")
    except Exception:
        tasks = []
    try:
        focus_warnings = json.loads(focusWarningsJson or "[]")
    except Exception:
        focus_warnings = []

    row = db.fetchone("SELECT * FROM exam_sessions WHERE id = ?", (sessionId.strip(),)) if sessionId.strip() else None
    if row and row["status"] == "submitted":
        raise HTTPException(409, "Bài thi này đã được nộp trước đó (chặn nộp trùng).")

    if row is None:
        dup = db.fetchone(
            "SELECT id FROM exam_sessions WHERE exam_id = ? AND lower(student_code) = lower(?) AND assignment_id = ? AND status = 'submitted'",
            (examId, sid_code, assignmentId.strip()),
        )
        if dup:
            raise HTTPException(409, f"MSSV {sid_code} đã nộp bài thi này rồi (chế độ Thi chỉ cho nộp 1 lần).")

    # Check server clock bounds & near-deadline anomaly
    server_started = _parse_iso(row["started_at"]) if row else (_parse_iso(startedAt) or now)
    due = _parse_iso(row["due_at"]) if row else None
    if due is not None:
        delta_to_due = (due - now).total_seconds()
        if delta_to_due < -20:
            anomalies.append(f"late_submission:{abs(int(delta_to_due))}s")
        elif 0 <= delta_to_due <= 10:
            anomalies.append("submitted_near_deadline")

    if len(focus_warnings) >= 2:
        anomalies.append(f"focus_lost:{len(focus_warnings)}")

    # Store optional zip submission & regrade on server if CLI is available
    sub_key = ""
    final_score = score1000
    verified = 0
    if file is not None:
        raw = await file.read()
        storage = get_storage(_data_dir())
        sub_key = f"exam_submissions/{examId}/{sid_code}_{uuid.uuid4().hex[:8]}.zip"
        storage.put_bytes(sub_key, raw, "application/zip")
        exams_dir = _data_dir() / "exams"
        if exams_dir.exists() and any(exams_dir.glob("*.json")):
            with tempfile.TemporaryDirectory() as td:
                zp = Path(td) / "sub.zip"
                zp.write_bytes(raw)
                res = regrade_submission_detailed(zp, exams_dir)
                if res.get("verified") and res.get("regraded") is not None:
                    verified = 1
                    final_score = int(res["regraded"])
                    if final_score != score1000:
                        anomalies.append(f"claimed_mismatch:client={score1000},server={final_score}")
                    if res.get("tasks"):
                        tasks = res["tasks"]

    class_id = row["class_id"] if row else ""
    if not class_id and className.strip():
        cls = db.fetchone("SELECT id FROM classes WHERE lower(code) = lower(?) OR lower(name) = lower(?)", (className.strip(), className.strip()))
        if cls:
            class_id = cls["id"]

    server_elapsed = max(0.0, (now - server_started).total_seconds()) if row else max(0.0, float(elapsedSeconds))
    final_submitted_at = now.isoformat()

    if row:
        db.execute(
            """UPDATE exam_sessions SET
                exam_title=?, class_id=?, student_name=?, class_name=?, status='submitted',
                submitted_at=?, elapsed_seconds=?, score_1000=?, earned=?, max_points=?,
                regraded_score=?, verified=?, tasks_json=?, focus_warnings_json=?, anomalies_json=?, submission_key=?
               WHERE id=?""",
            (
                examTitle or row["exam_title"] or examId,
                class_id,
                sname,
                className.strip(),
                final_submitted_at,
                round(server_elapsed, 1),
                final_score,
                earned,
                maxPoints,
                final_score if verified else None,
                verified,
                json.dumps(tasks, ensure_ascii=False),
                json.dumps(focus_warnings, ensure_ascii=False),
                json.dumps(anomalies, ensure_ascii=False),
                sub_key,
                row["id"],
            ),
        )
        sid = row["id"]
    else:
        sid = "exs_" + uuid.uuid4().hex[:12]
        db.execute(
            """INSERT INTO exam_sessions(
                id, assignment_id, exam_id, exam_title, class_id, student_code, student_name, class_name,
                mode, status, started_at, due_at, submitted_at, elapsed_seconds, score_1000, earned, max_points,
                regraded_score, verified, tasks_json, focus_warnings_json, anomalies_json, submission_key, created_at
            ) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?,?)""",
            (
                sid,
                assignmentId.strip(),
                examId,
                examTitle or examId,
                class_id,
                sid_code,
                sname,
                className.strip(),
                "exam",
                "submitted",
                server_started.isoformat(),
                (due or now).isoformat(),
                final_submitted_at,
                round(server_elapsed, 1),
                final_score,
                earned,
                maxPoints,
                final_score if verified else None,
                verified,
                json.dumps(tasks, ensure_ascii=False),
                json.dumps(focus_warnings, ensure_ascii=False),
                json.dumps(anomalies, ensure_ascii=False),
                sub_key,
                now.isoformat(),
            ),
        )
    db.commit()
    return {
        "ok": True,
        "sessionId": sid,
        "score": final_score,
        "verified": bool(verified),
        "anomalies": anomalies,
        "message": "Đã nộp kết quả thi về hệ thống LMS" + (" (đã chấm lại trên server)" if verified else ""),
    }


