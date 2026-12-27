"""Question Bank & Exam Sets LMS v2 endpoints."""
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

# --------------------------------------------------------------------------- Question Bank
class QuestionIn(BaseModel):
    title: str
    qType: str = "mcq_single"
    topicTag: str = ""
    difficulty: str = "medium"
    points: int = 100
    payload: dict[str, Any] = Field(default_factory=dict)
    graderSpec: dict[str, Any] = Field(default_factory=dict)
    templateKey: str = ""



@router.get("/questions")
def list_questions(
    qType: str = "",
    kind: str = "",
    topic: str = "",
    difficulty: str = "",
    q: str = "",
    user: dict = Depends(require_teacher),
):
    db = get_db()
    sql = "SELECT * FROM questions WHERE 1=1"
    params: list[Any] = []
    if user["role"] != "admin":
        sql += " AND owner_id = ?"
        params.append(user["id"])
    if qType:
        sql += " AND q_type = ?"
        params.append(qType)
    if kind in ("quiz", "practice"):
        if kind == "practice":
            sql += " AND q_type = 'excel_task'"
        else:
            sql += " AND q_type != 'excel_task'"
    if topic:
        sql += " AND lower(topic_tag) LIKE ?"
        params.append(f"%{topic.lower()}%")
    if difficulty:
        sql += " AND difficulty = ?"
        params.append(difficulty)
    if q:
        sql += " AND (lower(title) LIKE ? OR lower(topic_tag) LIKE ?)"
        params.extend([f"%{q.lower()}%", f"%{q.lower()}%"])
    sql += " ORDER BY updated_at DESC"
    return [_format_question(r) for r in db.fetchall(sql, params)]


@router.post("/questions")
def create_question(req: QuestionIn, user: dict = Depends(require_teacher)):
    if req.qType not in VALID_QTYPES:
        raise HTTPException(400, f"Loại câu hỏi không hợp lệ: {req.qType}")
    if req.difficulty not in VALID_DIFFICULTIES:
        raise HTTPException(400, "Độ khó phải là easy | medium | hard")
    db = get_db()
    qid = "q_" + uuid.uuid4().hex[:10]
    now = _now_iso()
    q_kind = _infer_question_kind(req.qType)
    db.execute(
        "INSERT INTO questions(id, owner_id, title, q_type, question_kind, topic_tag, difficulty, points, payload_json, grader_spec_json, template_key, created_at, updated_at) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?)",
        (
            qid,
            user["id"],
            req.title.strip(),
            req.qType,
            q_kind,
            req.topicTag.strip(),
            req.difficulty,
            req.points,
            json.dumps(req.payload, ensure_ascii=False),
            json.dumps(req.graderSpec, ensure_ascii=False),
            req.templateKey,
            now,
            now,
        ),
    )
    db.commit()
    return _format_question(db.fetchone("SELECT * FROM questions WHERE id = ?", (qid,)))


@router.put("/questions/{question_id}")
def update_question(question_id: str, req: QuestionIn, user: dict = Depends(require_teacher)):
    db = get_db()
    row = db.fetchone("SELECT * FROM questions WHERE id = ?", (question_id,))
    if not row:
        raise HTTPException(404, "Không tìm thấy câu hỏi")
    if user["role"] != "admin" and row["owner_id"] != user["id"]:
        raise HTTPException(403, "Không có quyền sửa câu hỏi này")
    if req.qType not in VALID_QTYPES:
        raise HTTPException(400, "Loại câu hỏi không hợp lệ")
    q_kind = _infer_question_kind(req.qType)
    db.execute(
        "UPDATE questions SET title=?, q_type=?, question_kind=?, topic_tag=?, difficulty=?, points=?, payload_json=?, grader_spec_json=?, template_key=?, updated_at=? WHERE id=?",
        (
            req.title.strip(),
            req.qType,
            q_kind,
            req.topicTag.strip(),
            req.difficulty,
            req.points,
            json.dumps(req.payload, ensure_ascii=False),
            json.dumps(req.graderSpec, ensure_ascii=False),
            req.templateKey,
            _now_iso(),
            question_id,
        ),
    )
    db.commit()
    return _format_question(db.fetchone("SELECT * FROM questions WHERE id = ?", (question_id,)))


