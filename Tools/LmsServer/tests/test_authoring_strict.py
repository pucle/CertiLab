"""Stage 3 strict authoring test suite (>= 55 tricky/invalid cases, zero silent guessing)."""
from __future__ import annotations

import json
import sys
import unicodedata
from pathlib import Path

import pytest

SERVER_DIR = Path(__file__).resolve().parent.parent
if str(SERVER_DIR) not in sys.path:
    sys.path.insert(0, str(SERVER_DIR))

import authoring_outline as ao  # noqa: E402


# ---------------------------------------------------------------------------
# 1. Catalog & Samples
# ---------------------------------------------------------------------------
def test_catalog_loaded_from_checkspecs():
    cat = ao.get_check_catalog()
    assert cat["total"] == 86
    assert len(cat["byApp"]["excel"]) == 44
    assert len(cat["byApp"]["word"]) == 21
    assert len(cat["byApp"]["powerpoint"]) == 21


def test_all_sample_outlines_parse_cleanly():
    samples = ao.get_authoring_samples()
    q_res = ao.parse_quiz_outline(samples["quiz"]["sampleOutline"])
    assert q_res["valid"] is True, q_res["errors"]
    assert len(q_res["data"]["questions"]) >= 5

    for app in ("excel", "word", "powerpoint"):
        p_res = ao.parse_practice_outline(samples["practice"][app]["sampleOutline"])
        assert p_res["valid"] is True, f"{app}: {p_res['errors']}"
        assert len(p_res["data"]["projects"]) >= 1


def test_generated_prompts_include_live_checks():
    for app, expected_check in (
        ("excel", "formulaUses"),
        ("word", "wordParagraphStyle"),
        ("powerpoint", "pptSlideHidden"),
    ):
        pr = ao.build_external_prompt("practice", app)
        assert expected_check in pr
    qpr = ao.build_external_prompt("quiz", "excel")
    assert "mcq_single" in qpr and "short_text" in qpr and "order" in qpr


# ---------------------------------------------------------------------------
# 2. >= 55 Tricky / Invalid Cases (NO silent bad output allowed)
# ---------------------------------------------------------------------------
def _q(body: str) -> dict:
    return ao.parse_quiz_outline(body)


def _p(body: str, known_sheets=None, known_files=None) -> dict:
    return ao.parse_practice_outline(body, known_sheets=known_sheets, known_files=known_files)


