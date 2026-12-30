"""Phase 9: Authoring Studio API
- Versioned multi-app MOS exams (create, edit, revision history, fork, export/import)
- "Ghi lời giải" (Before/After OOXML diff auto-suggesting checks + anyOf wrapper)
- Auto-compose exam from Question/Sample Bank (by subject, objectives, count, shuffle)
- Deterministic Seed-based anti-cheat exam variants
- Flexible Assignment Windows (modes, open/close dates, max attempts, score visibility, review toggle)
- Item Analysis (difficulty index, blank/skip rate, avg active seconds, check failure diagnostics)
"""
from __future__ import annotations

import hashlib
import json
import random
import tempfile
import uuid
import zipfile
import xml.etree.ElementTree as ET
from datetime import datetime, timezone
from pathlib import Path
from typing import Any

from fastapi import APIRouter, Depends, File, Form, HTTPException, Query, UploadFile
from pydantic import BaseModel

from auth import require_user

router = APIRouter(prefix="/api/authoring", tags=["authoring-phase9"])


def _db():
    import server
    return server._v2_db


def _uid(user: dict[str, Any]) -> str:
    return str(user.get("id") or user.get("sub") or "")


def _now_iso() -> str:
    return datetime.now(timezone.utc).isoformat()


def _require_author(user=Depends(require_user)):
    # Teachers, admins, and self-learners creating personal practice exams are all allowed;
    # class assignment windows remain teacher/admin only.
    return user


def _require_staff(user=Depends(require_user)):
    if user.get("role") not in ("admin", "teacher"):
        raise HTTPException(403, "Chỉ giáo viên hoặc quản trị viên mới có quyền thực hiện thao tác này.")
    return user


# ---------------------------------------------------------------------------
# 1. Versioned Exams, Revisions & Forking
# ---------------------------------------------------------------------------
class SaveExamReq(BaseModel):
    id: str | None = None
    app: str = "excel"
    office_version: str = "M365"
    title: str
    passing_score: int = 700
    duration_minutes: int = 50
    is_public: bool = False
    summary: str = "Cập nhật đề"
    exam: dict[str, Any]
    audit_token: str = ""
    starter_sha256: str = ""
    project_audits: list[dict[str, str]] = []


def _project_audit_hash(app_norm: str, proj: dict[str, Any]) -> str:
    """Canonical SHA-256 digest of a single project's grading structure."""
    canonical = {
        "app": app_norm,
        "id": proj.get("id") or "",
        "template": proj.get("template") or "",
        "tasks": [
            {"id": t.get("id") or "", "checks": t.get("checks") or []}
            for t in (proj.get("tasks") or [])
        ],
    }
    raw = json.dumps(canonical, sort_keys=True, ensure_ascii=False, separators=(",", ":"))
    return hashlib.sha256(raw.encode("utf-8")).hexdigest()


def _exam_audit_hash(exam_obj: dict[str, Any]) -> str:
    """Canonical SHA-256 digest of practical exam grading structure (app, projects, tasks, checks)."""
    canonical = {
        "app": str(exam_obj.get("app") or "").strip().lower(),
        "projects": [
            {
                "id": p.get("id") or "",
                "template": p.get("template") or "",
                "tasks": [
                    {
                        "id": t.get("id") or "",
                        "checks": t.get("checks") or [],
                    }
                    for t in (p.get("tasks") or [])
                ],
            }
            for p in (exam_obj.get("projects") or [])
        ],
    }
    raw = json.dumps(canonical, sort_keys=True, ensure_ascii=False, separators=(",", ":"))
    return hashlib.sha256(raw.encode("utf-8")).hexdigest()


@router.get("/exams")
def list_authoring_exams(app: str = Query("all"), user=Depends(_require_author)):
    db = _db()
    uid = _uid(user)
    is_staff = user.get("role") in ("admin", "teacher")
    sql = "SELECT id, owner_id, app, office_version, title, version, parent_exam_id, passing_score, duration_minutes, is_public, updated_at FROM authoring_exams WHERE (owner_id=? OR is_public=1)"
    params: list[Any] = [uid]
    if is_staff and user.get("role") == "admin":
        sql = "SELECT id, owner_id, app, office_version, title, version, parent_exam_id, passing_score, duration_minutes, is_public, updated_at FROM authoring_exams WHERE 1=1"
        params = []
    if app and app.lower() != "all":
        sql += " AND LOWER(app)=?"
        params.append(app.lower())
    sql += " ORDER BY updated_at DESC LIMIT 100"
    return {"items": db.fetchall(sql, tuple(params))}


@router.post("/exams")
def save_authoring_exam(req: SaveExamReq, user=Depends(_require_author)):
    db = _db()
    uid = _uid(user)
    now = _now_iso()
    app_norm = (req.app or "excel").strip().lower()
    if app_norm not in ("excel", "word", "powerpoint"):
        raise HTTPException(400, "Môn không hợp lệ.")
    exam_id = (req.id or "").strip() or f"ex_{app_norm}_{uuid.uuid4().hex[:8]}"
    existing = db.fetchone("SELECT * FROM authoring_exams WHERE id=?", (exam_id,))
    exam_payload = dict(req.exam or {})
    exam_payload.setdefault("id", exam_id)
    exam_payload["app"] = app_norm
    exam_payload["title"] = req.title.strip()
    exam_payload["durationMinutes"] = req.duration_minutes
    exam_payload["passingScore"] = req.passing_score

    # Server-enforced publish gate: public practical exams must pass strict validation AND matching audit_token (bound to examHash + starterSha256)
    has_practical_tasks = any(
        bool(p.get("tasks")) for p in (exam_payload.get("projects") or [])
    )
    if req.is_public and has_practical_tasks:
        val_errs = [
            e for e in _ao().validate_practice_exam_strict(exam_payload)
            if e.get("severity") != "warning"
        ]
        if val_errs:
            raise HTTPException(
                400,
                f"Đề chưa hợp lệ ({len(val_errs)} lỗi), không thể xuất bản công khai: {val_errs[0].get('reasonVi')}",
            )
        from auth import decode_token
        practical_projects = [p for p in (exam_payload.get("projects") or []) if p.get("tasks")]
        if len(practical_projects) > 1:
            if not req.project_audits:
                raise HTTPException(
                    400,
                    f"Đề có {len(practical_projects)} project: bắt buộc kiểm định riêng từng project (thiếu project_audits).",
                )
            audit_map = {str(a.get("projectId") or ""): a for a in req.project_audits}
            audited_meta: dict[str, dict[str, str]] = {}
            for proj in practical_projects:
                pid = str(proj.get("id") or "")
                entry = audit_map.get(pid)
                if not entry or not entry.get("auditToken") or not entry.get("starterSha256"):
                    raise HTTPException(
                        400,
                        f"Project '{proj.get('title') or pid}' chưa được kiểm định cặp file hoặc thiếu SHA-256 file gốc.",
                    )
                try:
                    claims = decode_token(str(entry["auditToken"]))
                except Exception:
                    raise HTTPException(400, f"Chứng nhận kiểm định của project '{pid}' không hợp lệ hoặc đã hết hạn.")
                exp_p_hash = _project_audit_hash(app_norm, proj)
                tok_sha = str(claims.get("starterSha256") or "").strip().lower()
                sub_sha = str(entry.get("starterSha256") or "").strip().lower()
                if (
                    claims.get("typ") != "exam_audit"
                    or not claims.get("ok")
                    or claims.get("uid") != uid
                    or str(claims.get("projectId") or "") != pid
                    or str(claims.get("projectHash") or "") != exp_p_hash
                    or not tok_sha
                    or sub_sha != tok_sha
                ):
                    raise HTTPException(
                        400,
                        f"Project '{proj.get('title') or pid}' đã thay đổi nội dung hoặc file gốc sau lần kiểm định. Vui lòng kiểm định lại.",
                    )
                audited_meta[pid] = {"starterSha256": tok_sha, "projectHash": exp_p_hash}
            exam_payload["auditedProjects"] = audited_meta
        else:
            if not req.audit_token:
                raise HTTPException(
                    400,
                    "Không thể xuất bản công khai: đề thực hành bắt buộc phải kiểm định cặp file gốc (0 điểm) / đáp án (đủ điểm) trước khi xuất bản.",
                )
            try:
                claims = decode_token(req.audit_token)
            except Exception:
                raise HTTPException(400, "Chứng nhận kiểm định cặp file không hợp lệ hoặc đã hết hạn. Vui lòng kiểm định lại.")
            expected_hash = _exam_audit_hash(exam_payload)
            tok_starter_sha = str(claims.get("starterSha256") or "").strip().lower()
            if (
                claims.get("typ") != "exam_audit"
                or not claims.get("ok")
                or claims.get("uid") != uid
                or claims.get("examHash") != expected_hash
                or not tok_starter_sha
            ):
                raise HTTPException(
                    400,
                    "Nội dung đề đã thay đổi sau lần kiểm định gần nhất. Vui lòng chạy lại kiểm định cặp file trước khi xuất bản.",
                )
            submitted_starter_sha = (req.starter_sha256 or "").strip().lower()
            if not submitted_starter_sha:
                raise HTTPException(
                    400,
                    "Thiếu mã băm SHA-256 của file gốc khi xuất bản đề thực hành. Vui lòng kiểm định lại cặp file trước khi xuất bản.",
                )
            if submitted_starter_sha != tok_starter_sha:
                raise HTTPException(
                    400,
                    "File gốc đã thay đổi (lệch mã băm SHA-256) sau lần kiểm định gần nhất. Vui lòng chạy lại kiểm định cặp file.",
                )
            for proj in practical_projects:
                p_sha = str(proj.get("templateSha256") or "").strip().lower()
                if p_sha and p_sha != tok_starter_sha:
                    raise HTTPException(
                        400,
                        f"File gốc của project '{proj.get('title') or proj.get('id')}' không khớp SHA-256 đã kiểm định. Vui lòng kiểm định lại.",
                    )
            exam_payload["auditedStarterSha256"] = tok_starter_sha
            if practical_projects:
                p0 = practical_projects[0]
                p0_id = str(p0.get("id") or "p1")
                exam_payload["auditedProjects"] = {
                    p0_id: {"starterSha256": tok_starter_sha, "projectHash": _project_audit_hash(app_norm, p0)}
                }

    exam_json_str = json.dumps(exam_payload, ensure_ascii=False)

    if existing:
        if existing["owner_id"] != uid and user.get("role") != "admin":
            raise HTTPException(403, "Bạn không có quyền sửa đề này (hãy dùng Nhân bản / Fork).")
        new_ver = int(existing["version"]) + 1
        db.execute(
            """UPDATE authoring_exams
               SET app=?, office_version=?, title=?, version=?, passing_score=?, duration_minutes=?, is_public=?, exam_json=?, updated_at=?
               WHERE id=?""",
            (app_norm, req.office_version, req.title.strip(), new_ver, req.passing_score, req.duration_minutes, 1 if req.is_public else 0, exam_json_str, now, exam_id),
        )
    else:
        new_ver = 1
        db.execute(
            """INSERT INTO authoring_exams
               (id, owner_id, app, office_version, title, version, parent_exam_id, passing_score, duration_minutes, is_public, exam_json, created_at, updated_at)
               VALUES (?, ?, ?, ?, ?, 1, '', ?, ?, ?, ?, ?, ?)""",
            (exam_id, uid, app_norm, req.office_version, req.title.strip(), req.passing_score, req.duration_minutes, 1 if req.is_public else 0, exam_json_str, now, now),
        )

    db.execute(
        """INSERT INTO authoring_exam_revisions (id, exam_id, version, editor_id, summary, exam_json, created_at)
           VALUES (?, ?, ?, ?, ?, ?, ?)""",
        (uuid.uuid4().hex[:12], exam_id, new_ver, uid, (req.summary or "").strip()[:240], exam_json_str, now),
    )
    db.commit()
    return {"id": exam_id, "version": new_ver, "app": app_norm, "title": req.title.strip(), "updated_at": now}


