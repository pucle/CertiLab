-- Prompt 5: Reversible idempotency_keys table for atomic, duplicate-proof submission & start endpoints.
CREATE TABLE IF NOT EXISTS idempotency_keys (
    key_hash TEXT PRIMARY KEY,
    user_id TEXT NOT NULL,
    route TEXT NOT NULL,
    status_code INTEGER NOT NULL DEFAULT 200,
    response_json TEXT NOT NULL,
    created_at TEXT NOT NULL
);

CREATE INDEX IF NOT EXISTS idx_idempotency_user_created ON idempotency_keys(user_id, created_at);