INVALID_QUIZ_CASES = [
    ("01_empty_text", ""),
    ("02_whitespace_only", "   \n\t\n  "),
    ("03_missing_title", "Câu hỏi: 1+1?\nLoại câu: mcq_single\nLựa chọn: 1\nLựa chọn: 2\nĐáp án: B"),
    ("04_no_questions", "Tiêu đề: Quiz rỗng\nChế độ: classic"),
    ("05_unknown_key", "Tiêu đề: T\nKhóa lạ: abc\nCâu hỏi: Q\nLoại câu: mcq_single\nLựa chọn: A\nLựa chọn: B\nĐáp án: A"),
    ("06_unknown_qtype", "Tiêu đề: T\nCâu hỏi: Q\nLoại câu: essay_ai\nLựa chọn: A\nLựa chọn: B\nĐáp án: A"),
    ("07_missing_qtype", "Tiêu đề: T\nCâu hỏi: Q\nLựa chọn: A\nLựa chọn: B\nĐáp án: A"),
    ("08_missing_answer_mcq", "Tiêu đề: T\nCâu hỏi: Q\nLoại câu: mcq_single\nLựa chọn: A\nLựa chọn: B"),
    ("09_single_option_only", "Tiêu đề: T\nCâu hỏi: Q\nLoại câu: mcq_single\nLựa chọn: Only\nĐáp án: A"),
    ("10_answer_out_of_range", "Tiêu đề: T\nCâu hỏi: Q\nLoại câu: mcq_single\nLựa chọn: A\nLựa chọn: B\nĐáp án: D"),
    ("11_mcq_single_two_answers", "Tiêu đề: T\nCâu hỏi: Q\nLoại câu: mcq_single\nLựa chọn: A\nLựa chọn: B\nLựa chọn: C\nĐáp án: A, B"),
    ("12_mcq_multi_no_answer", "Tiêu đề: T\nCâu hỏi: Q\nLoại câu: mcq_multi\nLựa chọn: A\nLựa chọn: B\nLựa chọn: C"),
    ("13_mcq_multi_bad_token", "Tiêu đề: T\nCâu hỏi: Q\nLoại câu: mcq_multi\nLựa chọn: A\nLựa chọn: B\nĐáp án: A, Z"),
    ("14_tf_bad_answer", "Tiêu đề: T\nCâu hỏi: Q\nLoại câu: true_false\nLựa chọn: Đúng\nLựa chọn: Sai\nĐáp án: Maybe"),
    ("15_short_text_no_answer", "Tiêu đề: T\nCâu hỏi: Hàm tính tổng?\nLoại câu: short_text"),
    ("16_order_single_item", "Tiêu đề: T\nCâu hỏi: Sắp xếp\nLoại câu: order\nLựa chọn: Bước 1\nĐáp án: 1"),
    ("17_order_mismatch_count", "Tiêu đề: T\nCâu hỏi: Sắp xếp\nLoại câu: order\nLựa chọn: A\nLựa chọn: B\nLựa chọn: C\nĐáp án: 1, 2"),
    ("18_bad_points_text", "Tiêu đề: T\nCâu hỏi: Q\nLoại câu: mcq_single\nLựa chọn: A\nLựa chọn: B\nĐáp án: A\nĐiểm: abc"),
    ("19_negative_points", "Tiêu đề: T\nCâu hỏi: Q\nLoại câu: mcq_single\nLựa chọn: A\nLựa chọn: B\nĐáp án: A\nĐiểm: -50"),
    ("20_zero_points", "Tiêu đề: T\nCâu hỏi: Q\nLoại câu: mcq_single\nLựa chọn: A\nLựa chọn: B\nĐáp án: A\nĐiểm: 0"),
    ("21_unclosed_multiline_block", "Tiêu đề: T\nCâu hỏi: <<<\nNội dung chưa đóng"),
    ("22_stray_line_without_colon", "Tiêu đề: T\nĐây là dòng văn tự do không có khóa\nCâu hỏi: Q\nLoại câu: mcq_single\nLựa chọn: A\nLựa chọn: B\nĐáp án: A"),
    ("23_invalid_mode", "Tiêu đề: T\nChế độ: battle_royale_fake\nCâu hỏi: Q\nLoại câu: mcq_single\nLựa chọn: A\nLựa chọn: B\nĐáp án: A"),
    ("24_ambiguous_date_short_text", "Tiêu đề: T\nCâu hỏi: Ngày?\nLoại câu: short_text\nĐáp án: 03/04/2026"),
    ("25_ambiguous_number_short_text", "Tiêu đề: T\nCâu hỏi: Giá?\nLoại câu: short_text\nĐáp án: 1,234"),
    ("26_duplicate_option_label", "Tiêu đề: T\nCâu hỏi: Q\nLoại câu: mcq_single\nLựa chọn: A\nLựa chọn: B\nĐáp án: 0"),
    ("27_missing_question_prompt", "Tiêu đề: T\nCâu hỏi:\nLoại câu: mcq_single\nLựa chọn: A\nLựa chọn: B\nĐáp án: A"),
    ("28_malformed_option_before_q", "Tiêu đề: T\nLựa chọn: Orphan"),
    ("29_malformed_answer_before_q", "Tiêu đề: T\nĐáp án: A"),
    ("30_bad_time_limit", "Tiêu đề: T\nCâu hỏi: Q\nLoại câu: mcq_single\nLựa chọn: A\nLựa chọn: B\nĐáp án: A\nThời gian: -5"),
    ("31_empty_title_value", "Tiêu đề:   \nCâu hỏi: Q\nLoại câu: mcq_single\nLựa chọn: A\nLựa chọn: B\nĐáp án: A"),
    ("32_order_duplicate_index", "Tiêu đề: T\nCâu hỏi: Sắp xếp\nLoại câu: order\nLựa chọn: A\nLựa chọn: B\nĐáp án: 1, 1"),
    ("33_unknown_key_english", "Title: T\nMagicAI: auto\nQuestion: Q\nType: mcq_single\nOption: A\nOption: B\nAnswer: A"),
    ("34_short_text_empty_pipe", "Tiêu đề: T\nCâu hỏi: Q\nLoại câu: short_text\nĐáp án: |"),
]


