"""Step 5 End-to-End Delivery Test:
Teacher creates a 2-project Excel exam -> audits both projects separately ->
publishes publicly (fails if missing 1 project) -> uploads starter files (SHA-256 verified) ->
publishes to exam_set assigned to class -> student IN class downloads (SHA-256 verified, no checks leaked)
and gets graded accurately -> student OUTSIDE class gets 403 -> editing exam creates v2 without altering v1.
"""
from __future__ import annotations

import hashlib
import importlib
import json
import os
import sys
import tempfile
from pathlib import Path

import openpyxl
import pytest
from fastapi.testclient import TestClient

SERVER_DIR = Path(__file__).resolve().parent.parent
if str(SERVER_DIR) not in sys.path:
    sys.path.insert(0, str(SERVER_DIR))

CLI_EXE = Path(r"D:\Downloads\ExcelPractice\Tools\GradeCli\bin\Release\net8.0\mospractice-cli.exe")


def _make_pair(dir_path: Path, prefix: str, sheet: str, cell: str, formula: str) -> tuple[bytes, bytes]:
    s_path = dir_path / f"{prefix}_starter.xlsx"
    a_path = dir_path / f"{prefix}_solved.xlsx"
    wb = openpyxl.Workbook()
    ws = wb.active
    ws.title = sheet
    ws["A1"] = 10
    ws["A2"] = 20
    wb.save(s_path)
    ws[cell] = formula
    wb.save(a_path)
    return s_path.read_bytes(), a_path.read_bytes()


