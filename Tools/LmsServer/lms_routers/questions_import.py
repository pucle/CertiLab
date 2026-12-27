"""Bulk Question Import (CSV / JSON) LMS v2 endpoints."""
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

def _norm_quiz_header(h: str) -> str:
    return re.sub(r"[^a-z0-9\u00c0-\u1ef9]+", " ", (h or "").strip().lower()).strip()


def _parse_correct_tokens(raw_correct: str, options: list[str]) -> list[int]:
    if not raw_correct:
        return [0] if options else []
    tokens = [t.strip() for t in re.split(r"[,;|]+", str(raw_correct)) if t.strip()]
    out: list[int] = []
    has_zero = any(t == "0" for t in tokens)
    for t in tokens:
        up = t.upper()
        if up in ("A", "B", "C", "D", "E", "F"):
            idx = ord(up) - ord("A")
            if 0 <= idx < len(options) and idx not in out:
                out.append(idx)
            continue
        if t.isdigit():
            n = int(t)
            idx = n if has_zero else (n - 1 if n >= 1 else 0)
            if 0 <= idx < len(options) and idx not in out:
                out.append(idx)
            continue
        for i, opt in enumerate(options):
            if opt.strip().lower() == t.lower() and i not in out:
                out.append(i)
                break
    return out or ([0] if options else [])


def _parse_csv_questions(csv_text: str, default_points: int = 1000) -> list[dict[str, Any]]:
    clean = csv_text.lstrip("\ufeff").strip()
    if not clean:
        raise HTTPException(400, "Nội dung CSV trống")
    sample = clean[:2048]
    try:
        dialect = csv.Sniffer().sniff(sample, delimiters=",;\t")
    except Exception:
        dialect = csv.excel
    reader = csv.DictReader(io.StringIO(clean), dialect=dialect)
    if not reader.fieldnames:
        raise HTTPException(400, "Không đọc được tiêu đề cột CSV")

    parsed: list[dict[str, Any]] = []
    for row in reader:
        norm = {_norm_quiz_header(k): (v or "").strip() for k, v in row.items() if k is not None}
        prompt = (
            norm.get("question")
            or norm.get("question text")
            or norm.get("prompt")
            or norm.get("title")
            or norm.get("câu hỏi")
            or norm.get("nội dung")
            or ""
        )
        if not prompt:
            continue

        opts: list[str] = []
        for keys in (
            ("answer 1", "option 1", "a", "đáp án 1", "lựa chọn 1"),
            ("answer 2", "option 2", "b", "đáp án 2", "lựa chọn 2"),
            ("answer 3", "option 3", "c", "đáp án 3", "lựa chọn 3"),
            ("answer 4", "option 4", "d", "đáp án 4", "lựa chọn 4"),
            ("answer 5", "option 5", "e"),
            ("answer 6", "option 6", "f"),
        ):
            val = next((norm[k] for k in keys if norm.get(k)), "")
            if val:
                opts.append(val)
        if not opts and norm.get("options"):
            opts = [x.strip() for x in re.split(r"[|;]", norm["options"]) if x.strip()]

        raw_type = (norm.get("type") or norm.get("qtype") or norm.get("loại") or "").lower()
        raw_correct = (
            norm.get("correct answer s")
            or norm.get("correct answer")
            or norm.get("correct answers")
            or norm.get("correct")
            or norm.get("answer")
            or norm.get("đáp án đúng")
            or norm.get("đáp án")
            or ""
        )
        topic = norm.get("topic") or norm.get("topictag") or norm.get("chủ đề") or "MO-210"
        diff = (norm.get("difficulty") or norm.get("độ khó") or "medium").lower()
        if diff not in VALID_DIFFICULTIES:
            diff = "medium"

        pts_raw = norm.get("points") or norm.get("điểm") or ""
        points = int(pts_raw) if pts_raw.isdigit() else default_points
        time_raw = norm.get("time limit sec") or norm.get("time limit") or norm.get("time") or norm.get("thời gian") or ""
        time_sec = int(time_raw) if time_raw.isdigit() else 0

        if raw_type in ("short_text", "text", "điền từ") or (not opts and raw_correct):
            q_type = "short_text"
            accepted = [x.strip() for x in re.split(r"[|;]+", raw_correct) if x.strip()]
            payload: dict[str, Any] = {"prompt": prompt, "acceptedAnswers": accepted}
        elif raw_type in ("order", "sắp xếp"):
            q_type = "order"
            payload = {"prompt": prompt, "items": opts, "correctOrder": opts}
        else:
            correct_indices = _parse_correct_tokens(raw_correct, opts)
            if raw_type in ("true_false", "tf", "đúng sai") or (
                len(opts) == 2 and {o.lower() for o in opts} <= {"true", "false", "đúng", "sai"}
            ):
                q_type = "true_false"
            elif raw_type in ("mcq_multi", "multi", "nhiều đáp án") or len(correct_indices) > 1:
                q_type = "mcq_multi"
            else:
                q_type = "mcq_single"
            payload = {"prompt": prompt, "options": opts, "correctIndices": correct_indices}

        if time_sec > 0:
            payload["timeLimitSec"] = max(5, min(180, time_sec))

        parsed.append(
            {
                "title": prompt[:180],
                "qType": q_type,
                "topicTag": topic,
                "difficulty": diff,
                "points": max(1, points),
                "payload": payload,
                "graderSpec": {},
            }
        )
    if not parsed:
        raise HTTPException(400, "Không tìm thấy dòng câu hỏi hợp lệ nào trong file CSV")
    return parsed