@router.get("/exams/{exam_id}/revisions")
def list_exam_revisions(exam_id: str, user=Depends(_require_author)):
    db = _db()
    rows = db.fetchall(
        "SELECT id, exam_id, version, editor_id, summary, created_at FROM authoring_exam_revisions WHERE exam_id=? ORDER BY version DESC LIMIT 50",
        (exam_id,),
    )
    return {"exam_id": exam_id, "items": rows}


@router.post("/exams/{exam_id}/fork")
def fork_exam(exam_id: str, user=Depends(_require_author)):
    db = _db()
    uid = _uid(user)
    src = db.fetchone("SELECT * FROM authoring_exams WHERE id=?", (exam_id,))
    if not src:
        raise HTTPException(404, "Không tìm thấy đề gốc để nhân bản.")
    if not src["is_public"] and src["owner_id"] != uid and user.get("role") != "admin":
        raise HTTPException(403, "Đề gốc đang ở chế độ riêng tư.")
    now = _now_iso()
    new_id = f"ex_{src['app']}_{uuid.uuid4().hex[:8]}"
    new_title = f"{src['title']} (Bản sao)"
    payload = json.loads(src["exam_json"])
    payload["id"] = new_id
    payload["title"] = new_title
    raw = json.dumps(payload, ensure_ascii=False)
    db.execute(
        """INSERT INTO authoring_exams
           (id, owner_id, app, office_version, title, version, parent_exam_id, passing_score, duration_minutes, is_public, exam_json, created_at, updated_at)
           VALUES (?, ?, ?, ?, ?, 1, ?, ?, ?, 0, ?, ?, ?)""",
        (new_id, uid, src["app"], src["office_version"], new_title, exam_id, src["passing_score"], src["duration_minutes"], raw, now, now),
    )
    db.execute(
        "INSERT INTO authoring_exam_revisions (id, exam_id, version, editor_id, summary, exam_json, created_at) VALUES (?, ?, 1, ?, ?, ?, ?)",
        (uuid.uuid4().hex[:12], new_id, uid, f"Nhân bản từ {exam_id}", raw, now),
    )
    db.commit()
    return {"id": new_id, "parent_exam_id": exam_id, "title": new_title, "version": 1}


# ---------------------------------------------------------------------------
# 2. "Ghi lời giải" — Before/After OOXML Diff Auto-Suggester (+ anyOf)
# ---------------------------------------------------------------------------
def _python_ooxml_diff(before_bytes: bytes, after_bytes: bytes, app: str) -> list[dict[str, Any]]:
    """Fast pure-Python OOXML diff mirroring Core/SolutionRecorder.cs so it works even without CLI invocation."""
    checks: list[dict[str, Any]] = []
    with tempfile.TemporaryDirectory() as td:
        bp = Path(td) / "before.bin"
        ap = Path(td) / "after.bin"
        bp.write_bytes(before_bytes)
        ap.write_bytes(after_bytes)
        with zipfile.ZipFile(bp, "r") as bz, zipfile.ZipFile(ap, "r") as az:
            def read_xml(z: zipfile.ZipFile, name: str):
                try:
                    return ET.fromstring(z.read(name))
                except Exception:
                    return None

            if app == "word":
                b_doc = read_xml(bz, "word/document.xml")
                a_doc = read_xml(az, "word/document.xml")
                if a_doc is not None:
                    b_land = any(el.attrib.get("{http://schemas.openxmlformats.org/wordprocessingml/2006/main}orient") == "landscape" for el in (b_doc.iter() if b_doc is not None else []))
                    a_land = any(el.attrib.get("{http://schemas.openxmlformats.org/wordprocessingml/2006/main}orient") == "landscape" for el in a_doc.iter())
                    if a_land and not b_land:
                        checks.append({"type": "wordPageSetup", "property": "orientation", "value": "landscape", "points": 1})
                    b_styles = {el.attrib.get("{http://schemas.openxmlformats.org/wordprocessingml/2006/main}val", "") for el in (b_doc.iter() if b_doc is not None else []) if el.tag.endswith("}pStyle")}
                    for el in a_doc.iter():
                        if el.tag.endswith("}pStyle"):
                            st = el.attrib.get("{http://schemas.openxmlformats.org/wordprocessingml/2006/main}val", "")
                            if st and st not in b_styles:
                                checks.append({"type": "wordParagraphStyle", "expected": st, "points": 1})
                                b_styles.add(st)
                    b_tbl = sum(1 for el in (b_doc.iter() if b_doc is not None else []) if el.tag.endswith("}tbl"))
                    a_tbl = sum(1 for el in a_doc.iter() if el.tag.endswith("}tbl"))
                    if a_tbl > b_tbl:
                        checks.append({"type": "wordTableExists", "property": "minRows", "value": "2", "points": 1})
                    if any("TOC" in (el.text or "").upper() for el in a_doc.iter() if el.tag.endswith("}instrText")):
                        checks.append({"type": "wordTocExists", "points": 1})
                a_set = read_xml(az, "word/settings.xml")
                b_set = read_xml(bz, "word/settings.xml")
                if a_set is not None and any(el.tag.endswith("}trackRevisions") for el in a_set.iter()) and not (b_set is not None and any(el.tag.endswith("}trackRevisions") for el in b_set.iter())):
                    checks.append({"type": "wordTrackChanges", "value": "true", "points": 1})

            elif app == "powerpoint":
                b_p = read_xml(bz, "ppt/presentation.xml")
                a_p = read_xml(az, "ppt/presentation.xml")
                b_cnt = sum(1 for el in (b_p.iter() if b_p is not None else []) if el.tag.endswith("}sldId"))
                a_cnt = sum(1 for el in (a_p.iter() if a_p is not None else []) if el.tag.endswith("}sldId"))
                if a_cnt != b_cnt and a_cnt > 0:
                    checks.append({"type": "pptSlideCount", "expected": str(a_cnt), "points": 1})
                for i in range(1, a_cnt + 1):
                    bs = read_xml(bz, f"ppt/slides/slide{i}.xml")
                    as_ = read_xml(az, f"ppt/slides/slide{i}.xml")
                    if as_ is None:
                        continue
                    if as_.attrib.get("show") == "0" and (bs is None or bs.attrib.get("show") != "0"):
                        checks.append({"type": "pptSlideHidden", "target": str(i), "value": "true", "points": 1})
                    if any(el.tag.endswith("}transition") for el in as_.iter()) and not (bs is not None and any(el.tag.endswith("}transition") for el in bs.iter())):
                        checks.append({"type": "pptTransition", "target": str(i), "expected": "fade", "points": 1})
                    if any(el.tag.endswith("}timing") for el in as_.iter()) and not (bs is not None and any(el.tag.endswith("}timing") for el in bs.iter())):
                        checks.append({"type": "pptAnimation", "target": str(i), "points": 1})

            else:
                # Excel diff: new tables, new charts, new sheets
                b_tables = {n for n in bz.namelist() if n.startswith("xl/tables/table")}
                a_tables = {n for n in az.namelist() if n.startswith("xl/tables/table")}
                for t in sorted(a_tables - b_tables):
                    tdoc = read_xml(az, t)
                    tname = (tdoc.attrib.get("displayName") or tdoc.attrib.get("name") or "Table1") if tdoc is not None else "Table1"
                    checks.append({"type": "tableExists", "expected": tname, "points": 1})
                b_charts = sum(1 for n in bz.namelist() if n.startswith("xl/charts/chart"))
                a_charts = sum(1 for n in az.namelist() if n.startswith("xl/charts/chart"))
                if a_charts > b_charts:
                    checks.append({"type": "chartExists", "points": 1})
                b_wb = read_xml(bz, "xl/workbook.xml")
                a_wb = read_xml(az, "xl/workbook.xml")
                b_sh = {el.attrib.get("name", "") for el in (b_wb.iter() if b_wb is not None else []) if el.tag.endswith("}sheet")}
                for el in (a_wb.iter() if a_wb is not None else []):
                    if el.tag.endswith("}sheet"):
                        nm = el.attrib.get("name", "")
                        if nm and nm not in b_sh:
                            checks.append({"type": "sheetExists", "sheet": nm, "points": 1})
    return checks