@pytest.mark.parametrize("case_id,text", INVALID_QUIZ_CASES)
def test_invalid_quiz_cases_blocked(case_id: str, text: str):
    res = _q(text)
    assert res["valid"] is False, f"{case_id} should have failed validation!"
    assert len(res["errors"]) >= 1
    e0 = res["errors"][0]
    assert e0.get("code") and e0.get("reasonVi") and e0.get("fixVi")


INVALID_PRACTICE_CASES = [
    ("35_p_empty", "", None, None),
    ("36_p_missing_app", "Tiêu đề: Đề X\nProject: P1\nCâu: Q1\nLoại kiểm tra: cellValue\nSheet: S1\nÔ: A1\nKết quả mong đợi: 10", None, None),
    ("37_p_invalid_app", "Tiêu đề: Đề X\nMôn: photoshop\nProject: P1\nCâu: Q1\nLoại kiểm tra: cellValue\nSheet: S1\nÔ: A1\nKết quả mong đợi: 10", None, None),
    ("38_p_missing_title", "Môn: excel\nProject: P1\nCâu: Q1\nLoại kiểm tra: cellValue\nSheet: S1\nÔ: A1\nKết quả mong đợi: 10", None, None),
    ("39_p_no_project", "Tiêu đề: Đề X\nMôn: excel", None, None),
    ("40_p_unknown_check", "Tiêu đề: Đề X\nMôn: excel\nProject: P1\nCâu: Q1\nLoại kiểm tra: magicAiCheck\nSheet: S1\nÔ: A1", None, None),
    ("41_p_cross_subject_word_in_excel", "Tiêu đề: Đề X\nMôn: excel\nProject: P1\nCâu: Q1\nLoại kiểm tra: wordParagraphStyle\nKết quả mong đợi: Heading1", None, None),
    ("42_p_cross_subject_excel_in_word", "Tiêu đề: Đề X\nMôn: word\nProject: P1\nCâu: Q1\nLoại kiểm tra: formulaUses\nSheet: S1\nÔ: A1\nKết quả mong đợi: SUM", None, None),
    ("43_p_cross_subject_word_in_ppt", "Tiêu đề: Đề X\nMôn: powerpoint\nProject: P1\nCâu: Q1\nLoại kiểm tra: wordTocExists", None, None),
    ("44_p_missing_required_cell", "Tiêu đề: Đề X\nMôn: excel\nProject: P1\nCâu: Q1\nLoại kiểm tra: cellValue\nSheet: S1\nKết quả mong đợi: 10", None, None),
    ("45_p_missing_required_sheet", "Tiêu đề: Đề X\nMôn: excel\nProject: P1\nCâu: Q1\nLoại kiểm tra: cellValue\nÔ: A1\nKết quả mong đợi: 10", None, None),
    ("46_p_bad_sheet_ref", "Tiêu đề: Đề X\nMôn: excel\nProject: P1\nCâu: Q1\nLoại kiểm tra: cellValue\nSheet: KhongTonTai\nÔ: A1\nKết quả mong đợi: 10", ["Sales Q1"], None),
    ("47_p_bad_file_ref", "Tiêu đề: Đề X\nMôn: excel\nProject: P1\nFile gốc: thieu.xlsx\nCâu: Q1\nLoại kiểm tra: cellValue\nSheet: Sales\nÔ: A1\nKết quả mong đợi: 10", ["Sales"], ["data.xlsx"]),
    ("48_p_unclosed_block", "Tiêu đề: Đề X\nMôn: excel\nProject: P1\nCâu: <<<\nchưa đóng", None, None),
    ("49_p_bad_points", "Tiêu đề: Đề X\nMôn: excel\nProject: P1\nCâu: Q1\nLoại kiểm tra: cellValue\nSheet: S1\nÔ: A1\nKết quả mong đợi: 10\nĐiểm: không phải số", None, None),
    ("50_p_unknown_key", "Tiêu đề: Đề X\nMôn: excel\nProject: P1\nCâu: Q1\nKhóa bậy: 123\nLoại kiểm tra: cellValue\nSheet: S1\nÔ: A1\nKết quả mong đợi: 10", None, None),
    ("51_p_missing_check_type", "Tiêu đề: Đề X\nMôn: excel\nProject: P1\nCâu: Tính tổng ở D10\nSheet: S1\nÔ: D10", None, None),
    ("52_p_ambiguous_date_expected", "Tiêu đề: Đề X\nMôn: excel\nProject: P1\nCâu: Q1\nLoại kiểm tra: cellValue\nSheet: S1\nÔ: A1\nKết quả mong đợi: 03/04/2026", None, None),
    ("53_p_ambiguous_number_expected", "Tiêu đề: Đề X\nMôn: excel\nProject: P1\nCâu: Q1\nLoại kiểm tra: cellValue\nSheet: S1\nÔ: A1\nKết quả mong đợi: 1,234", None, None),
    ("54_p_bad_cell_ref_format", "Tiêu đề: Đề X\nMôn: excel\nProject: P1\nCâu: Q1\nLoại kiểm tra: cellValue\nSheet: S1\nÔ: NOT_A_CELL\nKết quả mong đợi: 10", None, None),
    ("55_p_free_text_line", "Tiêu đề: Đề X\nMôn: excel\nHãy tự đoán đề này giúp tôi", None, None),
    ("56_p_zero_tasks_in_project", "Tiêu đề: Đề X\nMôn: excel\nProject: P1", None, None),
]


