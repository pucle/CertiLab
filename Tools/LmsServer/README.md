# CertiLab Backend API & Live Game Server (FastAPI + WebSocket)

Backend chính của **CertiLab v2.0.0** (tương thích ngược với biến môi trường và API cũ của `MosPractice` / `ExcelPractice`).

## 1. Chạy nhanh ở môi trường local

```powershell
pip install -r requirements.txt
copy .env.example .env   # điền JWT_SECRET, ADMIN_TOKEN, ... (không commit .env)

# Đường dẫn tới CLI Grader (tùy chọn nhưng cần để chấm thực hành & audit-pair)
$env:MOSPRACTICE_CLI="dotnet D:\Downloads\ExcelPractice\Release\GradeCli\mospractice-cli.dll"

# Chạy migration (tùy chọn, server cũng tự chạy khi khởi động tùy cấu hình)
python migrate.py upgrade

# Khởi động FastAPI + WebSocket
uvicorn server:app --host 0.0.0.0 --port 8000
```

## 2. Kiến trúc module chính

| Nhóm | File / Router | Chức năng |
|---|---|---|
| **Core & Infra** | `server.py`, `db.py`, `migrate.py`, `storage.py`, `auth.py`, `ops_routes.py` | Khởi tạo FastAPI, middleware CORS/lỗi, SQLite (local) / PostgreSQL (production), Local / S3-compatible (Backblaze B2), JWT (chấp nhận cả `iss` cũ để không downtime), health/ready probes (`/health`, `/healthz`, `/readyz`). |
| **LMS & Lớp học** | `lms_routes.py`, `lms_routers/`, `attempts_routes.py`, `session_package_routes.py` | Quản lý lớp, import học viên CSV, ngân hàng câu hỏi, bộ đề, giao bài, thi chính thức, nộp bài và chấm lại qua `mospractice-cli`. |
| **Authoring Studio (Zero-AI)** | `authoring_routes.py`, `authoring_outline.py`, `authoring_samples/` | Soạn đề bằng Form/Outline/Prompt không dùng AI, catalog hợp nhất **86 phép chấm** từ `Core/CheckSpecs.cs` (31 phép pair-verified), **`audit-pair`** theo từng project ràng buộc `starter_sha256`, upload/download **starter assets có phiên bản** (migration `015`), và **`publish-to-exam-set`**. |
| **Thi đấu Live Game** | `live_routes.py`, `live_engine.py`, `live_analytics.py`, `scoring.py`, `quiz_grader.py`, `game_modes/` | PIN 6 số, WebSocket đồng bộ `serverNow`, 5 loại Quiz + câu thực hành chấm trên server, **6 chế độ chơi**: `classic`, `self_paced`, `team_pk`, `pvp_1v1`, `race`, `survival`. |
| **Tự học, Cộng đồng & Phân tích** | `self_study_routes.py`, `community_routes.py`, `auth_oauth_routes.py`, `student_analytics_routes.py`, `teacher_analytics_routes.py`, `addin_routes.py` | Study Guide, tự học, chia sẻ cộng đồng & quyền riêng tư, OAuth + Onboarding, phân tích mục tiêu MOS cho học viên & giáo viên, API cho Add-in/Desktop. |

## 3. Migrations cơ sở dữ liệu

Thư mục `migrations/` gồm **15 cặp migration** có thể rollback (`001` → `015`):
- `001_lms_core` · `002_live_game` · `003_profiles_and_reports` · `004_practice_live` · `005_legacy_assignments`
- `006_self_study` · `007_mos_platform_core` · `008_auth_oauth_onboarding` · `009_gmetrix_sessions` · `010_community_privacy`
- `011_authoring_studio` · `012_perf_indexes` · `013_subject_classification` · `014_idempotency_keys` · `015_authoring_starter_assets`

```powershell
python migrate.py upgrade
python migrate.py downgrade --steps 1
```

## 4. Các endpoint Authoring Studio quan trọng (`/api/authoring/...`)

- `GET /catalog` — catalog phép chấm hợp nhất từ `Core/CheckSpecs.cs`
- `GET /samples` & `GET /sample-bundle/{app}/{item}` — bộ đề mẫu Word/Excel/PowerPoint
- `GET /prompt` — template prompt có cấu trúc (zero-AI)
- `POST /parse-outline` & `POST /validate-strict` — phân tích & kiểm tra nghiêm ngặt đề cương
- `POST /audit-pair` — kiểm định cặp file starter/solved theo từng project (ràng buộc `starter_sha256`)
- `POST /exams/{exam_id}/upload-starter` & `GET /exams/{exam_id}/projects/{project_id}/starter` — quản lý starter assets có phiên bản
- `POST /exams/{exam_id}/publish-to-exam-set` — xuất bản đề đã audit sang bộ đề lớp học

## 5. Docker & Deploy (Render)

`Dockerfile` build đa tầng kèm **.NET 8 Runtime + `mospractice-cli`** và **bắt buộc copy `Core/CheckSpecs.cs`** vào runtime image (fail loudly nếu thiếu). Biến môi trường mẫu xem tại `.env.example`, blueprint xem tại `../../render.yaml`.

Hỗ trợ cả biến môi trường `MOSPRACTICE_CLI` và tên cũ `EXPRACTICE_CLI`.

## 6. Kiểm thử

```powershell
pytest
```

Các bộ test chính nằm trong `tests/` (bao gồm `test_contracts_p3.py`, `test_authoring_strict.py`, `test_authoring_e2e_delivery.py`, `test_live_pin_modes.py`, v.v.) và script kiểm thử tải `load_test.py`.