@router.post("/diff-suggest")
async def diff_suggest_checks(
    app: str = Form("excel"),
    wrap_any_of: bool = Form(False),
    before_file: UploadFile = File(...),
    after_file: UploadFile = File(...),
    user=Depends(_require_author),
):
    b_bytes = await before_file.read()
    a_bytes = await after_file.read()
    try:
        suggested = _python_ooxml_diff(b_bytes, a_bytes, (app or "excel").strip().lower())
    except zipfile.BadZipFile:
        raise HTTPException(400, "File tải lên không phải định dạng Office OOXML hợp lệ (.xlsx / .docx / .pptx).")
    if wrap_any_of and len(suggested) > 1:
        suggested = [{"type": "anyOf", "points": 1, "checks": suggested}]
    return {"app": app, "count": len(suggested), "checks": suggested}


# ---------------------------------------------------------------------------
# 3. Question Bank Auto-Compose & Deterministic Seed Variant
# ---------------------------------------------------------------------------
class ComposeExamReq(BaseModel):
    app: str = "excel"
    title: str = "Đề luyện tập tổng hợp"
    objectives: list[str] = []
    task_count: int = 10
    duration_minutes: int = 30
    passing_score: int = 700
    shuffle: bool = True
    seed: str = ""


@router.post("/compose")
def compose_exam_from_bank(req: ComposeExamReq, user=Depends(_require_author)):
    app_norm = (req.app or "excel").strip().lower()
    samples_dir = Path(__file__).resolve().parent.parent.parent / "AddIn" / "Exams" / "Samples"
    pool: list[tuple[dict[str, Any], dict[str, Any]]] = []
    if samples_dir.exists():
        for jf in sorted(samples_dir.glob("*.json")):
            try:
                ex = json.loads(jf.read_text(encoding="utf-8"))
                if (ex.get("app") or "excel").lower() != app_norm:
                    continue
                for proj in ex.get("projects") or []:
                    for t in proj.get("tasks") or []:
                        obj = t.get("objective")
                        obj_id = obj.get("objectiveId", "") if isinstance(obj, dict) else str(obj or "")
                        if req.objectives and not any(o.lower() in obj_id.lower() for o in req.objectives):
                            continue
                        pool.append((proj, t))
            except Exception:
                continue

    if req.shuffle:
        rng = random.Random(req.seed or uuid.uuid4().hex)
        rng.shuffle(pool)

    chosen = pool[: max(1, min(req.task_count, len(pool)))]
    by_proj: dict[str, dict[str, Any]] = {}
    for proj, task in chosen:
        pid = proj["id"]
        if pid not in by_proj:
            by_proj[pid] = {
                "id": pid,
                "title": proj.get("title", pid),
                "template": proj.get("template", ""),
                "workbook": proj.get("workbook"),
                "tasks": [],
            }
        by_proj[pid]["tasks"].append(task)

    composed = {
        "id": f"composed_{app_norm}_{uuid.uuid4().hex[:6]}",
        "title": req.title,
        "app": app_norm,
        "durationMinutes": req.duration_minutes,
        "passingScore": req.passing_score,
        "projects": list(by_proj.values()),
    }
    return {"exam": composed, "task_count": sum(len(p["tasks"]) for p in composed["projects"])}


class SeedVariantReq(BaseModel):
    exam: dict[str, Any]
    student_seed: str


@router.post("/seed-variant")
def generate_seed_variant(req: SeedVariantReq, user=Depends(_require_author)):
    seed = (req.student_seed or "default").strip()
    digest = hashlib.sha256(seed.encode("utf-8")).digest()
    mult = 2 + (digest[0] % 4)  # deterministic integer multiplier 2..5
    clone = json.loads(json.dumps(req.exam))
    clone["id"] = f"{clone.get('id', 'exam')}__seed_{''.join(c for c in seed.lower() if c.isalnum())[:10]}"

    def scale_checks(chks: list[dict[str, Any]]):
        for c in chks:
            if c.get("type") == "cellValue" and c.get("expected") is not None:
                try:
                    c["expected"] = str(round(float(c["expected"]) * mult, 4)).rstrip("0").rstrip(".")
                except Exception:
                    pass
            if isinstance(c.get("checks"), list):
                scale_checks(c["checks"])

    for p in clone.get("projects") or []:
        wb = p.get("workbook")
        if isinstance(wb, dict):
            for sh in wb.get("sheets") or []:
                for blk in sh.get("blocks") or []:
                    for row in blk.get("rows") or []:
                        for idx, val in enumerate(row):
                            if isinstance(val, (int, float)) and not isinstance(val, bool):
                                row[idx] = round(val * mult, 4)
        for t in p.get("tasks") or []:
            scale_checks(t.get("checks") or [])

    return {"seed": seed, "multiplier": mult, "exam": clone}


# ---------------------------------------------------------------------------
# 4. Flexible Assignment Windows (Open/Close, Modes, Attempts, Visibility)
# ---------------------------------------------------------------------------
class AssignmentWindowReq(BaseModel):
    class_id: str = ""
    allowed_modes: str = "both"  # training | testing | both
    time_limit_minutes: int = 50
    max_attempts: int = 0
    open_at: str = ""
    close_at: str = ""
    score_visibility: str = "immediate"  # immediate | after_close | manual
    allow_review: bool = True


