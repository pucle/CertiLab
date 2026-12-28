"""Blocker #5 — Rate limit behind Render/Cloudflare proxy.

Requirements:
- Local (no CLIENT_IP_HEADER, not Render): use socket peer only, NEVER X-Forwarded-For.
- CLIENT_IP_HEADER=cf-connecting-ip: accept only exactly ONE valid IP in that header.
- Missing/invalid header (or RENDER=true without CLIENT_IP_HEADER): log a warning, do NOT trust
  X-Forwarded-For, fall back to the socket peer.
- Rate-limit stores are bounded LRU and never wiped wholesale (no store.clear()), so an IP flood
  cannot unblock an attacker.
"""
from __future__ import annotations

import logging
import os
import sys
import tempfile
from pathlib import Path

import pytest

SERVER_DIR = Path(__file__).resolve().parent.parent
if str(SERVER_DIR) not in sys.path:
    sys.path.insert(0, str(SERVER_DIR))


@pytest.fixture(scope="module")
def b5_app():
    tmp = tempfile.mkdtemp(prefix="certilab_b5_")
    os.environ["DATABASE_URL"] = ""
    os.environ["STORAGE_BACKEND"] = "local"
    os.environ["LMS_DATA"] = tmp
    os.environ["JWT_SECRET"] = "b5-proxy-test-secret-0123456789abcdef"
    os.environ["ADMIN_TOKEN"] = "b5-proxy-admin-token-0123456789"
    os.environ["ENABLE_LMS_V2"] = "true"
    os.environ["ENABLE_LIVE_GAME"] = "true"

    import db as db_mod
    db_mod._DB_SINGLETON = None

    import server
    from fastapi.testclient import TestClient

    server.init_runtime()
    with TestClient(server.app) as c:
        yield c, server


@pytest.fixture()
def fresh_limiter(b5_app, monkeypatch):
    c, server = b5_app
    from security_utils import ClassroomRateLimiter

    monkeypatch.setattr(server, "_rate_limiter", ClassroomRateLimiter())
    monkeypatch.setenv("RATE_LIMIT_AUTH_FAIL_PER_MIN", "5")
    monkeypatch.delenv("CLIENT_IP_HEADER", raising=False)
    monkeypatch.delenv("RENDER", raising=False)
    return c, server


def _failed_logins(c, n, header_fn):
    out = []
    for i in range(n):
        r = c.post(
            "/api/lms/auth/login",
            headers=header_fn(i),
            json={"username": "b5_nobody", "password": "wrong_password"},
        )
        out.append(r.status_code)
    return out


def test_b5_local_mode_ignores_spoofed_xff_and_uses_socket_peer(fresh_limiter):
    c, _ = fresh_limiter
    statuses = _failed_logins(c, 10, lambda i: {"X-Forwarded-For": f"198.51.100.{i + 1}"})
    assert 429 in statuses, f"Rotating X-Forwarded-For bypassed the limiter in local mode: {statuses}"


def test_b5_render_cf_connecting_ip_single_valid_ip(fresh_limiter, monkeypatch):
    c, _ = fresh_limiter
    monkeypatch.setenv("CLIENT_IP_HEADER", "cf-connecting-ip")
    monkeypatch.setenv("RENDER", "true")
    statuses = _failed_logins(
        c, 10,
        lambda i: {"X-Forwarded-For": f"203.0.113.{i + 1}", "CF-Connecting-IP": "198.51.100.77"},
    )
    assert 429 in statuses, f"CF-Connecting-IP was not used as the client key: {statuses}"


@pytest.mark.parametrize(
    "bad_headers",
    [
        {"CF-Connecting-IP": "1.2.3.4, 5.6.7.8"},
        {"CF-Connecting-IP": "not-an-ip"},
        {},
    ],
    ids=["multi_ip", "not_an_ip", "missing"],
)
def test_b5_render_invalid_or_missing_header_never_trusts_xff(fresh_limiter, monkeypatch, caplog, bad_headers):
    c, _ = fresh_limiter
    monkeypatch.setenv("CLIENT_IP_HEADER", "cf-connecting-ip")
    monkeypatch.setenv("RENDER", "true")
    import security_utils
    monkeypatch.setattr(security_utils, "_LAST_WARN_AT", {}, raising=False)
    with caplog.at_level(logging.WARNING, logger="mospractice.security"):
        statuses = _failed_logins(
            c, 10, lambda i: {"X-Forwarded-For": f"203.0.113.{i + 1}", **bad_headers}
        )
    assert 429 in statuses, f"Fell back to X-Forwarded-For with bad CF header: {statuses}"
    assert any("client_ip_header" in rec.getMessage() for rec in caplog.records), "No warning was logged"


