"""Reports, CSV Export & Student Portal Overview LMS v2 endpoints."""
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

# --------------------------------------------------------------------------- Reports & Export
def _teacher_class_ids(db, user: dict) -> list[str]:
    if user["role"] == "admin":
        return []
    return [r["id"] for r in db.fetchall("SELECT id FROM classes WHERE teacher_id = ?", (user["id"],))]


def _query_exam_reports(db, user: dict, class_name: str = "", exam_id: str = "", student_id: str = "", anomaly_only: bool = False):
    sql = "SELECT * FROM exam_sessions WHERE status = 'submitted'"
    params: list[Any] = []
    if user["role"] != "admin":
        cids = _teacher_class_ids(db, user)
        if not cids:
            sql += " AND 1=0"
        else:
            ph = ",".join("?" for _ in cids)
            sql += f" AND class_id IN ({ph})"
            params.extend(cids)
    if class_name:
        sql += " AND lower(class_name) LIKE ?"
        params.append(f"%{class_name.lower()}%")
    if exam_id:
        sql += " AND lower(exam_id) LIKE ?"
        params.append(f"%{exam_id.lower()}%")
    if student_id:
        sql += " AND (lower(student_code) LIKE ? OR lower(student_name) LIKE ?)"
        params.extend([f"%{student_id.lower()}%", f"%{student_id.lower()}%"])
    sql += " ORDER BY submitted_at DESC"
    rows = db.fetchall(sql, params)
    out = []
    for r in rows:
        anomalies = json.loads(r["anomalies_json"] or "[]")
        focus = json.loads(r["focus_warnings_json"] or "[]")
        if anomaly_only and not anomalies:
            continue
        out.append(
            {
                "id": r["id"],
                "assignmentId": r["assignment_id"],
                "examId": r["exam_id"],
                "examTitle": r["exam_title"],
                "classId": r["class_id"],
                "className": r["class_name"],
                "studentCode": r["student_code"],
                "studentName": r["student_name"],
                "score1000": r["score_1000"],
                "earned": r["earned"],
                "maxPoints": r["max_points"],
                "verified": bool(r["verified"]),
                "elapsedSeconds": r["elapsed_seconds"],
                "startedAt": r["started_at"],
                "submittedAt": r["submitted_at"],
                "focusWarningsCount": len(focus),
                "anomalies": anomalies,
                "tasksCount": len(json.loads(r["tasks_json"] or "[]")),
            }
        )
    return out


@router.get("/reports/exams")
def get_exam_reports(
    className: str = "",
    examId: str = "",
    student: str = "",
    anomalyOnly: bool = False,
    user: dict = Depends(require_teacher),
):
    db = get_db()
    return _query_exam_reports(db, user, className, examId, student, anomalyOnly)


@router.get("/reports/assignments")
def get_assignment_report_list(user: dict = Depends(require_teacher)):
    db = get_db()
    sql = """SELECT a.id, a.title, a.due_at, a.max_attempts, a.created, c.class_id, c.settings_json,
                    cl.code AS class_code, cl.name AS class_name
             FROM assignments a
             JOIN assignment_configs c ON c.assignment_id = a.id
             JOIN classes cl ON cl.id = c.class_id
             ORDER BY a.created DESC"""
    rows = db.fetchall(sql)
    teacher_ids = _teacher_class_ids(db, user) if user["role"] != "admin" else None
    out = []
    for row in rows:
        if teacher_ids is not None and row["class_id"] not in teacher_ids:
            continue
        subs = db.fetchall("SELECT student_id FROM submissions WHERE assignment_id = ?", (row["id"],))
        out.append({
            "id": row["id"], "title": row["title"], "dueAt": row["due_at"],
            "maxAttempts": row["max_attempts"], "createdAt": row["created"],
            "classId": row["class_id"], "classCode": row["class_code"], "className": row["class_name"],
            "studentCount": db.fetchone("SELECT COUNT(*) AS n FROM class_students WHERE class_id = ?", (row["class_id"],))["n"],
            "submittedCount": len({str(s["student_id"]).lower() for s in subs}),
        })
    return out