@router.put("/assignments/{assignment_id}/window")
def upsert_assignment_window(assignment_id: str, req: AssignmentWindowReq, user=Depends(_require_staff)):
    if req.allowed_modes not in ("training", "testing", "both"):
        raise HTTPException(400, "allowed_modes phải là training | testing | both.")
    if req.score_visibility not in ("immediate", "after_close", "manual"):
        raise HTTPException(400, "score_visibility phải là immediate | after_close | manual.")
    db = _db()
    now = _now_iso()
    db.execute(
        """INSERT OR REPLACE INTO assignment_windows
           (assignment_id, owner_id, class_id, allowed_modes, time_limit_minutes, max_attempts, open_at, close_at, score_visibility, allow_review, updated_at)
           VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)""",
        (assignment_id, _uid(user), req.class_id, req.allowed_modes, req.time_limit_minutes, req.max_attempts, req.open_at, req.close_at, req.score_visibility, 1 if req.allow_review else 0, now),
    )
    db.commit()
    return {"ok": True, "assignment_id": assignment_id, "updated_at": now}


@router.get("/assignments/{assignment_id}/window")
def get_assignment_window(assignment_id: str, user=Depends(require_user)):
    db = _db()
    row = db.fetchone("SELECT * FROM assignment_windows WHERE assignment_id=?", (assignment_id,))
    if not row:
        return {"assignment_id": assignment_id, "allowed_modes": "both", "time_limit_minutes": 50, "max_attempts": 0, "score_visibility": "immediate", "allow_review": True}
    return {**row, "allow_review": bool(row.get("allow_review"))}


# ---------------------------------------------------------------------------
# 5. Item Analysis (Exam Quality Diagnostics for Teachers)
# ---------------------------------------------------------------------------
@router.get("/exams/{exam_id}/item-analysis")
def get_exam_item_analysis(exam_id: str, user=Depends(_require_staff)):
    db = _db()
    rows = db.fetchall(
        """SELECT task_id,
                  MAX(objective_id) AS objective_id,
                  COUNT(*) AS total_responses,
                  SUM(CASE WHEN passed = 1 THEN 1 ELSE 0 END) AS passed_count,
                  SUM(CASE WHEN earned_points = 0 AND active_seconds < 3 THEN 1 ELSE 0 END) AS blank_count,
                  AVG(active_seconds) AS avg_seconds,
                  AVG(CASE WHEN max_points > 0 THEN (earned_points * 100.0 / max_points) ELSE 0 END) AS avg_accuracy
           FROM task_results
           WHERE exam_id = ?
           GROUP BY task_id
           ORDER BY avg_accuracy ASC""",
        (exam_id,),
    )
    items = []
    for r in rows:
        tot = max(1, int(r.get("total_responses") or 0))
        pass_rate = round(int(r.get("passed_count") or 0) * 100.0 / tot, 1)
        blank_rate = round(int(r.get("blank_count") or 0) * 100.0 / tot, 1)
        flags: list[str] = []
        if pass_rate < 25.0:
            flags.append("Quá khó (<25%)")
        elif pass_rate > 95.0:
            flags.append("Quá dễ (>95%)")
        if blank_rate > 30.0:
            flags.append("Bỏ trống cao (>30%)")
        items.append({
            "task_id": r["task_id"],
            "objective_id": r.get("objective_id") or "",
            "total_responses": int(r.get("total_responses") or 0),
            "pass_rate_pct": pass_rate,
            "blank_rate_pct": blank_rate,
            "avg_accuracy_pct": round(float(r.get("avg_accuracy") or 0), 1),
            "avg_seconds": round(float(r.get("avg_seconds") or 0), 1),
            "flags": flags,
        })
    return {"exam_id": exam_id, "task_count": len(items), "items": items}


# ---------------------------------------------------------------------------
# 6. Phase 5: Subject Classification Inbox, Batch Confirmation & Subject Validator
# ---------------------------------------------------------------------------
_EXAM_CODE_BY_APP = {"excel": "MO-210", "word": "MO-110", "powerpoint": "MO-310", "unclassified": ""}


def _suggest_subject(title: str, topic_tag: str = "", raw_blob: str = "") -> tuple[str, str]:
    text = f"{title} {topic_tag} {raw_blob}".lower()
    if any(k in text for k in ("mo-110", "mo110", "wordparagraph", "wordtable", "wordpage", "wordtoc", "track changes", "heading 1", "microsoft word", "docx")):
        return "word", "Phát hiện từ khóa/check đặc trưng của Word (MO-110)"
    if any(k in text for k in ("mo-310", "mo310", "pptslide", "ppttransition", "pptanimation", "slide master", "powerpoint", "pptx", "widescreen")):
        return "powerpoint", "Phát hiện từ khóa/check đặc trưng của PowerPoint (MO-310)"
    if any(k in text for k in ("mo-210", "mo210", "formulauses", "cellvalue", "vlookup", "xlookup", "sumif", "pivot", "excel", "xlsx", "worksheet")):
        return "excel", "Phát hiện từ khóa/check đặc trưng của Excel (MO-210)"
    return "unclassified", "Chưa đủ dấu hiệu rõ ràng — đưa vào hộp 'Chưa phân loại' để xác nhận"


@router.get("/classification/map")
def get_subject_classification_map(user=Depends(_require_author)):
    db = _db()
    rows = db.fetchall("SELECT entity_type, entity_id, app, exam_code, status FROM subject_classifications")
    out: dict[str, dict[str, dict[str, str]]] = {"question": {}, "exam_set": {}, "authoring_exam": {}}
    for r in rows:
        et = r["entity_type"]
        if et in out:
            out[et][r["entity_id"]] = {
                "app": r["app"],
                "exam_code": r["exam_code"],
                "status": r["status"],
            }
    return out


@router.get("/classification/inbox")
def get_classification_inbox(user=Depends(_require_author)):
    db = _db()
    existing = {
        (r["entity_type"], r["entity_id"]): r
        for r in db.fetchall("SELECT entity_type, entity_id, app, status FROM subject_classifications")
    }
    inbox: list[dict[str, Any]] = []

    for q in db.fetchall("SELECT id, title, topic_tag, q_type, payload_json FROM questions ORDER BY created_at DESC LIMIT 300"):
        rec = existing.get(("question", q["id"]))
        cur_app = rec["app"] if rec else "excel"
        cur_status = rec["status"] if rec else "unconfirmed"
        sug_app, reason = _suggest_subject(q["title"], q.get("topic_tag") or "", q.get("payload_json") or "")
        if cur_app == "unclassified" or cur_status != "confirmed" or (sug_app != "unclassified" and sug_app != cur_app):
            inbox.append({
                "entity_type": "question",
                "id": q["id"],
                "title": q["title"],
                "current_app": cur_app,
                "suggested_app": sug_app if sug_app != "unclassified" else "excel",
                "status": "unclassified" if sug_app == "unclassified" and cur_status != "confirmed" else "needs_review",
                "reason": reason,
            })

    for s in db.fetchall("SELECT id, title, description, settings_json FROM exam_sets ORDER BY created_at DESC LIMIT 200"):
        rec = existing.get(("exam_set", s["id"]))
        cur_app = rec["app"] if rec else "excel"
        cur_status = rec["status"] if rec else "unconfirmed"
        sug_app, reason = _suggest_subject(s["title"], s.get("description") or "", s.get("settings_json") or "")
        if cur_app == "unclassified" or cur_status != "confirmed" or (sug_app != "unclassified" and sug_app != cur_app):
            inbox.append({
                "entity_type": "exam_set",
                "id": s["id"],
                "title": s["title"],
                "current_app": cur_app,
                "suggested_app": sug_app if sug_app != "unclassified" else "excel",
                "status": "unclassified" if sug_app == "unclassified" and cur_status != "confirmed" else "needs_review",
                "reason": reason,
            })

    return {"count": len(inbox), "items": inbox}


class ClassifyBatchItem(BaseModel):
    entity_type: str
    id: str
    app: str
    suggested_app: str = ""


class ClassifyBatchReq(BaseModel):
    items: list[ClassifyBatchItem]


@router.post("/classification/confirm")
def confirm_classification_batch(req: ClassifyBatchReq, user=Depends(_require_author)):
    db = _db()
    now = _utc()
    confirmed = 0
    for it in req.items:
        et = it.entity_type if it.entity_type in ("question", "exam_set", "authoring_exam") else "question"
        new_app = it.app.strip().lower()
        if new_app not in ("excel", "word", "powerpoint", "unclassified"):
            continue
        code = _EXAM_CODE_BY_APP[new_app]
        status = "unclassified" if new_app == "unclassified" else "confirmed"
        prev = db.fetchone(
            "SELECT app FROM subject_classifications WHERE entity_type = ? AND entity_id = ?",
            (et, it.id),
        )
        old_app = prev["app"] if prev else "excel"
        if prev:
            db.execute(
                """UPDATE subject_classifications
                   SET app = ?, exam_code = ?, status = ?, suggested_app = ?, updated_by = ?, updated_at = ?
                   WHERE entity_type = ? AND entity_id = ?""",
                (new_app, code, status, it.suggested_app, user["id"], now, et, it.id),
            )
        else:
            db.execute(
                """INSERT INTO subject_classifications
                   (entity_type, entity_id, app, exam_code, status, suggested_app, updated_by, updated_at)
                   VALUES (?, ?, ?, ?, ?, ?, ?, ?)""",
                (et, it.id, new_app, code, status, it.suggested_app, user["id"], now),
            )
        db.execute(
            """INSERT INTO subject_classification_log
               (id, entity_type, entity_id, old_app, new_app, suggested_app, confirmed_by, created_at)
               VALUES (?, ?, ?, ?, ?, ?, ?, ?)""",
            (f"scl_{uuid.uuid4().hex[:10]}", et, it.id, old_app, new_app, it.suggested_app, user["id"], now),
        )
        confirmed += 1
    return {"confirmed": confirmed}


