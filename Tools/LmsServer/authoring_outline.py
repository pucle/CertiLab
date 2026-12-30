"""Strict, zero-AI authoring engine for CertiLab (Quiz & Desktop Practical Exams).

Design invariants:
1. No AI API calls, no regex/keyword guessing of free-text prompt intent.
2. Grading logic comes ONLY from structured fields (qType/checkType + explicit params).
3. Syntax normalization (NFC, NBSP, ZWSP, smart quotes, Word bullets) touches syntax ONLY —
   never alters formulas, accepted answers, leading zeros, case sensitivity, or sheet names with spaces.
4. Any missing, unknown, malformed, or ambiguous input produces a structured bilingual error
   ({code, line, field, severity, reasonVi, reasonEn, fixVi, fixEn}) and blocks publishing.
5. Practical check catalog is loaded directly from Core/CheckSpecs.cs (single source of truth).
"""
from __future__ import annotations

import json
import re
import unicodedata
from pathlib import Path
from typing import Any

# ---------------------------------------------------------------------------
# 1. Load live check catalog directly from Core/CheckSpecs.cs
# ---------------------------------------------------------------------------
_CHECK_SPECS_CACHE: dict[str, Any] | None = None

_SPEC_RE = re.compile(
    r'new\("(?P<type>[^"]+)",\s*"(?P<label>[^"]+)",\s*(?:new\[\]\s*\{(?P<fields>[^}]*)\}|Array\.Empty<string>\(\)),\s*'
    r'(?:new\[\]\s*\{(?P<req>[^}]*)\}|Array\.Empty<string>\(\)),\s*'
    r'(?P<help>"(?:[^"\\]|\\.)*"(?:\s*\+\s*"(?:[^"\\]|\\.)*")*)',
    re.MULTILINE,
)
_STR_LIT_RE = re.compile(r'"((?:[^"\\]|\\.)*)"')


def _find_check_specs_path() -> Path | None:
    here = Path(__file__).resolve()
    for p in (
        here.parent / "Core" / "CheckSpecs.cs",
        here.parent.parent.parent / "Core" / "CheckSpecs.cs",
        Path("/app/Core/CheckSpecs.cs"),
        Path("Core/CheckSpecs.cs"),
    ):
        if p.exists():
            return p
    return None


def _infer_app_for_check(check_type: str) -> str:
    if check_type.startswith("word"):
        return "word"
    if check_type.startswith("ppt"):
        return "powerpoint"
    return "excel"


VERIFIED_AUTHORING_CHECKS: frozenset[str] = frozenset({
    # Excel (21) — verified starter=0 / solved=full with mospractice-cli.exe
    "allOf", "anyOf", "cellFill", "cellFormula", "cellValue",
    "chartExists", "chartTitle", "conditionalFormat", "dataValidation",
    "definedName", "fontBold", "formulaUses", "freezeRows",
    "horizontalAlignment", "mergedRange", "numberFormat",
    "pageSetup", "sheetExists", "sheetOrder", "sheetProperty", "tableExists",
    # Word (6)
    "wordPageSetup", "wordParagraphStyle", "wordTableExists",
    "wordTextContains", "wordTocExists", "wordTrackChanges",
    # PowerPoint (4)
    "pptAnimation", "pptSlideHidden", "pptSlideText", "pptTransition",
})


def get_check_catalog(include_unverified: bool = True) -> dict[str, Any]:
    """Return grader checks parsed directly from Core/CheckSpecs.cs with pair-verification flag."""
    global _CHECK_SPECS_CACHE
    if _CHECK_SPECS_CACHE is None:
        path = _find_check_specs_path()
        if path is None or not path.exists():
            raise RuntimeError(
                "Thiếu Core/CheckSpecs.cs trên máy chủ — không thể nạp danh mục kiểu kiểm tra (không trả danh sách rỗng)."
            )
        specs: list[dict[str, Any]] = []
        src = path.read_text(encoding="utf-8")
        for m in _SPEC_RE.finditer(src):
            ctype = m.group("type")
            label = m.group("label")
            fields = _STR_LIT_RE.findall(m.group("fields") or "")
            required = _STR_LIT_RE.findall(m.group("req") or "")
            help_parts = _STR_LIT_RE.findall(m.group("help") or "")
            help_text = "".join(help_parts).replace('\\"', '"')
            specs.append({
                "type": ctype,
                "app": _infer_app_for_check(ctype),
                "label": label,
                "fields": fields,
                "required": required,
                "help": help_text,
                "verifiedPair": ctype in VERIFIED_AUTHORING_CHECKS,
            })
        by_type = {s["type"]: s for s in specs}
        by_app = {
            "excel": [s for s in specs if s["app"] == "excel"],
            "word": [s for s in specs if s["app"] == "word"],
            "powerpoint": [s for s in specs if s["app"] == "powerpoint"],
        }
        _CHECK_SPECS_CACHE = {
            "source": str(path) if path else "unavailable",
            "total": len(specs),
            "all": specs,
            "byType": by_type,
            "byApp": by_app,
        }

    if include_unverified:
        return _CHECK_SPECS_CACHE

    vis = [s for s in _CHECK_SPECS_CACHE["all"] if s.get("verifiedPair")]
    hidden = [s["type"] for s in _CHECK_SPECS_CACHE["all"] if not s.get("verifiedPair")]
    return {
        "source": _CHECK_SPECS_CACHE["source"],
        "total": len(vis),
        "totalAll": _CHECK_SPECS_CACHE["total"],
        "hiddenCount": len(hidden),
        "hiddenChecks": hidden,
        "all": vis,
        "byType": {s["type"]: s for s in vis},
        "byApp": {
            "excel": [s for s in vis if s["app"] == "excel"],
            "word": [s for s in vis if s["app"] == "word"],
            "powerpoint": [s for s in vis if s["app"] == "powerpoint"],
        },
    }


# ---------------------------------------------------------------------------
# 2. Structured Error Helper
# ---------------------------------------------------------------------------
def make_error(
    code: str,
    line: int,
    field: str,
    reason_vi: str,
    reason_en: str,
    fix_vi: str,
    fix_en: str,
    severity: str = "error",
) -> dict[str, Any]:
    return {
        "code": code,
        "line": line,
        "field": field,
        "severity": severity,
        "reasonVi": reason_vi,
        "reasonEn": reason_en,
        "fixVi": fix_vi,
        "fixEn": fix_en,
    }


# ---------------------------------------------------------------------------
# 3. Syntax Normalization (NEVER mutates answers/formulas/match strings)
# ---------------------------------------------------------------------------
_ZERO_WIDTH_RE = re.compile(r"[\ufeff\u200b\u200c\u200d\u200e\u200f\u2060]")
_WORD_BULLET_PREFIX_RE = re.compile(r"^[\s\u00a0]*[•◦▪▫●○■□‣⁃–—\-*]+[\s\u00a0]+")
_SMART_QUOTE_MAP = str.maketrans({
    "\u201c": '"',
    "\u201d": '"',
    "\u2018": "'",
    "\u2019": "'",
    "\u00a0": " ",
})


def normalize_syntax_key(raw_key: str) -> str:
    """Normalize a key name for strict dictionary lookup (NFC, strip ZWSP/NBSP/bullets/case)."""
    s = _ZERO_WIDTH_RE.sub("", unicodedata.normalize("NFC", raw_key or ""))
    s = s.translate(_SMART_QUOTE_MAP)
    s = _WORD_BULLET_PREFIX_RE.sub("", s)
    s = re.sub(r"\s+", " ", s).strip().lower()
    return s


def normalize_line_envelope(raw_line: str) -> str:
    """Remove invisible BOM/ZWSP and normalize NFC on the line envelope without changing answer text."""
    return _ZERO_WIDTH_RE.sub("", unicodedata.normalize("NFC", raw_line or ""))


def normalize_value_syntax(raw_val: str) -> str:
    """Light syntax trim for metadata/IDs only (keeps leading zeros, case, inner quotes)."""
    return raw_val.replace("\u00a0", " ").strip()


def _unquote_if_wrapped(val: str) -> str:
    s = val.strip()
    if len(s) >= 2 and s[0] in ('"', "'", "\u201c", "\u2018") and s[-1] in ('"', "'", "\u201d", "\u2019"):
        # Only strip matching outer smart/straight wrapper quotes when requested for sheet names
        pairs = {('"', '"'), ("'", "'"), ("\u201c", "\u201d"), ("\u2018", "\u2019")}
        if (s[0], s[-1]) in pairs:
            return s[1:-1]
    return s


# ---------------------------------------------------------------------------
# 4. Fixed Bilingual Key Maps (VI / EN)
# ---------------------------------------------------------------------------
QUIZ_KEYS: dict[str, str] = {
    # Exam header
    "tiêu đề": "title", "tieu de": "title", "title": "title",
    "chế độ": "mode", "che do": "mode", "mode": "mode",
    "môn": "app", "mon": "app", "app": "app", "subject": "app",
    "thời gian": "timeLimitSec", "thoi gian": "timeLimitSec", "time": "timeLimitSec", "timelimit": "timeLimitSec", "timelimitsec": "timeLimitSec",
    "mô tả": "description", "mo ta": "description", "description": "description",
    "thập phân": "decimalSep", "thap phan": "decimalSep", "decimal": "decimalSep", "decimalsep": "decimalSep",
    "ngày": "dateFormat", "ngay": "dateFormat", "dateformat": "dateFormat", "date": "dateFormat",
    # Question fields
    "câu": "question", "cau": "question", "câu hỏi": "question", "cau hoi": "question", "question": "question", "prompt": "question",
    "loại": "qType", "loai": "qType", "loại câu": "qType", "loai cau": "qType", "type": "qType", "qtype": "qType",
    "lựa chọn": "option", "lua chon": "option", "option": "option", "choice": "option",
    "mục": "item", "muc": "item", "item": "item",
    "đáp án": "answer", "dap an": "answer", "đáp án đúng": "answer", "answer": "answer", "correct": "answer",
    "thứ tự đúng": "correctOrder", "thu tu dung": "correctOrder", "correctorder": "correctOrder",
    "giải thích": "explanation", "giai thich": "explanation", "explanation": "explanation",
    "điểm": "points", "diem": "points", "points": "points",
    "chủ đề": "topicTag", "chu de": "topicTag", "topic": "topicTag", "topictag": "topicTag",
    "độ khó": "difficulty", "do kho": "difficulty", "difficulty": "difficulty",
    "phân biệt hoa thường": "caseSensitive", "phan biet hoa thuong": "caseSensitive", "casesensitive": "caseSensitive",
}

