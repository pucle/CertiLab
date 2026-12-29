"""Prompt 3 Backend Contract Tests:
1. OpenAPI schema snapshot diff (paths, methods, response codes, component schemas).
2. Role authorization matrix (guest / student / teacher / admin + cross-user isolation).
3. Idempotency verification (sync-result duplicate submission keeps single record set).
Runs 100% locally on isolated SQLite + local storage (never touches Neon/B2).
"""
from __future__ import annotations

import json
import os
import sys
import tempfile
from pathlib import Path
from typing import Any

import pytest

SERVER_DIR = Path(__file__).resolve().parent.parent
if str(SERVER_DIR) not in sys.path:
    sys.path.insert(0, str(SERVER_DIR))

SNAPSHOT_PATH = Path(__file__).resolve().parent / "openapi_snapshot.json"


def _canonical_openapi(schema: dict[str, Any]) -> dict[str, Any]:
    """Extract stable API contract surface (paths, methods, params, request/response schemas)."""
    paths_out: dict[str, Any] = {}
    for path in sorted(schema.get("paths", {}).keys()):
        methods_out: dict[str, Any] = {}
        for method, op in sorted(schema["paths"][path].items()):
            if method.lower() not in ("get", "post", "put", "patch", "delete", "head", "options"):
                continue
            params = sorted(
                [[p.get("in", ""), p.get("name", ""), bool(p.get("required", False))] for p in op.get("parameters", [])]
            )
            req_ref = None
            rb = op.get("requestBody", {}).get("content", {})
            for ct in sorted(rb.keys()):
                req_ref = [ct, rb[ct].get("schema")]
                break
            responses = {code: sorted(list(r.get("content", {}).keys())) for code, r in sorted(op.get("responses", {}).items())}
            methods_out[method.lower()] = {
                "params": params,
                "request": req_ref,
                "responses": responses,
            }
        paths_out[path] = methods_out

    schemas = schema.get("components", {}).get("schemas", {})
    comp_out = {}
    for name in sorted(schemas.keys()):
        s = schemas[name]
        comp_out[name] = {
            "type": s.get("type"),
            "required": sorted(s.get("required", [])),
            "properties": sorted(list(s.get("properties", {}).keys())),
        }
    return {"paths": paths_out, "schemas": comp_out}


def _create_and_login(c, adm_hdr: dict[str, str], username: str, password: str, role: str, display_name: str) -> dict[str, str]:
    cu = c.post(
        "/api/lms/users",
        headers=adm_hdr,
        json={"username": username, "password": password, "role": role, "displayName": display_name},
    )
    assert cu.status_code in (200, 201), cu.text
    lg = c.post("/api/lms/auth/login", json={"username": username, "password": password})
    assert lg.status_code == 200, lg.text
    return {"Authorization": f"Bearer {lg.json()['token']}"}


@pytest.fixture(scope="module")
def client_and_env():
    tmp = tempfile.mkdtemp(prefix="certilab_p3_contract_")
    os.environ["DATABASE_URL"] = ""
    os.environ["STORAGE_BACKEND"] = "local"
    os.environ["LMS_DATA"] = tmp
    os.environ["JWT_SECRET"] = "p3-contract-test-secret-0123456789abcdef"
    os.environ["ADMIN_TOKEN"] = "p3-contract-admin-token-0123456789"
    os.environ["ENABLE_LMS_V2"] = "true"
    os.environ["ENABLE_LIVE_GAME"] = "true"

    import db as db_mod
    db_mod._DB_SINGLETON = None  # force fresh SQLite in isolated tmp dir

    import server
    from fastapi.testclient import TestClient

    server.init_runtime()
    with TestClient(server.app) as c:
        yield c, server, tmp


def test_openapi_contract_matches_snapshot(client_and_env):
    _, server, _ = client_and_env
    live = _canonical_openapi(server.app.openapi())
    serialized = json.dumps(live, indent=2, sort_keys=True, ensure_ascii=False) + "\n"

    if os.environ.get("UPDATE_OPENAPI_SNAPSHOT") == "1":
        SNAPSHOT_PATH.write_text(serialized, encoding="utf-8")

    assert SNAPSHOT_PATH.exists(), f"Missing snapshot at {SNAPSHOT_PATH}"
    expected = json.loads(SNAPSHOT_PATH.read_text(encoding="utf-8"))
    assert live["paths"] == expected["paths"], "OpenAPI paths/methods/contracts drifted from snapshot!"
    assert live["schemas"] == expected["schemas"], "OpenAPI component schemas drifted from snapshot!"


