"""Tests for unified Word, PowerPoint, and Excel Practical Live Game support."""
import io
import json
import sys
import zipfile
from pathlib import Path
from unittest.mock import MagicMock, patch

import pytest
from fastapi import HTTPException

SERVER_DIR = Path(__file__).resolve().parents[1]
if str(SERVER_DIR) not in sys.path:
    sys.path.insert(0, str(SERVER_DIR))

from grader_bridge import grade_task_workbook
from live_analytics import verify_office_document
from live_engine import _app_for_qtype, _ext_for_app, _is_practical_qtype
from live_routes import _detect_room_practical_app, _mime_for_office_ext, _sample_starter_bytes
from lms_routers.common import VALID_QTYPES, _infer_question_kind
from quiz_grader import reveal_payload, sanitize_question_for_client


def _make_ooxml_zip(required_part: str) -> bytes:
    buf = io.BytesIO()
    with zipfile.ZipFile(buf, "w", zipfile.ZIP_DEFLATED) as z:
        z.writestr("[Content_Types].xml", "<Types>" + ("x" * 120) + "</Types>")
        z.writestr(required_part, "<root>" + ("y" * 120) + "</root>")
    return buf.getvalue()


def test_qtype_helpers_and_validation():
    assert "word_task" in VALID_QTYPES
    assert "powerpoint_task" in VALID_QTYPES
    assert "excel_task" in VALID_QTYPES
    assert _infer_question_kind("word_task") == "practice"
    assert _infer_question_kind("powerpoint_task") == "practice"
    assert _infer_question_kind("excel_task") == "practice"
    assert _infer_question_kind("mcq_single") == "quiz"

    assert _app_for_qtype("word_task") == "word"
    assert _app_for_qtype("docx_task") == "word"
    assert _app_for_qtype("powerpoint_task") == "powerpoint"
    assert _app_for_qtype("ppt_task") == "powerpoint"
    assert _app_for_qtype("pptx_task") == "powerpoint"
    assert _app_for_qtype("excel_task") == "excel"
    assert _app_for_qtype("mcq_single") == ""

    assert _is_practical_qtype("word_task") is True
    assert _is_practical_qtype("powerpoint_task") is True
    assert _is_practical_qtype("mcq_single") is False
    assert _ext_for_app("word") == ".docx"
    assert _ext_for_app("powerpoint") == ".pptx"
    assert _ext_for_app("excel") == ".xlsx"


def test_verify_office_document_word_ppt_excel():
    docx_bytes = _make_ooxml_zip("word/document.xml")
    pptx_bytes = _make_ooxml_zip("ppt/presentation.xml")
    xlsx_bytes = _make_ooxml_zip("xl/workbook.xml")

    assert verify_office_document(docx_bytes, "word") == []
    assert verify_office_document(pptx_bytes, "powerpoint") == []
    assert verify_office_document(xlsx_bytes, "excel") == []

    # Cross-type mismatch MUST be rejected
    with pytest.raises(HTTPException) as exc_w:
        verify_office_document(pptx_bytes, "word")
    assert exc_w.value.status_code == 400

    with pytest.raises(HTTPException) as exc_p:
        verify_office_document(docx_bytes, "powerpoint")
    assert exc_p.value.status_code == 400

    with pytest.raises(HTTPException) as exc_bad:
        verify_office_document(b"not-a-zip", "word")
    assert exc_bad.value.status_code == 400


def test_route_helpers_mime_and_samples():
    assert _detect_room_practical_app(json.dumps([{"qType": "word_task"}])) == "word"
    assert _detect_room_practical_app(json.dumps([{"qType": "powerpoint_task"}])) == "powerpoint"
    assert _detect_room_practical_app(json.dumps([{"qType": "excel_task"}])) == "excel"
    assert _detect_room_practical_app(json.dumps([{"qType": "mcq_single"}])) == ""

    assert "wordprocessingml" in _mime_for_office_ext(".docx")
    assert "presentationml" in _mime_for_office_ext(".pptx")
    assert "spreadsheetml" in _mime_for_office_ext(".xlsx")

    word_sample = _sample_starter_bytes("word")
    ppt_sample = _sample_starter_bytes("powerpoint")
    assert word_sample is not None and len(word_sample) > 500
    assert ppt_sample is not None and len(ppt_sample) > 500
    verify_office_document(word_sample, "word")
    verify_office_document(ppt_sample, "powerpoint")


def test_quiz_grader_sanitizes_word_and_ppt_tasks():
    for qt in ("excel_task", "word_task", "powerpoint_task"):
        q = {
            "id": f"q_{qt}",
            "title": "Sample task",
            "qType": qt,
            "payload": {"prompt": "Do X", "promptEn": "Do X EN", "taskId": "t1", "expectedFormula": "=SUM(A1:A2)"},
        }
        san = sanitize_question_for_client(q, 0, 1)
        assert san["payload"]["taskId"] == "t1"
        assert san["payload"]["promptEn"] == "Do X EN"
        assert "expectedFormula" not in san["payload"]

        rev = reveal_payload(q)
        assert rev["expectedFormula"] == "=SUM(A1:A2)"


def test_grade_task_workbook_passes_app_flag(tmp_path: Path):
    doc = tmp_path / "sample.docx"
    doc.write_bytes(_make_ooxml_zip("word/document.xml"))

    mock_proc = MagicMock()
    mock_proc.returncode = 0
    mock_proc.stdout = json.dumps({"correct": True, "criteriaPassed": 2, "criteriaTotal": 2, "checks": []})
    mock_proc.stderr = ""

    with patch("grader_bridge.get_cli_cmd", return_value=["dotnet", "mospractice-cli.dll"]):
        with patch("grader_bridge.subprocess.run", return_value=mock_proc) as run_mock:
            res = grade_task_workbook(doc, task_spec={"id": "t1", "checks": []}, tmp_dir=tmp_path, app_kind="word")
            assert res["correct"] is True
            called_cmd = run_mock.call_args[0][0]
            assert "--app" in called_cmd
            assert called_cmd[called_cmd.index("--app") + 1] == "word"