PRACTICE_KEYS: dict[str, str] = {
    # Exam header
    "id": "id", "mã đề": "id", "ma de": "id",
    "tiêu đề": "title", "tieu de": "title", "title": "title",
    "môn": "app", "mon": "app", "app": "app", "subject": "app",
    "thời lượng": "durationMinutes", "thoi luong": "durationMinutes", "duration": "durationMinutes", "durationminutes": "durationMinutes",
    "mốc đạt": "passingScore", "moc dat": "passingScore", "passingscore": "passingScore",
    "thập phân": "decimalSep", "thap phan": "decimalSep", "decimal": "decimalSep",
    "ngăn đối số": "formulaSep", "ngan doi so": "formulaSep", "formulasep": "formulaSep",
    "ngày": "dateFormat", "ngay": "dateFormat", "dateformat": "dateFormat", "date": "dateFormat",
    # Project fields
    "project": "project", "dự án": "project", "du an": "project",
    "mã project": "projectId", "projectid": "projectId",
    "mô tả": "overview", "mo ta": "overview", "overview": "overview",
    "file gốc": "template", "file goc": "template", "template": "template", "file dữ liệu gốc": "template",
    "file đáp án": "solved", "file dap an": "solved", "solved": "solved",
    # Task fields
    "câu": "task", "cau": "task", "task": "task",
    "mã câu": "taskId", "taskid": "taskId",
    "mục tiêu": "objective", "muc tieu": "objective", "objective": "objective",
    "gợi ý": "hint", "goi y": "hint", "hint": "hint",
    "lời giải": "solution", "loi giai": "solution", "solution": "solution",
    # Check fields
    "kiểm tra": "check", "kiem tra": "check", "check": "check",
    "loại kiểm tra": "checkType", "loai kiem tra": "checkType", "checktype": "checkType", "type": "checkType",
    "trang": "sheet", "sheet": "sheet",
    "ô": "cell", "o": "cell", "cell": "cell",
    "vùng": "range", "vung": "range", "range": "range",
    "đối tượng": "target", "doi tuong": "target", "target": "target",
    "thuộc tính": "property", "thuoc tinh": "property", "property": "property",
    "mong đợi": "expected", "mong doi": "expected", "kết quả mong đợi": "expected", "expected": "expected",
    "chấp nhận": "accept", "chap nhan": "accept", "accept": "accept",
    "giá trị": "value", "gia tri": "value", "value": "value",
    "màu": "color", "mau": "color", "color": "color",
    "định dạng": "format", "dinh dang": "format", "format": "format",
    "loại biểu đồ": "chartType", "charttype": "chartType",
    "sai số": "tolerance", "sai so": "tolerance", "tolerance": "tolerance",
    "điểm": "points", "diem": "points", "points": "points",
}

QTYPE_ALIASES: dict[str, str] = {
    "mcq_single": "mcq_single", "single": "mcq_single", "1 đáp án": "mcq_single", "trắc nghiệm": "mcq_single", "trắc nghiệm 1 đáp án": "mcq_single",
    "mcq_multi": "mcq_multi", "multi": "mcq_multi", "nhiều đáp án": "mcq_multi",
    "true_false": "true_false", "tf": "true_false", "đúng/sai": "true_false", "đúng sai": "true_false",
    "short_text": "short_text", "text": "short_text", "điền từ": "short_text", "điền ngắn": "short_text", "trả lời ngắn": "short_text",
    "order": "order", "sắp xếp": "order",
}

VALID_QUIZ_MODES = {"practice", "assignment", "exam", "live"}
VALID_DIFFICULTIES = {"easy", "medium", "hard"}
VALID_APPS = {"excel", "word", "powerpoint"}

CELL_REF_RE = re.compile(r"^\$?[A-Za-z]{1,3}\$?[1-9][0-9]*$")
RANGE_REF_RE = re.compile(
    r"^(?:(?:'[^']+'|[A-Za-z0-9_ ]+)!)?\$?[A-Za-z]{1,3}\$?[1-9][0-9]*(?::\$?[A-Za-z]{1,3}\$?[1-9][0-9]*)?$"
)
AMBIGUOUS_DATE_RE = re.compile(r"^\s*(0?[1-9]|1[0-2])[/-](0?[1-9]|1[0-2])[/-]\d{4}\s*$")
AMBIGUOUS_DEC_RE = re.compile(r"^\s*-?\d{1,3},\d{3}\s*$")
BOOL_TRUE = {"true", "1", "yes", "có", "co", "đúng", "dung"}
BOOL_FALSE = {"false", "0", "no", "không", "khong", "sai"}


def _parse_strict_bool(raw: str) -> bool | None:
    low = normalize_syntax_key(raw)
    if low in BOOL_TRUE:
        return True
    if low in BOOL_FALSE:
        return False
    return None


def _parse_strict_number(raw: str, decimal_sep: str) -> tuple[float | None, str]:
    """Parse number strictly without guessing ',' vs '.' when ambiguous."""
    s = raw.strip().replace("\u00a0", " ")
    if not s:
        return None, "empty"
    if not decimal_sep and AMBIGUOUS_DEC_RE.match(s):
        return None, "ambiguous_decimal"
    if decimal_sep == ",":
        if re.match(r"^-?\d{1,3}(\.\d{3})*(,\d+)?$", s) or re.match(r"^-?\d+(,\d+)?$", s):
            return float(s.replace(".", "").replace(",", ".")), ""
        return None, "invalid"
    if decimal_sep == ".":
        if re.match(r"^-?\d{1,3}(,\d{3})*(\.\d+)?$", s) or re.match(r"^-?\d+(\.\d+)?$", s):
            return float(s.replace(",", "")), ""
        return None, "invalid"
    # No explicit decimal_sep: allow unambiguous plain ints/floats with dot only
    if re.match(r"^-?\d+(\.\d+)?$", s):
        return float(s), ""
    if re.match(r"^-?\d+,\d+$", s):
        return None, "ambiguous_decimal"
    return None, "invalid"


def _check_date_ambiguity(val: str, date_fmt: str) -> bool:
    if date_fmt:
        return False
    return bool(AMBIGUOUS_DATE_RE.match(val.strip()))


def _check_formula_sep_ambiguity(formula: str, formula_sep: str) -> bool:
    if formula_sep:
        return False
    s = formula.strip()
    if not s.startswith("="):
        return False
    # If formula contains a semicolon inside parens AND no explicit declaration, flag if both ; and , exist
    # or if semicolon is used (since Excel English uses ',' while Vietnamese locale uses ';').
    return ";" in s and "," in s


def _split_kv_line(line: str) -> tuple[str, str] | None:
    if ":" not in line:
        return None
    k, v = line.split(":", 1)
    return k, v