def test_health_contract_no_db(client_and_env):
    c, _, _ = client_and_env
    r = c.get("/health")
    assert r.status_code == 200
    body = r.json()
    assert body.get("status") == "ok"


def test_rbac_guest_student_teacher_admin(client_and_env):
    c, _, _ = client_and_env
    adm_hdr = {"Authorization": f"Bearer {os.environ['ADMIN_TOKEN']}"}

    # 1. Guest rejected on protected endpoints
    assert c.get("/api/attempts/saved").status_code == 401
    assert c.get("/api/lms/classes").status_code == 401
    assert c.get("/api/admin/ops/quota-status").status_code == 401
    assert c.post("/api/attempts/start", json={"app": "excel", "examId": "mo210-sample-1"}).status_code == 401

    # 2. Admin can access ops/quota-status
    q_adm = c.get("/api/admin/ops/quota-status", headers=adm_hdr)
    assert q_adm.status_code == 200
    assert "neon" in q_adm.json() and "backblazeB2" in q_adm.json()

    # 3. Provision Teacher, Student A, Student B
    hdr_teacher = _create_and_login(c, adm_hdr, "teacher_p3", "TeacherPass123!", "teacher", "Teacher P3")
    hdr_a = _create_and_login(c, adm_hdr, "stu_p3_a", "StudentPass123!", "student", "Student A")
    hdr_b = _create_and_login(c, adm_hdr, "stu_p3_b", "StudentPass123!", "student", "Student B")

    # 4. Teacher can create/list classes, but forbidden from admin ops
    cls_res = c.post("/api/lms/classes", headers=hdr_teacher, json={"name": "MOS Class P3", "code": "P3CLS"})
    assert cls_res.status_code in (200, 201), cls_res.text
    assert c.get("/api/lms/classes", headers=hdr_teacher).status_code == 200
    assert c.get("/api/admin/ops/quota-status", headers=hdr_teacher).status_code == 403

    # 5. Student forbidden from teacher/admin actions & cannot mutate another student's attempt
    assert c.post("/api/lms/classes", headers=hdr_a, json={"name": "Hack Class", "code": "HACK1"}).status_code == 403
    assert c.get("/api/admin/ops/quota-status", headers=hdr_a).status_code == 403

    st = c.post("/api/attempts/start", headers=hdr_a, json={"app": "excel", "examId": "mo210-sample-1", "mode": "training"})
    assert st.status_code == 200, st.text
    aid = st.json()["attemptId"]

    assert c.patch(f"/api/attempts/{aid}/state", headers=hdr_b, json={"status": "paused"}).status_code == 403
    assert c.post(f"/api/attempts/{aid}/finish", headers=hdr_b, json={}).status_code == 403
    assert c.post(
        f"/api/sessions/{aid}/sync-result",
        headers=hdr_b,
        json={"score1000": 900, "earnedPoints": 9, "maxPoints": 10, "elapsedSeconds": 10, "tasks": []},
    ).status_code == 403