class ValidateExamReq(BaseModel):
    app: str
    title: str = ""
    exam: dict[str, Any] = {}


@router.post("/validate")
def validate_authoring_exam(req: ValidateExamReq, user=Depends(_require_author)):
    app_norm = (req.app or "").strip().lower()
    errors: list[str] = []
    warnings: list[str] = []
    if app_norm not in ("excel", "word", "powerpoint"):
        errors.append("Môn thi (app) bắt buộc phải là excel, word hoặc powerpoint.")
    if not (req.title or req.exam.get("title") or "").strip():
        errors.append("Thiếu tiêu đề đề thi.")

    projects = req.exam.get("projects") or []
    if not projects:
        warnings.append("Đề hiện chưa có project/câu hỏi nào (có thể ghép tự động hoặc ghi lời giải).")

    for p_idx, proj in enumerate(projects, 1):
        for t_idx, task in enumerate(proj.get("tasks") or [], 1):
            for chk in task.get("checks") or []:
                ctype = str(chk.get("type") or "")
                low = ctype.lower()
                if app_norm == "excel" and (low.startswith("word") or low.startswith("ppt")):
                    errors.append(f"Project {p_idx} Câu {t_idx}: check '{ctype}' không thuộc môn Excel.")
                elif app_norm == "word" and (low.startswith("ppt") or low in ("formulauses", "cellvalue", "tableexists", "chartproperty")):
                    errors.append(f"Project {p_idx} Câu {t_idx}: check '{ctype}' không thuộc môn Word.")
                elif app_norm == "powerpoint" and (low.startswith("word") or low in ("formulauses", "cellvalue", "tableexists", "chartproperty")):
                    errors.append(f"Project {p_idx} Câu {t_idx}: check '{ctype}' không thuộc môn PowerPoint.")

    return {"valid": len(errors) == 0, "app": app_norm, "errors": errors, "warnings": warnings}


# ---------------------------------------------------------------------------
# 7. Strict Zero-AI Authoring Outline, Catalog, Samples & Starter/Solved Audit
# ---------------------------------------------------------------------------
def _ao():
    import authoring_outline
    return authoring_outline


@router.get("/catalog")
def get_authoring_catalog():
    """Live catalog of pair-verified grader checks parsed directly from Core/CheckSpecs.cs."""
    return _ao().get_check_catalog(include_unverified=False)


@router.get("/samples")
def get_authoring_samples_api():
    """Downloadable sample Quiz/Practice outlines, blank templates, binary bundles, and schema-derived prompts."""
    data = _ao().get_authoring_samples()
    ext_map = {"excel": ".xlsx", "word": ".docx", "powerpoint": ".pptx"}
    for app, ext in ext_map.items():
        if app in (data.get("practice") or {}):
            data["practice"][app]["bundle"] = {
                "starterUrl": f"/api/authoring/sample-bundle/{app}/starter",
                "starterName": f"{app}-starter{ext}",
                "solvedUrl": f"/api/authoring/sample-bundle/{app}/solved",
                "solvedName": f"{app}-solved{ext}",
                "outlineUrl": f"/api/authoring/sample-bundle/{app}/outline",
                "outlineName": f"{app}-outline.txt",
                "examUrl": f"/api/authoring/sample-bundle/{app}/exam",
                "examName": f"{app}-exam.json",
            }
    return data


_SAMPLE_BUNDLE_ROOT = Path(__file__).resolve().parent / "authoring_samples"
_SAMPLE_BUNDLE_FILES = {
    "excel": {
        "starter": ("starter.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"),
        "solved": ("solved.xlsx", "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet"),
        "outline": ("outline.txt", "text/plain; charset=utf-8"),
        "exam": ("exam.json", "application/json; charset=utf-8"),
    },
    "word": {
        "starter": ("starter.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document"),
        "solved": ("solved.docx", "application/vnd.openxmlformats-officedocument.wordprocessingml.document"),
        "outline": ("outline.txt", "text/plain; charset=utf-8"),
        "exam": ("exam.json", "application/json; charset=utf-8"),
    },
    "powerpoint": {
        "starter": ("starter.pptx", "application/vnd.openxmlformats-officedocument.presentationml.presentation"),
        "solved": ("solved.pptx", "application/vnd.openxmlformats-officedocument.presentationml.presentation"),
        "outline": ("outline.txt", "text/plain; charset=utf-8"),
        "exam": ("exam.json", "application/json; charset=utf-8"),
    },
}


@router.get("/sample-bundle/{app}/{item}")
def download_authoring_sample_bundle(app: str, item: str):
    """Download verified starter/solved/outline/exam sample file for Excel, Word, or PowerPoint."""
    from fastapi.responses import FileResponse
    a = (app or "").strip().lower()
    it = (item or "").strip().lower()
    app_map = _SAMPLE_BUNDLE_FILES.get(a)
    if not app_map or it not in app_map:
        raise HTTPException(404, "Không tìm thấy file mẫu yêu cầu.")
    fname, media_type = app_map[it]
    fpath = _SAMPLE_BUNDLE_ROOT / a / fname
    if not fpath.exists():
        raise HTTPException(404, "File mẫu chưa sẵn sàng trên máy chủ.")
    return FileResponse(path=str(fpath), media_type=media_type, filename=f"{a}-{fname}")


@router.get("/prompt")
def get_authoring_prompt(
    kind: str = Query("quiz"),
    app: str = Query("excel"),
):
    """Schema-driven prompt text for external chatbots (zero drift with CheckSpecs.cs)."""
    k = (kind or "quiz").strip().lower()
    a = (app or "excel").strip().lower()
    if k not in ("quiz", "practice"):
        raise HTTPException(400, "kind phải là 'quiz' hoặc 'practice'.")
    if a not in ("excel", "word", "powerpoint"):
        raise HTTPException(400, "app phải là 'excel', 'word' hoặc 'powerpoint'.")
    return {"kind": k, "app": a, "prompt": _ao().build_external_prompt(k, a)}


class ParseOutlineReq(BaseModel):
    kind: str = "quiz"  # quiz | practice
    text: str = ""
    knownSheets: list[str] | None = None
    knownFiles: list[str] | None = None


@router.post("/parse-outline")
def parse_authoring_outline(req: ParseOutlineReq, user=Depends(_require_author)):
    """Strictly parse a bilingual VI/EN text outline into canonical schema + structured errors."""
    ao = _ao()
    k = (req.kind or "quiz").strip().lower()
    if k == "quiz":
        res = ao.parse_quiz_outline(req.text or "")
    elif k == "practice":
        res = ao.parse_practice_outline(
            req.text or "",
            known_sheets=req.knownSheets,
            known_files=req.knownFiles,
        )
    else:
        raise HTTPException(400, "kind phải là 'quiz' hoặc 'practice'.")
    all_errs = list(res.get("errors") or [])
    err_items = [e for e in all_errs if e.get("severity") != "warning"]
    warn_items = [e for e in all_errs if e.get("severity") == "warning"]
    return {
        "ok": bool(res.get("valid")),
        "valid": bool(res.get("valid")),
        "kind": k,
        "document": res.get("data"),
        "data": res.get("data"),
        "errors": err_items,
        "warnings": warn_items,
        "machineUnderstanding": res.get("understanding"),
        "understanding": res.get("understanding"),
    }


class ValidateStrictReq(BaseModel):
    kind: str = "practice"  # quiz | practice
    app: str = "excel"
    title: str = ""
    document: dict[str, Any] = {}
    knownSheets: list[str] | None = None
    knownFiles: list[str] | None = None


