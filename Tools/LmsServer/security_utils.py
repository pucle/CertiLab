"""Security & Reliability utilities for CertiLab LMS Backend (Prompt 5):
- Structured log redaction (never logs password, token, authorization, secret, pin).
- Classroom-safe rate limiting (40+ students on a shared NAT IP never falsely blocked,
  while credential brute-force and PIN scanning are blocked with 429 + Retry-After).
- Atomic Idempotency-Key persistence helpers compatible with SQLite and PostgreSQL.
"""
from __future__ import annotations

import hashlib
import json
import os
import re
import threading
import time
from collections import deque
from datetime import datetime, timezone
from typing import Any

_SENSITIVE_KEY_TOKENS = (
    "password",
    "passwd",
    "secret",
    "token",
    "authorization",
    "cookie",
    "pin",
    "code_verifier",
    "api_key",
    "access_key",
    "private_key",
)
_BEARER_RE = re.compile(r"(?i)\bBearer\s+[A-Za-z0-9\-_\.=]+")


def sanitize_for_log(value: Any, _depth: int = 0) -> Any:
    """Recursively redact sensitive keys and bearer tokens before writing structured logs."""
    if _depth > 6:
        return "[TRUNCATED]"
    if isinstance(value, dict):
        out: dict[str, Any] = {}
        for k, v in value.items():
            kl = str(k).lower()
            if any(tok in kl for tok in _SENSITIVE_KEY_TOKENS):
                out[k] = "[REDACTED]"
            else:
                out[k] = sanitize_for_log(v, _depth + 1)
        return out
    if isinstance(value, (list, tuple)):
        return [sanitize_for_log(x, _depth + 1) for x in value[:50]]
    if isinstance(value, str):
        return _BEARER_RE.sub("Bearer [REDACTED]", value)
    return value


class ClassroomRateLimiter:
    """Bounded in-memory sliding-window limiter safe for 40-student shared classroom NAT IPs.

    - General bucket: high per-IP cap (env RATE_LIMIT_PER_MIN, default 600/min).
    - Auth failure bucket: counts ONLY failed auth attempts per IP (env RATE_LIMIT_AUTH_FAIL_PER_MIN, default 15/min),
      so 40 legitimate students logging in simultaneously from 1 IP incur 0 failure weight.
    - PIN failure bucket: counts ONLY failed room PIN joins per IP (env RATE_LIMIT_PIN_FAIL_PER_MIN, default 15/min),
      so 40 legitimate students joining a valid room PIN simultaneously from 1 IP incur 0 failure weight.
    """

    def __init__(self) -> None:
        self._lock = threading.Lock()
        self._general: dict[str, deque[float]] = {}
        self._auth_fail: dict[str, deque[float]] = {}
        self._pin_fail: dict[str, deque[float]] = {}

    @staticmethod
    def _limit(env_name: str, default_val: int, floor: int = 3) -> int:
        try:
            return max(floor, int(os.environ.get(env_name, str(default_val))))
        except Exception:
            return default_val

    @staticmethod
    def _prune(dq: deque[float], now: float, window_sec: float = 60.0) -> None:
        cutoff = now - window_sec
        while dq and dq[0] < cutoff:
            dq.popleft()

    def _evict_if_huge(self, store: dict[str, deque[float]], now: float) -> None:
        if len(store) > 2000:
            stale = [k for k, dq in store.items() if not dq or (now - dq[-1]) > 60.0]
            for k in stale:
                store.pop(k, None)
            if len(store) > 2000:
                store.clear()

    def is_auth_path(self, path: str) -> bool:
        return path in (
            "/api/lms/auth/login",
            "/api/lms/auth/student-login",
            "/api/auth/app-exchange",
            "/api/auth/device/poll",
        )

    def is_pin_path(self, path: str) -> bool:
        return path == "/api/live/rooms/join"

    def check_before_request(self, ip: str, path: str) -> tuple[bool, int, str]:
        """Return (allowed, retry_after_sec, reason)."""
        now = time.monotonic()
        with self._lock:
            self._evict_if_huge(self._general, now)
            if self.is_auth_path(path):
                dq_a = self._auth_fail.get(ip)
                if dq_a is not None:
                    self._prune(dq_a, now)
                    if len(dq_a) >= self._limit("RATE_LIMIT_AUTH_FAIL_PER_MIN", 15, floor=3):
                        return False, 30, "Đăng nhập sai quá nhiều lần. Vui lòng đợi 30 giây rồi thử lại."
            if self.is_pin_path(path):
                dq_p = self._pin_fail.get(ip)
                if dq_p is not None:
                    self._prune(dq_p, now)
                    if len(dq_p) >= self._limit("RATE_LIMIT_PIN_FAIL_PER_MIN", 15, floor=3):
                        return False, 30, "Nhập sai mã PIN quá nhiều lần. Vui lòng đợi 30 giây rồi thử lại."

            dq = self._general.setdefault(ip, deque())
            self._prune(dq, now)
            if len(dq) >= self._limit("RATE_LIMIT_PER_MIN", 600, floor=30):
                return False, 10, "Bạn thao tác quá nhanh. Vui lòng đợi vài giây rồi thử lại."
            dq.append(now)
            return True, 0, ""

    def record_after_response(self, ip: str, path: str, status_code: int) -> None:
        """Record only failed auth or failed PIN attempts to protect shared classroom NAT IPs."""
        if status_code < 400 or status_code == 429:
            return
        now = time.monotonic()
        with self._lock:
            if self.is_auth_path(path) and status_code in (400, 401, 403):
                self._evict_if_huge(self._auth_fail, now)
                dq = self._auth_fail.setdefault(ip, deque())
                self._prune(dq, now)
                dq.append(now)
            elif self.is_pin_path(path) and status_code in (400, 403, 404):
                self._evict_if_huge(self._pin_fail, now)
                dq = self._pin_fail.setdefault(ip, deque())
                self._prune(dq, now)
                dq.append(now)