def test_idempotency_sync_result_no_duplicate_rows(client_and_env):
    c, _, _ = client_and_env
    adm_hdr = {"Authorization": f"Bearer {os.environ['ADMIN_TOKEN']}"}
    hdr_raw = _create_and_login(c, adm_hdr, "stu_p3_idem", "StudentPass123!", "student", "Student Idem")
    hdr = {**hdr_raw, "Idempotency-Key": "idem-p3-fixed-key-0001"}

    st = c.post("/api/attempts/start", headers=hdr, json={"app": "excel", "examId": "mo210-sample-1", "mode": "testing"})
    assert st.status_code == 200, st.text
    aid = st.json()["attemptId"]

    payload = {
        "score1000": 800,
        "earnedPoints": 8.0,
        "maxPoints": 10.0,
        "elapsedSeconds": 120,
        "tasks": [
            {"taskId": "t1", "projectId": "p1", "objectiveId": "MO210.1.1", "earned": 4.0, "maxPoints": 5.0, "passed": True, "activeSeconds": 60},
            {"taskId": "t2", "projectId": "p1", "objectiveId": "MO210.1.2", "earned": 4.0, "maxPoints": 5.0, "passed": True, "activeSeconds": 60},
        ],
    }

    r1 = c.post(f"/api/sessions/{aid}/sync-result", headers=hdr, json=payload)
    assert r1.status_code == 200, r1.text
    assert r1.json().get("ok") is True

    r2 = c.post(f"/api/sessions/{aid}/sync-result", headers=hdr, json=payload)
    assert r2.status_code == 200, r2.text
    assert r2.json().get("idempotent") is True
    assert r2.json().get("score1000") == 800

    from db import get_db
    db = get_db(Path(os.environ["LMS_DATA"]))
    cnt = db.fetchone("SELECT COUNT(*) AS n FROM task_results WHERE attempt_id = ?", (aid,))
    assert int(cnt["n"]) == 2, f"Expected 2 task_results, got {cnt['n']}"


def test_release_workflow_manual_dispatch_only():
    """Release workflow build-addin.yml must ONLY trigger manually (workflow_dispatch), never automatically on push/PR."""
    wf_path = Path(__file__).resolve().parents[3] / ".github" / "workflows" / "build-addin.yml"
    assert wf_path.exists(), f"Missing workflow file: {wf_path}"
    lines = wf_path.read_text(encoding="utf-8").splitlines()
    in_on_block = False
    on_keys: list[str] = []
    for raw in lines:
        code = raw.split("#", 1)[0].rstrip()
        if not code.strip():
            continue
        if not code.startswith(" "):
            if code.startswith("on:"):
                in_on_block = True
                inline = code[3:].strip()
                if inline:
                    on_keys.append(inline.strip("[] "))
                continue
            if in_on_block:
                break
        elif in_on_block:
            indent = len(code) - len(code.lstrip(" "))
            if indent == 2 and code.strip().endswith(":"):
                on_keys.append(code.strip()[:-1].strip())
            elif indent == 2 and ":" in code:
                on_keys.append(code.strip().split(":", 1)[0].strip())

    assert "workflow_dispatch" in on_keys, f"Expected workflow_dispatch in build-addin.yml triggers, got {on_keys}"
    assert "push" not in on_keys, f"Release workflow must NOT auto-run on push, got triggers: {on_keys}"
    assert "pull_request" not in on_keys, f"Release workflow must NOT auto-run on pull_request, got triggers: {on_keys}"