@pytest.mark.parametrize("case_id,text,sheets,files", INVALID_PRACTICE_CASES)
def test_invalid_practice_cases_blocked(case_id: str, text: str, sheets, files):
    res = _p(text, known_sheets=sheets, known_files=files)
    assert res["valid"] is False, f"{case_id} should have failed validation!"
    assert len(res["errors"]) >= 1


# ---------------------------------------------------------------------------
# 3. Language / Data Preservation & Normalization Rules
# ---------------------------------------------------------------------------
def test_preserves_leading_zeros_case_and_sheet_spaces():
    text = (
        "Tiêu đề: Đề bảo toàn dữ liệu\n"
        "Môn: excel\n"
        "Project: P1\n"
        "Câu: Nhập mã nhân viên\n"
        "Loại kiểm tra: cellValue\n"
        "Sheet: Bảng Lương Quý 1\n"
        "Ô: B2\n"
        "Kết quả mong đợi: 00123\n"
    )
    res = ao.parse_practice_outline(text, known_sheets=["Bảng Lương Quý 1"])
    assert res["valid"] is True, res["errors"]
    chk = res["data"]["projects"][0]["tasks"][0]["checks"][0]
    assert chk["sheet"] == "Bảng Lương Quý 1"
    assert chk["expected"] == "00123"


def test_normalizes_nfd_nbsp_zwsp_smart_quotes_word_bullets_syntax_only():
    raw = (
        "\ufeff•\u00a0Ti\u00eau\u00a0đề:\u200b Đề kiểm thử Unicode\n"
        "–\u00a0Chế\u00a0độ:\u00a0live\n"
        "–\u00a0Câu hỏi:\u00a0Mã “NV-01” viết sao?\n"
        "–\u00a0Loại câu:\u00a0short_text\n"
        "–\u00a0Đáp án:\u00a000AbC\n"
    )
    nfd = unicodedata.normalize("NFD", raw)
    res = ao.parse_quiz_outline(nfd)
    assert res["valid"] is True, res["errors"]
    q = res["data"]["questions"][0]
    assert q["payload"]["acceptedAnswers"] == ["00AbC"]


