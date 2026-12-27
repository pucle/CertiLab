"""Class Assignments LMS v2 endpoints."""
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

class ClassAssignmentIn(BaseModel):
    examSetId: str
    dueAt: str = ""



class ConfigureAssignmentRequest(BaseModel):
    assignmentId: str
    classId: str = ""
    scoringPolicy: str = "highest"
    examMode: str = "assignment"
    durationMinutes: int = 30


@router.post("/assignments/configure")
def configure_assignment(req: ConfigureAssignmentRequest, user: dict = Depends(require_teacher)):
    if req.scoringPolicy not in VALID_SCORING_POLICIES:
        raise HTTPException(400, "scoringPolicy không hợp lệ")
    if req.examMode not in ("assignment", "exam"):
        raise HTTPException(400, "examMode phải là assignment | exam")
    db = get_db()
    if req.classId:
        _require_class_access(db, req.classId, user)
    existing = db.fetchone("SELECT * FROM assignment_configs WHERE assignment_id = ?", (req.assignmentId,))
    if existing:
        if user["role"] != "admin" and existing["owner_id"] != user["id"]:
            raise HTTPException(403, "Không có quyền sửa cấu hình bài này")
        db.execute(
            "UPDATE assignment_configs SET class_id=?, scoring_policy=?, exam_mode=?, duration_minutes=? WHERE assignment_id=?",
            (req.classId, req.scoringPolicy, req.examMode, max(1, req.durationMinutes), req.assignmentId),
        )
    else:
        db.execute(
            "INSERT INTO assignment_configs(assignment_id, owner_id, class_id, scoring_policy, exam_mode, duration_minutes, settings_json) VALUES(?,?,?,?,?,?,?)",
            (req.assignmentId, user["id"], req.classId, req.scoringPolicy, req.examMode, max(1, req.durationMinutes), "{}"),
        )
    db.commit()
    return {"ok": True}


@router.get("/classes/{class_id}/assignments")
def list_class_assignments(class_id: str, user: dict = Depends(require_teacher)):
    db = get_db()
    _require_class_access(db, class_id, user)
    rows = db.fetchall(
        """SELECT a.id, a.title, a.description, a.due_at, a.max_attempts, a.created, c.duration_minutes, c.scoring_policy, c.settings_json
           FROM assignments a JOIN assignment_configs c ON c.assignment_id = a.id
           WHERE c.class_id = ? ORDER BY a.created DESC""",
        (class_id,),
    )
    for row in rows:
        try:
            row["examSetId"] = json.loads(row.get("settings_json") or "{}").get("examSetId", "")
        except (TypeError, json.JSONDecodeError):
            row["examSetId"] = ""
        row.pop("settings_json", None)
    return rows


@router.delete("/classes/{class_id}/assignments/{assignment_id}")
def revoke_class_assignment(class_id: str, assignment_id: str, user: dict = Depends(require_teacher)):
    """Thu hồi một bài đã giao khỏi lớp (học viên không còn thấy bài này; dữ liệu điểm đã nộp vẫn được giữ)."""
    db = get_db()
    _require_class_access(db, class_id, user)
    cfg = db.fetchone(
        "SELECT * FROM assignment_configs WHERE assignment_id = ? AND class_id = ?",
        (assignment_id, class_id),
    )
    if not cfg:
        raise HTTPException(404, "Không tìm thấy bài giao này trong lớp")
    if user["role"] != "admin" and cfg["owner_id"] != user["id"]:
        raise HTTPException(403, "Chỉ giáo viên giao bài hoặc quản trị viên mới được thu hồi")
    db.execute("DELETE FROM assignment_configs WHERE assignment_id = ? AND class_id = ?", (assignment_id, class_id))
    db.execute("DELETE FROM assignments WHERE id = ?", (assignment_id,))
    db.commit()
    try:
        storage = get_storage(_data_dir())
        if hasattr(storage, "delete"):
            storage.delete(f"packages/{assignment_id}.mospractice")
            storage.delete(f"packages/{assignment_id}.expractice")
    except Exception:
        pass
    return {"ok": True, "revoked": assignment_id}