def test_release_workflow_publish_release_default_false_and_artifact_only():
    """When publish_release is false (the default), build-addin.yml must ONLY upload artifacts and NEVER touch releases/tags or hold contents:write."""
    import yaml

    wf_path = Path(__file__).resolve().parents[3] / ".github" / "workflows" / "build-addin.yml"
    doc = yaml.safe_load(wf_path.read_text(encoding="utf-8"))
    assert isinstance(doc, dict)

    on_cfg = doc.get("on") if "on" in doc else doc.get(True)
    assert isinstance(on_cfg, dict) and list(on_cfg.keys()) == ["workflow_dispatch"], f"Unexpected triggers: {on_cfg}"

    wd_cfg = on_cfg["workflow_dispatch"]
    assert isinstance(wd_cfg, dict) and "inputs" in wd_cfg, "workflow_dispatch must define inputs.publish_release"
    pub_input = wd_cfg["inputs"].get("publish_release")
    assert isinstance(pub_input, dict), "Missing inputs.publish_release"
    assert pub_input.get("type") == "boolean", f"publish_release must be boolean, got {pub_input}"
    assert pub_input.get("default") is False, f"publish_release default must be False, got {pub_input}"

    top_perm = doc.get("permissions") or {}
    assert top_perm.get("contents") == "read", f"Top-level contents permission must be read, got {top_perm}"

    jobs = doc.get("jobs") or {}
    build_job = jobs.get("build")
    assert isinstance(build_job, dict), "Missing 'build' job"
    build_perm = build_job.get("permissions") or top_perm
    assert build_perm.get("contents") == "read", (
        f"'build' job must NOT hold contents:write during dry-run; got permissions={build_perm}"
    )

    build_steps = build_job.get("steps") or []
    upload_steps = [
        s for s in build_steps
        if str(s.get("uses", "")).startswith("actions/upload-artifact@v4")
    ]
    assert upload_steps, "'build' job must upload build output via actions/upload-artifact@v4"
    for us in upload_steps:
        cond = str(us.get("if", ""))
        assert "publish_release" not in cond, f"Artifact upload must run on dry-run too, got if={cond}"

    forbidden_tokens = ("gh release", "git tag", "git push", "softprops/action-gh-release")
    for s in build_steps:
        run_cmd = str(s.get("run", ""))
        uses_ref = str(s.get("uses", ""))
        for tok in forbidden_tokens:
            assert tok not in run_cmd and tok not in uses_ref, (
                f"'build' job must not touch releases/tags ({tok} found in step {s.get('name')})"
            )

    release_touching_jobs = 0
    for jname, jcfg in jobs.items():
        if not isinstance(jcfg, dict):
            continue
        jperm = jcfg.get("permissions") or {}
        j_if = str(jcfg.get("if", ""))
        steps = jcfg.get("steps") or []
        touches_release = (
            jperm.get("contents") == "write"
            or any(
                any(tok in str(st.get("run", "")) or tok in str(st.get("uses", "")) for tok in forbidden_tokens)
                for st in steps
            )
        )
        if touches_release:
            release_touching_jobs += 1
            assert "inputs.publish_release == true" in j_if, (
                f"Job '{jname}' has contents:write or touches releases/tags without job-level "
                f"'inputs.publish_release == true' guard (got if={j_if!r})"
            )

    assert release_touching_jobs == 1, f"Expected exactly 1 gated publish job, found {release_touching_jobs}"


def _eval_gh_bool_if(expr: str, *, event_name: str, inputs: dict[str, object]) -> bool:
    """Deterministic evaluator for simple GitHub Actions boolean `if:` expressions used in our workflow gates."""
    s = str(expr or "").strip()
    if not s:
        return True
    if s.startswith("${{") and s.endswith("}}"):
        s = s[3:-2].strip()
    if s == "inputs.run_macos_gate == true":
        return inputs.get("run_macos_gate") is True
    if s == "inputs.publish_release == true":
        return inputs.get("publish_release") is True
    if s == "github.event_name == 'workflow_dispatch'":
        return event_name == "workflow_dispatch"
    raise AssertionError(f"Unsupported/unrecognized workflow if expression in contract test: {expr!r}")