@router.delete("/questions/{question_id}")
def delete_question(question_id: str, user: dict = Depends(require_teacher)):
    db = get_db()
    row = db.fetchone("SELECT * FROM questions WHERE id = ?", (question_id,))
    if not row:
        raise HTTPException(404, "Không tìm thấy câu hỏi")
    if user["role"] != "admin" and row["owner_id"] != user["id"]:
        raise HTTPException(403, "Không có quyền xóa câu hỏi này")
    db.execute("DELETE FROM exam_set_items WHERE question_id = ?", (question_id,))
    db.execute("DELETE FROM questions WHERE id = ?", (question_id,))
    db.commit()
    return {"ok": True}


class ImportExamQuestionsRequest(BaseModel):
    examJson: dict[str, Any]
    difficulty: str = "medium"
    pointsPerTask: int = 100


@router.post("/questions/import-exam-json")
def import_exam_questions(req: ImportExamQuestionsRequest, user: dict = Depends(require_teacher)):
    """Import TaskDefs from an existing ExcelPractice Exam JSON directly into Question Bank."""
    exam = req.examJson
    exam_id = str(exam.get("id") or "custom")
    projects = exam.get("projects") or []
    db = get_db()
    created: list[dict] = []
    now = _now_iso()
    for proj in projects:
        pid = str(proj.get("id") or "p1")
        for idx, task in enumerate(proj.get("tasks") or []):
            tid = str(task.get("id") or f"{pid}t{idx+1}")
            vi_text = ((task.get("i18n") or {}).get("vi") or {}).get("text") or ""
            title = (vi_text or str(task.get("text") or tid)).strip()
            topic = str(task.get("objective") or exam.get("title") or exam_id)
            checks = task.get("checks") or []
            target_sheet = ""
            for ch in checks:
                if isinstance(ch, dict) and ch.get("sheet"):
                    target_sheet = str(ch["sheet"])
                    break
            qid = "q_" + uuid.uuid4().hex[:10]
            payload = {
                "prompt": title,
                "promptEn": task.get("text", ""),
                "solution": task.get("solution", ""),
                "hints": task.get("hints") or [],
                "examId": exam_id,
                "projectId": pid,
                "projectTitle": str(proj.get("title") or ""),
                "projectOverview": str(proj.get("overview") or ""),
                "taskId": tid,
                "sheet": target_sheet,
            }
            if proj.get("workbook"):
                payload["workbookSpec"] = proj["workbook"]
            if isinstance(proj.get("files"), list) and proj["files"]:
                payload["projectFiles"] = proj["files"]
            if isinstance(proj.get("i18n"), dict) and proj["i18n"]:
                payload["projectI18n"] = proj["i18n"]
            db.execute(
                "INSERT INTO questions(id, owner_id, title, q_type, question_kind, topic_tag, difficulty, points, payload_json, grader_spec_json, template_key, created_at, updated_at) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?)",
                (
                    qid,
                    user["id"],
                    title[:180],
                    "excel_task",
                    "practice",
                    topic,
                    req.difficulty if req.difficulty in VALID_DIFFICULTIES else "medium",
                    req.pointsPerTask,
                    json.dumps(payload, ensure_ascii=False),
                    json.dumps(task, ensure_ascii=False),
                    "",
                    now,
                    now,
                ),
            )
            created.append({"id": qid, "taskId": tid, "title": title[:120]})
    db.commit()
    return {"ok": True, "imported": len(created), "questions": created}


# --------------------------------------------------------------------------- Exam Sets & Publishing
class ExamSetIn(BaseModel):
    title: str
    description: str = ""
    mode: str = "assignment"
    contentKind: str = ""
    durationMinutes: int = 30
    maxAttempts: int = 1
    scoringPolicy: str = "highest"
    sourceExamId: str = ""
    questionIds: list[str] = Field(default_factory=list)
    settings: dict[str, Any] = Field(default_factory=dict)



@router.get("/exam-sets")
def list_exam_sets(kind: str = "", user: dict = Depends(require_teacher)):
    db = get_db()
    rows = (
        db.fetchall("SELECT * FROM exam_sets ORDER BY created_at DESC")
        if user["role"] == "admin"
        else db.fetchall("SELECT * FROM exam_sets WHERE owner_id = ? ORDER BY created_at DESC", (user["id"],))
    )
    formatted = [_format_exam_set(db, r) for r in rows]
    if kind in ("quiz", "practice"):
        return [es for es in formatted if es["contentKind"] == kind]
    return formatted