def test_b5_extract_client_ip_unit(monkeypatch, caplog):
    from starlette.requests import Request
    import security_utils
    from security_utils import extract_client_ip

    def req(headers):
        return Request({
            "type": "http",
            "method": "GET",
            "path": "/",
            "headers": [(k.lower().encode(), v.encode()) for k, v in headers],
            "client": ("10.0.0.9", 5555),
        })

    monkeypatch.delenv("CLIENT_IP_HEADER", raising=False)
    monkeypatch.delenv("RENDER", raising=False)
    assert extract_client_ip(req([("X-Forwarded-For", "1.1.1.1")])) == "10.0.0.9"

    monkeypatch.setenv("CLIENT_IP_HEADER", "cf-connecting-ip")
    assert extract_client_ip(req([("CF-Connecting-IP", "203.0.113.5")])) == "203.0.113.5"
    assert extract_client_ip(req([("CF-Connecting-IP", " 2001:DB8::1 ")])) == "2001:db8::1"
    # Two occurrences of the header -> not exactly one IP -> peer
    assert extract_client_ip(req([("CF-Connecting-IP", "203.0.113.5"), ("CF-Connecting-IP", "203.0.113.6")])) == "10.0.0.9"
    monkeypatch.setattr(security_utils, "_LAST_WARN_AT", {}, raising=False)
    with caplog.at_level(logging.WARNING, logger="mospractice.security"):
        assert extract_client_ip(req([("CF-Connecting-IP", "nope"), ("X-Forwarded-For", "1.1.1.1")])) == "10.0.0.9"
    assert any("client_ip_header" in r.getMessage() for r in caplog.records)

    monkeypatch.delenv("CLIENT_IP_HEADER", raising=False)
    monkeypatch.setenv("RENDER", "true")
    assert extract_client_ip(req([("X-Forwarded-For", "1.1.1.1")])) == "10.0.0.9"


def test_b5_bounded_lru_never_clears_blocked_attacker_on_ip_flood(monkeypatch):
    from security_utils import ClassroomRateLimiter

    monkeypatch.setenv("RATE_LIMIT_AUTH_FAIL_PER_MIN", "5")
    lim = ClassroomRateLimiter()
    path = "/api/lms/auth/login"
    attacker = "198.51.100.9"
    for _ in range(5):
        lim.record_after_response(attacker, path, 401)
    assert lim.check_before_request(attacker, path)[0] is False

    for i in range(2500):
        ip = f"10.{(i >> 16) & 255}.{(i >> 8) & 255}.{i & 255}"
        lim.check_before_request(ip, path)
        lim.record_after_response(ip, path, 401)

    allowed, retry_after, _ = lim.check_before_request(attacker, path)
    assert allowed is False and retry_after > 0, "IP flood wiped the limiter and unblocked the attacker"


def test_b5_pin_rate_limiter_bounded_and_keeps_attacker(monkeypatch):
    from fastapi import HTTPException
    import live_engine

    lim = live_engine.PinRateLimiter(max_failures=8, window_sec=60)
    for _ in range(8):
        lim.record_failure("198.51.100.9")
    with pytest.raises(HTTPException):
        lim.check("198.51.100.9")

    cap = getattr(live_engine, "PIN_LIMITER_MAX_KEYS", 4096)
    for i in range(cap + 1000):
        lim.record_failure(f"key-{i}")

    assert len(lim._failures) <= cap, f"PinRateLimiter is unbounded: {len(lim._failures)} keys"
    with pytest.raises(HTTPException):
        lim.check("198.51.100.9")