@router.post("/validate-strict")
def validate_authoring_strict(req: ValidateStrictReq, user=Depends(_require_author)):
    """Strict structured validation + 'Máy hiểu như sau' preview."""
    ao = _ao()
    k = (req.kind or "practice").strip().lower()
    doc = dict(req.document or {})
    if req.title and not doc.get("title"):
        doc["title"] = req.title.strip()
    if k == "practice":
        if req.app and not doc.get("app"):
            doc["app"] = req.app.strip().lower()
        errs = ao.validate_practice_exam_strict(
            doc,
            known_sheets=req.knownSheets,
            known_files=req.knownFiles,
        )
        error_items = [e for e in errs if e.get("severity") != "warning"]
        warn_items = [e for e in errs if e.get("severity") == "warning"]
        return {
            "ok": len(error_items) == 0,
            "kind": "practice",
            "errors": error_items,
            "warnings": warn_items,
            "machineUnderstanding": ao.build_machine_understanding("practice", doc),
        }
    if k == "quiz":
        errs = []
        questions = doc.get("questions") or []
        if not str(doc.get("title") or "").strip():
            errs.append(ao.make_error(
                "E_QUIZ_TITLE_MISSING", 0, "title",
                "Thiếu tiêu đề đề quiz.",
                "Quiz title is required.",
                "Nhập tiêu đề đề trước khi xuất bản.",
                "Provide a quiz title before publishing.",
            ))
        if not questions:
            errs.append(ao.make_error(
                "E_QUIZ_EMPTY", 0, "questions",
                "Đề quiz chưa có câu hỏi nào.",
                "Quiz has no questions.",
                "Thêm ít nhất một câu hỏi.",
                "Add at least one question.",
            ))
        for i, q in enumerate(questions, 1):
            qt = str(q.get("qType") or "").strip()
            if qt not in ("mcq_single", "mcq_multi", "true_false", "short_text", "order"):
                errs.append(ao.make_error(
                    "E_QUIZ_UNKNOWN_TYPE", i, f"questions[{i-1}].qType",
                    f"Câu {i}: loại câu '{qt}' không hợp lệ.",
                    f"Question {i}: invalid type '{qt}'.",
                    "Chọn 1 trong: mcq_single, mcq_multi, true_false, short_text, order.",
                    "Choose one of: mcq_single, mcq_multi, true_false, short_text, order.",
                ))
            p = q.get("payload") or {}
            if not str(p.get("prompt") or q.get("title") or "").strip():
                errs.append(ao.make_error(
                    "E_QUIZ_PROMPT_MISSING", i, f"questions[{i-1}].prompt",
                    f"Câu {i}: thiếu nội dung câu hỏi.",
                    f"Question {i}: missing prompt.",
                    "Nhập nội dung câu hỏi.",
                    "Enter the question prompt.",
                ))
            if qt in ("mcq_single", "mcq_multi", "true_false"):
                opts = p.get("options") or []
                corr = p.get("correctIndices") or []
                if len(opts) < 2:
                    errs.append(ao.make_error(
                        "E_QUIZ_OPTS_MISSING", i, f"questions[{i-1}].options",
                        f"Câu {i}: cần ít nhất 2 lựa chọn.",
                        f"Question {i}: at least 2 options are required.",
                        "Bổ sung các lựa chọn trả lời.",
                        "Add at least 2 answer options.",
                    ))
                if not corr or any((not isinstance(c, int) or c < 0 or c >= len(opts)) for c in corr):
                    errs.append(ao.make_error(
                        "E_QUIZ_ANSWER_INVALID", i, f"questions[{i-1}].correctIndices",
                        f"Câu {i}: thiếu hoặc sai chỉ số đáp án đúng.",
                        f"Question {i}: missing or out-of-range correctIndices.",
                        "Chọn đáp án đúng hợp lệ trong danh sách lựa chọn.",
                        "Select valid correct option index(es).",
                    ))
                if qt in ("mcq_single", "true_false") and len(corr) != 1:
                    errs.append(ao.make_error(
                        "E_QUIZ_SINGLE_COUNT", i, f"questions[{i-1}].correctIndices",
                        f"Câu {i}: loại {qt} chỉ được có đúng 1 đáp án đúng.",
                        f"Question {i}: {qt} must have exactly 1 correct answer.",
                        "Chọn đúng 1 đáp án hoặc đổi sang mcq_multi.",
                        "Select exactly 1 answer or switch to mcq_multi.",
                    ))
            elif qt == "short_text":
                acc = p.get("acceptedAnswers") or []
                if not acc:
                    errs.append(ao.make_error(
                        "E_QUIZ_SHORT_EMPTY", i, f"questions[{i-1}].acceptedAnswers",
                        f"Câu {i}: thiếu danh sách đáp án chấp nhận.",
                        f"Question {i}: acceptedAnswers is empty.",
                        "Nhập ít nhất 1 đáp án chấp nhận.",
                        "Provide at least 1 accepted answer.",
                    ))
            elif qt == "order":
                items = p.get("items") or []
                order = p.get("correctOrder") or []
                if len(items) < 2 or len(order) != len(items):
                    errs.append(ao.make_error(
                        "E_QUIZ_ORDER_INVALID", i, f"questions[{i-1}].correctOrder",
                        f"Câu {i}: thứ tự đúng phải có đủ {len(items)} mục (tối thiểu 2).",
                        f"Question {i}: correctOrder must match items length (min 2).",
                        "Đảm bảo các mục và thứ tự đúng khớp nhau.",
                        "Ensure items and correctOrder match.",
                    ))
        error_items = [e for e in errs if e.get("severity") != "warning"]
        warn_items = [e for e in errs if e.get("severity") == "warning"]
        return {
            "ok": len(error_items) == 0,
            "kind": "quiz",
            "errors": error_items,
            "warnings": warn_items,
            "machineUnderstanding": ao.build_machine_understanding("quiz", doc),
        }
    raise HTTPException(400, "kind phải là 'quiz' hoặc 'practice'.")


def _extract_xlsx_sheets(raw_bytes: bytes) -> list[str]:
    import io
    sheets: list[str] = []
    with zipfile.ZipFile(io.BytesIO(raw_bytes), "r") as z:
        if "xl/workbook.xml" in z.namelist():
            wb = ET.fromstring(z.read("xl/workbook.xml"))
            for el in wb.iter():
                if el.tag.endswith("}sheet"):
                    nm = el.attrib.get("name", "")
                    if nm:
                        sheets.append(nm)
    return sheets


_MAX_AUDIT_UPLOAD_BYTES = int(
    __import__("os").environ.get("MAX_AUDIT_UPLOAD_BYTES", str(25 * 1024 * 1024))
)
_AUDIT_RATE_LIMIT = int(__import__("os").environ.get("AUDIT_RATE_LIMIT_PER_MIN", "15"))
_AUDIT_RATE_BUCKETS: dict[str, list[float]] = {}


def _check_audit_rate_limit(uid: str) -> None:
    import time
    now = time.monotonic()
    arr = [t for t in _AUDIT_RATE_BUCKETS.get(uid, []) if now - t < 60.0]
    if len(arr) >= _AUDIT_RATE_LIMIT:
        raise HTTPException(429, f"Bạn đã gọi kiểm định quá {_AUDIT_RATE_LIMIT} lần/phút. Vui lòng đợi giây lát.")
    arr.append(now)
    _AUDIT_RATE_BUCKETS[uid] = arr


