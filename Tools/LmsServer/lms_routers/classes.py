"""Classes & CSV Roster LMS v2 endpoints."""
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

# --------------------------------------------------------------------------- Classes & CSV Roster
class CreateClassRequest(BaseModel):
    code: str
    name: str


class AddStudentRequest(BaseModel):
    studentCode: str
    fullName: str
    email: str = ""



@router.get("/classes")
def list_classes(user: dict = Depends(require_teacher)):
    db = get_db()
    if user["role"] == "admin":
        rows = db.fetchall(
            "SELECT c.*, (SELECT COUNT(*) FROM class_students s WHERE s.class_id = c.id) AS student_count FROM classes c ORDER BY c.created_at DESC"
        )
    else:
        rows = db.fetchall(
            "SELECT c.*, (SELECT COUNT(*) FROM class_students s WHERE s.class_id = c.id) AS student_count FROM classes c WHERE c.teacher_id = ? ORDER BY c.created_at DESC",
            (user["id"],),
        )
    return rows


@router.post("/classes")
def create_class(req: CreateClassRequest, user: dict = Depends(require_teacher)):
    code = req.code.strip()
    name = req.name.strip()
    if not code or not name:
        raise HTTPException(400, "Thiếu mã lớp hoặc tên lớp")
    db = get_db()
    if db.fetchone("SELECT id FROM classes WHERE lower(code) = lower(?)", (code,)):
        raise HTTPException(409, f"Mã lớp '{code}' đã tồn tại")
    cid = "cls_" + uuid.uuid4().hex[:10]
    db.execute(
        "INSERT INTO classes(id, code, name, teacher_id, created_at) VALUES(?,?,?,?,?)",
        (cid, code, name, user["id"], _now_iso()),
    )
    db.commit()
    return {"id": cid, "code": code, "name": name, "teacher_id": user["id"], "student_count": 0}


@router.delete("/classes/{class_id}")
def delete_class(class_id: str, user: dict = Depends(require_teacher)):
    db = get_db()
    _require_class_access(db, class_id, user)
    db.execute("DELETE FROM class_students WHERE class_id = ?", (class_id,))
    db.execute("DELETE FROM classes WHERE id = ?", (class_id,))
    db.commit()
    return {"ok": True}


@router.get("/classes/{class_id}/students")
def list_class_students(class_id: str, user: dict = Depends(require_teacher)):
    db = get_db()
    _require_class_access(db, class_id, user)
    return db.fetchall("SELECT * FROM class_students WHERE class_id = ? ORDER BY student_code ASC", (class_id,))


@router.post("/classes/{class_id}/students")
def add_class_student(class_id: str, req: AddStudentRequest, user: dict = Depends(require_teacher)):
    db = get_db()
    _require_class_access(db, class_id, user)
    code = req.studentCode.strip()
    name = req.fullName.strip()
    if not code or not name:
        raise HTTPException(400, "Thiếu MSSV hoặc Họ tên")
    sid = "cs_" + uuid.uuid4().hex[:10]
    existing = db.fetchone("SELECT id FROM class_students WHERE class_id = ? AND lower(student_code) = lower(?)", (class_id, code))
    if existing:
        db.execute("UPDATE class_students SET full_name = ?, email = ? WHERE id = ?", (name, req.email.strip(), existing["id"]))
        db.commit()
        return {"id": existing["id"], "student_code": code, "full_name": name, "email": req.email.strip(), "updated": True}
    db.execute(
        "INSERT INTO class_students(id, class_id, student_code, full_name, email, created_at) VALUES(?,?,?,?,?,?)",
        (sid, class_id, code, name, req.email.strip(), _now_iso()),
    )
    db.commit()
    return {"id": sid, "student_code": code, "full_name": name, "email": req.email.strip()}


@router.delete("/classes/{class_id}/students/{student_row_id}")
def delete_class_student(class_id: str, student_row_id: str, user: dict = Depends(require_teacher)):
    db = get_db()
    _require_class_access(db, class_id, user)
    db.execute("DELETE FROM class_students WHERE id = ? AND class_id = ?", (student_row_id, class_id))
    db.commit()
    return {"ok": True}


def _norm_header(h: str) -> str:
    s = h.strip().lower().lstrip("\ufeff").replace("đ", "d")
    s = "".join(ch for ch in unicodedata.normalize("NFD", s) if unicodedata.category(ch) != "Mn")
    return re.sub(r"[\s_\-]+", "", s)


@router.post("/classes/{class_id}/import-csv")
async def import_class_csv(
    class_id: str,
    file: UploadFile | None = File(None),
    csvText: str = Form(""),
    user: dict = Depends(require_teacher),
):
    db = get_db()
    _require_class_access(db, class_id, user)
    raw = ""
    if file is not None:
        raw = (await file.read()).decode("utf-8-sig", errors="replace")
    elif csvText:
        raw = csvText.lstrip("\ufeff")
    else:
        raise HTTPException(400, "Thiếu file CSV hoặc csvText")

    reader = csv.DictReader(io.StringIO(raw))
    if not reader.fieldnames:
        raise HTTPException(400, "File CSV trống hoặc thiếu tiêu đề cột")
    hmap = {_norm_header(f): f for f in reader.fieldnames if f}

    def pick(row: dict, aliases: list[str]) -> str:
        for a in aliases:
            orig = hmap.get(a)
            if orig and row.get(orig) is not None:
                return str(row[orig]).strip()
        return ""

    inserted = 0
    updated = 0
    skipped = 0
    now = _now_iso()
    for row in reader:
        name = pick(row, ["fullname", "hoten", "hovaten", "name", "ten", "studentname"])
        code = pick(row, ["studentcode", "studentid", "mssv", "masinhvien", "mahocvien", "id", "ma"])
        email = pick(row, ["email", "mail"])
        if not name or not code:
            skipped += 1
            continue
        existing = db.fetchone("SELECT id FROM class_students WHERE class_id = ? AND lower(student_code) = lower(?)", (class_id, code))
        if existing:
            db.execute("UPDATE class_students SET full_name = ?, email = ? WHERE id = ?", (name, email, existing["id"]))
            updated += 1
        else:
            db.execute(
                "INSERT INTO class_students(id, class_id, student_code, full_name, email, created_at) VALUES(?,?,?,?,?,?)",
                ("cs_" + uuid.uuid4().hex[:10], class_id, code, name, email, now),
            )
            inserted += 1
    db.commit()
    return {"ok": True, "inserted": inserted, "updated": updated, "skipped": skipped}