@router.post("/exam-sets")
def create_exam_set(req: ExamSetIn, user: dict = Depends(require_teacher)):
    if req.mode not in VALID_EXAM_MODES:
        raise HTTPException(400, "Chế độ đề không hợp lệ")
    if req.scoringPolicy not in VALID_SCORING_POLICIES:
        raise HTTPException(400, "Chính sách tính điểm phải là highest | latest | average")
    db = get_db()
    content_kind = _infer_exam_set_kind(db, req.questionIds, req.contentKind)
    esid = "es_" + uuid.uuid4().hex[:10]
    db.execute(
        "INSERT INTO exam_sets(id, owner_id, title, description, mode, content_kind, duration_minutes, max_attempts, scoring_policy, source_exam_id, exam_json_key, settings_json, created_at) VALUES(?,?,?,?,?,?,?,?,?,?,?,?,?)",
        (
            esid,
            user["id"],
            req.title.strip(),
            req.description.strip(),
            req.mode,
            content_kind,
            max(1, req.durationMinutes),
            max(0, req.maxAttempts),
            req.scoringPolicy,
            req.sourceExamId.strip(),
            "",
            json.dumps(req.settings, ensure_ascii=False),
            _now_iso(),
        ),
    )
    for i, qid in enumerate(req.questionIds):
        db.execute(
            "INSERT INTO exam_set_items(id, exam_set_id, question_id, order_index, points_override) VALUES(?,?,?,?,?)",
            ("esi_" + uuid.uuid4().hex[:10], esid, qid, i, None),
        )
    db.commit()
    return _format_exam_set(db, db.fetchone("SELECT * FROM exam_sets WHERE id = ?", (esid,)))


@router.put("/exam-sets/{exam_set_id}")
def update_exam_set(exam_set_id: str, req: ExamSetIn, user: dict = Depends(require_teacher)):
    if req.mode not in VALID_EXAM_MODES:
        raise HTTPException(400, "Chế độ đề không hợp lệ")
    if req.scoringPolicy not in VALID_SCORING_POLICIES:
        raise HTTPException(400, "Chính sách tính điểm phải là highest | latest | average")
    db = get_db()
    row = db.fetchone("SELECT * FROM exam_sets WHERE id = ?", (exam_set_id,))
    if not row:
        raise HTTPException(404, "Không tìm thấy bộ đề")
    if user["role"] != "admin" and row["owner_id"] != user["id"]:
        raise HTTPException(403, "Không có quyền sửa bộ đề này")
    db.execute(
        """UPDATE exam_sets SET title=?, description=?, mode=?, duration_minutes=?, max_attempts=?,
           scoring_policy=?, source_exam_id=?, settings_json=? WHERE id=?""",
        (
            req.title.strip(),
            req.description.strip(),
            req.mode,
            max(1, req.durationMinutes),
            max(0, req.maxAttempts),
            req.scoringPolicy,
            req.sourceExamId.strip(),
            json.dumps(req.settings, ensure_ascii=False),
            exam_set_id,
        ),
    )
    db.execute("DELETE FROM exam_set_items WHERE exam_set_id = ?", (exam_set_id,))
    for i, qid in enumerate(req.questionIds):
        db.execute(
            "INSERT INTO exam_set_items(id, exam_set_id, question_id, order_index, points_override) VALUES(?,?,?,?,?)",
            ("esi_" + uuid.uuid4().hex[:10], exam_set_id, qid, i, None),
        )
    db.commit()
    return _format_exam_set(db, db.fetchone("SELECT * FROM exam_sets WHERE id = ?", (exam_set_id,)))



class BulkDeleteIn(BaseModel):
    ids: list[str] = Field(default_factory=list)


@router.post("/questions/bulk-delete")
def bulk_delete_questions(req: BulkDeleteIn, user: dict = Depends(require_teacher)):
    if not req.ids:
        return {"ok": True, "deleted": 0}
    db = get_db()
    deleted = 0
    for qid in req.ids:
        row = db.fetchone("SELECT id, owner_id FROM questions WHERE id = ?", (qid,))
        if not row:
            continue
        if user["role"] != "admin" and row["owner_id"] != user["id"]:
            continue
        db.execute("DELETE FROM exam_set_items WHERE question_id = ?", (qid,))
        db.execute("DELETE FROM questions WHERE id = ?", (qid,))
        deleted += 1
    db.commit()
    return {"ok": True, "deleted": deleted}


@router.post("/exam-sets/bulk-delete")
def bulk_delete_exam_sets(req: BulkDeleteIn, user: dict = Depends(require_teacher)):
    if not req.ids:
        return {"ok": True, "deleted": 0}
    db = get_db()
    deleted = 0
    for esid in req.ids:
        row = db.fetchone("SELECT id, owner_id FROM exam_sets WHERE id = ?", (esid,))
        if not row:
            continue
        if user["role"] != "admin" and row["owner_id"] != user["id"]:
            continue
        db.execute("DELETE FROM exam_set_items WHERE exam_set_id = ?", (esid,))
        db.execute("DELETE FROM exam_sets WHERE id = ?", (esid,))
        deleted += 1
    db.commit()
    return {"ok": True, "deleted": deleted}


