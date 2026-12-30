-- Versioned private starter file assets for Authoring Studio practical exams.
-- Solved files and grading specs are NEVER stored in student-downloadable asset rows.
CREATE TABLE IF NOT EXISTS authoring_starter_assets (
    id TEXT PRIMARY KEY,
    exam_id TEXT NOT NULL,
    version INTEGER NOT NULL,
    project_id TEXT NOT NULL,
    storage_key TEXT NOT NULL,
    filename TEXT NOT NULL,
    media_type TEXT NOT NULL,
    sha256 TEXT NOT NULL,
    size_bytes INTEGER NOT NULL,
    uploaded_by TEXT NOT NULL,
    created_at TEXT NOT NULL,
    UNIQUE (exam_id, version, project_id)
);

CREATE INDEX IF NOT EXISTS idx_auth_starter_exam ON authoring_starter_assets(exam_id, version);