# ---------------------------------------------------------------------------
# 5. Parse Quiz Outline
# ---------------------------------------------------------------------------
def parse_quiz_outline(text: str) -> dict[str, Any]:
    errors: list[dict[str, Any]] = []
    raw_lines = normalize_line_envelope(text).replace("\r\n", "\n").replace("\r", "\n").split("\n")
    meta: dict[str, Any] = {"title": "", "mode": "", "app": "excel", "timeLimitSec": 25, "description": "", "decimalSep": "", "dateFormat": ""}
    questions: list[dict[str, Any]] = []
    cur: dict[str, Any] | None = None
    in_block = False
    block_field = ""
    block_start_line = 0
    block_lines: list[str] = []
    seen_prompts: set[str] = set()

    def flush_block():
        nonlocal in_block, block_field, block_lines
        joined = "\n".join(block_lines)
        if cur is not None:
            if block_field == "question":
                cur["prompt"] = (cur["prompt"] + "\n" + joined).strip() if cur["prompt"] else joined
            elif block_field == "explanation":
                cur["explanation"] = joined
        elif block_field == "description":
            meta["description"] = joined
        in_block = False
        block_field = ""
        block_lines = []

    for line_no, raw in enumerate(raw_lines, start=1):
        if in_block:
            if raw.strip() == ">>>":
                flush_block()
            else:
                block_lines.append(raw)
            continue

        stripped = raw.strip()
        if not stripped or stripped.startswith("#") or stripped.startswith("//") or stripped == "---":
            continue

        kv = _split_kv_line(raw)
        if kv is None:
            errors.append(make_error(
                "E_PARSE_BAD_LINE", line_no, "",
                f"Dòng {line_no} không đúng dạng 'Khóa: giá trị'.",
                f"Line {line_no} does not match 'Key: value' format.",
                "Viết lại theo dạng 'Khóa: giá trị' hoặc bắt đầu ghi chú bằng dấu #.",
                "Rewrite as 'Key: value' or prefix comments with #.",
            ))
            continue

        raw_k, raw_v = kv
        key_norm = normalize_syntax_key(raw_k)
        canon = QUIZ_KEYS.get(key_norm)
        if canon is None:
            errors.append(make_error(
                "E_PARSE_UNKNOWN_KEY", line_no, raw_k.strip(),
                f"Không nhận ra khóa '{raw_k.strip()}' ở dòng {line_no}.",
                f"Unknown key '{raw_k.strip()}' at line {line_no}.",
                "Chỉ dùng các khóa cố định trong tài liệu dàn ý Quiz (Tiêu đề, Chế độ, Câu hỏi, Loại, Lựa chọn, Đáp án, Giải thích, Điểm, Chủ đề, Độ khó).",
                "Use only the fixed Quiz outline keys (Title, Mode, Question, Type, Option, Answer, Explanation, Points, Topic, Difficulty).",
            ))
            continue

        val = raw_v.strip()
        if val == "<<<":
            in_block = True
            block_field = canon
            block_start_line = line_no
            block_lines = []
            continue

        # Start new question block
        if canon == "question":
            cur = {
                "line": line_no,
                "prompt": raw_v.strip(),
                "qType": "",
                "options": [],
                "items": [],
                "answerRaw": "",
                "answerLine": 0,
                "correctOrderRaw": "",
                "explanation": "",
                "pointsRaw": "",
                "pointsLine": 0,
                "topicTag": "MO-210",
                "difficulty": "medium",
                "caseSensitive": False,
            }
            questions.append(cur)
            continue

        if cur is None:
            if canon == "title":
                meta["title"] = val
            elif canon == "mode":
                low = normalize_syntax_key(val)
                if low not in VALID_QUIZ_MODES:
                    errors.append(make_error(
                        "E_VAL_INVALID_MODE", line_no, "mode",
                        f"Chế độ '{val}' không hợp lệ.",
                        f"Invalid mode '{val}'.",
                        "Chọn một trong: practice | assignment | exam | live.",
                        "Use one of: practice | assignment | exam | live.",
                    ))
                else:
                    meta["mode"] = low
            elif canon == "app":
                low = normalize_syntax_key(val)
                if low not in VALID_APPS:
                    errors.append(make_error(
                        "E_VAL_WRONG_SUBJECT", line_no, "app",
                        f"Môn '{val}' không hợp lệ.",
                        f"Invalid subject '{val}'.",
                        "Chọn một trong: excel | word | powerpoint.",
                        "Use one of: excel | word | powerpoint.",
                    ))
                else:
                    meta["app"] = low
            elif canon == "timeLimitSec":
                if not val.isdigit() or not (5 <= int(val) <= 300):
                    errors.append(make_error(
                        "E_VAL_BAD_TIME", line_no, "timeLimitSec",
                        f"Thời gian mỗi câu '{val}' không hợp lệ (5–300 giây).",
                        f"Invalid time limit '{val}' (must be 5–300 seconds).",
                        "Nhập số nguyên từ 5 đến 300.",
                        "Enter an integer between 5 and 300.",
                    ))
                else:
                    meta["timeLimitSec"] = int(val)
            elif canon == "description":
                meta["description"] = val
            elif canon == "decimalSep":
                if val not in (".", ","):
                    errors.append(make_error(
                        "E_VAL_BAD_DECIMAL", line_no, "decimalSep",
                        f"Dấu thập phân '{val}' không hợp lệ.",
                        f"Invalid decimal separator '{val}'.",
                        "Chỉ dùng '.' hoặc ','.",
                        "Use '.' or ','.",
                    ))
                else:
                    meta["decimalSep"] = val
            elif canon == "dateFormat":
                low = val.lower()
                if low not in ("dd/mm", "mm/dd", "yyyy-mm-dd"):
                    errors.append(make_error(
                        "E_VAL_BAD_DATEFMT", line_no, "dateFormat",
                        f"Định dạng ngày '{val}' không hợp lệ.",
                        f"Invalid date format '{val}'.",
                        "Chọn một trong: dd/mm | mm/dd | yyyy-mm-dd.",
                        "Use one of: dd/mm | mm/dd | yyyy-mm-dd.",
                    ))
                else:
                    meta["dateFormat"] = low
            else:
                errors.append(make_error(
                    "E_PARSE_ORPHAN_FIELD", line_no, raw_k.strip(),
                    f"Trường '{raw_k.strip()}' xuất hiện trước dòng 'Câu hỏi:'.",
                    f"Field '{raw_k.strip()}' appeared before any 'Question:' line.",
                    "Đặt các trường của câu hỏi bên dưới dòng 'Câu hỏi:'.",
                    "Place question fields underneath a 'Question:' line.",
                ))
            continue

        # Inside a question
        if canon == "qType":
            mapped = QTYPE_ALIASES.get(normalize_syntax_key(val))
            if not mapped:
                errors.append(make_error(
                    "E_VAL_UNKNOWN_TYPE", line_no, "qType",
                    f"Loại câu hỏi '{val}' không được hỗ trợ.",
                    f"Unsupported question type '{val}'.",
                    "Chọn một trong: mcq_single | mcq_multi | true_false | short_text | order.",
                    "Use one of: mcq_single | mcq_multi | true_false | short_text | order.",
                ))
            else:
                cur["qType"] = mapped
        elif canon == "option":
            cur["options"].append(raw_v[1:] if raw_v.startswith(" ") else raw_v)
        elif canon == "item":
            cur["items"].append(raw_v[1:] if raw_v.startswith(" ") else raw_v)
        elif canon == "answer":
            cur["answerRaw"] = raw_v[1:] if raw_v.startswith(" ") else raw_v
            cur["answerLine"] = line_no
        elif canon == "correctOrder":
            cur["correctOrderRaw"] = raw_v[1:] if raw_v.startswith(" ") else raw_v
            cur["answerLine"] = line_no
        elif canon == "explanation":
            cur["explanation"] = val
        elif canon == "points":
            cur["pointsRaw"] = val
            cur["pointsLine"] = line_no
        elif canon == "topicTag":
            cur["topicTag"] = val
        elif canon == "difficulty":
            low = normalize_syntax_key(val)
            if low not in VALID_DIFFICULTIES:
                errors.append(make_error(
                    "E_VAL_BAD_DIFFICULTY", line_no, "difficulty",
                    f"Độ khó '{val}' không hợp lệ.",
                    f"Invalid difficulty '{val}'.",
                    "Chọn: easy | medium | hard.",
                    "Use: easy | medium | hard.",
                ))
            else:
                cur["difficulty"] = low
        elif canon == "caseSensitive":
            b = _parse_strict_bool(val)
            if b is None:
                errors.append(make_error(
                    "E_VAL_BAD_BOOL", line_no, "caseSensitive",
                    f"Giá trị '{val}' không phải boolean hợp lệ.",
                    f"Value '{val}' is not a valid boolean.",
                    "Dùng: có/không hoặc true/false.",
                    "Use: true/false.",
                ))
            else:
                cur["caseSensitive"] = b
        elif canon == "timeLimitSec":
            if not val.isdigit() or not (5 <= int(val) <= 300):
                errors.append(make_error(
                    "E_VAL_BAD_TIME", line_no, "timeLimitSec",
                    f"Thời gian '{val}' không hợp lệ (5–300 giây).",
                    f"Invalid timeLimitSec '{val}' (must be 5–300).",
                    "Nhập số nguyên từ 5 đến 300.",
                    "Enter an integer between 5 and 300.",
                ))
            else:
                cur["timeLimitSec"] = int(val)

    if in_block:
        errors.append(make_error(
            "E_PARSE_UNCLOSED_BLOCK", block_start_line, block_field,
            f"Khối nhiều dòng '<<<' mở ở dòng {block_start_line} chưa có dòng đóng '>>>'.",
            f"Multiline block '<<<' opened at line {block_start_line} is missing closing '>>>'.",
            "Thêm dòng chỉ chứa '>>>' ở cuối khối.",
            "Add a line containing only '>>>' to close the block.",
        ))

    if not meta["title"].strip():
        errors.append(make_error(
            "E_VAL_REQUIRED", 1, "title",
            "Thiếu dòng 'Tiêu đề:' của đề Quiz.",
            "Missing Quiz 'Title:' field.",
            "Thêm 'Tiêu đề: <tên đề>' ở đầu dàn ý.",
            "Add 'Title: <exam title>' at the top of the outline.",
        ))
    if not meta["mode"]:
        errors.append(make_error(
            "E_VAL_REQUIRED", 1, "mode",
            "Thiếu dòng 'Chế độ:' (practice | assignment | exam | live).",
            "Missing 'Mode:' field (practice | assignment | exam | live).",
            "Thêm 'Chế độ: live' (hoặc practice / assignment / exam).",
            "Add 'Mode: live' (or practice / assignment / exam).",
        ))
    if not questions:
        errors.append(make_error(
            "E_VAL_REQUIRED", 1, "questions",
            "Đề Quiz chưa có câu hỏi nào.",
            "Quiz has no questions.",
            "Thêm ít nhất một dòng 'Câu hỏi: ...'.",
            "Add at least one 'Question: ...' block.",
        ))

    # Strict per-question validation (NO silent defaults!)
    normalized_questions: list[dict[str, Any]] = []
    for idx, q in enumerate(questions, start=1):
        ln = q["line"]
        prompt = q["prompt"]
        if not prompt.strip():
            errors.append(make_error(
                "E_VAL_REQUIRED", ln, "question",
                f"Câu {idx}: nội dung câu hỏi đang để trống.",
                f"Question {idx}: prompt is empty.",
                "Nhập nội dung sau 'Câu hỏi:' hoặc trong khối <<< ... >>>.",
                "Enter the question text after 'Question:' or inside <<< ... >>>.",
            ))
        else:
            p_key = prompt.strip().lower()
            if p_key in seen_prompts:
                errors.append(make_error(
                    "E_PARSE_DUP_ID", ln, "question",
                    f"Câu {idx}: trùng nội dung với câu hỏi trước đó.",
                    f"Question {idx}: duplicate prompt text.",
                    "Sửa nội dung câu hỏi cho khác nhau.",
                    "Make each question prompt unique.",
                    severity="warning",
                ))
            seen_prompts.add(p_key)

        qtype = q["qType"]
        if not qtype:
            errors.append(make_error(
                "E_VAL_REQUIRED", ln, "qType",
                f"Câu {idx}: thiếu trường 'Loại:' (hệ thống không tự đoán loại câu).",
                f"Question {idx}: missing 'Type:' (system never guesses question type).",
                "Ghi rõ 'Loại: mcq_single | mcq_multi | true_false | short_text | order'.",
                "Specify 'Type: mcq_single | mcq_multi | true_false | short_text | order'.",
            ))
            continue

        points = 1000
        if q["pointsRaw"]:
            if not q["pointsRaw"].isdigit() or int(q["pointsRaw"]) <= 0:
                errors.append(make_error(
                    "E_VAL_BAD_POINTS", q["pointsLine"] or ln, "points",
                    f"Câu {idx}: điểm '{q['pointsRaw']}' phải là số nguyên dương.",
                    f"Question {idx}: points '{q['pointsRaw']}' must be a positive integer.",
                    "Nhập số nguyên >= 1 (ví dụ: 1000).",
                    "Enter an integer >= 1 (e.g. 1000).",
                ))
            else:
                points = int(q["pointsRaw"])

        payload: dict[str, Any] = {"prompt": prompt, "explanation": q["explanation"]}
        if q.get("timeLimitSec"):
            payload["timeLimitSec"] = q["timeLimitSec"]

        ans_raw = q["answerRaw"].strip()
        ans_ln = q["answerLine"] or ln

        if qtype in ("mcq_single", "mcq_multi", "true_false"):
            opts = list(q["options"])
            if qtype == "true_false" and not opts:
                opts = ["Đúng", "Sai"]
            if len(opts) < 2:
                errors.append(make_error(
                    "E_VAL_REQUIRED", ln, "options",
                    f"Câu {idx}: loại '{qtype}' cần ít nhất 2 dòng 'Lựa chọn:'.",
                    f"Question {idx}: type '{qtype}' requires at least 2 'Option:' lines.",
                    "Thêm các dòng 'Lựa chọn: ...' bên dưới câu hỏi.",
                    "Add 'Option: ...' lines below the question.",
                ))
            if not ans_raw:
                errors.append(make_error(
                    "E_VAL_INVALID_ANSWER", ans_ln, "answer",
                    f"Câu {idx}: thiếu 'Đáp án:' (hệ thống không tự chọn đáp án A).",
                    f"Question {idx}: missing 'Answer:' (system never defaults to option A).",
                    "Nhập chỉ số 1-based hoặc chữ cái (vd: 'Đáp án: 2' hoặc 'Đáp án: B').",
                    "Provide 1-based index or letter (e.g. 'Answer: 2' or 'Answer: B').",
                ))
                corr_indices: list[int] = []
            else:
                tokens = [t.strip() for t in re.split(r"[,;|]+", ans_raw) if t.strip()]
                corr_indices = []
                bad_tokens: list[str] = []
                for t in tokens:
                    up = t.upper()
                    if len(up) == 1 and "A" <= up <= "Z":
                        idx0 = ord(up) - ord("A")
                        if 0 <= idx0 < len(opts):
                            if idx0 not in corr_indices:
                                corr_indices.append(idx0)
                        else:
                            bad_tokens.append(t)
                    elif t.isdigit() and int(t) >= 1:
                        idx0 = int(t) - 1
                        if 0 <= idx0 < len(opts):
                            if idx0 not in corr_indices:
                                corr_indices.append(idx0)
                        else:
                            bad_tokens.append(t)
                    else:
                        # Exact match (preserving case/leading zero!)
                        hit = next((i for i, o in enumerate(opts) if o == t), -1)
                        if hit >= 0:
                            if hit not in corr_indices:
                                corr_indices.append(hit)
                        else:
                            bad_tokens.append(t)
                if bad_tokens:
                    errors.append(make_error(
                        "E_VAL_INVALID_ANSWER", ans_ln, "answer",
                        f"Câu {idx}: đáp án không khớp lựa chọn nào: {', '.join(bad_tokens)}.",
                        f"Question {idx}: answer token(s) do not match any option: {', '.join(bad_tokens)}.",
                        "Dùng số thứ tự từ 1 đến số lượng lựa chọn, chữ cái A-F, hoặc chuỗi khớp chính xác.",
                        "Use 1-based index, letter A-F, or exact option text.",
                    ))
                if qtype in ("mcq_single", "true_false") and len(corr_indices) > 1:
                    errors.append(make_error(
                        "E_VAL_INVALID_ANSWER", ans_ln, "answer",
                        f"Câu {idx}: loại '{qtype}' chỉ được có 1 đáp án đúng nhưng đang khai báo {len(corr_indices)}.",
                        f"Question {idx}: type '{qtype}' allows only 1 correct answer, got {len(corr_indices)}.",
                        "Giữ 1 đáp án hoặc đổi 'Loại: mcq_multi'.",
                        "Keep 1 answer or change 'Type: mcq_multi'.",
                    ))
            payload["options"] = opts
            payload["correctIndices"] = corr_indices

        elif qtype == "short_text":
            if not ans_raw:
                errors.append(make_error(
                    "E_VAL_INVALID_ANSWER", ans_ln, "answer",
                    f"Câu {idx}: câu điền từ ngắn thiếu 'Đáp án:'.",
                    f"Question {idx}: short_text question is missing 'Answer:'.",
                    "Nhập các đáp án chấp nhận, ngăn cách bằng dấu '|'.",
                    "Enter accepted answers separated by '|'.",
                ))
                accepted: list[str] = []
            else:
                # Preserve exact leading zeros, case, inner punctuation!
                accepted = [part for part in ans_raw.split("|") if part != ""]
                for acc in accepted:
                    if _check_date_ambiguity(acc, meta["dateFormat"]):
                        errors.append(make_error(
                            "E_VAL_AMBIGUOUS_DATE", ans_ln, "answer",
                            f"Câu {idx}: ngày '{acc}' hai nghĩa (dd/mm hay mm/dd?).",
                            f"Question {idx}: ambiguous date '{acc}' (dd/mm vs mm/dd?).",
                            "Thêm 'Ngày: dd/mm' hoặc 'Ngày: mm/dd' (hoặc viết yyyy-mm-dd).",
                            "Declare 'DateFormat: dd/mm' or 'mm/dd' (or use yyyy-mm-dd).",
                        ))
                    if not meta["decimalSep"] and AMBIGUOUS_DEC_RE.match(acc):
                        errors.append(make_error(
                            "E_VAL_AMBIGUOUS_NUMBER", ans_ln, "answer",
                            f"Câu {idx}: số '{acc}' hai nghĩa dấu ',' (thập phân hay nghìn?).",
                            f"Question {idx}: ambiguous number '{acc}' (decimal vs thousands separator?).",
                            "Khai báo 'Thập phân: ,' hoặc 'Thập phân: .' ở đầu dàn ý.",
                            "Declare 'Decimal: .' or 'Decimal: ,' in the outline header.",
                        ))
            payload["acceptedAnswers"] = accepted
            payload["caseSensitive"] = bool(q["caseSensitive"])

        elif qtype == "order":
            items = list(q["items"] or q["options"])
            if len(items) < 2:
                errors.append(make_error(
                    "E_VAL_REQUIRED", ln, "items",
                    f"Câu {idx}: loại 'order' cần ít nhất 2 dòng 'Mục:' hoặc 'Lựa chọn:'.",
                    f"Question {idx}: 'order' requires at least 2 'Item:' or 'Option:' lines.",
                    "Thêm các dòng 'Mục: ...' theo thứ tự.",
                    "Add 'Item: ...' lines.",
                ))
            order_raw = q["correctOrderRaw"].strip() or ans_raw
            if not order_raw:
                errors.append(make_error(
                    "E_VAL_INVALID_ANSWER", ans_ln, "correctOrder",
                    f"Câu {idx}: loại 'order' bắt buộc khai báo 'Thứ tự đúng:' (hoặc 'Đáp án:').",
                    f"Question {idx}: 'order' requires 'CorrectOrder:' (or 'Answer:').",
                    "Ví dụ: 'Thứ tự đúng: 2,1,3' hoặc 'Bước A | Bước B | Bước C'.",
                    "Example: 'CorrectOrder: 2,1,3' or 'Step A | Step B | Step C'.",
                ))
                correct_order: list[str] = []
            elif "|" in order_raw:
                correct_order = [p.strip() for p in order_raw.split("|") if p.strip()]
                if set(correct_order) != set(items) or len(correct_order) != len(items):
                    errors.append(make_error(
                        "E_VAL_INVALID_ANSWER", ans_ln, "correctOrder",
                        f"Câu {idx}: 'Thứ tự đúng' phải chứa đúng toàn bộ các mục đã liệt kê.",
                        f"Question {idx}: 'CorrectOrder' must match the exact set of listed items.",
                        "Kiểm tra lại từng mục trong 'Thứ tự đúng:'.",
                        "Verify every item in 'CorrectOrder:'.",
                    ))
            else:
                toks = [t.strip() for t in re.split(r"[,;]+", order_raw) if t.strip()]
                if len(toks) == len(items) and all(t.isdigit() and 1 <= int(t) <= len(items) for t in toks) and len(set(toks)) == len(items):
                    correct_order = [items[int(t) - 1] for t in toks]
                else:
                    errors.append(make_error(
                        "E_VAL_INVALID_ANSWER", ans_ln, "correctOrder",
                        f"Câu {idx}: thứ tự '{order_raw}' không hợp lệ.",
                        f"Question {idx}: invalid order '{order_raw}'.",
                        f"Dùng hoán vị 1..{len(items)} (vd: 2,1,3) hoặc liệt kê ngăn cách bằng '|'.",
                        f"Use a permutation of 1..{len(items)} (e.g. 2,1,3) or '|'-separated items.",
                    ))
                    correct_order = []
            payload["items"] = items
            payload["correctOrder"] = correct_order

        normalized_questions.append({
            "title": prompt[:180],
            "qType": qtype,
            "topicTag": q["topicTag"],
            "difficulty": q["difficulty"],
            "points": points,
            "payload": payload,
            "graderSpec": {},
        })

    blocking = [e for e in errors if e["severity"] == "error"]
    quiz_doc = {
        "kind": "quiz",
        "title": meta["title"],
        "app": meta["app"],
        "mode": meta["mode"],
        "description": meta["description"],
        "timeLimitSec": meta["timeLimitSec"],
        "questions": normalized_questions,
    }
    return {
        "valid": len(blocking) == 0,
        "kind": "quiz",
        "data": quiz_doc,
        "errors": errors,
        "understanding": build_machine_understanding("quiz", quiz_doc),
    }


