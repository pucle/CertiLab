"""Database abstraction supporting SQLite (local/dev) and Neon PostgreSQL (pooled + cold-start retry)."""
from contextlib import contextmanager
import logging
import os
from pathlib import Path
import random
import sqlite3
import threading
import time
from typing import Any, Callable, Iterable, TypeVar

_T = TypeVar("_T")

logger = logging.getLogger("mospractice.db")

_TRANSIENT_SQLSTATES = {"57P01", "57P02", "57P03", "08000", "08003", "08006", "25P03"}
_RETRYABLE_TX_SQLSTATES = {"40P01", "40001"}


def _is_retryable_tx_conflict(exc: Exception) -> bool:
    state = getattr(exc, "sqlstate", None)
    if state in _RETRYABLE_TX_SQLSTATES:
        return True
    if type(exc).__name__ in ("DeadlockDetected", "SerializationFailure"):
        return True
    return "deadlock detected" in str(exc).lower()


def _is_transient_pg_error(exc: Exception) -> bool:
    state = getattr(exc, "sqlstate", None)
    if state in _TRANSIENT_SQLSTATES:
        return True
    name = type(exc).__name__
    if name in ("OperationalError", "InterfaceError", "PoolTimeout"):
        return True
    msg = str(exc).lower()
    return any(tok in msg for tok in ("terminating connection", "server closed the connection", "connection is closed", "endpoint is disabled", "compute is waking"))


class _DbTx:
    """Single-connection atomic transaction handle supporting SQLite and PostgreSQL (pooled or direct)."""

    def __init__(self, backend: str, conn: Any):
        self.backend = backend
        self._conn = conn

    def _sql(self, query: str) -> str:
        if self.backend == "postgres":
            return query.replace("?", "%s")
        return query

    def execute(self, query: str, params: Iterable[Any] = ()):
        cur = self._conn.cursor()
        cur.execute(self._sql(query), tuple(params))
        return cur

    def fetchone(self, query: str, params: Iterable[Any] = ()) -> dict[str, Any] | None:
        cur = self._conn.cursor()
        try:
            cur.execute(self._sql(query), tuple(params))
            row = cur.fetchone()
            return dict(row) if row is not None else None
        finally:
            if self.backend == "postgres":
                try:
                    cur.close()
                except Exception:
                    pass

    def fetchall(self, query: str, params: Iterable[Any] = ()) -> list[dict[str, Any]]:
        cur = self._conn.cursor()
        try:
            cur.execute(self._sql(query), tuple(params))
            return [dict(r) for r in cur.fetchall()]
        finally:
            if self.backend == "postgres":
                try:
                    cur.close()
                except Exception:
                    pass

    def commit(self) -> None:
        # Commit is intentionally deferred to the outer `with db.transaction():` exit
        pass

    def rollback(self) -> None:
        self._conn.rollback()


