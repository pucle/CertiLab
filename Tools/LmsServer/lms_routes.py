"""LMS v2 router aggregator (split into Tools/LmsServer/lms_routers/* in Prompt 4).
Preserves exact URL prefixes, route registration order, auth dependencies, and OpenAPI contract.
"""
from fastapi import APIRouter

from lms_routers import (
    assignments,
    auth_users,
    classes,
    exams,
    questions_import,
    reports,
    submissions,
)
from lms_routers.common import (
    VALID_DIFFICULTIES,
    VALID_EXAM_MODES,
    VALID_QTYPES,
    VALID_ROLES,
    VALID_SCORING_POLICIES,
    compute_policy_score,
)

router = APIRouter(prefix="/api/lms", tags=["lms"])
router.include_router(auth_users.router)
router.include_router(classes.router)
router.include_router(exams.router)
router.include_router(questions_import.router)
router.include_router(assignments.router)
router.include_router(submissions.router)
router.include_router(reports.router)

__all__ = [
    "router",
    "compute_policy_score",
    "VALID_ROLES",
    "VALID_QTYPES",
    "VALID_DIFFICULTIES",
    "VALID_EXAM_MODES",
    "VALID_SCORING_POLICIES",
]