def test_two_project_authoring_to_student_e2e():
    if not CLI_EXE.exists():
        pytest.skip("mospractice-cli.exe not available")

    with tempfile.TemporaryDirectory() as tmp:
        os.environ["DATABASE_URL"] = ""
        os.environ["DATABASE_POOLED_URL"] = ""
        os.environ["STORAGE_BACKEND"] = "local"
        os.environ["LMS_DATA"] = tmp
        os.environ["JWT_SECRET"] = "e2e-delivery-secret-0123456789abcdef"
        os.environ["MOSPRACTICE_CLI"] = str(CLI_EXE)

        import db as db_mod
        db_mod.reset_db_cache()
        import server as srv
        importlib.reload(srv)
        import auth
        import grader_bridge as gb

        c = TestClient(srv.app)
        db = db_mod.get_db(Path(tmp))
        try:
            db.execute(
                "INSERT INTO classes(id, teacher_id, code, name, created_at) VALUES(?,?,?,?,?)",
                ("cls_e2e", "gv_e2e", "MOS101", "Lớp MOS 101", "2026-12-30T00:00:00Z"),
            )
            db.execute(
                "INSERT INTO class_students(id, class_id, student_code, full_name, email, created_at) VALUES(?,?,?,?,?,?)",
                ("cs_1", "cls_e2e", "SV_IN", "Học viên trong lớp", "", "2026-12-30T00:00:00Z"),
            )
            db.commit()

            hdr_gv = {"Authorization": f"Bearer {auth.issue_token({'sub': 'gv_e2e', 'id': 'gv_e2e', 'role': 'teacher', 'displayName': 'GV'})}"}
            hdr_in = {"Authorization": f"Bearer {auth.issue_token({'sub': 'st_in', 'id': 'st_in', 'role': 'student', 'studentCode': 'SV_IN', 'displayName': 'IN'})}"}
            hdr_out = {"Authorization": f"Bearer {auth.issue_token({'sub': 'st_out', 'id': 'st_out', 'role': 'student', 'studentCode': 'SV_OUT', 'displayName': 'OUT'})}"}

            td = Path(tmp)
            p1_s, p1_a = _make_pair(td, "p1", "Sales", "A3", "=SUM(A1:A2)")
            p2_s, p2_a = _make_pair(td, "p2", "Bonus", "A3", "=AVERAGE(A1:A2)")
            p1_sha = hashlib.sha256(p1_s).hexdigest()
            p2_sha = hashlib.sha256(p2_s).hexdigest()

            exam_obj = {
                "app": "excel",
                "title": "Đề 2 Project E2E",
                "projects": [
                    {
                        "id": "p1",
                        "title": "Project Sales",
                        "template": "p1_starter.xlsx",
                        "tasks": [{"id": "t1", "text": "Dùng SUM ở A3", "checks": [{"type": "formulaUses", "sheet": "Sales", "cell": "A3", "accept": ["SUM("], "points": 10}]}],
                    },
                    {
                        "id": "p2",
                        "title": "Project Bonus",
                        "template": "p2_starter.xlsx",
                        "tasks": [{"id": "t2", "text": "Dùng AVERAGE ở A3", "checks": [{"type": "formulaUses", "sheet": "Bonus", "cell": "A3", "accept": ["AVERAGE("], "points": 10}]}],
                    },
                ],
            }

            # 1. Audit both projects separately
            a1 = c.post(
                "/api/authoring/audit-pair",
                headers=hdr_gv,
                data={"exam_json": json.dumps(exam_obj), "project_id": "p1"},
                files={"starter_file": ("p1_s.xlsx", p1_s, "application/octet-stream"), "solved_file": ("p1_a.xlsx", p1_a, "application/octet-stream")},
            )
            assert a1.status_code == 200 and a1.json()["ok"] is True and a1.json()["starterSha256"] == p1_sha
            a2 = c.post(
                "/api/authoring/audit-pair",
                headers=hdr_gv,
                data={"exam_json": json.dumps(exam_obj), "project_id": "p2"},
                files={"starter_file": ("p2_s.xlsx", p2_s, "application/octet-stream"), "solved_file": ("p2_a.xlsx", p2_a, "application/octet-stream")},
            )
            assert a2.status_code == 200 and a2.json()["ok"] is True and a2.json()["starterSha256"] == p2_sha

            # 2. Publishing with only 1 project audited -> BLOCKED 400
            r_partial = c.post(
                "/api/authoring/exams",
                headers=hdr_gv,
                json={
                    "app": "excel", "title": exam_obj["title"], "is_public": True, "exam": exam_obj,
                    "project_audits": [{"projectId": "p1", "auditToken": a1.json()["auditToken"], "starterSha256": p1_sha}],
                },
            )
            assert r_partial.status_code == 400

            # 3. Publishing with BOTH projects audited & matching SHA-256 -> ALLOWED 200
            r_pub = c.post(
                "/api/authoring/exams",
                headers=hdr_gv,
                json={
                    "app": "excel", "title": exam_obj["title"], "is_public": True, "exam": exam_obj,
                    "project_audits": [
                        {"projectId": "p1", "auditToken": a1.json()["auditToken"], "starterSha256": p1_sha},
                        {"projectId": "p2", "auditToken": a2.json()["auditToken"], "starterSha256": p2_sha},
                    ],
                },
            )
            assert r_pub.status_code == 200, r_pub.text
            exam_id = r_pub.json()["id"]

            # 4. Upload wrong starter bytes -> BLOCKED 400; correct starter bytes -> ALLOWED 200
            assert c.post(f"/api/authoring/exams/{exam_id}/upload-starter", headers=hdr_gv, data={"project_id": "p1"}, files={"file": ("p1.xlsx", p2_s, "application/octet-stream")}).status_code == 400
            assert c.post(f"/api/authoring/exams/{exam_id}/upload-starter", headers=hdr_gv, data={"project_id": "p1"}, files={"file": ("p1.xlsx", p1_s, "application/octet-stream")}).status_code == 200
            assert c.post(f"/api/authoring/exams/{exam_id}/upload-starter", headers=hdr_gv, data={"project_id": "p2"}, files={"file": ("p2.xlsx", p2_s, "application/octet-stream")}).status_code == 200

            # 5. Publish to exam_set & assign to class cls_e2e
            r_es = c.post(f"/api/authoring/exams/{exam_id}/publish-to-exam-set", headers=hdr_gv, json={"class_id": "cls_e2e", "mode": "assignment"})
            assert r_es.status_code == 200, r_es.text
            es_id = r_es.json()["examSetId"]

            # Verify student-facing payload_json contains NO checks / NO solved file!
            q_rows = db.fetchall("SELECT payload_json FROM questions q JOIN exam_set_items esi ON esi.question_id=q.id WHERE esi.exam_set_id=?", (es_id,))
            assert len(q_rows) == 2
            for qr in q_rows:
                pl = json.loads(qr["payload_json"])
                assert "checks" not in pl and "graderSpec" not in pl

            # 6. Student IN class downloads both starters with exact SHA-256
            d1 = c.get(f"/api/authoring/exams/{exam_id}/projects/p1/starter?version=1", headers=hdr_in)
            d2 = c.get(f"/api/authoring/exams/{exam_id}/projects/p2/starter?version=1", headers=hdr_in)
            assert d1.status_code == 200 and d1.headers["x-starter-sha256"] == p1_sha and hashlib.sha256(d1.content).hexdigest() == p1_sha
            assert d2.status_code == 200 and d2.headers["x-starter-sha256"] == p2_sha and hashlib.sha256(d2.content).hexdigest() == p2_sha

            # 7. Student OUTSIDE class -> 403 Forbidden!
            assert c.get(f"/api/authoring/exams/{exam_id}/projects/p1/starter?version=1", headers=hdr_out).status_code == 403

            # 8. Grade student's solved work -> exact full score (10/10 on both projects)
            g1 = gb.grade_task_workbook(td / "p1_solved.xlsx", exam_obj["projects"][0]["tasks"][0])
            g2 = gb.grade_task_workbook(td / "p2_solved.xlsx", exam_obj["projects"][1]["tasks"][0])
            assert g1["earned"] == 10 and g1["max"] == 10
            assert g2["earned"] == 10 and g2["max"] == 10

            # 9. Teacher saves edited draft v2 -> v1 exam_set & starter asset stay untouched!
            r_v2 = c.post("/api/authoring/exams", headers=hdr_gv, json={"id": exam_id, "app": "excel", "title": "Đề 2 Project v2", "is_public": False, "exam": exam_obj})
            assert r_v2.status_code == 200 and r_v2.json()["version"] == 2
            d1_still = c.get(f"/api/authoring/exams/{exam_id}/projects/p1/starter?version=1", headers=hdr_in)
            assert d1_still.status_code == 200 and d1_still.headers["x-starter-sha256"] == p1_sha
        finally:
            db_mod.reset_db_cache()