@router.post("/audit-pair")
async def audit_starter_and_solved_pair(
    exam_json: str = Form(...),
    starter_file: UploadFile = File(...),
    solved_file: UploadFile = File(...),
    project_id: str = Form(""),
    user=Depends(_require_author),
):
    """Verify practical exam invariant: starter file must score 0 pts, solved file must score full pts."""
    import grader_bridge
    _check_audit_rate_limit(_uid(user))
    try:
        exam_obj = json.loads(exam_json)
    except Exception as ex:
        raise HTTPException(400, f"exam_json không hợp lệ: {ex}")

    s_bytes = await starter_file.read(_MAX_AUDIT_UPLOAD_BYTES + 1)
    if len(s_bytes) > _MAX_AUDIT_UPLOAD_BYTES:
        raise HTTPException(413, f"File dữ liệu gốc vượt quá giới hạn {_MAX_AUDIT_UPLOAD_BYTES // (1024 * 1024)} MB.")
    a_bytes = await solved_file.read(_MAX_AUDIT_UPLOAD_BYTES + 1)
    if len(a_bytes) > _MAX_AUDIT_UPLOAD_BYTES:
        raise HTTPException(413, f"File đáp án vượt quá giới hạn {_MAX_AUDIT_UPLOAD_BYTES // (1024 * 1024)} MB.")
    app_norm = str(exam_obj.get("app") or "excel").strip().lower()
    ext = {"excel": ".xlsx", "word": ".docx", "powerpoint": ".pptx"}.get(app_norm, ".xlsx")

    practical_projects = [p for p in (exam_obj.get("projects") or []) if p.get("tasks")]
    pid_filter = (project_id or "").strip()
    if pid_filter:
        target_projects = [p for p in practical_projects if str(p.get("id") or "") == pid_filter]
        if not target_projects:
            raise HTTPException(404, f"Không tìm thấy project '{pid_filter}' có câu hỏi trong đề.")
    elif len(practical_projects) > 1:
        raise HTTPException(
            400,
            "Đề có nhiều project: vui lòng truyền project_id để kiểm định riêng từng project bằng cặp file của chính nó.",
        )
    else:
        target_projects = practical_projects

    audited_project_id = str(target_projects[0].get("id") or "p1") if target_projects else ""
    project_hash = _project_audit_hash(app_norm, target_projects[0]) if target_projects else ""

    # Optional sheet existence validation for Excel starter workbook (scoped to target_projects ONLY)
    ao = _ao()
    ref_errors: list[dict[str, Any]] = []
    if app_norm == "excel":
        try:
            sheets = _extract_xlsx_sheets(s_bytes)
            scoped_exam = {**exam_obj, "projects": target_projects}
            ref_errors = [
                e for e in ao.validate_practice_exam_strict(scoped_exam, known_sheets=sheets)
                if e.get("severity") != "warning"
            ]
        except zipfile.BadZipFile:
            raise HTTPException(400, "File dữ liệu gốc không phải định dạng Office OOXML hợp lệ.")

    starter_earned = 0.0
    starter_max = 0.0
    solved_earned = 0.0
    solved_max = 0.0
    task_reports: list[dict[str, Any]] = []
    grader_unavailable = False

    with tempfile.TemporaryDirectory() as td:
        sp = Path(td) / f"starter{ext}"
        ap = Path(td) / f"solved{ext}"
        sp.write_bytes(s_bytes)
        ap.write_bytes(a_bytes)

        for proj in target_projects:
            for task in proj.get("tasks") or []:
                tid = str(task.get("id") or "task")
                checks = task.get("checks") or []
                t_max = sum(float(c.get("points") or 1) for c in checks)
                try:
                    sr = grader_bridge.grade_task_workbook(sp, task)
                    ar = grader_bridge.grade_task_workbook(ap, task)
                    s_pts = float(sr.get("earned", sr.get("earnedPoints", 0)))
                    a_pts = float(ar.get("earned", ar.get("earnedPoints", 0)))
                    s_mx = float(sr.get("max", sr.get("maxPoints", t_max))) or t_max
                    a_mx = float(ar.get("max", ar.get("maxPoints", t_max))) or t_max
                except Exception as ex:
                    grader_unavailable = True
                    s_pts, a_pts, s_mx, a_mx = -1.0, -1.0, t_max, t_max
                    task_reports.append({
                        "taskId": tid,
                        "error": str(ex),
                        "starterPoints": None,
                        "solvedPoints": None,
                        "maxPoints": t_max,
                        "ok": False,
                    })
                    continue

                starter_earned += s_pts
                starter_max += s_mx
                solved_earned += a_pts
                solved_max += a_mx
                task_reports.append({
                    "taskId": tid,
                    "starterPoints": s_pts,
                    "solvedPoints": a_pts,
                    "maxPoints": a_mx,
                    "ok": (s_pts == 0 and a_pts >= a_mx and a_mx > 0),
                })

    passed = (
        not grader_unavailable
        and not ref_errors
        and starter_max > 0
        and starter_earned == 0
        and solved_earned >= solved_max
    )
    exam_hash = _exam_audit_hash(exam_obj)
    starter_sha256 = hashlib.sha256(s_bytes).hexdigest()
    solved_sha256 = hashlib.sha256(a_bytes).hexdigest()
    audit_token = ""
    if passed:
        from auth import issue_token
        audit_token = issue_token(
            {
                "typ": "exam_audit",
                "examHash": exam_hash,
                "projectId": audited_project_id,
                "projectHash": project_hash,
                "starterSha256": starter_sha256,
                "solvedSha256": solved_sha256,
                "uid": _uid(user),
                "ok": True,
            },
            ttl_seconds=6 * 3600,
        )
    return {
        "ok": passed,
        "projectId": audited_project_id,
        "projectHash": project_hash,
        "examHash": exam_hash,
        "starterSha256": starter_sha256,
        "solvedSha256": solved_sha256,
        "auditToken": audit_token,
        "graderUnavailable": grader_unavailable,
        "starterScore": starter_earned,
        "starterMax": starter_max,
        "solvedScore": solved_earned,
        "solvedMax": solved_max,
        "referenceErrors": ref_errors,
        "tasks": task_reports,
        "messageVi": (
            "Đạt kiểm định: file gốc 0 điểm, file đáp án đủ điểm."
            if passed
            else (
                "Chưa thể chạy bộ chấm CLI trên máy chủ để kiểm định file gốc/đáp án."
                if grader_unavailable
                else "Chặn xuất bản: file gốc phải 0 điểm và file đáp án phải đủ điểm (và không có lỗi tham chiếu)."
            )
        ),
    }


# ---------------------------------------------------------------------------
# 8. Step 4: Versioned Starter Assets & Publish-to-Exam-Set (Student Delivery)
# ---------------------------------------------------------------------------
_MEDIA_BY_EXT = {
    ".xlsx": "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
    ".docx": "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
    ".pptx": "application/vnd.openxmlformats-officedocument.presentationml.presentation",
}


def _storage():
    import os
    from storage import get_storage
    return get_storage(Path(os.environ.get("LMS_DATA", "data")))


@router.post("/exams/{exam_id}/upload-starter")
async def upload_authoring_starter_asset(
    exam_id: str,
    project_id: str = Form(...),
    file: UploadFile = File(...),
    user=Depends(_require_author),
):
    """Store starter file privately in storage backend, strictly enforcing audited SHA-256."""
    db = _db()
    uid = _uid(user)
    ex = db.fetchone("SELECT * FROM authoring_exams WHERE id=?", (exam_id,))
    if not ex:
        raise HTTPException(404, "Không tìm thấy đề.")
    if ex["owner_id"] != uid and user.get("role") != "admin":
        raise HTTPException(403, "Bạn không có quyền tải file gốc cho đề này.")

    payload = json.loads(ex["exam_json"] or "{}")
    pid = project_id.strip()
    audited_projects = payload.get("auditedProjects") or {}
    expected_sha = str((audited_projects.get(pid) or {}).get("starterSha256") or "").strip().lower()
    if not expected_sha:
        raise HTTPException(
            400,
            f"Project '{pid}' chưa có mã băm SHA-256 đã kiểm định. Hãy kiểm định và xuất bản đề trước.",
        )

    raw = await file.read(_MAX_AUDIT_UPLOAD_BYTES + 1)
    if len(raw) > _MAX_AUDIT_UPLOAD_BYTES:
        raise HTTPException(413, f"File gốc vượt quá {_MAX_AUDIT_UPLOAD_BYTES // (1024 * 1024)} MB.")
    actual_sha = hashlib.sha256(raw).hexdigest().lower()
    if actual_sha != expected_sha:
        raise HTTPException(
            400,
            "SHA-256 file gốc tải lên KHÔNG khớp với file đã kiểm định. Từ chối lưu.",
        )

    app_norm = str(ex["app"] or "excel").lower()
    ext = {"excel": ".xlsx", "word": ".docx", "powerpoint": ".pptx"}.get(app_norm, ".xlsx")
    ver = int(ex["version"])
    storage_key = f"authoring_starters/{exam_id}/v{ver}/{pid}{ext}"
    media_type = _MEDIA_BY_EXT.get(ext, "application/octet-stream")
    _storage().put_bytes(storage_key, raw, media_type)

    now = _now_iso()
    db.execute(
        """INSERT INTO authoring_starter_assets
           (id, exam_id, version, project_id, storage_key, filename, media_type, sha256, size_bytes, uploaded_by, created_at)
           VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, ?, ?)
           ON CONFLICT (exam_id, version, project_id) DO UPDATE SET
               storage_key=excluded.storage_key,
               filename=excluded.filename,
               media_type=excluded.media_type,
               sha256=excluded.sha256,
               size_bytes=excluded.size_bytes,
               uploaded_by=excluded.uploaded_by,
               created_at=excluded.created_at""",
        (uuid.uuid4().hex[:12], exam_id, ver, pid, storage_key, f"{pid}{ext}", media_type, actual_sha, len(raw), uid, now),
    )
    db.commit()
    return {
        "ok": True,
        "examId": exam_id,
        "version": ver,
        "projectId": pid,
        "sha256": actual_sha,
        "sizeBytes": len(raw),
    }