# ---------------------------------------------------------------------------
# 6. Parse Practice Outline (Excel / Word / PowerPoint)
# ---------------------------------------------------------------------------
def parse_practice_outline(
    text: str,
    known_sheets: list[str] | None = None,
    known_files: list[str] | None = None,
) -> dict[str, Any]:
    catalog = get_check_catalog()
    by_type = catalog["byType"]
    errors: list[dict[str, Any]] = []

    raw_lines = normalize_line_envelope(text).replace("\r\n", "\n").replace("\r", "\n").split("\n")
    exam: dict[str, Any] = {
        "id": "",
        "title": "",
        "app": "",
        "durationMinutes": 50,
        "passingScore": 700,
        "projects": [],
    }
    meta_fmt = {"decimalSep": "", "formulaSep": "", "dateFormat": ""}

    cur_proj: dict[str, Any] | None = None
    cur_task: dict[str, Any] | None = None
    cur_chk: dict[str, Any] | None = None
    in_block = False
    block_field = ""
    block_start_line = 0
    block_lines: list[str] = []
    seen_proj_ids: set[str] = set()
    seen_task_ids: set[tuple[str, str]] = set()

    def flush_block():
        nonlocal in_block, block_field, block_lines
        joined = "\n".join(block_lines)
        if block_field == "overview" and cur_proj is not None:
            cur_proj["overview"] = joined
        elif block_field == "task" and cur_task is not None:
            cur_task["text"] = (cur_task["text"] + "\n" + joined).strip() if cur_task["text"] else joined
        elif block_field == "solution" and cur_task is not None:
            cur_task["solution"] = joined
        elif block_field == "hint" and cur_task is not None:
            cur_task["hints"].append(joined)
        in_block = False
        block_field = ""
        block_lines = []

    for line_no, raw in enumerate(raw_lines, start=1):
        if in_block:
            if raw.strip() == ">>>":
                flush_block()
            else:
                block_lines.append(raw)
            continue

        stripped = raw.strip()
        if not stripped or stripped.startswith("#") or stripped.startswith("//") or stripped == "---":
            continue

        kv = _split_kv_line(raw)
        if kv is None:
            errors.append(make_error(
                "E_PARSE_BAD_LINE", line_no, "",
                f"Dòng {line_no} không đúng dạng 'Khóa: giá trị'.",
                f"Line {line_no} does not match 'Key: value' format.",
                "Viết lại theo dạng 'Khóa: giá trị' hoặc thêm '#' ở đầu nếu là chú thích.",
                "Rewrite as 'Key: value' or prefix comments with '#'.",
            ))
            continue

        raw_k, raw_v = kv
        canon = PRACTICE_KEYS.get(normalize_syntax_key(raw_k))
        if canon is None:
            errors.append(make_error(
                "E_PARSE_UNKNOWN_KEY", line_no, raw_k.strip(),
                f"Không nhận ra khóa '{raw_k.strip()}' ở dòng {line_no}.",
                f"Unknown key '{raw_k.strip()}' at line {line_no}.",
                "Chỉ dùng các khóa cố định của dàn ý Thực hành (Tiêu đề, Môn, Project, File gốc, Câu, Loại kiểm tra, Trang, Ô, Vùng, Mong đợi, Điểm, Gợi ý...).",
                "Use only fixed Practice outline keys (Title, App, Project, Template, Task, CheckType, Sheet, Cell, Range, Expected, Points, Hint...).",
            ))
            continue

        val = raw_v.strip()
        if val == "<<<":
            in_block = True
            block_field = canon
            block_start_line = line_no
            block_lines = []
            continue

        if canon == "project":
            pid = f"p{len(exam['projects']) + 1}"
            if pid in seen_proj_ids:
                errors.append(make_error("E_PARSE_DUP_ID", line_no, "projectId", f"Trùng mã project '{pid}'.", f"Duplicate project ID '{pid}'.", "Đặt 'Mã project:' riêng biệt.", "Assign a unique 'ProjectId:'."))
            seen_proj_ids.add(pid)
            cur_proj = {"id": pid, "title": val, "template": "", "solved": "", "overview": "", "tasks": [], "_line": line_no}
            cur_task = None
            cur_chk = None
            exam["projects"].append(cur_proj)
            continue

        if canon == "task":
            if cur_proj is None:
                errors.append(make_error("E_PARSE_ORPHAN_FIELD", line_no, "task", "Dòng 'Câu:' nằm ngoài 'Project:'.", "'Task:' appeared before any 'Project:'.", "Khai báo 'Project: ...' trước khi thêm 'Câu:'.", "Declare 'Project: ...' before adding 'Task:'."))
                continue
            tid = f"t{len(cur_proj['tasks']) + 1}"
            cur_task = {"id": tid, "text": val, "objective": "", "hints": [], "solution": "", "checks": [], "_line": line_no}
            cur_chk = None
            cur_proj["tasks"].append(cur_task)
            continue

        if canon == "check" or canon == "checkType":
            if cur_task is None:
                errors.append(make_error("E_PARSE_ORPHAN_FIELD", line_no, canon, f"Dòng '{raw_k.strip()}:' nằm ngoài 'Câu:'.", f"'{raw_k.strip()}:' appeared before any 'Task:'.", "Thêm dòng 'Câu: ...' trước.", "Add a 'Task: ...' line first."))
                continue
            if canon == "check" or cur_chk is None or (cur_chk.get("type") and canon == "checkType"):
                cur_chk = {"type": val if canon == "checkType" else "", "points": 1.0, "tolerance": 1e-6, "_line": line_no}
                cur_task["checks"].append(cur_chk)
            else:
                cur_chk["type"] = val
            continue

        # Header fields (before any project)
        if cur_proj is None:
            if canon == "id":
                exam["id"] = val
            elif canon == "title":
                exam["title"] = val
            elif canon == "app":
                low = normalize_syntax_key(val)
                if low not in VALID_APPS:
                    errors.append(make_error("E_VAL_WRONG_SUBJECT", line_no, "app", f"Môn '{val}' không hợp lệ.", f"Invalid app '{val}'.", "Chọn: excel | word | powerpoint.", "Use: excel | word | powerpoint."))
                else:
                    exam["app"] = low
            elif canon == "durationMinutes":
                if not val.isdigit() or not (1 <= int(val) <= 600):
                    errors.append(make_error("E_VAL_BAD_TIME", line_no, "durationMinutes", f"Thời lượng '{val}' không hợp lệ (1–600 phút).", f"Invalid duration '{val}' (1–600 min).", "Nhập số nguyên 1–600.", "Enter an integer 1–600."))
                else:
                    exam["durationMinutes"] = int(val)
            elif canon == "passingScore":
                if not val.isdigit() or not (100 <= int(val) <= 1000):
                    errors.append(make_error("E_VAL_BAD_POINTS", line_no, "passingScore", f"Mốc đạt '{val}' phải từ 100 đến 1000.", f"passingScore '{val}' must be 100–1000.", "Dùng mặc định 700.", "Use default 700."))
                else:
                    exam["passingScore"] = int(val)
            elif canon == "decimalSep":
                if val in (".", ","):
                    meta_fmt["decimalSep"] = val
                else:
                    errors.append(make_error("E_VAL_BAD_DECIMAL", line_no, "decimalSep", f"Dấu thập phân '{val}' không hợp lệ.", f"Invalid decimalSep '{val}'.", "Chỉ dùng '.' hoặc ','.", "Use '.' or ','."))
            elif canon == "formulaSep":
                if val in (";", ","):
                    meta_fmt["formulaSep"] = val
                else:
                    errors.append(make_error("E_VAL_BAD_FORMULA_SEP", line_no, "formulaSep", f"Dấu ngăn đối số '{val}' không hợp lệ.", f"Invalid formulaSep '{val}'.", "Chỉ dùng ',' hoặc ';'.", "Use ',' or ';'."))
            elif canon == "dateFormat":
                if val.lower() in ("dd/mm", "mm/dd", "yyyy-mm-dd"):
                    meta_fmt["dateFormat"] = val.lower()
                else:
                    errors.append(make_error("E_VAL_BAD_DATEFMT", line_no, "dateFormat", f"Định dạng ngày '{val}' không hợp lệ.", f"Invalid dateFormat '{val}'.", "Chọn: dd/mm | mm/dd | yyyy-mm-dd.", "Use: dd/mm | mm/dd | yyyy-mm-dd."))
            continue

        # Project fields (before task)
        if cur_task is None:
            if canon == "projectId":
                if val in seen_proj_ids and val != cur_proj["id"]:
                    errors.append(make_error("E_PARSE_DUP_ID", line_no, "projectId", f"Trùng mã project '{val}'.", f"Duplicate project ID '{val}'.", "Đặt mã project khác.", "Use a unique project ID."))
                seen_proj_ids.discard(cur_proj["id"])
                cur_proj["id"] = val
                seen_proj_ids.add(val)
            elif canon == "template":
                cur_proj["template"] = val
            elif canon == "solved":
                cur_proj["solved"] = val
            elif canon == "overview":
                cur_proj["overview"] = val
            continue

        # Check fields (when inside check)
        if cur_chk is not None and canon in ("sheet", "cell", "range", "target", "property", "expected", "accept", "value", "color", "format", "chartType", "tolerance", "points", "hint"):
            raw_keep = raw_v[1:] if raw_v.startswith(" ") else raw_v
            if canon == "sheet":
                cur_chk["sheet"] = _unquote_if_wrapped(raw_keep)
            elif canon == "cell":
                cur_chk["cell"] = val
            elif canon == "range":
                cur_chk["range"] = val
            elif canon == "target":
                cur_chk["target"] = val
            elif canon == "property":
                cur_chk["property"] = val
            elif canon == "expected":
                cur_chk["expected"] = raw_keep
            elif canon == "accept":
                cur_chk.setdefault("accept", []).extend([p for p in raw_keep.split("|") if p != ""])
            elif canon == "value":
                cur_chk["value"] = raw_keep
            elif canon == "color":
                cur_chk["color"] = val.lstrip("#")
            elif canon == "format":
                cur_chk["format"] = raw_keep
            elif canon == "chartType":
                cur_chk["chartType"] = val
            elif canon == "hint":
                cur_chk["hint"] = raw_keep
            elif canon == "tolerance":
                num, err = _parse_strict_number(val, meta_fmt["decimalSep"])
                if err or num is None or num < 0:
                    errors.append(make_error("E_VAL_AMBIGUOUS_NUMBER" if err == "ambiguous_decimal" else "E_VAL_BAD_NUMBER", line_no, "tolerance", f"Sai số '{val}' không hợp lệ hoặc hai nghĩa dấu thập phân.", f"Invalid or ambiguous tolerance '{val}'.", "Khai báo 'Thập phân: .' hoặc ',' ở đầu dàn ý và nhập số >= 0.", "Declare decimal separator in header and enter a number >= 0."))
                else:
                    cur_chk["tolerance"] = num
            elif canon == "points":
                num, err = _parse_strict_number(val, meta_fmt["decimalSep"])
                if err or num is None or num <= 0:
                    errors.append(make_error("E_VAL_BAD_POINTS", line_no, "points", f"Điểm '{val}' phải > 0.", f"Points '{val}' must be > 0.", "Nhập số dương (vd: 1 hoặc 2.5).", "Enter a positive number (e.g. 1 or 2.5)."))
                else:
                    cur_chk["points"] = num
            continue

        # Task fields
        if canon == "taskId":
            cur_task["id"] = val
        elif canon == "objective":
            cur_task["objective"] = val
        elif canon == "hint":
            cur_task["hints"].append(raw_v[1:] if raw_v.startswith(" ") else raw_v)
        elif canon == "solution":
            cur_task["solution"] = raw_v[1:] if raw_v.startswith(" ") else raw_v

    if in_block:
        errors.append(make_error("E_PARSE_UNCLOSED_BLOCK", block_start_line, block_field, f"Khối '<<<' dòng {block_start_line} chưa đóng bằng '>>>'.", f"Block '<<<' at line {block_start_line} not closed with '>>>'.", "Thêm dòng '>>>'.", "Add a closing '>>>' line."))

    # Strict validation of assembled practice exam
    validate_errors = validate_practice_exam_strict(
        exam,
        known_sheets=known_sheets,
        known_files=known_files,
        decimal_sep=meta_fmt["decimalSep"],
        formula_sep=meta_fmt["formulaSep"],
        date_format=meta_fmt["dateFormat"],
    )
    errors.extend(validate_errors)

    # Strip internal _line metadata before returning clean schema JSON
    clean_projects = []
    for p in exam["projects"]:
        cp = {k: v for k, v in p.items() if not k.startswith("_")}
        cp["tasks"] = []
        for t in p["tasks"]:
            ct = {k: v for k, v in t.items() if not k.startswith("_")}
            ct["checks"] = [{k: v for k, v in c.items() if not k.startswith("_")} for c in t["checks"]]
            cp["tasks"].append(ct)
        clean_projects.append(cp)
    clean_exam = {**exam, "projects": clean_projects}

    blocking = [e for e in errors if e["severity"] == "error"]
    return {
        "valid": len(blocking) == 0,
        "kind": "practice",
        "data": clean_exam,
        "errors": errors,
        "understanding": build_machine_understanding("practice", clean_exam),
    }