def _idem_hash(user_id: str, route: str, raw_key: str) -> str:
    h = hashlib.sha256(f"{user_id}|{route}|{raw_key.strip()}".encode("utf-8")).hexdigest()
    return h


def lookup_idempotency(
    db,
    user_id: str,
    route: str,
    raw_key: str | None,
    *,
    strict: bool = False,
) -> dict[str, Any] | None:
    if not raw_key or not raw_key.strip():
        return None
    kh = _idem_hash(user_id, route, raw_key)
    if strict:
        row = db.fetchone("SELECT status_code, response_json FROM idempotency_keys WHERE key_hash = ?", (kh,))
        return json.loads(row["response_json"]) if row else None
    try:
        row = db.fetchone("SELECT status_code, response_json FROM idempotency_keys WHERE key_hash = ?", (kh,))
        if row:
            return json.loads(row["response_json"])
    except Exception:
        if hasattr(db, "rollback"):
            try:
                db.rollback()
            except Exception:
                pass
        return None
    return None


def save_idempotency(
    db,
    user_id: str,
    route: str,
    raw_key: str | None,
    payload: dict[str, Any],
    status_code: int = 200,
    *,
    strict: bool = False,
) -> None:
    if not raw_key or not raw_key.strip():
        return
    kh = _idem_hash(user_id, route, raw_key)
    now = datetime.now(timezone.utc).isoformat()
    sql = (
        "INSERT INTO idempotency_keys(key_hash, user_id, route, status_code, response_json, created_at) "
        "VALUES(?,?,?,?,?,?) ON CONFLICT (key_hash) DO NOTHING"
    )
    params = (kh, user_id, route, int(status_code), json.dumps(payload, ensure_ascii=False), now)
    if strict:
        db.execute(sql, params)
        return
    try:
        db.execute(sql, params)
        db.commit()
    except Exception:
        if hasattr(db, "rollback"):
            try:
                db.rollback()
            except Exception:
                pass