class DbConn:
    """Thread-safe wrapper normalizing SQLite and psycopg3 (pooled or direct) connections."""

    def __init__(self, backend: str, conn: Any = None, reconnect=None, pool: Any = None, sqlite_path: Path | None = None):
        self.backend = backend
        self.conn = conn
        self._reconnect = reconnect
        self._pool = pool
        self._sqlite_path = sqlite_path
        self._lock = threading.RLock()
        self._in_tx = False

    def _sql(self, query: str) -> str:
        if self.backend == "postgres":
            return query.replace("?", "%s")
        return query

    def _execute_pooled(self, sql: str, args: tuple[Any, ...], fetch: str = "none") -> tuple[Any, int]:
        """Execute against psycopg_pool with Neon cold-start retry (0.3s, 0.8s, 1.5s)."""
        waits = (0.3, 0.8, 1.5)
        last_exc: Exception | None = None
        for attempt in range(len(waits) + 1):
            try:
                with self._pool.connection() as conn:
                    with conn.cursor() as cur:
                        cur.execute(sql, args)
                        rc = int(cur.rowcount if cur.rowcount is not None else 0)
                        if fetch == "one":
                            row = cur.fetchone()
                            res = dict(row) if row is not None else None
                        elif fetch == "all":
                            res = [dict(r) for r in cur.fetchall()]
                        else:
                            res = None
                    conn.commit()
                    return res, rc
            except Exception as exc:
                last_exc = exc
                if attempt < len(waits) and _is_transient_pg_error(exc):
                    logger.warning("Neon transient/cold-start error (attempt %d): %s", attempt + 1, exc)
                    time.sleep(waits[attempt])
                    continue
                raise
        raise last_exc  # pragma: no cover

    def execute(self, query: str, params: Iterable[Any] = ()):
        sql = self._sql(query)
        args = tuple(params)
        if self._pool is not None:
            # Return a lightweight cursor-like object backed by pooled execution (including real .rowcount)
            rows, rc = self._execute_pooled(
                sql,
                args,
                fetch="all" if sql.lstrip().upper().startswith(("SELECT", "SHOW", "WITH")) else "none",
            )
            return _PooledResult(rows or [], rowcount=rc)

        with self._lock:
            waits = (0.3, 0.8, 1.5)
            for attempt in range(len(waits) + 1):
                try:
                    cur = self.conn.cursor()
                    cur.execute(sql, args)
                    return cur
                except Exception as exc:
                    state = getattr(exc, "sqlstate", None)
                    if self.backend != "postgres" or attempt >= len(waits):
                        raise
                    safe_read = sql.lstrip().upper().startswith(("SELECT", "SHOW", "WITH"))
                    if state == "25P02" and (safe_read or not self._in_tx):
                        self.conn.rollback()
                        continue
                    if self._reconnect and (_is_transient_pg_error(exc) or bool(getattr(self.conn, "closed", False))):
                        try:
                            self.conn.close()
                        except Exception:
                            pass
                        time.sleep(waits[attempt])
                        self.conn = self._reconnect()
                        if safe_read:
                            continue
                    raise

    def fetchone(self, query: str, params: Iterable[Any] = ()) -> dict[str, Any] | None:
        if self._pool is not None:
            res, _ = self._execute_pooled(self._sql(query), tuple(params), fetch="one")
            return res
        with self._lock:
            cur = self.execute(query, params)
            row = cur.fetchone()
            return dict(row) if row is not None else None

    def fetchall(self, query: str, params: Iterable[Any] = ()) -> list[dict[str, Any]]:
        if self._pool is not None:
            res, _ = self._execute_pooled(self._sql(query), tuple(params), fetch="all")
            return res
        with self._lock:
            cur = self.execute(query, params)
            return [dict(r) for r in cur.fetchall()]

    @contextmanager
    def transaction(self):
        """Run a multi-statement unit of work atomically on a single connection with automatic COMMIT/ROLLBACK."""
        if self._pool is not None:
            with self._pool.connection() as conn:
                try:
                    yield _DbTx(self.backend, conn)
                    conn.commit()
                except Exception:
                    try:
                        conn.rollback()
                    except Exception:
                        pass
                    raise
            return

        with self._lock:
            if self.backend == "sqlite":
                if self._in_tx:
                    sp_name = f"sp_{int(time.monotonic_ns())}"
                    self.conn.execute(f"SAVEPOINT {sp_name}")
                    try:
                        yield _DbTx(self.backend, self.conn)
                        self.conn.execute(f"RELEASE SAVEPOINT {sp_name}")
                    except Exception:
                        try:
                            self.conn.execute(f"ROLLBACK TO SAVEPOINT {sp_name}")
                            self.conn.execute(f"RELEASE SAVEPOINT {sp_name}")
                        except Exception:
                            pass
                        raise
                    return
                if getattr(self.conn, "in_transaction", False):
                    self.conn.commit()
                self.conn.execute("BEGIN IMMEDIATE")
            elif self.backend == "postgres":
                try:
                    # 3 == PQTRANS_INERROR: clear stale aborted transaction before starting a new atomic unit
                    if getattr(getattr(self.conn, "info", None), "transaction_status", 0) == 3:
                        self.conn.rollback()
                except Exception:
                    pass
                # Ensure unpooled connection survived idle periods / server restarts before beginning unit of work
                if self._reconnect is not None:
                    need_reconnect = bool(getattr(self.conn, "closed", False))
                    if not need_reconnect:
                        try:
                            with self.conn.cursor() as probe:
                                probe.execute("SELECT 1")
                            self.conn.rollback()
                        except Exception as probe_exc:
                            if _is_transient_pg_error(probe_exc) or bool(getattr(self.conn, "closed", False)):
                                need_reconnect = True
                            else:
                                try:
                                    self.conn.rollback()
                                except Exception:
                                    pass
                    if need_reconnect:
                        try:
                            self.conn.close()
                        except Exception:
                            pass
                        self.conn = self._reconnect()
            self._in_tx = True
            try:
                yield _DbTx(self.backend, self.conn)
                self.conn.commit()
            except Exception:
                try:
                    self.conn.rollback()
                except Exception:
                    pass
                raise
            finally:
                self._in_tx = False

    def run_in_transaction(self, fn: Callable[["_DbTx"], _T], max_retries: int = 3) -> _T:
        """Execute ``fn(tx)`` atomically inside ``self.transaction()``, retrying the entire unit on PostgreSQL 40P01/40001."""
        retries = max(0, int(max_retries))
        for attempt in range(retries + 1):
            try:
                with self.transaction() as tx:
                    return fn(tx)
            except Exception as exc:
                if attempt < retries and _is_retryable_tx_conflict(exc):
                    delay = (0.025 * (2 ** attempt)) + random.uniform(0.0, 0.025)
                    logger.warning(
                        "Retrying DB transaction after deadlock/serialization conflict (sqlstate=%s, attempt=%d/%d): %s",
                        getattr(exc, "sqlstate", "?"),
                        attempt + 1,
                        retries,
                        exc,
                    )
                    time.sleep(delay)
                    continue
                raise
        raise RuntimeError("Unreachable transaction retry loop")  # pragma: no cover

    def executescript(self, script: str):
        if self._pool is not None:
            with self._pool.connection() as conn:
                with conn.cursor() as cur:
                    for stmt in [s.strip() for s in script.split(";") if s.strip()]:
                        cur.execute(stmt)
                conn.commit()
            return
        with self._lock:
            if self.backend == "sqlite":
                self.conn.executescript(script)
            else:
                cur = self.conn.cursor()
                for stmt in [s.strip() for s in script.split(";") if s.strip()]:
                    cur.execute(stmt)
                self.conn.commit()

    def commit(self):
        if self._pool is not None:
            return  # Pooled calls auto-commit per statement/unit
        with self._lock:
            self.conn.commit()

    def rollback(self):
        if self._pool is not None:
            return
        with self._lock:
            if self.conn is not None:
                self.conn.rollback()

    def get_db_size_bytes(self) -> int:
        if self.backend == "postgres":
            row = self.fetchone("SELECT pg_database_size(current_database()) AS sz")
            return int(row["sz"]) if row and row.get("sz") is not None else 0
        if self._sqlite_path and self._sqlite_path.exists():
            return int(self._sqlite_path.stat().st_size)
        return 0

    def close(self):
        if self._pool is not None:
            try:
                self._pool.close()
            except Exception:
                pass
        if self.conn is not None:
            try:
                self.conn.close()
            except Exception:
                pass