def test_round_trip_export_reimport_practice():
    samples = ao.get_authoring_samples()
    res1 = ao.parse_practice_outline(samples["practice"]["excel"]["sampleOutline"])
    assert res1["valid"] is True
    # Serialize to JSON and reload, verifying strict validator still passes
    dumped = json.dumps(res1["data"], ensure_ascii=False)
    reloaded = json.loads(dumped)
    errs = ao.validate_practice_exam_strict(reloaded)
    assert [e for e in errs if e.get("severity") != "warning"] == []
    assert reloaded == res1["data"]


def test_sample_bundles_audit_pair_and_server_publish_gate():
    import os
    import tempfile
    from fastapi.testclient import TestClient

    cli = Path(r"D:\Downloads\ExcelPractice\Tools\GradeCli\bin\Release\net8.0\mospractice-cli.exe")
    if not cli.exists():
        pytest.skip("mospractice-cli.exe not available")

    tmp = tempfile.mkdtemp(prefix="certilab_gate_")
    os.environ["DATABASE_URL"] = ""
    os.environ["DATABASE_POOLED_URL"] = ""
    os.environ["STORAGE_BACKEND"] = "local"
    os.environ["LMS_DATA"] = tmp
    os.environ["JWT_SECRET"] = "gate-test-secret-0123456789abcdef012345"
    os.environ["MOSPRACTICE_CLI"] = str(cli)

    import db as db_mod
    db_mod.reset_db_cache()
    import importlib
    import server as srv
    importlib.reload(srv)
    import auth

    tok = auth.issue_token({"sub": "gv_gate", "id": "gv_gate", "role": "teacher", "displayName": "GV"})
    hdr = {"Authorization": f"Bearer {tok}"}
    c = TestClient(srv.app)

    samples_root = Path(__file__).resolve().parent.parent / "authoring_samples"
    ext_map = {"excel": ".xlsx", "word": ".docx", "powerpoint": ".pptx"}

    for app, ext in ext_map.items():
        d = samples_root / app
        assert (d / f"starter{ext}").exists()
        assert (d / f"solved{ext}").exists()
        assert (d / "outline.txt").exists()
        assert (d / "exam.json").exists()

        # Verify outline parses cleanly
        o_res = ao.parse_practice_outline((d / "outline.txt").read_text(encoding="utf-8"))
        assert o_res["valid"] is True, f"{app}: {o_res['errors']}"

        # Verify download endpoints work
        assert c.get(f"/api/authoring/sample-bundle/{app}/starter").status_code == 200
        assert c.get(f"/api/authoring/sample-bundle/{app}/solved").status_code == 200
        assert c.get(f"/api/authoring/sample-bundle/{app}/outline").status_code == 200

        # Verify audit-pair passes with starter=0, solved=max and issues auditToken
        exam_obj = json.loads((d / "exam.json").read_text(encoding="utf-8"))
        r_aud = c.post(
            "/api/authoring/audit-pair",
            headers=hdr,
            data={"exam_json": json.dumps(exam_obj, ensure_ascii=False)},
            files={
                "starter_file": (f"starter{ext}", (d / f"starter{ext}").read_bytes(), "application/octet-stream"),
                "solved_file": (f"solved{ext}", (d / f"solved{ext}").read_bytes(), "application/octet-stream"),
            },
        )
        assert r_aud.status_code == 200, r_aud.text
        aud = r_aud.json()
        assert aud["ok"] is True, aud
        assert aud["starterScore"] == 0
        assert aud["solvedScore"] == aud["solvedMax"] and aud["solvedMax"] > 0
        assert aud["auditToken"]

        # Only test publish gate once on Excel bundle
        if app == "excel":
            # 1. Public publish WITHOUT audit_token -> BLOCKED 400
            r_no_tok = c.post(
                "/api/authoring/exams",
                headers=hdr,
                json={"app": app, "title": exam_obj["title"], "is_public": True, "exam": exam_obj},
            )
            assert r_no_tok.status_code == 400

            # 2. Private draft WITHOUT audit_token -> ALLOWED 200
            r_draft = c.post(
                "/api/authoring/exams",
                headers=hdr,
                json={"app": app, "title": exam_obj["title"], "is_public": False, "exam": exam_obj},
            )
            assert r_draft.status_code == 200, r_draft.text

            # 3. Public publish WITH valid audit_token BUT missing starter_sha256 -> BLOCKED 400
            r_no_sha = c.post(
                "/api/authoring/exams",
                headers=hdr,
                json={"app": app, "title": exam_obj["title"], "is_public": True, "exam": exam_obj, "audit_token": aud["auditToken"]},
            )
            assert r_no_sha.status_code == 400

            # 4. Public publish AFTER modifying checks with OLD audit_token -> BLOCKED 400
            tampered = json.loads(json.dumps(exam_obj))
            tampered["projects"][0]["tasks"][0]["checks"][0]["points"] = 99
            r_tamper = c.post(
                "/api/authoring/exams",
                headers=hdr,
                json={"app": app, "title": exam_obj["title"], "is_public": True, "exam": tampered, "audit_token": aud["auditToken"], "starter_sha256": aud["starterSha256"]},
            )
            assert r_tamper.status_code == 400

            # 5. Public publish WITH SWAPPED starter_sha256 -> BLOCKED 400
            assert aud.get("starterSha256")
            r_swap = c.post(
                "/api/authoring/exams",
                headers=hdr,
                json={
                    "app": app,
                    "title": exam_obj["title"],
                    "is_public": True,
                    "exam": exam_obj,
                    "audit_token": aud["auditToken"],
                    "starter_sha256": "0" * 64,
                },
            )
            assert r_swap.status_code == 400

            # 6. Public publish WITH matching starter_sha256 -> ALLOWED 200
            r_ok_sha = c.post(
                "/api/authoring/exams",
                headers=hdr,
                json={
                    "app": app,
                    "title": exam_obj["title"],
                    "is_public": True,
                    "exam": exam_obj,
                    "audit_token": aud["auditToken"],
                    "starter_sha256": aud["starterSha256"],
                },
            )
            assert r_ok_sha.status_code == 200, r_ok_sha.text

            # 7. Public publish WITH INVALID schema (cross-subject check) -> BLOCKED 400
            bad_exam = json.loads(json.dumps(exam_obj))
            bad_exam["projects"][0]["tasks"][0]["checks"] = [{"type": "wordParagraphStyle", "expected": "Heading1", "points": 5}]
            r_bad = c.post(
                "/api/authoring/exams",
                headers=hdr,
                json={"app": app, "title": exam_obj["title"], "is_public": True, "exam": bad_exam, "audit_token": aud["auditToken"], "starter_sha256": aud["starterSha256"]},
            )
            assert r_bad.status_code == 400

            # 8. Multi-project exam sent to single-pair audit-pair -> BLOCKED 400
            multi_exam = json.loads(json.dumps(exam_obj))
            multi_exam["projects"].append({
                "id": "p2",
                "title": "Project 2",
                "tasks": exam_obj["projects"][0]["tasks"],
            })
            r_multi = c.post(
                "/api/authoring/audit-pair",
                headers=hdr,
                data={"exam_json": json.dumps(multi_exam, ensure_ascii=False)},
                files={
                    "starter_file": (f"starter{ext}", (d / f"starter{ext}").read_bytes(), "application/octet-stream"),
                    "solved_file": (f"solved{ext}", (d / f"solved{ext}").read_bytes(), "application/octet-stream"),
                },
            )
            assert r_multi.status_code == 400

            # 9. Catalog API returns ONLY pair-verified checks (21/6/4 = 31)
            cat_res = c.get("/api/authoring/catalog")
            assert cat_res.status_code == 200
            cj = cat_res.json()
            assert cj["total"] == 31
            assert cj["hiddenCount"] == 55
            assert len(cj["byApp"]["excel"]) == 21
            assert len(cj["byApp"]["word"]) == 6
            assert len(cj["byApp"]["powerpoint"]) == 4

    db_mod.reset_db_cache()