def validate_practice_exam_strict(
    exam: dict[str, Any],
    known_sheets: list[str] | None = None,
    known_files: list[str] | None = None,
    decimal_sep: str = "",
    formula_sep: str = "",
    date_format: str = "",
) -> list[dict[str, Any]]:
    """Strict structured validation against Core/CheckSpecs.cs + optional starter file references."""
    catalog = get_check_catalog()
    by_type = catalog["byType"]
    errors: list[dict[str, Any]] = []

    app_norm = (exam.get("app") or "").strip().lower()
    if app_norm not in VALID_APPS:
        errors.append(make_error(
            "E_VAL_WRONG_SUBJECT", 1, "app",
            f"Thiếu hoặc sai môn thi ('{exam.get('app') or ''}').",
            f"Missing or invalid exam subject ('{exam.get('app') or ''}').",
            "Chọn đúng một trong: excel | word | powerpoint.",
            "Choose one of: excel | word | powerpoint.",
        ))
    if not (exam.get("title") or "").strip():
        errors.append(make_error(
            "E_VAL_REQUIRED", 1, "title",
            "Thiếu tiêu đề đề thực hành.",
            "Missing practical exam title.",
            "Nhập dòng 'Tiêu đề: ...'.",
            "Provide 'Title: ...'.",
        ))
    projects = exam.get("projects") or []
    if not projects:
        errors.append(make_error(
            "E_VAL_REQUIRED", 1, "projects",
            "Đề thực hành phải có ít nhất 1 Project.",
            "Practical exam must contain at least 1 Project.",
            "Thêm 'Project: <tên>' kèm file gốc và các câu hỏi.",
            "Add a 'Project: <name>' with starter file and tasks.",
        ))

    sheet_set = {s for s in (known_sheets or [])}
    file_set = {f.lower() for f in (known_files or [])}

    for p_idx, proj in enumerate(projects, 1):
        pln = int(proj.get("_line") or 0)
        tpl = (proj.get("template") or "").strip()
        if known_files is not None and tpl and tpl.lower() not in file_set:
            errors.append(make_error(
                "E_REF_FILE_MISSING", pln, "template",
                f"Project {p_idx}: không tìm thấy file gốc '{tpl}'.",
                f"Project {p_idx}: starter file '{tpl}' was not found.",
                "Tải lên đúng file gốc hoặc sửa tên ở dòng 'File gốc:'.",
                "Upload the matching starter file or fix 'Template:'.",
            ))

        tasks = proj.get("tasks") or []
        if not tasks:
            errors.append(make_error(
                "E_VAL_REQUIRED", pln, "tasks",
                f"Project {p_idx}: chưa có câu hỏi nào.",
                f"Project {p_idx}: contains no tasks.",
                "Thêm ít nhất 1 dòng 'Câu: ...'.",
                "Add at least 1 'Task: ...' block.",
            ))

        for t_idx, task in enumerate(tasks, 1):
            tln = int(task.get("_line") or pln)
            if not (task.get("text") or "").strip():
                errors.append(make_error(
                    "E_VAL_REQUIRED", tln, "task",
                    f"P{p_idx} Câu {t_idx}: thiếu nội dung đề bài.",
                    f"P{p_idx} Task {t_idx}: missing task prompt.",
                    "Điền nội dung câu đề.",
                    "Enter task instructions.",
                ))
            checks = task.get("checks") or []
            if not checks:
                errors.append(make_error(
                    "E_VAL_REQUIRED", tln, "checks",
                    f"P{p_idx} Câu {t_idx}: chưa có tiêu chí kiểm tra (Check).",
                    f"P{p_idx} Task {t_idx}: has no grading checks.",
                    "Thêm ít nhất 1 dòng 'Loại kiểm tra: ...' kèm tham số.",
                    "Add at least 1 'CheckType: ...' with required fields.",
                ))
            for c_idx, chk in enumerate(checks, 1):
                cln = int(chk.get("_line") or tln)
                ctype = (chk.get("type") or "").strip()
                if not ctype:
                    errors.append(make_error(
                        "E_VAL_REQUIRED", cln, "checkType",
                        f"P{p_idx} Câu {t_idx} Check {c_idx}: thiếu 'Loại kiểm tra'.",
                        f"P{p_idx} Task {t_idx} Check {c_idx}: missing 'CheckType'.",
                        "Chọn loại kiểm tra từ danh sách bộ chấm.",
                        "Select a check type from the grader catalog.",
                    ))
                    continue
                spec = by_type.get(ctype)
                if spec is None:
                    errors.append(make_error(
                        "E_VAL_UNKNOWN_TYPE", cln, "checkType",
                        f"P{p_idx} Câu {t_idx} Check {c_idx}: loại kiểm tra '{ctype}' không tồn tại trong bộ chấm.",
                        f"P{p_idx} Task {t_idx} Check {c_idx}: unknown check type '{ctype}'.",
                        "Chỉ dùng mã có trong bảng CheckSpecs.cs (tải danh sách từ nút Sao chép prompt).",
                        "Use only types listed in CheckSpecs.cs.",
                    ))
                    continue
                if app_norm in VALID_APPS and spec["app"] != app_norm:
                    errors.append(make_error(
                        "E_VAL_WRONG_SUBJECT", cln, "checkType",
                        f"P{p_idx} Câu {t_idx}: '{ctype}' thuộc môn {spec['app'].upper()}, không dùng được cho đề {app_norm.upper()}.",
                        f"P{p_idx} Task {t_idx}: '{ctype}' belongs to {spec['app'].upper()}, incompatible with {app_norm.upper()}.",
                        f"Chọn loại kiểm tra thuộc môn {app_norm.upper()}.",
                        f"Pick a check type belonging to {app_norm.upper()}.",
                    ))

                # Required fields (supports "A|B")
                for req_expr in spec["required"]:
                    alts = [a.strip() for a in req_expr.split("|")]
                    def _has_field(fname: str) -> bool:
                        key = fname[0].lower() + fname[1:]
                        v = chk.get(key)
                        if v is None:
                            return False
                        if isinstance(v, list):
                            return len(v) > 0
                        return str(v).strip() != ""
                    if not any(_has_field(a) for a in alts):
                        errors.append(make_error(
                            "E_VAL_REQUIRED", cln, req_expr,
                            f"P{p_idx} Câu {t_idx} Check '{ctype}': thiếu trường bắt buộc '{req_expr}'.",
                            f"P{p_idx} Task {t_idx} Check '{ctype}': missing required field '{req_expr}'.",
                            f"Điền ít nhất một trong các trường: {req_expr}.",
                            f"Provide at least one of: {req_expr}.",
                        ))

                # Reference validation (sheet names with spaces allowed, cell/range syntax)
                sh = (chk.get("sheet") or "").strip()
                if known_sheets is not None and sh and sh not in sheet_set:
                    errors.append(make_error(
                        "E_REF_SHEET_MISSING", cln, "sheet",
                        f"P{p_idx} Câu {t_idx}: sheet '{sh}' không tồn tại trong file gốc ({', '.join(known_sheets)}).",
                        f"P{p_idx} Task {t_idx}: sheet '{sh}' does not exist in starter workbook.",
                        "Kiểm tra chính xác tên sheet (kể cả dấu cách và chữ hoa/thường).",
                        "Verify exact sheet name (including spaces and casing).",
                    ))
                cell_ref = (chk.get("cell") or "").strip()
                if cell_ref and not CELL_REF_RE.match(cell_ref):
                    errors.append(make_error(
                        "E_REF_CELL_INVALID", cln, "cell",
                        f"P{p_idx} Câu {t_idx}: địa chỉ ô '{cell_ref}' không hợp lệ.",
                        f"P{p_idx} Task {t_idx}: invalid cell reference '{cell_ref}'.",
                        "Nhập dạng A1, B4 hoặc $D$10.",
                        "Use format A1, B4, or $D$10.",
                    ))
                rng_ref = (chk.get("range") or "").strip()
                if rng_ref and not RANGE_REF_RE.match(rng_ref):
                    errors.append(make_error(
                        "E_REF_CELL_INVALID", cln, "range",
                        f"P{p_idx} Câu {t_idx}: vùng '{rng_ref}' không hợp lệ.",
                        f"P{p_idx} Task {t_idx}: invalid range reference '{rng_ref}'.",
                        "Nhập dạng A1:D10 hoặc 'Sales Q1'!A1:D10.",
                        "Use format A1:D10 or 'Sales Q1'!A1:D10.",
                    ))

                # Ambiguity checks on expected/formula
                exp = str(chk.get("expected") or "")
                if exp:
                    if _check_date_ambiguity(exp, date_format):
                        errors.append(make_error(
                            "E_VAL_AMBIGUOUS_DATE", cln, "expected",
                            f"P{p_idx} Câu {t_idx}: ngày '{exp}' hai nghĩa (dd/mm hay mm/dd?).",
                            f"P{p_idx} Task {t_idx}: ambiguous date '{exp}'.",
                            "Khai báo 'Ngày: dd/mm' hoặc 'Ngày: mm/dd' (hoặc dùng yyyy-mm-dd).",
                            "Declare date format in header or use yyyy-mm-dd.",
                        ))
                    if _check_formula_sep_ambiguity(exp, formula_sep):
                        errors.append(make_error(
                            "E_VAL_AMBIGUOUS_FORMULA_SEP", cln, "expected",
                            f"P{p_idx} Câu {t_idx}: công thức '{exp}' có cả ',' và ';' nên không rõ dấu ngăn đối số.",
                            f"P{p_idx} Task {t_idx}: formula '{exp}' mixes ',' and ';'.",
                            "Khai báo 'Ngăn đối số: ,' hoặc ';' ở đầu dàn ý.",
                            "Declare 'FormulaSep: ,' or ';' in the outline header.",
                        ))
                    if not decimal_sep and AMBIGUOUS_DEC_RE.match(exp):
                        errors.append(make_error(
                            "E_VAL_AMBIGUOUS_NUMBER", cln, "expected",
                            f"P{p_idx} Câu {t_idx}: số '{exp}' hai nghĩa dấu ',' (thập phân hay hàng nghìn?).",
                            f"P{p_idx} Task {t_idx}: ambiguous number '{exp}' (decimal vs thousands separator?).",
                            "Khai báo 'Thập phân: ,' hoặc 'Thập phân: .' ở đầu dàn ý.",
                            "Declare 'Decimal: .' or 'Decimal: ,' in the outline header.",
                        ))
    return errors