@router.get("/reports/assignments/{assignment_id}")
def get_assignment_report(assignment_id: str, user: dict = Depends(require_teacher)):
    db = get_db()
    assignment = db.fetchone(
        """SELECT a.id, a.title, a.description, a.due_at, a.max_attempts, a.created,
                  c.class_id, c.duration_minutes, c.scoring_policy, cl.code AS class_code, cl.name AS class_name
           FROM assignments a JOIN assignment_configs c ON c.assignment_id = a.id
           JOIN classes cl ON cl.id = c.class_id WHERE a.id = ?""",
        (assignment_id,),
    )
    if not assignment:
        raise HTTPException(404, "Không tìm thấy bài giao cho lớp")
    _require_class_access(db, assignment["class_id"], user)
    roster = db.fetchall(
        "SELECT student_code, full_name, email FROM class_students WHERE class_id = ? ORDER BY lower(full_name), lower(student_code)",
        (assignment["class_id"],),
    )
    subs = db.fetchall(
        """SELECT student_id, score, verified, attempt, created, note
           FROM submissions WHERE assignment_id = ? ORDER BY created ASC""",
        (assignment_id,),
    )
    by_student: dict[str, list[dict[str, Any]]] = {}
    for sub in subs:
        by_student.setdefault(str(sub["student_id"]).strip().lower(), []).append(sub)
    policy = assignment["scoring_policy"] or "highest"
    students = []
    for person in roster:
        attempts = by_student.get(str(person["student_code"]).strip().lower(), [])
        scores = [int(s["score"] or 0) for s in attempts]
        final_score = compute_policy_score(scores, policy)
        last = attempts[-1] if attempts else None
        students.append({
            "studentCode": person["student_code"], "studentName": person["full_name"], "email": person["email"],
            "attempts": len(attempts), "score": final_score, "latestScore": scores[-1] if scores else None,
            "bestScore": max(scores) if scores else None, "submittedAt": last["created"] if last else "",
            "verified": bool(last["verified"]) if last else False, "note": last["note"] if last else "",
        })
    return {
        "assignment": {
            "id": assignment["id"], "title": assignment["title"], "dueAt": assignment["due_at"],
            "maxAttempts": assignment["max_attempts"], "durationMinutes": assignment["duration_minutes"],
            "scoringPolicy": policy, "classId": assignment["class_id"],
            "classCode": assignment["class_code"], "className": assignment["class_name"],
        },
        "students": students,
    }


@router.get("/reports/exams.csv")
def export_exam_reports_csv(
    className: str = "",
    examId: str = "",
    student: str = "",
    anomalyOnly: bool = False,
    user: dict = Depends(require_teacher),
):
    db = get_db()
    rows = _query_exam_reports(db, user, className, examId, student, anomalyOnly)
    buf = io.StringIO()
    w = csv.writer(buf)
    w.writerow(["StudentCode", "StudentName", "ClassName", "ExamId", "ExamTitle", "Score1000", "VerifiedOnServer", "ElapsedSeconds", "SubmittedAt", "FocusWarnings", "Anomalies"])
    for r in rows:
        w.writerow([
            r["studentCode"],
            r["studentName"],
            r["className"],
            r["examId"],
            r["examTitle"],
            r["score1000"],
            "yes" if r["verified"] else "no",
            r["elapsedSeconds"],
            r["submittedAt"],
            r["focusWarningsCount"],
            "; ".join(r["anomalies"]),
        ])
    return PlainTextResponse("\ufeff" + buf.getvalue(), media_type="text/csv; charset=utf-8")


@router.get("/reports/exams/{session_id}")
def get_exam_report_detail(session_id: str, user: dict = Depends(require_teacher)):
    db = get_db()
    r = db.fetchone("SELECT * FROM exam_sessions WHERE id = ?", (session_id,))
    if not r:
        raise HTTPException(404, "Không tìm thấy bài thi")
    if user["role"] != "admin" and r["class_id"] not in _teacher_class_ids(db, user):
        raise HTTPException(403, "Không có quyền xem bài thi này")
    return {
        "id": r["id"],
        "examId": r["exam_id"],
        "examTitle": r["exam_title"],
        "className": r["class_name"],
        "studentCode": r["student_code"],
        "studentName": r["student_name"],
        "score1000": r["score_1000"],
        "earned": r["earned"],
        "maxPoints": r["max_points"],
        "verified": bool(r["verified"]),
        "elapsedSeconds": r["elapsed_seconds"],
        "startedAt": r["started_at"],
        "dueAt": r["due_at"],
        "submittedAt": r["submitted_at"],
        "tasks": json.loads(r["tasks_json"] or "[]"),
        "focusWarnings": json.loads(r["focus_warnings_json"] or "[]"),
        "anomalies": json.loads(r["anomalies_json"] or "[]"),
    }