def _parse_json_questions(data: Any, default_points: int = 1000) -> tuple[str, list[dict[str, Any]]]:
    suggested_title = ""
    if isinstance(data, dict) and isinstance(data.get("projects"), list):
        # ExcelPractice Exam JSON format
        suggested_title = str(data.get("title") or data.get("id") or "")
        exam_id = str(data.get("id") or "custom")
        out: list[dict[str, Any]] = []
        for proj in data.get("projects") or []:
            pid = str(proj.get("id") or "p1")
            for idx, task in enumerate(proj.get("tasks") or []):
                tid = str(task.get("id") or f"{pid}t{idx+1}")
                vi_text = ((task.get("i18n") or {}).get("vi") or {}).get("text") or ""
                title = (vi_text or str(task.get("text") or tid)).strip()
                topic = str(task.get("objective") or data.get("title") or exam_id)
                checks = task.get("checks") or []
                target_sheet = next((str(ch["sheet"]) for ch in checks if isinstance(ch, dict) and ch.get("sheet")), "")
                payload: dict[str, Any] = {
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
                out.append(
                    {
                        "title": title[:180],
                        "qType": "excel_task",
                        "topicTag": topic,
                        "difficulty": "medium",
                        "points": 100,
                        "payload": payload,
                        "graderSpec": task,
                    }
                )
        return suggested_title, out

    if isinstance(data, dict):
        suggested_title = str(data.get("title") or "")
        raw_list = data.get("questions") or data.get("items") or []
    elif isinstance(data, list):
        raw_list = data
    else:
        raise HTTPException(400, "Định dạng JSON không hợp lệ (cần mảng câu hỏi hoặc object có 'questions' / 'projects')")

    out_q: list[dict[str, Any]] = []
    for item in raw_list:
        if not isinstance(item, dict):
            continue
        p_obj = item.get("payload") if isinstance(item.get("payload"), dict) else {}
        prompt = str(item.get("prompt") or item.get("question") or item.get("title") or p_obj.get("prompt") or "").strip()
        if not prompt:
            continue
        q_type = str(item.get("qType") or item.get("type") or "mcq_single").strip()
        if q_type not in VALID_QTYPES:
            q_type = "mcq_single"
        opts = list(p_obj.get("options") or item.get("options") or item.get("answers") or [])
        if p_obj:
            payload = dict(p_obj)
            payload.setdefault("prompt", prompt)
        elif q_type == "short_text":
            acc = item.get("acceptedAnswers") or item.get("correct") or []
            if isinstance(acc, str):
                acc = [x.strip() for x in acc.split("|") if x.strip()]
            payload = {"prompt": prompt, "acceptedAnswers": acc}
        elif q_type == "order":
            items = list(item.get("items") or opts)
            payload = {"prompt": prompt, "items": items, "correctOrder": list(item.get("correctOrder") or items)}
        else:
            raw_corr = item.get("correctIndices") if "correctIndices" in item else item.get("correct", [0])
            if isinstance(raw_corr, list):
                corr = [int(x) for x in raw_corr]
            elif isinstance(raw_corr, int):
                corr = [raw_corr]
            else:
                corr = _parse_correct_tokens(str(raw_corr), opts)
            if q_type == "true_false" and not opts:
                opts = ["Đúng", "Sai"]
            payload = {"prompt": prompt, "options": opts, "correctIndices": corr}
        if item.get("timeLimitSec"):
            payload["timeLimitSec"] = int(item["timeLimitSec"])

        diff = str(item.get("difficulty") or "medium").lower()
        if diff not in VALID_DIFFICULTIES:
            diff = "medium"
        out_q.append(
            {
                "title": str(item.get("title") or prompt)[:180],
                "qType": q_type,
                "topicTag": str(item.get("topicTag") or item.get("topic") or "MO-210"),
                "difficulty": diff,
                "points": int(item.get("points") or default_points),
                "payload": payload,
                "graderSpec": item.get("graderSpec") or {},
            }
        )
    if not out_q:
        raise HTTPException(400, "Không tìm thấy câu hỏi hợp lệ nào trong JSON")
    return suggested_title, out_q


class BulkImportRequest(BaseModel):
    content: str
    format: str = "auto"  # auto | csv | json
    createExamSet: bool = False
    examSetTitle: str = ""
    mode: str = "live"
    durationMinutes: int = 20
    maxAttempts: int = 1
    scoringPolicy: str = "highest"
    defaultPoints: int = 1000


@router.post("/questions/import-bulk")
def import_bulk_questions(req: BulkImportRequest, user: dict = Depends(require_teacher)):
    raw = (req.content or "").lstrip("\ufeff").strip()
    if not raw:
        raise HTTPException(400, "Nội dung import trống")
    fmt = req.format.lower().strip()
    if fmt == "auto":
        fmt = "json" if raw.startswith("{") or raw.startswith("[") else "csv"

    suggested_title = ""
    if fmt == "json":
        try:
            data = json.loads(raw)
        except Exception as ex:
            raise HTTPException(400, f"JSON không hợp lệ: {ex}")
        suggested_title, parsed = _parse_json_questions(data, default_points=req.defaultPoints)
    else:
        parsed = _parse_csv_questions(raw, default_points=req.defaultPoints)

    db = get_db()
    now = _now_iso()
    created_ids: list[str] = []
    created_rows: list[dict[str, Any]] = []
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
        created_rows.append({"id": qid, "title": q["title"], "qType": q["qType"]})

    exam_set = None
    if req.createExamSet:
        mode = req.mode if req.mode in VALID_EXAM_MODES else "live"
        policy = req.scoringPolicy if req.scoringPolicy in VALID_SCORING_POLICIES else "highest"
        esid = "es_" + uuid.uuid4().hex[:10]
        es_title = req.examSetTitle.strip() or suggested_title or f"Bộ đề nhập ({len(created_ids)} câu)"
        db.execute(
            "INSERT INTO exam_sets(id, owner_id, title, description, mode, duration_minutes, max_attempts, scoring_policy, source_exam_id, exam_json_key, settings_json, created_at) VALUES(?,?,?,?,?,?,?,?,?,?,?,?)",
            (esid, user["id"], es_title, "", mode, max(1, req.durationMinutes), max(0, req.maxAttempts), policy, "", "", "{}", now),
        )
        for i, qid in enumerate(created_ids):
            db.execute(
                "INSERT INTO exam_set_items(id, exam_set_id, question_id, order_index, points_override) VALUES(?,?,?,?,?)",
                ("esi_" + uuid.uuid4().hex[:10], esid, qid, i, None),
            )
        db.commit()
        exam_set = _format_exam_set(db, db.fetchone("SELECT * FROM exam_sets WHERE id = ?", (esid,)))
    else:
        db.commit()

    return {"ok": True, "imported": len(created_ids), "questions": created_rows, "examSet": exam_set}