class PublishToExamSetReq(BaseModel):
    class_id: str = ""
    mode: str = "assignment"
    max_attempts: int = 1
    scoring_policy: str = "highest"


@router.post("/exams/{exam_id}/publish-to-exam-set")
def publish_authoring_exam_to_exam_set(
    exam_id: str,
    req: PublishToExamSetReq,
    user=Depends(_require_staff),
):
    """Bridge an audited public authoring exam into the existing exam_sets delivery flow (immutable version)."""
    db = _db()
    uid = _uid(user)
    ex = db.fetchone("SELECT * FROM authoring_exams WHERE id=?", (exam_id,))
    if not ex:
        raise HTTPException(404, "Không tìm thấy đề.")
    if ex["owner_id"] != uid and user.get("role") != "admin":
        raise HTTPException(403, "Bạn không có quyền giao đề này.")
    if not ex["is_public"]:
        raise HTTPException(400, "Chỉ đề đã kiểm định & xuất bản công khai (is_public=1) mới giao được cho lớp.")

    ver = int(ex["version"])
    payload = json.loads(ex["exam_json"] or "{}")
    practical_projects = [p for p in (payload.get("projects") or []) if p.get("tasks")]
    if not practical_projects:
        raise HTTPException(400, "Đề chưa có project/câu hỏi thực hành nào.")

    assets = db.fetchall(
        "SELECT project_id, sha256, filename FROM authoring_starter_assets WHERE exam_id=? AND version=?",
        (exam_id, ver),
    )
    asset_map = {r["project_id"]: r for r in assets}
    for proj in practical_projects:
        pid = str(proj.get("id") or "")
        if pid not in asset_map:
            raise HTTPException(
                400,
                f"Project '{proj.get('title') or pid}' chưa tải file gốc đã kiểm định lên hệ thống lưu trữ.",
            )

    now = _now_iso()
    es_id = f"es_auth_{uuid.uuid4().hex[:10]}"
    source_tag = f"{exam_id}@v{ver}"
    settings = {
        "contentKind": "practice",
        "app": ex["app"],
        "sourceAuthoringExamId": exam_id,
        "sourceAuthoringVersion": ver,
        "assignedClassId": req.class_id.strip(),
        "projects": [
            {
                "id": str(p.get("id") or ""),
                "title": str(p.get("title") or p.get("id") or ""),
                "starterUrl": f"/api/authoring/exams/{exam_id}/projects/{p.get('id')}/starter?version={ver}",
                "starterSha256": asset_map[str(p.get("id") or "")]["sha256"],
            }
            for p in practical_projects
        ],
    }

    db.execute(
        """INSERT INTO exam_sets
           (id, owner_id, title, description, mode, duration_minutes, max_attempts, scoring_policy, source_exam_id, exam_json_key, settings_json, created_at)
           VALUES (?, ?, ?, ?, ?, ?, ?, ?, ?, '', ?, ?)""",
        (
            es_id,
            uid,
            f"{ex['title']} (v{ver})",
            f"Xuất từ Authoring Studio ({source_tag})",
            req.mode if req.mode in ("assignment", "practice", "exam", "live") else "assignment",
            int(ex["duration_minutes"]),
            max(0, int(req.max_attempts)),
            req.scoring_policy if req.scoring_policy in ("highest", "latest", "average") else "highest",
            source_tag,
            json.dumps(settings, ensure_ascii=False),
            now,
        ),
    )

    order_idx = 0
    for proj in practical_projects:
        pid = str(proj.get("id") or "")
        for t in (proj.get("tasks") or []):
            qid = f"q_auth_{uuid.uuid4().hex[:10]}"
            pts = int(sum(float(c.get("points") or 1) for c in (t.get("checks") or []))) or 1
            # Student-facing payload ONLY: NEVER include checks/graderSpec/solved file!
            student_payload = {
                "prompt": str(t.get("text") or ""),
                "hints": list(t.get("hints") or []),
                "projectId": pid,
                "projectTitle": str(proj.get("title") or pid),
                "starterUrl": f"/api/authoring/exams/{exam_id}/projects/{pid}/starter?version={ver}",
                "starterSha256": asset_map[pid]["sha256"],
            }
            db.execute(
                """INSERT INTO questions
                   (id, owner_id, title, q_type, topic_tag, difficulty, points, payload_json, grader_spec_json, template_key, created_at, updated_at)
                   VALUES (?, ?, ?, 'excel_task', ?, 'medium', ?, ?, ?, ?, ?, ?)""",
                (
                    qid,
                    uid,
                    str(t.get("text") or f"{pid}")[:180],
                    str(ex["app"]).upper(),
                    pts,
                    json.dumps(student_payload, ensure_ascii=False),
                    json.dumps(t, ensure_ascii=False),  # server-only grading spec
                    f"authoring_starters/{exam_id}/v{ver}/{pid}",
                    now,
                    now,
                ),
            )
            db.execute(
                "INSERT INTO exam_set_items (id, exam_set_id, question_id, order_index, points_override) VALUES (?, ?, ?, ?, ?)",
                (f"esi_{uuid.uuid4().hex[:10]}", es_id, qid, order_idx, pts),
            )
            order_idx += 1

    if req.class_id.strip():
        db.execute(
            """INSERT OR REPLACE INTO assignment_configs
               (assignment_id, owner_id, class_id, scoring_policy, exam_mode, duration_minutes, settings_json)
               VALUES (?, ?, ?, ?, ?, ?, ?)""",
            (
                es_id,
                uid,
                req.class_id.strip(),
                req.scoring_policy if req.scoring_policy in ("highest", "latest", "average") else "highest",
                req.mode if req.mode in ("assignment", "practice", "exam", "live") else "assignment",
                int(ex["duration_minutes"]),
                json.dumps({"examSetId": es_id, "sourceExamId": source_tag}, ensure_ascii=False),
            ),
        )

    db.commit()
    return {
        "ok": True,
        "examSetId": es_id,
        "examId": exam_id,
        "version": ver,
        "classId": req.class_id.strip(),
        "questionCount": order_idx,
        "projects": settings["projects"],
    }


@router.get("/exams/{exam_id}/projects/{project_id}/starter")
def download_authoring_starter_asset(
    exam_id: str,
    project_id: str,
    version: int = Query(0),
    user=Depends(require_user),
):
    """Download private starter file. Enforces strict authorization & returns X-Starter-Sha256."""
    from fastapi.responses import Response
    db = _db()
    uid = _uid(user)
    role = str(user.get("role") or "")
    ex = db.fetchone("SELECT id, owner_id, version, is_public FROM authoring_exams WHERE id=?", (exam_id,))
    if not ex:
        raise HTTPException(404, "Không tìm thấy đề.")

    target_ver = version if version > 0 else int(ex["version"])

    # Authorization: owner/admin/teacher OR student enrolled in a class assigned this exam_id@v{target_ver}
    allowed = (role in ("admin", "teacher")) or (ex["owner_id"] == uid)
    if not allowed:
        student_code = str(user.get("studentCode") or user.get("student_code") or "").strip()
        if student_code:
            ac_rows = db.fetchall(
                "SELECT class_id, settings_json FROM assignment_configs WHERE class_id != ''"
            )
            tag = f"{exam_id}@v{target_ver}"
            for r in ac_rows:
                try:
                    st = json.loads(r.get("settings_json") or "{}")
                except Exception:
                    st = {}
                if st.get("sourceExamId") == tag:
                    enr = db.fetchone(
                        "SELECT id FROM class_students WHERE class_id=? AND LOWER(student_code)=LOWER(?)",
                        (r["class_id"], student_code),
                    )
                    if enr:
                        allowed = True
                        break
    if not allowed:
        raise HTTPException(403, "Bạn không thuộc lớp được giao đề này.")

    asset = db.fetchone(
        "SELECT * FROM authoring_starter_assets WHERE exam_id=? AND version=? AND project_id=?",
        (exam_id, target_ver, project_id.strip()),
    )
    if not asset:
        raise HTTPException(404, "Không tìm thấy file gốc cho project này.")

    raw = _storage().get_bytes(asset["storage_key"])
    actual_sha = hashlib.sha256(raw).hexdigest().lower()
    if actual_sha != str(asset["sha256"]).lower():
        raise HTTPException(500, "Lỗi toàn vẹn file gốc trên hệ thống lưu trữ (SHA-256 không khớp).")

    return Response(
        content=raw,
        media_type=asset["media_type"],
        headers={
            "Content-Disposition": f'attachment; filename="{asset["filename"]}"',
            "X-Starter-Sha256": actual_sha,
        },
    )