@router.get("/reports/questions-stats")
def question_stats(examId: str = "", user: dict = Depends(require_teacher)):
    db = get_db()
    sql = "SELECT tasks_json, class_id FROM exam_sessions WHERE status = 'submitted'"
    params: list[Any] = []
    if examId:
        sql += " AND exam_id = ?"
        params.append(examId)
    if user["role"] != "admin":
        cids = _teacher_class_ids(db, user)
        if not cids:
            return []
        sql += f" AND class_id IN ({','.join('?' for _ in cids)})"
        params.extend(cids)
    agg: dict[str, dict[str, Any]] = {}
    for row in db.fetchall(sql, params):
        for t in json.loads(row["tasks_json"] or "[]"):
            tid = str(t.get("task") or t.get("id") or "")
            if not tid:
                continue
            st = agg.setdefault(tid, {"taskId": tid, "attempts": 0, "correct": 0, "totalSeconds": 0.0})
            st["attempts"] += 1
            if t.get("correct"):
                st["correct"] += 1
            st["totalSeconds"] += float(t.get("seconds") or 0.0)
    return [
        {
            "taskId": v["taskId"],
            "attempts": v["attempts"],
            "correctRate": round(100.0 * v["correct"] / v["attempts"], 1) if v["attempts"] else 0.0,
            "avgSeconds": round(v["totalSeconds"] / v["attempts"], 1) if v["attempts"] else 0.0,
        }
        for v in sorted(agg.values(), key=lambda x: x["correctRate"])
    ]


# --------------------------------------------------------------------------- Student Portal

@router.get("/student/overview")
def student_overview(
    studentCode: str = Query(""),
    classCode: str = Query(""),
    user: dict = Depends(require_user),
):
    db = get_db()
    if user.get("role") in ("admin", "teacher"):
        code = studentCode.strip() or str(user.get("studentCode") or user.get("username") or "").strip()
    else:
        code = str(user.get("studentCode") or user.get("username") or "").strip()
    my = db.fetchall(
        "SELECT cs.class_id, c.code, c.name FROM class_students cs JOIN classes c ON c.id = cs.class_id WHERE lower(cs.student_code) = lower(?)",
        (code,),
    )
    my_ids = {r["class_id"] for r in my}
    cls = None
    if classCode.strip():
        cls = db.fetchone("SELECT * FROM classes WHERE lower(code) = lower(?)", (classCode.strip(),))
    elif my:
        cls = {"id": my[0]["class_id"], "code": my[0]["code"], "name": my[0]["name"]}
    assignments = db.fetchall("SELECT * FROM assignments ORDER BY created DESC")
    items = []
    for a in assignments:
        cfg = db.fetchone("SELECT * FROM assignment_configs WHERE assignment_id = ?", (a["id"],))
        if cfg and cfg["class_id"] and cfg["class_id"] not in my_ids:
            continue
        subs = db.fetchall(
            "SELECT score, created FROM submissions WHERE assignment_id = ? AND lower(student_id) = lower(?) ORDER BY created ASC",
            (a["id"], code),
        )
        policy = cfg["scoring_policy"] if cfg else "highest"
        items.append(
            {
                "id": a["id"],
                "title": a["title"],
                "description": a["description"],
                "dueAt": a["due_at"],
                "maxAttempts": a["max_attempts"],
                "scoringPolicy": policy,
                "examMode": cfg["exam_mode"] if cfg else "assignment",
                "myAttempts": len(subs),
                "myScore": compute_policy_score([int(s["score"]) for s in subs], policy),
            }
        )
    exams = db.fetchall(
        "SELECT id, exam_id, exam_title, score_1000, elapsed_seconds, submitted_at, verified FROM exam_sessions WHERE lower(student_code) = lower(?) AND status = 'submitted' ORDER BY submitted_at DESC",
        (code,),
    )
    return {"class": cls, "assignments": items, "examHistory": exams}
