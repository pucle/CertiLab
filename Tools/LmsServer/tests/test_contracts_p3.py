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
    if s.lower() == "true":
        return True
    if s.lower() == "false":
        return False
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


def test_macos_gate_skipped_even_when_publish_release_true_and_deps_preserved():
    """When macOS gate is disabled (run_macos_gate: false), macOS job stays skipped even when
    publish_release == true, while publish-release still depends on build and quality-gate passing."""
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
    assert resolved_run_macos is False, "run_macos_gate must evaluate to False when macOS gate is skipped"

    macos_job = ci_doc["jobs"]["ooxml-grader-macos"]
    assert not macos_job.get("continue-on-error", False), "ooxml-grader-macos must NOT have continue-on-error"
    macos_runs = _eval_gh_bool_if(
        str(macos_job.get("if", "")),
        event_name="workflow_dispatch",
        inputs={"run_macos_gate": resolved_run_macos},
    )
    assert macos_runs is False, "ooxml-grader-macos must be skipped when run_macos_gate is false"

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


def test_inno_setup_script_valid_code_comments_and_excel_registration():
    """Guard against ISCC.exe [Code] Pascal Script compile failures (e.g. ';' INI comments in [Code])
    and ensure Excel .xll OPEN registration + clean-VM runtime bootstrapper are wired."""
    repo_root = Path(__file__).resolve().parents[3]
    iss_path = repo_root / "Installer" / "CertiLab.iss"
    prereq_ps1 = repo_root / "Installer" / "Ensure-Prereqs.ps1"
    assert iss_path.exists(), f"Missing Inno Setup script: {iss_path}"

    lines = iss_path.read_text(encoding="utf-8").splitlines()
    in_code = False
    code_lines: list[tuple[int, str]] = []
    for idx, raw in enumerate(lines, start=1):
        stripped = raw.strip()
        if stripped.startswith("[") and stripped.endswith("]"):
            sec = stripped[1:-1].strip().lower()
            if sec == "code":
                in_code = True
                continue
            elif in_code:
                # In Inno Setup, [Code] is normally the final section; another section header ends it.
                in_code = False
        if in_code:
            code_lines.append((idx, raw))

    assert code_lines, "Expected non-empty [Code] section in Installer/CertiLab.iss"

    # 1. No INI-style ';' comment lines inside Pascal Script [Code] (caused line 198 'Unknown identifier Remove')
    bad_semicolons = [
        (lineno, text)
        for lineno, text in code_lines
        if text.lstrip().startswith(";")
    ]
    assert not bad_semicolons, (
        f"INI-style ';' comments are invalid inside Inno Setup [Code] Pascal Script: {bad_semicolons}"
    )

    # 2. Balanced begin/end/try blocks in Pascal Script [Code]
    import re

    def _strip_pascal_strings_and_comments(src: str) -> str:
        # Remove // line comments and { ... } block comments and '...' string literals
        out = re.sub(r"'([^']|'')*'", "''", src)
        out = re.sub(r"//[^\n]*", "", out)
        out = re.sub(r"\{[^}]*\}", "", out, flags=re.DOTALL)
        return out

    code_src = "\n".join(t for _, t in code_lines)
    cleaned = _strip_pascal_strings_and_comments(code_src).lower()
    opens = len(re.findall(r"\b(begin|try|case)\b", cleaned))
    closes = len(re.findall(r"\bend\b", cleaned))
    assert opens == closes, f"Unbalanced begin/try/case ({opens}) vs end ({closes}) in CertiLab.iss [Code]"

    # 2b. Verify every identifier in [Code] is a known Pascal keyword, Inno Setup 6 built-in, or declared symbol
    pascal_keywords = {
        "and", "array", "begin", "break", "case", "const", "div", "do", "downto", "else", "end",
        "except", "exit", "false", "finally", "for", "function", "if", "in", "mod", "nil", "not",
        "of", "or", "out", "procedure", "record", "repeat", "result", "set", "shl", "shr", "then",
        "to", "true", "try", "type", "until", "var", "while", "with", "xor",
    }
    inno6_builtins = {
        # Types
        "ansistring", "boolean", "cardinal", "integer", "longint", "string", "tarrayofstring",
        "texecwait", "tfindrec", "tmsgboxtype", "tsetupstep", "tuninstallstep",
        # Constants
        "ewnowait", "ewwaituntilterminated", "file_attribute_directory", "hka", "hka32", "hka64",
        "hkcu", "hklm", "hklm32", "hklm64", "idno", "idok", "idyes", "mb_defbutton1",
        "mb_defbutton2", "mb_ok", "mb_yesno", "mbconfirmation", "mberror", "mbinformation",
        "ssinstall", "sspostinstall", "sw_hide", "sw_shownormal", "uspostuninstall", "usuninstall",
        "wpready",
        # Built-in functions, procedures, and WizardForm properties
        "activelanguage", "addquotes", "attributes", "caption", "comparetext",
        "curstepchanged", "curuninstallstepchanged", "custommessage", "deletefile", "deltree",
        "direxists", "exec", "expandconstant", "extracttemporaryfile", "fileexists", "findclose",
        "findfirst", "findnext", "forcedirectories", "initializesetup", "inttostr",
        "isadmininstallmode", "iswin64", "loadstringsfromfile", "lowercase", "msgbox",
        "nextbuttonclick", "paramcount", "paramstr", "pos", "regdeletekeyincludingsubkeys",
        "regdeletevalue", "regkeyexists", "regquerystringvalue", "regvalueexists",
        "regwritedwordvalue", "regwritestringvalue", "savestringstofile", "savestringtofile",
        "setarraylength", "shellexec", "sleep", "statuslabel", "strtointdef", "trim",
        "uninstallsilent", "wizardform", "wizardiscomponentselected", "wizardsilent",
    }
    declared: set[str] = set()
    for m in re.finditer(r"\b(?:function|procedure)\s+([a-z_][a-z0-9_]*)", cleaned):
        declared.add(m.group(1))
    # Variable and parameter declarations before ':' (e.g., "a, b: integer" or "const x, y: string")
    for decl_lhs in re.findall(r"([a-z_][a-z0-9_,\s]*)\s*:\s*[a-z_][a-z0-9_]*", cleaned):
        for tok in re.findall(r"\b([a-z_][a-z0-9_]*)\b", decl_lhs):
            if tok not in pascal_keywords:
                declared.add(tok)

    all_identifiers = set(re.findall(r"\b([a-z_][a-z0-9_]*)\b", cleaned))
    unknown = sorted(all_identifiers - pascal_keywords - inno6_builtins - declared)
    assert not unknown, f"Unknown Pascal Script identifiers in CertiLab.iss [Code]: {unknown}"

    # 2c. Verify exact parameter count (arity) of Inno Setup 6 built-in function/procedure calls
    expected_arity = {
        "addquotes": 1, "comparetext": 2, "custommessage": 1, "deletefile": 1, "deltree": 4,
        "direxists": 1, "exec": 6, "expandconstant": 1, "extracttemporaryfile": 1, "fileexists": 1,
        "findclose": 1, "findfirst": 2, "findnext": 1, "forcedirectories": 1, "inttostr": 1,
        "loadstringsfromfile": 2, "lowercase": 1, "msgbox": 3, "paramstr": 1, "pos": 2,
        "regdeletekeyincludingsubkeys": 2, "regdeletevalue": 3, "regkeyexists": 2,
        "regquerystringvalue": 4, "regvalueexists": 3, "regwritedwordvalue": 4,
        "regwritestringvalue": 4, "savestringstofile": 3, "savestringtofile": 3,
        "setarraylength": 2, "shellexec": 7, "sleep": 1, "strtointdef": 2, "trim": 1,
        "wizardiscomponentselected": 1,
    }
    for fn_name, want_argc in expected_arity.items():
        for m in re.finditer(rf"\b{fn_name}\s*\(", cleaned):
            start = m.end()
            depth = 1
            pos_i = start
            argc = 1
            has_tok = False
            while pos_i < len(cleaned) and depth > 0:
                ch = cleaned[pos_i]
                if ch == "(":
                    depth += 1
                    has_tok = True
                elif ch == ")":
                    depth -= 1
                elif ch == "," and depth == 1:
                    argc += 1
                elif not ch.isspace():
                    has_tok = True
                pos_i += 1
            actual_argc = argc if has_tok else 0
            assert actual_argc == want_argc, (
                f"Inno Setup built-in '{fn_name}' expects {want_argc} args, got {actual_argc}"
            )

    # 3. Excel Options OPEN registration on install & cleanup on uninstall + clean-VM Ensure-Prereqs.ps1
    assert r"\Excel\Options" in code_src, "CertiLab.iss [Code] must register CertiLab.xll under Excel\\Options"
    assert "RegisterExcelAddIn" in code_src, "CertiLab.iss [Code] must define and call RegisterExcelAddIn"
    assert "UnregisterExcelAddIn" in code_src, "CertiLab.iss [Code] must define and call UnregisterExcelAddIn"
    assert "Ensure-Prereqs.ps1" in iss_path.read_text(encoding="utf-8"), (
        "CertiLab.iss must bundle Ensure-Prereqs.ps1 for clean non-admin VMs"
    )
    assert prereq_ps1.exists(), f"Missing bundled prerequisite helper script: {prereq_ps1}"

    # 4. Brand icon wired into Inno Setup and both Windows .csproj executables
    ico_path = repo_root / "Installer" / "certilab.ico"
    assert ico_path.exists() and ico_path.stat().st_size > 1000, f"Missing valid brand icon: {ico_path}"
    assert "SetupIconFile=certilab.ico" in iss_path.read_text(encoding="utf-8"), (
        "CertiLab.iss must set SetupIconFile=certilab.ico"
    )
    for csproj_rel in (
        "Desktop/MosPractice.Desktop/MosPractice.Desktop.csproj",
        "Desktop/MosPractice.Setup/MosPractice.Setup.csproj",
    ):
        cs_txt = (repo_root / csproj_rel).read_text(encoding="utf-8")
        assert r"<ApplicationIcon>..\..\Installer\certilab.ico</ApplicationIcon>" in cs_txt, (
            f"{csproj_rel} must embed Installer\\certilab.ico via <ApplicationIcon>"
        )