# ---------------------------------------------------------------------------
# 7. "Máy hiểu như sau" (Machine Understanding Preview)
# ---------------------------------------------------------------------------
def build_machine_understanding(kind: str, doc: dict[str, Any]) -> list[dict[str, Any]]:
    rows: list[dict[str, Any]] = []
    if kind == "quiz":
        for i, q in enumerate(doc.get("questions") or [], 1):
            p = q.get("payload") or {}
            qt = q.get("qType")
            if qt in ("mcq_single", "mcq_multi", "true_false"):
                opts = p.get("options") or []
                corr = [f"#{k+1} ({opts[k]})" for k in (p.get("correctIndices") or []) if 0 <= k < len(opts)]
                summary = f"So khớp đáp án chọn đúng tập: {', '.join(corr) or '(chưa có)'}"
            elif qt == "short_text":
                cs = "có phân biệt HOA/thường" if p.get("caseSensitive") else "không phân biệt HOA/thường"
                summary = f"Khớp chính xác 1 trong {len(p.get('acceptedAnswers') or [])} chuỗi ({cs}): {' | '.join(p.get('acceptedAnswers') or [])}"
            elif qt == "order":
                summary = f"So khớp đúng thứ tự: {' -> '.join(p.get('correctOrder') or [])}"
            else:
                summary = str(qt)
            rows.append({
                "index": i,
                "title": q.get("title") or "",
                "type": qt,
                "points": q.get("points") or 1000,
                "gradingRule": summary,
            })
        return rows

    # Practice
    catalog = get_check_catalog()["byType"]
    for p_idx, proj in enumerate(doc.get("projects") or [], 1):
        for t_idx, task in enumerate(proj.get("tasks") or [], 1):
            chk_lines = []
            for c in task.get("checks") or []:
                ct = c.get("type") or "?"
                lbl = catalog.get(ct, {}).get("label", ct)
                loc = " ".join(x for x in [
                    f"sheet='{c['sheet']}'" if c.get("sheet") else "",
                    f"cell={c['cell']}" if c.get("cell") else "",
                    f"range={c['range']}" if c.get("range") else "",
                    f"target={c['target']}" if c.get("target") else "",
                    f"prop={c['property']}" if c.get("property") else "",
                    f"expected={c['expected']}" if c.get("expected") not in (None, "") else "",
                    f"value={c['value']}" if c.get("value") not in (None, "") else "",
                ] if x)
                chk_lines.append(f"[{ct}] {lbl} ({loc}) — {c.get('points', 1)}đ")
            rows.append({
                "index": f"P{p_idx}.T{t_idx}",
                "title": task.get("text") or "",
                "type": "practice_task",
                "points": sum(float(c.get("points") or 1) for c in (task.get("checks") or [])),
                "gradingRule": "; ".join(chk_lines) or "(chưa có check)",
            })
    return rows