def test_macos_gate_skipped_when_publish_release_not_true_and_on_push_pr():
    """Case 1 + CI parity:
    - When publish_release != true (false or omitted) in build-addin.yml, macOS job in quality-gate MUST be skipped.
    - On push / pull_request to main, CI jobs stay unchanged and macOS job remains skipped.
    """
    import yaml

    root = Path(__file__).resolve().parents[3] / ".github" / "workflows"
    rel_doc = yaml.safe_load((root / "build-addin.yml").read_text(encoding="utf-8"))
    ci_doc = yaml.safe_load((root / "ci-cross-os-grader.yml").read_text(encoding="utf-8"))

    ci_on = ci_doc.get("on") if "on" in ci_doc else ci_doc.get(True)
    assert "push" in ci_on and "pull_request" in ci_on and "workflow_call" in ci_on and "workflow_dispatch" in ci_on
    assert ci_on["push"]["branches"] == ["main"]
    assert ci_on["pull_request"]["branches"] == ["main"]

    wc_cfg = ci_on["workflow_call"]
    assert isinstance(wc_cfg, dict) and "inputs" in wc_cfg, "ci-cross-os-grader.yml workflow_call must define inputs.run_macos_gate"
    macos_in = wc_cfg["inputs"].get("run_macos_gate")
    assert isinstance(macos_in, dict) and macos_in.get("type") == "boolean" and macos_in.get("default") is False

    ci_jobs = ci_doc["jobs"]
    for core_job in ("version-sync", "ooxml-grader-matrix", "desktop-windows-gate", "web-gate", "backend-gate"):
        assert core_job in ci_jobs, f"Core CI job {core_job} missing"
        assert "if" not in ci_jobs[core_job], f"Core CI job {core_job} must always run on push/PR"

    macos_if = str(ci_jobs["ooxml-grader-macos"].get("if", ""))

    # Push & PR to main: inputs is empty -> macOS job skipped (unchanged CI behavior)
    assert _eval_gh_bool_if(macos_if, event_name="push", inputs={}) is False
    assert _eval_gh_bool_if(macos_if, event_name="pull_request", inputs={}) is False

    # build-addin.yml dry-run (publish_release=False or omitted): passes run_macos_gate=false -> macOS job skipped!
    qg_job = rel_doc["jobs"]["quality-gate"]
    assert qg_job.get("uses") == "./.github/workflows/ci-cross-os-grader.yml"
    qg_with = qg_job.get("with") or {}
    assert "run_macos_gate" in qg_with, "quality-gate in build-addin.yml must pass with.run_macos_gate"
    passed_expr = str(qg_with["run_macos_gate"])

    for pub_val in (False, None, "false", ""):
        rel_inputs = {} if pub_val is None else {"publish_release": pub_val}
        resolved_run_macos = _eval_gh_bool_if(passed_expr, event_name="workflow_dispatch", inputs=rel_inputs)
        assert resolved_run_macos is False, f"Expected run_macos_gate=False when publish_release={pub_val!r}"
        # Even though top-level github.event_name is 'workflow_dispatch', macOS job in called workflow MUST be skipped!
        macos_runs = _eval_gh_bool_if(
            macos_if,
            event_name="workflow_dispatch",
            inputs={"run_macos_gate": resolved_run_macos},
        )
        assert macos_runs is False, f"macOS gate must be skipped on dry-run (publish_release={pub_val!r})"


def test_macos_gate_mandatory_when_publish_release_true():
    """Case 2: When publish_release == true, macOS gate MUST run and publish-release MUST depend on quality-gate passing."""
    import yaml

    root = Path(__file__).resolve().parents[3] / ".github" / "workflows"
    rel_doc = yaml.safe_load((root / "build-addin.yml").read_text(encoding="utf-8"))
    ci_doc = yaml.safe_load((root / "ci-cross-os-grader.yml").read_text(encoding="utf-8"))

    qg_job = rel_doc["jobs"]["quality-gate"]
    qg_with = qg_job.get("with") or {}
    assert "run_macos_gate" in qg_with, "quality-gate in build-addin.yml must pass with.run_macos_gate"
    resolved_run_macos = _eval_gh_bool_if(
        str(qg_with["run_macos_gate"]),
        event_name="workflow_dispatch",
        inputs={"publish_release": True},
    )
    assert resolved_run_macos is True, "run_macos_gate must evaluate to True when publish_release == True"

    macos_job = ci_doc["jobs"]["ooxml-grader-macos"]
    assert not macos_job.get("continue-on-error", False), "ooxml-grader-macos must NOT have continue-on-error"
    macos_runs = _eval_gh_bool_if(
        str(macos_job.get("if", "")),
        event_name="workflow_dispatch",
        inputs={"run_macos_gate": resolved_run_macos},
    )
    assert macos_runs is True, "ooxml-grader-macos must execute when publish_release == True"

    build_needs = rel_doc["jobs"]["build"].get("needs") or []
    if isinstance(build_needs, str):
        build_needs = [build_needs]
    assert "quality-gate" in build_needs, "'build' must depend on 'quality-gate'"

    pub_job = rel_doc["jobs"]["publish-release"]
    pub_needs = pub_job.get("needs") or []
    if isinstance(pub_needs, str):
        pub_needs = [pub_needs]
    assert "build" in pub_needs, "'publish-release' must depend on 'build' (and transitively 'quality-gate')"
    pub_if = str(pub_job.get("if", ""))
    assert "always()" not in pub_if and "failure()" not in pub_if, (
        f"'publish-release' must NEVER bypass a failed quality-gate (if={pub_if!r})"
    )