@router.post("/exam-sets/import-package")
async def import_exam_package(
    file: UploadFile = File(...),
    examSetTitle: str = Form(""),
    mode: str = Form("assignment"),
    durationMinutes: int = Form(30),
    user: dict = Depends(require_teacher),
):
    """Nhập trực tiếp file đề ExcelPractice (.json) hoặc gói đề (.zip) giống Add-in để tạo thành Bộ đề."""
    raw_bytes = await file.read()
    fname = (file.filename or "").lower()
    json_text = ""
    if fname.endswith(".zip"):
        try:
            with zipfile.ZipFile(io.BytesIO(raw_bytes)) as zf:
                json_names = [n for n in zf.namelist() if n.lower().endswith(".json") and not n.lower().endswith(".answer.json")]
                if not json_names:
                    raise HTTPException(400, "Không tìm thấy file đề .json hợp lệ bên trong gói .zip")
                json_text = zf.read(json_names[0]).decode("utf-8-sig", errors="replace")
        except HTTPException:
            raise
        except Exception as ex:
            raise HTTPException(400, f"Không đọc được file .zip: {ex}")
    else:
        json_text = raw_bytes.decode("utf-8-sig", errors="replace")

    try:
        data = json.loads(json_text)
    except Exception as ex:
        raise HTTPException(400, f"File đề JSON không hợp lệ: {ex}")

    suggested_title, parsed = _parse_json_questions(data, default_points=100)
    db = get_db()
    now = _now_iso()
    created_ids: list[str] = []
    for q in parsed:
        qid = "q_" + uuid.uuid4().hex[:10]
        db.execute(
            "INSERT INTO questions(id, owner_id, title, q_type, topic_tag, difficulty, points, payload_json, grader_spec_json, template_key, created_at, updated_at) VALUES(?,?,?,?,?,?,?,?,?,?,?,?)",
            (
                qid,
                user["id"],
                q["title"],
                q["qType"],
                q["topicTag"],
                q["difficulty"],
                q["points"],
                json.dumps(q["payload"], ensure_ascii=False),
                json.dumps(q.get("graderSpec") or {}, ensure_ascii=False),
                "",
                now,
                now,
            ),
        )
        created_ids.append(qid)

    es_mode = mode if mode in VALID_EXAM_MODES else "assignment"
    es_dur = max(1, int(data.get("durationMinutes") or durationMinutes or 30))
    es_title = examSetTitle.strip() or suggested_title or Path(file.filename or "exam").stem
    esid = "es_" + uuid.uuid4().hex[:10]
    db.execute(
        "INSERT INTO exam_sets(id, owner_id, title, description, mode, duration_minutes, max_attempts, scoring_policy, source_exam_id, exam_json_key, settings_json, created_at) VALUES(?,?,?,?,?,?,?,?,?,?,?,?)",
        (esid, user["id"], es_title, "", es_mode, es_dur, 1, "highest", str(data.get("id") or ""), "", "{}", now),
    )
    for i, qid in enumerate(created_ids):
        db.execute(
            "INSERT INTO exam_set_items(id, exam_set_id, question_id, order_index, points_override) VALUES(?,?,?,?,?)",
            ("esi_" + uuid.uuid4().hex[:10], esid, qid, i, None),
        )
    db.commit()
    return {
        "ok": True,
        "imported": len(created_ids),
        "examSet": _format_exam_set(db, db.fetchone("SELECT * FROM exam_sets WHERE id = ?", (esid,))),
    }


@router.delete("/exam-sets/{exam_set_id}")
def delete_exam_set(exam_set_id: str, user: dict = Depends(require_teacher)):
    db = get_db()
    row = db.fetchone("SELECT * FROM exam_sets WHERE id = ?", (exam_set_id,))
    if not row:
        raise HTTPException(404, "Không tìm thấy bộ đề")
    if user["role"] != "admin" and row["owner_id"] != user["id"]:
        raise HTTPException(403, "Không có quyền xóa bộ đề này")
    db.execute("DELETE FROM exam_set_items WHERE exam_set_id = ?", (exam_set_id,))
    db.execute("DELETE FROM exam_sets WHERE id = ?", (exam_set_id,))
    db.commit()
    return {"ok": True}