# ---------------------------------------------------------------------------
# 8. Schema-Driven Prompt Generator (for external chatbots — ZERO AI API calls)
# ---------------------------------------------------------------------------
def build_external_prompt(kind: str, app: str = "excel") -> str:
    app_norm = (app or "excel").lower()
    if kind == "quiz":
        return (
            "Bạn là trợ lý soạn đề Quiz cho CertiLab. Hãy xuất đúng định dạng dàn ý văn bản sau, "
            "KHÔNG thêm JSON, KHÔNG bỏ trống trường bắt buộc, KHÔNG tự đoán đáp án.\n\n"
            "CÁC LOẠI CÂU HỖ TRỢ (bắt buộc ghi rõ):\n"
            "- mcq_single: trắc nghiệm 1 đáp án đúng (ít nhất 2 'Lựa chọn:', 1 'Đáp án:' dạng số 1..N hoặc A-F)\n"
            "- mcq_multi: trắc nghiệm nhiều đáp án đúng (ví dụ 'Đáp án: 1,3')\n"
            "- true_false: đúng/sai (mặc định Đúng / Sai, 'Đáp án: 1' hoặc '2')\n"
            "- short_text: điền từ ngắn ('Đáp án:' ngăn cách bằng '|', tùy chọn 'Phân biệt hoa thường: có/không')\n"
            "- order: sắp xếp ('Mục:' theo danh sách, bắt buộc 'Thứ tự đúng: 2,1,3' hoặc '|')\n\n"
            "CÚ PHÁP MẪU:\n"
            "Tiêu đề: [Tên bộ đề]\n"
            "Môn: " + app_norm + "\n"
            "Chế độ: live\n"
            "Thời gian: 25\n"
            "Thập phân: .\n"
            "Ngày: dd/mm\n\n"
            "Câu hỏi: [Nội dung câu 1]\n"
            "Loại: mcq_single\n"
            "Lựa chọn: [Phương án A]\n"
            "Lựa chọn: [Phương án B]\n"
            "Lựa chọn: [Phương án C]\n"
            "Lựa chọn: [Phương án D]\n"
            "Đáp án: 1\n"
            "Giải thích: [Giải thích ngắn]\n"
            "Điểm: 1000\n"
            "Chủ đề: MO-210\n"
            "Độ khó: easy\n"
        )

    catalog = get_check_catalog()
    checks = catalog["byApp"].get(app_norm, catalog["byApp"]["excel"])
    lines = [
        f"Bạn là trợ lý soạn đề thực hành CertiLab môn {app_norm.upper()}.",
        "Hãy xuất ĐÚNG định dạng dàn ý văn bản bên dưới. KHÔNG viết JSON, KHÔNG tự tạo loại kiểm tra ngoài danh sách.",
        "Lưu ý giới hạn bộ chấm: không chấm theo ý hiểu tự do của câu văn; chỉ chấm bằng các loại kiểm tra có cấu trúc bên dưới.",
        "- Với Excel: modelProperty chưa đọc được công thức DAX nhị phân; imageMatch chỉ chấm được trong Excel thật.",
        "- Nếu công thức có dấu ',' và ';' hãy khai báo rõ 'Ngăn đối số: ,' hoặc ';'.",
        "- Nếu có ngày dạng dd/mm hoặc mm/dd hãy khai báo rõ 'Ngày: dd/mm' hoặc 'mm/dd'.",
        "",
        f"DANH SÁCH {len(checks)} LOẠI KIỂM TRA HỢP LỆ (sinh trực tiếp từ Core/CheckSpecs.cs):",
    ]
    for c in checks:
        req = ", ".join(c["required"]) if c["required"] else "(tùy chọn)"
        lines.append(f"- {c['type']} — {c['label']} | Bắt buộc: {req}")
    lines.extend([
        "",
        "CÚ PHÁP MẪU:",
        "Tiêu đề: [Tên đề thực hành]",
        f"Môn: {app_norm}",
        "Thời lượng: 50",
        "Mốc đạt: 700",
        "Thập phân: .",
        "Ngày: dd/mm",
        "",
        "Project: [Tên dự án 1]",
        "File gốc: starter.xlsx" if app_norm == "excel" else ("File gốc: starter.docx" if app_norm == "word" else "File gốc: starter.pptx"),
        "File đáp án: solved.xlsx" if app_norm == "excel" else ("File đáp án: solved.docx" if app_norm == "word" else "File đáp án: solved.pptx"),
        "Câu: [Nội dung câu đề cho học viên đọc]",
        "Mục tiêu: MO210.4.1" if app_norm == "excel" else ("Mục tiêu: MO110.1.1" if app_norm == "word" else "Mục tiêu: MO310.1.1"),
        "Gợi ý: [Gợi ý ngắn nếu có]",
        "Loại kiểm tra: " + ("cellValue" if app_norm == "excel" else ("wordParagraphStyle" if app_norm == "word" else "pptSlideHidden")),
        "Trang: Sheet1" if app_norm == "excel" else "Đối tượng: 1",
        "Ô: B5" if app_norm == "excel" else "",
        "Mong đợi: 150" if app_norm == "excel" else ("Heading1" if app_norm == "word" else ""),
        "Giá trị: true" if app_norm == "powerpoint" else "",
        "Điểm: 1",
    ])
    return "\n".join(x for x in lines if x is not None and x != "")