@router.post("/classes/{class_id}/assignments")
def create_class_assignment(class_id: str, req: ClassAssignmentIn, request: Request, user: dict = Depends(require_teacher)):
    """Package an existing Excel-practice exam set for Add-in and assign it to one class."""
    db = get_db()
    _require_class_access(db, class_id, user)
    exam_set = db.fetchone("SELECT * FROM exam_sets WHERE id = ?", (req.examSetId,))
    if not exam_set:
        raise HTTPException(404, "Không tìm thấy bộ đề")
    if user["role"] != "admin" and exam_set["owner_id"] != user["id"]:
        raise HTTPException(403, "Không có quyền giao bộ đề này")
    title = exam_set["title"]
    duration_minutes = max(1, min(600, int(exam_set["duration_minutes"] or 30)))
    max_attempts = max(0, min(100, int(exam_set["max_attempts"] or 0)))
    question_ids = [r["question_id"] for r in db.fetchall(
        "SELECT question_id FROM exam_set_items WHERE exam_set_id = ? ORDER BY order_index ASC", (req.examSetId,)
    )]
    if not question_ids:
        raise HTTPException(400, "Bộ đề chưa có câu hỏi")
    if _infer_exam_set_kind(db, question_ids) != "practice":
        raise HTTPException(400, "Chỉ có thể giao bộ đề thực hành Excel qua Add-in")
    if len(question_ids) > 100:
        raise HTTPException(400, "Một bài giao tối đa 100 câu thực hành")
    placeholders = ",".join("?" for _ in question_ids)
    rows = db.fetchall(f"SELECT * FROM questions WHERE id IN ({placeholders})", tuple(question_ids))
    by_id = {r["id"]: r for r in rows}
    if len(by_id) != len(question_ids):
        raise HTTPException(400, "Một số câu hỏi đã bị xóa hoặc không còn truy cập được")

    projects: dict[str, dict[str, Any]] = {}
    for question_id in question_ids:
        row = by_id[question_id]
        if row["q_type"] != "excel_task":
            raise HTTPException(400, "Add-in chỉ nhận câu hỏi thực hành Excel, không nhận câu trắc nghiệm LMS")
        payload = json.loads(row["payload_json"] or "{}")
        workbook = payload.get("workbookSpec")
        if not isinstance(workbook, dict) or not workbook.get("sheets"):
            raise HTTPException(400, f'Câu “{row["title"]}” chưa có workbook mẫu. Mở câu hỏi và thêm workbookSpec trước khi giao.')
        source_project_id = str(payload.get("projectId") or row["id"])
        project_key = f"{payload.get('examId', '')}:{source_project_id}"
        if project_key not in projects:
            proj_obj: dict[str, Any] = {
                "id": f"p{len(projects) + 1}",
                "title": str(payload.get("projectTitle") or row["topic_tag"] or title),
                "overview": str(payload.get("projectOverview") or ""),
                "workbook": workbook,
                "tasks": [],
            }
            if isinstance(payload.get("projectFiles"), list) and payload["projectFiles"]:
                proj_obj["files"] = payload["projectFiles"]
            if isinstance(payload.get("projectI18n"), dict) and payload["projectI18n"]:
                proj_obj["i18n"] = payload["projectI18n"]
            projects[project_key] = proj_obj
        project = projects[project_key]
        if project["workbook"] != workbook:
            raise HTTPException(400, "Các câu thuộc cùng project có workbook mẫu không đồng nhất")
        task = json.loads(row["grader_spec_json"] or "{}")
        if not isinstance(task, dict):
            task = {}
        task = {k: task[k] for k in ("id", "text", "solution", "objective", "hints", "i18n", "checks") if k in task}
        task["id"] = str(task.get("id") or payload.get("taskId") or row["id"])
        task["text"] = str(task.get("text") or payload.get("prompt") or row["title"])
        task.setdefault("checks", [])
        if not task["checks"]:
            raise HTTPException(400, f'Câu “{row["title"]}” chưa có tiêu chí chấm (checks).')
        project["tasks"].append(task)

    assignment_id = "asg_" + uuid.uuid4().hex[:12]
    exam = {
        "id": assignment_id,
        "title": title,
        "durationMinutes": duration_minutes,
        "projects": list(projects.values()),
    }
    exam_bytes = json.dumps(exam, ensure_ascii=False, indent=2).encode("utf-8")
    due_at = req.dueAt.strip()
    server_url = (os.environ.get("PUBLIC_API_URL") or str(request.base_url)).rstrip("/")
    manifest = {
        "schema": 1,
        "examId": assignment_id,
        "title": title,
        "version": 1,
        "createdAt": _now_iso(),
        "files": [{"name": "exam.json", "sha256": hashlib.sha256(exam_bytes).hexdigest()}],
        "lms": {
            "serverUrl": server_url,
            "assignmentId": assignment_id,
            "submitUrl": "/api/submissions",
            "token": "",
            "title": title,
            "dueAt": due_at,
            "version": 1,
            "maxAttempts": max_attempts,
        },
        "keyId": "",
        "signature": "",
    }
    package_bytes = io.BytesIO()
    with zipfile.ZipFile(package_bytes, "w", compression=zipfile.ZIP_DEFLATED) as archive:
        archive.writestr("exam.json", exam_bytes)
        archive.writestr("manifest.json", json.dumps(manifest, ensure_ascii=False, indent=2).encode("utf-8"))
    get_storage(_data_dir()).put_bytes(f"packages/{assignment_id}.mospractice", package_bytes.getvalue(), "application/octet-stream")

    now = _now_iso()
    db.execute(
        """INSERT INTO assignments(id,title,description,due_at,version,exam_id,signed,max_attempts,created)
           VALUES(?,?,?,?,?,?,?,?,?)""",
        (assignment_id, title, "", due_at, 1, assignment_id, 0, max_attempts, now),
    )
    db.execute(
        """INSERT INTO assignment_configs(assignment_id,owner_id,class_id,scoring_policy,exam_mode,duration_minutes,settings_json)
           VALUES(?,?,?,?,?,?,?)""",
        (assignment_id, user["id"], class_id, exam_set["scoring_policy"] or "highest", "assignment", duration_minutes, json.dumps({"examSetId": req.examSetId})),
    )
    db.commit()

    exams_dir = _data_dir() / "exams"
    exams_dir.mkdir(parents=True, exist_ok=True)
    (exams_dir / f"{assignment_id}.json").write_bytes(exam_bytes)
    return {"id": assignment_id, "examSetId": req.examSetId, "title": title, "dueAt": due_at, "maxAttempts": max_attempts}