class _PooledResult:
    """Minimal cursor shim for legacy callers doing db.execute(...).fetchone() / iteration / .rowcount."""

    def __init__(self, rows: list[dict[str, Any]], rowcount: int = 0):
        self._rows = rows
        self.rowcount = int(rowcount if rowcount is not None else 0)

    def fetchone(self):
        return self._rows[0] if self._rows else None

    def fetchall(self):
        return list(self._rows)

    def __iter__(self):
        return iter(self._rows)


_cached_db: DbConn | None = None
_cached_key: str | None = None


def create_connection(data_dir: Path | None = None, database_url: str | None = None) -> DbConn:
    # Prefer Neon pooled endpoint (DATABASE_POOLED_URL) when configured
    url = (
        database_url
        if database_url is not None
        else (os.environ.get("DATABASE_POOLED_URL") or os.environ.get("DATABASE_URL") or "")
    ).strip()
    if url.startswith("postgres://") or url.startswith("postgresql://"):
        import psycopg
        from psycopg.rows import dict_row

        use_pool = os.environ.get("DB_USE_POOL", "true").strip().lower() != "false"
        if use_pool:
            try:
                from psycopg_pool import ConnectionPool

                min_sz = max(1, int(os.environ.get("DB_POOL_MIN", "1")))
                max_sz = max(min_sz, int(os.environ.get("DB_POOL_MAX", "5")))
                # Note: Neon PgBouncer (-pooler) rejects `options=-c statement_timeout=...` in the startup packet.
                pool = ConnectionPool(
                    conninfo=url,
                    min_size=min_sz,
                    max_size=max_sz,
                    max_idle=180,
                    max_lifetime=1800,
                    timeout=25,
                    check=ConnectionPool.check_connection,
                    open=True,
                    kwargs={
                        "row_factory": dict_row,
                        "prepare_threshold": None,
                        "connect_timeout": 10,
                    },
                )
                return DbConn("postgres", pool=pool)
            except ImportError:
                logger.warning("psycopg_pool not installed; falling back to single psycopg connection.")

        def connect():
            return psycopg.connect(url, row_factory=dict_row, prepare_threshold=None)

        return DbConn("postgres", conn=connect(), reconnect=connect)

    root = data_dir or Path(os.environ.get("LMS_DATA", "data"))
    root.mkdir(parents=True, exist_ok=True)
    db_path = root / "lms.db"
    conn = sqlite3.connect(db_path, check_same_thread=False)
    conn.row_factory = sqlite3.Row
    conn.execute("PRAGMA journal_mode=WAL")
    conn.execute("PRAGMA foreign_keys=ON")
    return DbConn("sqlite", conn=conn, sqlite_path=db_path)


def get_db(data_dir: Path | None = None) -> DbConn:
    global _cached_db, _cached_key
    root = str(data_dir or Path(os.environ.get("LMS_DATA", "data")))
    url = (os.environ.get("DATABASE_POOLED_URL") or os.environ.get("DATABASE_URL") or "").strip()
    key = f"{url}|{root}"
    if _cached_db is None or _cached_key != key:
        _cached_db = create_connection(Path(root), url)
        _cached_key = key
    return _cached_db


def reset_db_cache():
    global _cached_db, _cached_key
    if _cached_db is not None:
        _cached_db.close()
    _cached_db = None
    _cached_key = None