# ---------------------------------------------------------------------------
# 9. Downloadable Samples & Blank Outlines
# ---------------------------------------------------------------------------
SAMPLE_QUIZ_OUTLINE = """Tiêu đề: Đề Quiz mẫu đầy đủ 5 loại câu (CertiLab)
Môn: excel
Chế độ: live
Thời gian: 25
Thập phân: .
Ngày: dd/mm

# 1. Trắc nghiệm 1 đáp án
Câu hỏi: Hàm nào tính tổng một vùng ô trong Excel?
Loại: mcq_single
Lựa chọn: SUM
Lựa chọn: AVERAGE
Lựa chọn: COUNT
Lựa chọn: MAX
Đáp án: 1
Giải thích: SUM cộng toàn bộ các giá trị số trong vùng ô.
Điểm: 1000
Chủ đề: MO-210
Độ khó: easy

# 2. Trắc nghiệm nhiều đáp án
Câu hỏi: Những hàm nào thuộc nhóm hàm thống kê có điều kiện?
Loại: mcq_multi
Lựa chọn: SUMIF
Lựa chọn: COUNTIF
Lựa chọn: VLOOKUP
Lựa chọn: AVERAGEIF
Đáp án: 1,2,4
Giải thích: SUMIF, COUNTIF và AVERAGEIF đều lọc theo điều kiện.
Điểm: 1000
Chủ đề: MO-210
Độ khó: medium

# 3. Đúng / Sai
Câu hỏi: Nhấn phím F4 trong thanh công thức chuyển đổi tham chiếu tương đối sang tuyệt đối ($A$1).
Loại: true_false
Đáp án: 1
Giải thích: Phím F4 xoay vòng A1 -> $A$1 -> A$1 -> $A1.
Điểm: 1000
Chủ đề: MO-210
Độ khó: easy

# 4. Điền từ ngắn (giữ số 0 đứng đầu & phân biệt hoa thường)
Câu hỏi: Nhập mã phòng ban viết HOA gồm 3 ký tự bắt đầu bằng số 0 (ví dụ mẫu):
Loại: short_text
Đáp án: 00A|00B
Phân biệt hoa thường: có
Giải thích: Hệ thống giữ nguyên số 0 đứng đầu và kiểm tra chữ HOA.
Điểm: 1000
Chủ đề: MO-210
Độ khó: medium

# 5. Sắp xếp thứ tự
Câu hỏi: Sắp xếp các bước tạo bảng Excel Table từ vùng dữ liệu:
Loại: order
Mục: Chọn một ô trong vùng dữ liệu
Mục: Vào thẻ Insert chọn Table
Mục: Xác nhận My table has headers và nhấn OK
Thứ tự đúng: 1,2,3
Giải thích: Thực hiện tuần tự 3 bước để tạo Table chuẩn.
Điểm: 1000
Chủ đề: MO-210
Độ khó: easy
"""

BLANK_QUIZ_OUTLINE = """Tiêu đề: 
Môn: excel
Chế độ: live
Thời gian: 25
Thập phân: .
Ngày: dd/mm

Câu hỏi: 
Loại: mcq_single
Lựa chọn: 
Lựa chọn: 
Lựa chọn: 
Lựa chọn: 
Đáp án: 
Giải thích: 
Điểm: 1000
Chủ đề: MO-210
Độ khó: easy
"""

SAMPLE_PRACTICE_OUTLINES: dict[str, str] = {
    "excel": """Tiêu đề: Đề thực hành Excel mẫu (MO-210)
Môn: excel
Thời lượng: 50
Mốc đạt: 700
Thập phân: .
Ngày: dd/mm

Project: Báo cáo doanh số Q1
File gốc: starter_sales.xlsx
File đáp án: solved_sales.xlsx
Mô tả: <<<
Hoàn thiện công thức tổng doanh thu và định dạng tiêu đề bảng báo cáo.
>>>

Câu: Tại ô D10 của sheet 'Sales Q1', dùng hàm SUM tính tổng vùng D2:D9.
Mục tiêu: MO210.4.1
Gợi ý: Đặt con trỏ ở D10 và gõ =SUM(D2:D9).
Loại kiểm tra: cellFormula
Trang: Sales Q1
Ô: D10
Mong đợi: =SUM(D2:D9)
Điểm: 1
Loại kiểm tra: cellValue
Trang: Sales Q1
Ô: D10
Mong đợi: 360
Điểm: 1
""",
    "word": """Tiêu đề: Đề thực hành Word mẫu (MO-110)
Môn: word
Thời lượng: 50
Mốc đạt: 700

Project: Báo cáo tổng kết năm
File gốc: starter_report.docx
File đáp án: solved_report.docx

Câu: Chuyển hướng trang tài liệu sang nằm ngang (Landscape).
Mục tiêu: MO110.2.1
Gợi ý: Vào Layout -> Orientation -> Landscape.
Loại kiểm tra: wordPageSetup
Thuộc tính: orientation
Giá trị: landscape
Điểm: 1

Câu: Bật tính năng Track Changes cho tài liệu.
Mục tiêu: MO110.6.1
Loại kiểm tra: wordTrackChanges
Giá trị: true
Điểm: 1
""",
    "powerpoint": """Tiêu đề: Đề thực hành PowerPoint mẫu (MO-310)
Môn: powerpoint
Thời lượng: 50
Mốc đạt: 700

Project: Giới thiệu sản phẩm mới
File gốc: starter_deck.pptx
File đáp án: solved_deck.pptx

Câu: Ẩn slide số 3 khỏi chế độ trình chiếu.
Mục tiêu: MO310.2.1
Gợi ý: Nhấp chuột phải vào slide 3 -> Hide Slide.
Loại kiểm tra: pptSlideHidden
Đối tượng: 3
Giá trị: true
Điểm: 1

Câu: Đổi kích thước slide sang màn hình rộng Widescreen (16:9).
Mục tiêu: MO310.1.1
Loại kiểm tra: pptSlideSize
Mong đợi: widescreen
Điểm: 1
""",
}

BLANK_PRACTICE_OUTLINES: dict[str, str] = {
    "excel": """Tiêu đề: 
Môn: excel
Thời lượng: 50
Mốc đạt: 700
Thập phân: .
Ngày: dd/mm

Project: 
File gốc: starter.xlsx
File đáp án: solved.xlsx

Câu: 
Mục tiêu: 
Gợi ý: 
Loại kiểm tra: cellValue
Trang: Sheet1
Ô: A1
Mong đợi: 
Điểm: 1
""",
    "word": """Tiêu đề: 
Môn: word
Thời lượng: 50
Mốc đạt: 700

Project: 
File gốc: starter.docx
File đáp án: solved.docx

Câu: 
Mục tiêu: 
Gợi ý: 
Loại kiểm tra: wordTextContains
Mong đợi: 
Điểm: 1
""",
    "powerpoint": """Tiêu đề: 
Môn: powerpoint
Thời lượng: 50
Mốc đạt: 700

Project: 
File gốc: starter.pptx
File đáp án: solved.pptx

Câu: 
Mục tiêu: 
Gợi ý: 
Loại kiểm tra: pptSlideText
Đối tượng: 1
Mong đợi: 
Điểm: 1
""",
}


def get_authoring_samples() -> dict[str, Any]:
    return {
        "quiz": {
            "sampleOutline": SAMPLE_QUIZ_OUTLINE,
            "blankOutline": BLANK_QUIZ_OUTLINE,
            "prompt": build_external_prompt("quiz"),
        },
        "practice": {
            app: {
                "sampleOutline": SAMPLE_PRACTICE_OUTLINES[app],
                "blankOutline": BLANK_PRACTICE_OUTLINES[app],
                "prompt": build_external_prompt("practice", app),
            }
            for app in ("excel", "word", "powerpoint")
        },
    }
