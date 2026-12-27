"""Auth & Users LMS v2 endpoints."""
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

# --------------------------------------------------------------------------- Auth & Users
class LoginRequest(BaseModel):
    username: str = ""
    password: str = ""
    # Student lightweight identification (Class + StudentCode + FullName)
    studentCode: str = ""
    classCode: str = ""
    fullName: str = ""


class CreateUserRequest(BaseModel):
    username: str
    password: str
    role: str = "teacher"
    displayName: str = ""
    studentCode: str = ""



@router.post("/auth/login")
def login(req: LoginRequest):
    db = get_db()
    if req.username and req.password:
        u = db.fetchone("SELECT * FROM users WHERE username = ?", (req.username.strip(),))
        if not u or not verify_password(req.password, u["password_hash"]):
            raise HTTPException(401, "Sai tên đăng nhập hoặc mật khẩu")
        token = issue_token(
            {
                "id": u["id"],
                "username": u["username"],
                "role": u["role"],
                "displayName": u["display_name"],
                "studentCode": u["student_code"],
            }
        )
        return {
            "token": token,
            "user": {
                "id": u["id"],
                "username": u["username"],
                "role": u["role"],
                "displayName": u["display_name"],
                "studentCode": u["student_code"],
            },
        }

    # Học viên đăng nhập chỉ bằng MSSV (khớp danh sách lớp). Mã lớp là tuỳ chọn: có thì dùng để chọn đúng lớp
    # khi MSSV có mặt ở nhiều lớp; không có thì tự tìm lớp theo MSSV.
    code = req.studentCode.strip()
    ccode = req.classCode.strip()
    if not code:
        raise HTTPException(400, "Cần username/password hoặc MSSV")
    if ccode:
        cls = db.fetchone("SELECT * FROM classes WHERE lower(code) = lower(?)", (ccode,))
        if not cls:
            raise HTTPException(404, f"Không tìm thấy lớp '{ccode}'")
        roster = db.fetchone(
            "SELECT * FROM class_students WHERE class_id = ? AND lower(student_code) = lower(?)",
            (cls["id"], code),
        )
        if not roster:
            raise HTTPException(403, f"MSSV '{code}' không có trong danh sách lớp '{cls['name']}'")
    else:
        rows = db.fetchall(
            "SELECT cs.*, c.code AS c_code, c.name AS c_name FROM class_students cs JOIN classes c ON c.id = cs.class_id "
            "WHERE lower(cs.student_code) = lower(?) ORDER BY c.created_at DESC",
            (code,),
        )
        if not rows:
            raise HTTPException(403, f"MSSV '{code}' chưa có trong lớp nào. Hãy kiểm tra lại MSSV hoặc nhờ giáo viên thêm bạn vào lớp.")
        roster = rows[0]
        cls = {"id": roster["class_id"], "code": roster["c_code"], "name": roster["c_name"]}
    display = req.fullName.strip() or roster["full_name"]
    token = issue_token(
        {
            "id": f"stu_{cls['id']}_{roster['student_code']}",
            "username": roster["student_code"],
            "role": "student",
            "displayName": display,
            "studentCode": roster["student_code"],
            "classId": cls["id"],
            "classCode": cls["code"],
            "className": cls["name"],
        }
    )
    return {
        "token": token,
        "user": {
            "id": f"stu_{cls['id']}_{roster['student_code']}",
            "username": roster["student_code"],
            "role": "student",
            "displayName": display,
            "studentCode": roster["student_code"],
            "classId": cls["id"],
            "classCode": cls["code"],
            "className": cls["name"],
        },
    }


class UpdateProfileRequest(BaseModel):
    displayName: str = ""
    currentPassword: str = ""
    newPassword: str = ""


@router.get("/auth/me")
def me(user: dict = Depends(require_user)):
    return user


@router.put("/auth/me")
def update_me(req: UpdateProfileRequest, user: dict = Depends(require_user)):
    db = get_db()
    new_name = req.displayName.strip()
    if user.get("role") == "student":
        cid = user.get("classId") or ""
        scode = user.get("studentCode") or ""
        if new_name and cid and scode:
            db.execute(
                "UPDATE class_students SET full_name = ? WHERE class_id = ? AND student_code = ?",
                (new_name, cid, scode),
            )
            db.commit()
        updated_user = {**user, "displayName": new_name or user.get("displayName", "")}
        token = issue_token(updated_user)
        return {"token": token, "user": updated_user}

    row = db.fetchone("SELECT * FROM users WHERE id = ?", (user["id"],))
    if not row:
        raise HTTPException(404, "Không tìm thấy tài khoản")
    final_name = new_name or row["display_name"]
    if req.newPassword:
        if len(req.newPassword) < 4:
            raise HTTPException(400, "Mật khẩu mới tối thiểu 4 ký tự")
        if not req.currentPassword or not verify_password(req.currentPassword, row["password_hash"]):
            raise HTTPException(400, "Mật khẩu hiện tại không đúng")
        db.execute(
            "UPDATE users SET display_name = ?, password_hash = ? WHERE id = ?",
            (final_name, hash_password(req.newPassword), user["id"]),
        )
    else:
        db.execute("UPDATE users SET display_name = ? WHERE id = ?", (final_name, user["id"]))
    db.commit()
    updated_user = {
        "id": row["id"],
        "username": row["username"],
        "role": row["role"],
        "displayName": final_name,
        "studentCode": row["student_code"],
    }
    token = issue_token(updated_user)
    return {"token": token, "user": updated_user}


@router.get("/users")
def list_users(user: dict = Depends(require_admin)):
    db = get_db()
    rows = db.fetchall("SELECT id, username, role, display_name, student_code, created_at FROM users ORDER BY created_at DESC")
    return rows


@router.post("/users")
def create_user(req: CreateUserRequest, actor: dict = Depends(require_admin)):
    if req.role not in VALID_ROLES:
        raise HTTPException(400, "Vai trò không hợp lệ")
    if len(req.password) < 4:
        raise HTTPException(400, "Mật khẩu tối thiểu 4 ký tự")
    db = get_db()
    if db.fetchone("SELECT id FROM users WHERE username = ?", (req.username.strip(),)):
        raise HTTPException(409, "Tên đăng nhập đã tồn tại")
    uid = "usr_" + uuid.uuid4().hex[:12]
    db.execute(
        "INSERT INTO users(id, username, password_hash, role, display_name, student_code, avatar_json, created_at) VALUES(?,?,?,?,?,?,?,?)",
        (
            uid,
            req.username.strip(),
            hash_password(req.password),
            req.role,
            req.displayName.strip() or req.username.strip(),
            req.studentCode.strip(),
            "{}",
            _now_iso(),
        ),
    )
    db.commit()
    _audit(actor["id"], "create_user", "user", uid, {"role": req.role, "username": req.username.strip()})
    return {"id": uid, "username": req.username.strip(), "role": req.role, "displayName": req.displayName.strip() or req.username.strip()}


