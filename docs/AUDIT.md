# CertiLab — Báo cáo Khảo sát Sự thật & Baseline (Prompt 1)

- **Ngày khảo sát:** 2026-12-27
- **Repository:** `d:\Downloads\ExcelPractice`
- **Commit nền (trước audit):** `9743bd7` (`main`)
- **Môi trường cục bộ:** Windows, `.NET SDK 8.0.427`, `Python 3.11.9` (`pytest 8.4.2`), `Node.js` + `Vite 5.4.21`, **không cài Docker cục bộ** (`docker` not recognized).
- **Quy tắc tuân thủ:** Không sửa bất kỳ file code/config nào; không chạm Neon/B2 production; không in giá trị secret.

---

## 1. Baseline Build & Test (Lệnh thật, thời gian, Pass/Fail/Skip, Warning theo mã)

### 1.1. Build toàn bộ 10 dự án `.NET 8`

Lệnh chạy cho từng `.csproj`:
```powershell
dotnet build <csproj> -c Release -p:EnableSourceControlManagerQueries=false --no-restore --no-incremental
```

| Dự án (`.csproj`) | TFM | Exit | Thời gian | Errors | Warnings |
|---|---|---:|---:|---:|---:|
| `Core/ExamEngine.Core.csproj` | `net8.0` | 0 | 6.10s | 0 | 2 |
| `Desktop/MosPractice.Desktop/MosPractice.Desktop.csproj` | `net8.0-windows` | 0 | 10.32s | 0 | 30 |
| `AddIn/MosPractice.AddIn.csproj` | `net8.0-windows` | 0 | 15.16s | 0 | 10 |
| `Desktop/MosPractice.CrossPlatform/MosPractice.CrossPlatform.csproj` | `net8.0` | 0 | 6.01s | 0 | 2 |
| `Desktop/MosPractice.Setup/MosPractice.Setup.csproj` | `net8.0-windows` | 0 | 2.45s | 0 | 0 |
| `Desktop/MosPractice.ComSpike/MosPractice.ComSpike.csproj` | `net8.0-windows` | 0 | 5.75s | 0 | 2 |
| `Tools/GradeCli/MosPractice.Cli.csproj` | `net8.0` | 0 | 5.96s | 0 | 2 |
| `Tests/MosGraderTests/MosGraderTests.csproj` | `net8.0` | 0 | 10.03s | 0 | 2 |
| `Tests/CheckerSmoke/CheckerSmoke.csproj` | `net8.0` | 0 | 6.27s | 0 | 2 |
| `Tests/ReaderSmoke/ReaderSmoke.csproj` | `net8.0` | 0 | 7.35s | 0 | 2 |

**Tổng hợp Warning theo mã (trên cả 10 lượt build):**

| Mã warning | Tổng dòng warning | Số điểm gốc duy nhất | Vị trí `file:dòng` & nguyên nhân thật |
|---|---:|---:|---|
| `MSB3277` | 22 | 1 | `Desktop/MosPractice.Desktop/MosPractice.Desktop.csproj:26` — gói `Microsoft.Web.WebView2 1.0.2903.40` (`buildTransitive`) tự kéo `Microsoft.Web.WebView2.Wpf.dll` (`WindowsBase 5.0.0.0`) xung đột với `WindowsBase 4.0.0.0` của `net8.0-windows` WinForms. |
| `CS8604` | 18 | 1 | `Core/XlsxBook.cs:294` — đối số `c` có thể null khi gọi `XmlX.Kids(XContainer c, string local)` (bị lặp lại ở mọi project tham chiếu `Core`). |
| `CS8602` | 12 | 6 | `Desktop/MosPractice.Desktop/OfficeComHost.cs:124,257,258` (3 điểm) và `AddIn/LiveSession.cs:177,180,181` (3 điểm) — dereference biến nullable (`dynamic?` / reference nullable). |
| `NU1900` | 2 | 1 | `AddIn/MosPractice.AddIn.csproj` — không tải được chỉ mục lỗ hổng NuGet từ `https://api.nuget.org/v3/index.json` trong môi trường mạng hạn chế. |

### 1.2. Test suite `.NET 8` & Desktop Self-Tests

> **Lưu ý quan trọng:** `Tests/MosGraderTests`, `Tests/CheckerSmoke`, `Tests/ReaderSmoke` đều là `<OutputType>Exe</OutputType>` (console app tự kiểm tra, **không phải** xUnit/NUnit). Chạy `dotnet test` sẽ báo build thành công nhưng **0 test được chạy** — bắt buộc dùng `dotnet run` hoặc gọi `.exe`.

| Bộ kiểm thử | Lệnh chạy | Thời gian | Kết quả (Pass / Fail / Skip) | Exit |
|---|---|---:|---|---:|
| OOXML Grader (Excel + Word + PPT + SolutionRecorder + SeedVariant) | `dotnet run --project Tests/MosGraderTests/MosGraderTests.csproj -c Release --no-build` | 4.45s | **83 pass / 0 fail / 0 skip** | 0 |
| Validate 6 đề mẫu MO-110/210/310 (0 điểm khi chưa làm) | `dotnet run --project Tools/GradeCli/MosPractice.Cli.csproj -c Release --no-build -- validate --exam AddIn/Exams/Samples --check-zero` | 2.34s | **6 pass / 0 fail / 0 skip** | 0 |
| CheckerSmoke (cwd=`Tests/CheckerSmoke`) | `.\bin\Release\net8.0\CheckerSmoke.exe` | 2.32s | **179 pass / 0 fail / 0 skip** (`TẤT CẢ 179 CHECK ĐÚNG NHƯ MONG ĐỢI`) | 0 |
| ReaderSmoke (cwd=`Tests/ReaderSmoke`) | `.\bin\Release\net8.0\ReaderSmoke.exe` | 0.95s | **Pass** (`ALL READER TESTS OK`) | 0 |
| Desktop Dock Stability (20-cycle AppBar + 0px drift + self-heal) | `Desktop/MosPractice.Desktop/bin/Release/net8.0-windows/MosPractice.Desktop.exe --self-test-dock` | 5.14s | **4 pass / 0 fail / 0 skip** (`0px DRIFT`) | 0 |
| Desktop API Wake / Idempotency-Key / Offline | `Desktop/MosPractice.Desktop/bin/Release/net8.0-windows/MosPractice.Desktop.exe --self-test-api-wake` | 6.05s | **9 pass / 0 fail / 0 skip** | 0 |
| `--self-test-api-wake-60s`, `--self-test-open`, `--self-test-v15` | Chưa chạy trong baseline (60s thực / cần gói server xuất ra / cần đường dẫn outDir) | — | **Chưa kiểm** | — |

### 1.3. Build & Test `Web/` (React 18 + TypeScript 5.6 + Vite 5.4)

| Mục | Lệnh chạy (cwd=`Web/`) | Thời gian | Kết quả | Exit |
|---|---|---:|---|---:|
| TypeScript + Vite production build | `npm run build` (`tsc && vite build`) | 57.60s (lần 1: 33.46s; Vite transform 5.99s) | **Pass** (86 modules, 0 lỗi TS, 0 warning Vite) | 0 |
| Unit test `officeHost.test.mjs` | `node --test src/utils/__tests__/officeHost.test.mjs` | 0.19s | **3 pass / 0 fail / 0 skip** | 0 |
| Unit test `src/utils/quizState.test.ts` | Không có script chạy trong `Web/package.json` | — | **Không được chạy** (`runQuizStateTests()` chỉ được `export`, không có runner hay script `npm test`) | — |

### 1.4. Test Backend `Tools/LmsServer/` (FastAPI + SQLite cục bộ)

Biến môi trường cục bộ: `DATABASE_URL=""`, `STORAGE_BACKEND="local"`.

| Lượt chạy | Lệnh chạy (cwd=`Tools/LmsServer`) | Thời gian | Kết quả | Exit |
|---|---|---:|---|---:|
| Chạy mặc định | `pytest --tb=short -q` | 29.33s | **2 collection errors** (không chạy được test nào) | 2 |
| Chạy kèm `EXPRACTICE_CLI` + bỏ qua `tests/load_test.py` | `EXPRACTICE_CLI="dotnet D:\Downloads\ExcelPractice\Tools\GradeCli\bin\Release\net8.0\mospractice-cli.dll" pytest --ignore=tests/load_test.py -q` | 27.14s | **1 collection error** (`test_server.py:19 KeyError: 'signed'`) | 2 |
| Chạy toàn bộ test còn lại | `pytest --ignore=test_server.py --ignore=tests/load_test.py -q --tb=short` | 452.75s (pytest: 447.25s) | **33 pass / 10 fail / 0 skip** | 1 |

**Danh sách 2 lỗi collection + 10 test fail CÓ SẴN ở baseline:**

1. `Tools/LmsServer/test_server.py:5` & `:19` — đọc `os.environ["EXPRACTICE_CLI"]` ở top-level (crash khi import) và chạy script khẳng định `response.json()["signed"]` khi import (`KeyError: 'signed'`). Đây là script chạy tay (`python test_server.py`), không phải pytest test function.
2. `Tools/LmsServer/tests/load_test.py` — trùng tên module với `Tools/LmsServer/load_test.py` gây `import file mismatch`.
3. `test_phase1_data.py:60` (`test_migration_007_reversible`) — kỳ vọng rollback 3 bước sẽ chạm `007_mos_platform_core`, nhưng repo đã lên tới `013_subject_classification` (rollback 3 bước chỉ về `011`).
4. `test_prelaunch_qa.py:149` (`test_qa6_account_deletion_clean_neon_and_b2`) — **LỖI THẬT**: sau khi xóa tài khoản, file nộp bài trên storage (`excel/submissions/qa_del_u/a1.xlsx`) vẫn còn tồn tại (`store.exists(...) == True`).
5. `test_security_and_live.py:332` (`test_phase4_self_authoring_templates_xlsx_import_and_retry_wrong`) — kỳ vọng `len(tpls["sampleExams"]) == 3`, thực tế là `9` (do đã thêm 6 đề mẫu MO-110/210/310).
6. `tests/test_addin_download.py:42` & `:109` (`test_upload_personalize_and_download`, `test_github_release_sync_with_mocked_github`) — `KeyError: 'personalized'` khi truy cập `addin_routes._state["personalized"]`.
7. `tests/test_gd5_features.py:52` (`test_gd5_profiles_badges_reports_and_anticheat`) — `KeyError: 'unlocked'` trên `prof0`.
8. `tests/test_live_gd2.py:127` (`test_live_game_multiplayer_and_edge_cases`) — `KeyError: 'isCorrect'` từ `POST /api/live/rooms/{room_id}/answer`.
9. `tests/test_live_practical_gd3.py:102` (`test_live_practical_excel_task_end_to_end`) — `KeyError: 'isCorrect'`.
10. `tests/test_live_state_machine.py:128` (`test_state_machine_countdown_intro_pause_skip_and_no_leak`) — `KeyError: 'isCorrect'`.
11. `tests/test_student_assignments.py:82` (`test_student_flow_without_class_code_or_token`) — `KeyError: 'assignments'`.

> **Lưu ý về tốc độ:** 43 test mất **7 phút 27 giây** vì các test trong `tests/test_*.py` tự spawn tiến trình `uvicorn` thật trên localhost thay vì dùng `TestClient` in-process.

---

## 2. Xác minh từng nhận định (Đúng / Sai / Không kiểm được)

### 2.1. Tổng hợp trạng thái các nhận định

| # | Nhận định cần xác minh | Kết luận | Bằng chứng thực tế (`file:dòng` / lệnh) |
|---|---|---|---|
| 1 | "Có 126 file `bin/`/`obj/` đang bị git track" | **SAI** (thực tế nhiều hơn rất nhiều) | `git ls-files` cho thấy **196** file `bin/`/`obj/` (`AddIn/bin`: 86, `Tools/GradeCli`: 30, `Tests/CheckerSmoke`: 28, `AddIn/obj`: 20, `Core/obj`: 17, `Tests/ReaderSmoke`: 12, `Core/bin`: 3). Chưa kể thêm **30** file `__pycache__/*.pyc`, **3** file SQLite DB (`Tools/LmsServer/data/lms.db*`), và **102** file trong `Release/` (gồm cả `Release/ExcelPractice-Student.zip` và `answers/*.answer.json`). Tổng artifact bị track > **330 file** dù `.gitignore:4-17` đã liệt kê các thư mục này. |
| 2 | "`VERSION` và tên gói ở `csproj`, `package.json`, workflow, `render.yaml`, `Installer` chưa đồng bộ" | **ĐÚNG** | Chi tiết ở bảng 2.2 bên dưới. Đáng chú ý nhất: `Desktop/MosPractice.CrossPlatform/MosPractice.CrossPlatform.csproj` đang ghi `Version=1.3.0` (`AssemblyName=MosPractice.Runner`) trong khi `VERSION:1` là `2.0.0`; `Web/package.json:2-3` là `mospractice-web` `0.1.0`; `Installer/Build-Release.ps1:61-68` mới đọc `VERSION` động khi build release, còn build dev local `MosPractice.Desktop.csproj:10` cố định `2.0.0.0`. |
| 3 | "Backend `requirements.txt` chưa pin version" | **ĐÚNG** | `Tools/LmsServer/requirements.txt:1-9` có 9 gói (`fastapi`, `uvicorn[standard]`, `python-multipart`, `httpx`, `PyJWT`, `websockets`, `boto3`, `psycopg[binary]`, `psycopg-pool`) đều **không pin version**. `Web/package.json:11-21` dùng caret (`^`) nhưng đã có `Web/package-lock.json`. Các `.csproj` (`MosPractice.Desktop.csproj:26`, `MosPractice.AddIn.csproj:10`) đã pin version chính xác (`1.0.2903.40`, `1.8.0`). GitHub Actions (`build-addin.yml:25-27`, `ci-cross-os-grader.yml:20-22`) pin theo major tag (`@v4`), chưa pin commit SHA. |
| 4 | "Có thể lấy `pip freeze` từ Docker image hoặc log Render tại máy này để pin `requirements.txt`" | **KHÔNG KIỂM ĐƯỢC** (cục bộ không có Docker và không có log Render) | Lệnh `docker --version` báo không tồn tại trên máy. Môi trường Python cục bộ hiện có `fastapi==0.115.14`, `uvicorn==0.40.0`, `python-multipart==0.0.22`, `httpx==0.28.1`, `PyJWT==2.11.0`, `websockets==16.0`, `boto3==1.41.5`, `psycopg==3.3.9` — nhưng **không chắc trùng** phiên bản container Render production hiện hành. |
| 5 | "Danh sách 10 file mã nguồn lớn nhất" | **ĐÚNG** (có 1 file CSS lớn nằm top 3 nếu tính cả CSS) | Xem bảng 2.3 bên dưới: `BottomExamBarForm.cs` (2,058 dòng) và `lms_routes.py` (2,009 dòng) đứng đầu phần code logic; `Web/src/styles/fluent-subjects.css` có 1,714 dòng. |
| 6 | "Các cặp UI WinForms và WebView2 đang tồn tại song song" | **ĐÚNG** | Xem bảng 2.4 bên dưới: có 3 cặp chính song song (`DesktopHomeForm` ↔ `CertiLabWebHomeForm` + `ui/index.html`, `AttemptReportForm` ↔ `CertiLabWebReportForm` + `ui/report.html`, và WinForms chrome ↔ WebView2 `ui/exam-bar.html` ngay trong cùng `BottomExamBarForm.cs`) cộng thêm `ExamRunnerForm.cs` cũ (582 dòng, vẫn gọi qua `--layout != bottom` tại `Program.cs:205-208`). |
| 7 | "Các cờ `--self-test-*` thực sự tồn tại" | **ĐÚNG** (có tổng cộng **5** cờ `--self-test-*` + 1 cờ `--verify-proof`) | `Desktop/MosPractice.Desktop/Program.cs:22-73`: `--self-test-api-wake`, `--self-test-api-wake-60s`, `--self-test-dock`, `--self-test-open <dir> [outDir]`, `--self-test-v15 <outDir>` (và `--verify-proof <outDir>`). Trong đó CI (`ci-cross-os-grader.yml:31`) mới chỉ chạy `--self-test-dock`; `build-addin.yml` **chưa chạy self-test nào** trước khi phát hành release. |
| 8 | "Script/Installer/CI không dùng trực tiếp file trong `bin/`/`obj/` đã commit" | **ĐÚNG** (với 1 lưu ý nhỏ về `AddIn/bin`) | `Installer/Build-Release.ps1:53-57` thậm chí **chủ động xóa** `AddIn/bin`, `Core/bin`, `Tools/GradeCli/bin` trước khi build; `Installer/BuildHelpers.ps1:89` chỉ đọc `AddIn\bin\Release\net8.0-windows` **sau khi** bước 1 `dotnet publish` vừa chạy xong. Không có script hay CI nào phụ thuộc vào file `bin/`/`obj/` commit sẵn trong Git. |
| 9 | "File test ở root (`base.xlsx`, `test.xlsx`, `macro.xlsm`, `out.csv`, `checks.json`) không bị code tham chiếu" | **ĐÚNG** (là bản sao thừa của `Tests/CheckerSmoke/`) | `Tests/CheckerSmoke/Program.cs:8-29` và `make_fixture.py:60-160` đọc/tạo các file trùng tên ngay trong `Tests/CheckerSmoke/`. 5 file cùng tên ở root là bản thừa còn sót lại từ lần chạy `make_fixture.py` sai thư mục làm việc. |

### 2.2. Bảng đối chiếu `VERSION` và tên gói/dịch vụ trên toàn repo

| Vị trí (`file:dòng`) | Phiên bản | Tên gói / dịch vụ / định danh | Đồng bộ với `VERSION` (`2.0.0`)? |
|---|---|---|---|
| `VERSION:1` | `2.0.0` | — | Nguồn gốc |
| `Desktop/MosPractice.Desktop/MosPractice.Desktop.csproj:8-13` | `2.0.0.0` | `AssemblyName=MosPractice.Desktop` | Tĩnh (chỉ ghi đè khi `Build-Release.ps1` truyền `-p:Version`) |
| `Desktop/MosPractice.Setup/MosPractice.Setup.csproj` | `2.0.0.0` | `AssemblyName=MosPractice-Setup` | Tĩnh |
| `Desktop/MosPractice.CrossPlatform/MosPractice.CrossPlatform.csproj` | `1.3.0` | `AssemblyName=MosPractice.Runner` | **LỆCH (`1.3.0` ≠ `2.0.0`)** |
| `Core/ExamEngine.Core.csproj`, `AddIn/MosPractice.AddIn.csproj`, `Tools/GradeCli/MosPractice.Cli.csproj` | `(none)` | `ExamEngine.Core`, `MosPractice.AddIn`, `mospractice-cli` | Không khai báo `<Version>` |
| `Web/package.json:2-3` | `0.1.0` | `mospractice-web` | **LỆCH (`0.1.0` ≠ `2.0.0`)** |
| `Installer/Build-Release.ps1:61-75,99-118` | Đọc `VERSION` → `2.0.0.<run>` | `MosPractice-Setup.exe`, `MosPractice-Student-base.zip` | Khớp cho Desktop & Setup (không kiểm `CrossPlatform` hay `Web`) |
| `.github/workflows/build-addin.yml:56-94` | Không đọc `VERSION` cho `CrossPlatform` (`dotnet publish` thiếu `-p:Version`) | Release `addin-latest`, asset `MosPractice-*`, `ExcelPractice-Student-base.zip` | **LỆCH cho gói macOS/Linux (vẫn là `1.3.0`)** |
| `render.yaml:1-41` | — | `name: excelpractice-lms-api`, DB `excelpractice-db` | Tên dịch vụ Render cũ (`excelpractice-*`) |
| `Desktop/MosPractice.Desktop/AppBrand.cs:10-45` | — | `CertiLab`, `certilab://`, `.certilab`, `DataDir=%LOCALAPPDATA%\CertiLab`, `DefaultWebBaseUrl=https://excel-practice-lms.vercel.app` | Đã đổi thương hiệu, nhưng xem rủi ro #1 (nhiều file C# vẫn ghi thẳng `%LOCALAPPDATA%\MosPractice`) |

### 2.3. Top 10 file mã nguồn lớn nhất (loại trừ `bin/`, `obj/`, `node_modules/`, `dist/`, `Release/`, `data/`)

| # | Số dòng | Dung lượng | File | Vai trò |
|---:|---:|---:|---|---|
| 1 | 2,058 | 92.4 KB | `Desktop/MosPractice.Desktop/BottomExamBarForm.cs` | Dock thi + Office COM + chấm điểm + WebView2 bridge + tray/hotkey/AppBar + đồng bộ |
| 2 | 2,009 | 81.4 KB | `Tools/LmsServer/lms_routes.py` | Toàn bộ API LMS v2 (auth, classes, assignments, exams, submissions, reports) |
| 3 | 1,714 | 40.5 KB | `Web/src/styles/fluent-subjects.css` | CSS giao diện theo môn trên Web |
| 4 | 1,566 | 69.2 KB | `AddIn/ExamPane.cs` | Task pane luyện thi trong Excel-DNA Add-in |
| 5 | 1,552 | 69.7 KB | `AddIn/BuilderForm.cs` | Trình soạn đề WinForms trong Excel-DNA Add-in |
| 6 | 1,489 | 63.7 KB | `Tools/LmsServer/live_engine.py` | Engine phòng thi Live Quiz (state machine + WebSocket) |
| 7 | 1,484 | 68.7 KB | `AddIn/LivePaneControl.cs` | Giao diện Live Quiz trong Excel-DNA Add-in |
| 8 | 1,284 | 57.8 KB | `Web/src/pages/SelfStudyPage.tsx` | Trang tự luyện + Study Guide trên Web |
| 9 | 1,283 | 62.3 KB | `Desktop/MosPractice.Desktop/DesktopHomeForm.cs` | Trang chủ WinForms cũ (dự phòng khi thiếu WebView2 / `--legacy-ui`) |
| 10 | 1,195 | 63.7 KB | `Web/src/components/TeacherMosAnalytics.tsx` | Biểu đồ & báo cáo phân tích MOS cho giáo viên |

*(File lớn tiếp theo đáng chú ý: `Tools/LmsServer/self_study_routes.py` 1,155 dòng; `Desktop/MosPractice.Setup/SetupForm.cs` 1,066 dòng; `Tools/LmsServer/session_package_routes.py` 1,011 dòng.)*

### 2.4. Các cặp UI WinForms / WebView2 đang tồn tại song song

| Màn hình | Bản WinForms cũ | Bản WebView2 mới | Cách chuyển đổi & khoảng trống đồng bộ |
|---|---|---|---|
| Trang chủ Desktop | `Desktop/MosPractice.Desktop/DesktopHomeForm.cs` (1,283 dòng) | `CertiLabWebHomeForm.cs` (330 dòng) + `ui/index.html` | `Program.cs:211-249` mở `CertiLabWebHomeForm` mặc định, fallback sang `DesktopHomeForm` khi lỗi hoặc `--legacy-ui`. **Lệch nghiêm trọng:** `DesktopHomeForm.cs:82-86,120,134` đọc `%LOCALAPPDATA%\MosPractice\history.jsonl` và gọi `FlushPendingPostsAsync()`, còn `CertiLabWebHomeForm.cs:30-31` đọc `%LOCALAPPDATA%\CertiLab\history.jsonl` và **không gọi** `FlushPendingPostsAsync()`. |
| Dock làm bài đáy màn hình | Các panel `_titleBar`, `_tabBar`, `_contentPanel`, `_actionBar`, `_hintPanel` trong `BottomExamBarForm.cs` | `_dockWeb` + `ui/exam-bar.html` trong cùng `BottomExamBarForm.cs:258-374` | Đã ẩn chrome cũ khi WebView2 bật (`9743bd7`), giữ fallback khi WebView2 lỗi. Toàn bộ state vẫn gắn chặt vào `BottomExamBarForm.cs`. |
| Báo cáo kết quả | `Desktop/MosPractice.Desktop/AttemptReportForm.cs` (503 dòng) | `CertiLabWebReportForm.cs` (115 dòng) + `ui/report.html` | `BottomExamBarForm.cs:1948-1959` ưu tiên `CertiLabWebReportForm`, `catch` fallback về `AttemptReportForm`. |
| Giao diện cũ khác (không có bản WebView2) | `ExamRunnerForm.cs` (582 dòng, `--layout != bottom`), `LoginMyItemsDialog.cs` (361 dòng), `MyItemsPanel.cs` (422 dòng), `FirstRunWizardDialog.cs` (286 dòng), `AboutDiagnosticsDialog.cs` (183 dòng), `PerAppGuideDialog.cs` (174 dòng), `OfficePickerDialog.cs` (158 dòng), `UpdatePromptDialog.cs` (105 dòng) | — | Chưa tách controller chung với `CertiLabWebHomeForm`. |

---

## 3. Sơ đồ 3 luồng quan trọng & các điểm có thể mất dữ liệu

### 3.1. Luồng 1 — Đăng nhập & Lưu phiên xác thực

```mermaid
flowchart LR
    U["Học viên chọn đăng nhập<br/>(LoginMyItemsDialog.cs / Web)"] --> M1["Google PKCE + Loopback<br/>LoopbackAuthListener.cs:74<br/>(HttpClient 15s)"]
    U --> M2["Device Code 8 ký tự<br/>ApiClient.Shared"]
    U --> M3["MSSV / Tài khoản lớp<br/>SecureAuthStore.cs:131-143<br/>(HttpClient 15s)"]
    U --> M4["Deep link certilab://auth<br/>BottomExamBarForm.cs:1318-1348<br/>(HttpClient 15s)"]
    M1 --> API["Backend FastAPI<br/>auth.py:50-53<br/>JWT HS256 (TTL 8h)"]
    M2 --> API
    M3 --> API
    M4 --> API
    API --> SAVE["SecureAuthStore.Save()<br/>SecureAuthStore.cs:25-27,119-124<br/>DPAPI -> %LOCALAPPDATA%\\MosPractice\\auth.dpapi"]
    SAVE -. "LỖI MIGRATION" .-> MIG["AppBrand.cs:122-134<br/>chỉ migrate auth.dat / auth-session.dat<br/>KHÔNG migrate auth.dpapi"]
```

**Điểm rủi ro / mất phiên trong Luồng 1:**
1. **Cold-start Render làm hỏng đăng nhập (`SecureAuthStore.cs:29,131-143`, `LoopbackAuthListener.cs:74`, `BottomExamBarForm.cs:1322,1360`):** 4 chỗ đăng nhập / đổi mã phiên vẫn dùng `new HttpClient { Timeout = 15s/20s }` trực tiếp, **bỏ qua `ApiClient.Shared.EnsureBackendAwakeAsync()`**. Khi Render Free đang ngủ (~40–60s), học viên bị báo lỗi timeout ngay.
2. **Không có cơ chế refresh token (`Tools/LmsServer/auth.py:50-66`):** JWT hết hạn cứng sau `8 * 3600` giây (8 giờ). Nếu học viên mở máy làm bài khi token sắp/đã hết hạn, lúc nộp bài server trả `401` mà Desktop không tự gia hạn hoặc báo đăng nhập lại.
3. **Lệch thư mục dữ liệu `MosPractice` vs `CertiLab` (`SecureAuthStore.cs:25-27` vs `AppBrand.cs:27-37,128-129`):** Token lưu ở `%LOCALAPPDATA%\MosPractice\auth.dpapi` không nằm trong `AppBrand.MigratedFiles`.

---

### 3.2. Luồng 2 — Làm bài, Tự lưu (Autosave) và Chấm trực tiếp

```mermaid
flowchart TD
    S["Mở đề / phiên LMS<br/>BottomExamBarForm.cs:1395-1441"] --> W["Tạo bản sao làm việc trong %TEMP%\\MosPracticeDesktop\\&lt;guid&gt;\\p1.xlsx<br/>BottomExamBarForm.cs:178,1670"]
    W --> O["Mở Microsoft Office qua COM / ROT<br/>OfficeComHost.cs:136-224"]
    O --> E["Học viên thao tác trong Office"]
    E -->|"Mỗi 15s"| P["SaveSessionProgress()<br/>BottomExamBarForm.cs:549-570,2034<br/>⚠️ BỎ QUA nếu _currentExamPath rỗng (bài từ LMS!)<br/>⚠️ Ghi thẳng File.WriteAllText (không atomic)"]
    E -->|"Mỗi 45s"| A["Autosave Snapshot<br/>BottomExamBarForm.cs:2035-2044<br/>⚠️ Ghi đè 1 file duy nhất vào MosPractice\\Autosave<br/>⚠️ KHÔNG CÓ MÃ ĐỌC LẠI KHI CRASH"]
    E -->|"Bấm Kiểm tra (Training)"| G["GradeCurrentTask()<br/>BottomExamBarForm.cs:1967-2014"]
    G --> SN["OfficeComHost.SaveSnapshot()<br/>Excel/PPT: SaveCopyAs<br/>Word: IPersistFile -> fallback SaveAndCopy<br/>OfficeComHost.cs:250-307"]
    SN --> CORE["Core Grader.GradeTaskAuto()<br/>(OOXML đọc-chỉ trên file tạm)"]
```

**Điểm MẤT DỮ LIỆU nghiêm trọng trong Luồng 2:**
1. **Phiên mở từ LMS / Web / "Bài của tôi" KHÔNG BAO GIỜ được lưu tiến độ cục bộ (`BottomExamBarForm.cs:551,1079,1398,1441`):** `LoadExamPackage()` không gán `_currentExamPath`, trong khi `SaveSessionProgress()` kiểm tra `if (_exam == null || string.IsNullOrWhiteSpace(_currentExamPath)) return;`. Nếu crash/mất điện khi đang làm bài từ LMS, toàn bộ tiến độ cục bộ biến mất.
2. **Thư mục làm việc nằm trong `%TEMP%` với GUID ngẫu nhiên (`BottomExamBarForm.cs:178`) + Autosave ghi mà không đọc (`BottomExamBarForm.cs:2040-2043`):** Mỗi lần mở app sinh thư mục mới; file autosave chỉ có 1 bản bị ghi đè trực tiếp (không ghi tạm rồi đổi tên, không checksum) và **không có bất kỳ đoạn code nào đọc lại thư mục `Autosave`** để khôi phục sau crash.
3. **Hết giờ Testing mất sạch thay đổi trên project đang làm (`BottomExamBarForm.cs:2023-2027`):** Khi `_remainingSec == 0`, `OnClockTick()` gọi thẳng `ShowFinalReport1000()` mà **không gọi `_office.SaveSnapshot()`** cho project hiện tại! `ShowFinalReport1000()` chấm file gốc chưa lưu trên đĩa (`_projectWorkFiles[proj.Id]`).
4. **Lỗi chụp snapshot khi bấm "Nộp project" bị nuốt im lặng (`BottomExamBarForm.cs:1733-1741`):** Nếu Excel đang ở chế độ sửa ô (edit mode) hoặc Office bận khi học viên bấm "Nộp project", `catch { }` bỏ qua lỗi và chuyển sang project tiếp theo → bài vừa làm bị chấm trên file starter (0 điểm).
5. **Tách đôi thư mục lưu giữa `BottomExamBarForm` (`MosPractice\`) và `CertiLabWebHomeForm` (`CertiLab\`):**
   - `BottomExamBarForm.cs:180-183` ghi `saved-session.json` vào `%LOCALAPPDATA%\MosPractice\`.
   - `BottomExamBarForm.cs:1884` ghi `history.jsonl` vào `%LOCALAPPDATA%\MosPractice\`.
   - `CertiLabWebHomeForm.cs:30-31` lại đọc cả 2 file từ `%LOCALAPPDATA%\CertiLab\`!
   - Hệ quả: Sau lần migrate đầu tiên, mọi bài mới làm dở hoặc mới hoàn thành **không hiện trên Trang chủ WebView2**!

---

### 3.3. Luồng 3 — Nộp bài, Chấm tổng & Đồng bộ lên LMS

```mermaid
flowchart TD
    SUB["Nộp project cuối / Hết giờ<br/>BottomExamBarForm.cs:1756,2026"] --> RPT["ShowFinalReport1000()<br/>BottomExamBarForm.cs:1760-1965<br/>(⚠️ async void)"]
    RPT --> GR["Chấm lại từng project trên máy học viên<br/>Grader.GradeTaskAuto()"]
    GR --> HIST["Ghi lịch sử cục bộ<br/>BottomExamBarForm.cs:1884<br/>⚠️ Ghi vào MosPractice\\history.jsonl (sai thư mục!)"]
    GR --> SYNC["SecureAuthStore.SyncResultAsync()<br/>BottomExamBarForm.cs:1864-1878<br/>POST /api/sessions/{id}/sync-result"]
    SYNC -->|"⚠️ Raw HttpClient 15s<br/>KHÔNG qua ApiClient.Shared<br/>KHÔNG queueOnFailure<br/>catch {} nuốt lỗi"| FAIL["Mất mạng / Render ngủ / 401<br/>→ MẤT ĐỒNG BỘ IM LẶNG!<br/>(pending-sync.jsonl KHÔNG ĐƯỢC GHI)"]
    SYNC -->|"Thành công"| BE["session_package_routes.py:417-495<br/>⚠️ Tin điểm client gửi (score1000, tasks)<br/>⚠️ Check status=='submitted' không atomic (TOCTOU)"]
    BE --> DB["Neon PostgreSQL<br/>UPDATE attempts + INSERT task_results<br/>+ UPDATE user_objective_mastery"]
```

**Điểm MẤT DỮ LIỆU & GIAN LẬN nghiêm trọng trong Luồng 3:**
1. **Nộp bài KHÔNG đi qua `ApiClient.Shared` và KHÔNG vào hàng đợi offline (`BottomExamBarForm.cs:1864-1878`, `SecureAuthStore.cs:29,190-200`):** Khi Render đang ngủ (>15s), mất mạng hoặc lỗi 5xx, `SyncResultAsync()` ném exception và bị `catch { }` ở dòng 1878 nuốt mất; bài không được đưa vào `pending-sync.jsonl`, báo cáo chỉ để trống `syncNote`, học viên tưởng đã nộp nhưng điểm **không bao giờ lên LMS**.
2. **Hàng đợi offline là mã chết trên UI chính (`Core/ApiClient.cs:53-55,321-374`):**
   - `EnqueuePendingPost` / `queueOnFailure: true` **không được gọi ở bất kỳ nơi nào** trong `Desktop/` hay `AddIn/`.
   - `FlushPendingPostsAsync()` chỉ được gọi ở `DesktopHomeForm.cs:120,134` (UI cũ), **không gọi** ở `CertiLabWebHomeForm.cs` (UI mới).
   - `pending-sync.jsonl` chưa lưu `userId` → nguy cơ trên máy phòng lab dùng chung sẽ gửi bài của học sinh A bằng token của học sinh B.
3. **`ShowFinalReport1000()` là `async void` (`BottomExamBarForm.cs:1760`)** — ngoại lệ không bắt sẽ làm văng tiến trình hoặc treo im lặng.
4. **Backend tin điểm số do client gửi (`session_package_routes.py:417-469`, `attempts_routes.py:336-360`):** Không kiểm tra lại bằng `mospractice-cli` trên bản chụp OOXML; học sinh có thể gửi `score1000: 1000` qua API để gian lận.
5. **Race condition (TOCTOU) trong kiểm tra idempotency (`session_package_routes.py:429-457`):** Kiểm tra `row["status"] == "submitted"` trước rồi mới `UPDATE` mà không khóa hàng / không kiểm `WHERE status != 'submitted'` + không có bảng `Idempotency-Key` chung → 2 request đồng thời có thể nhân đôi `task_results` và làm sai `user_objective_mastery`.

---

## 4. Kết quả quét Secret (Working tree & Lịch sử Git)

> **Quy tắc 5:** Chỉ báo **vị trí** (`file:dòng` hoặc `commit:file`), tuyệt đối không in giá trị.

### 4.1. Working tree (`git ls-files`)
- **Tổng số match theo bộ regex secret (Google API key, GitHub PAT, Google OAuth Secret, OpenAI key, Private Key PEM, PostgreSQL URI có password, AWS AKIA, gán biến `JWT_SECRET`/`ADMIN_TOKEN`/v.v. >= 12 ký tự):** **17 vị trí**, **100% là chuỗi giả định cho tài liệu hướng dẫn hoặc unit test**, không có secret production thật:
  - Tài liệu mẫu: `README.md:504`, `README.md:505`, `README.md:648`, `Tools/LmsServer/README.md:4`
  - File mẫu môi trường: `Tools/LmsServer/.env.example:5`, `Tools/LmsServer/.env.example:8`, `Tools/LmsServer/.env.example:15`
  - Fixture unit test cục bộ:
    - `Tools/LmsServer/tests/test_addin_download.py:34`
    - `Tools/LmsServer/tests/test_cors_errors.py:17`
    - `Tools/LmsServer/tests/test_game_modes_gd4.py:24`
    - `Tools/LmsServer/tests/test_gd5_features.py:25`
    - `Tools/LmsServer/tests/test_live_gd2.py:23`
    - `Tools/LmsServer/tests/test_live_practical_gd3.py:28`
    - `Tools/LmsServer/tests/test_live_state_machine.py:20`, `:156`
    - `Tools/LmsServer/tests/test_lms_gd1.py:29`
    - `Tools/LmsServer/tests/test_student_assignments.py:28`
- **File nhạy cảm trong working tree:** Chỉ có 2 file `.env.example` (`Tools/LmsServer/.env.example`, `Web/.env.example`), không có `.env`, `.pfx`, `.pem`, `.key`.
- **Cảnh báo bổ sung (ngoài regex chuỗi):** `Tools/LmsServer/data/lms.db`, `lms.db-shm`, `lms.db-wal` đang bị **track trong Git** (có thể chứa dữ liệu thử nghiệm / hash mật khẩu cục bộ) và `Release/ExcelPractice-Student/app/Exams/answers/*.answer.json` chứa **đáp án đề thi** bị track công khai trong thư mục `Release/`.

### 4.2. Lịch sử Git (`git log --all`)
- Regex secret toàn bộ lịch sử: **1 commit duy nhất** khớp là `96b3d6a` (`2026-12-08`, `first commit`) tại `README.md` (chính là dòng URI mẫu `postgresql://user:password@host:5432/dbname?sslmode=require` ở `README.md:648`).
- File `.env*` / key trong toàn bộ lịch sử: chỉ có `Tools/LmsServer/.env.example` (`96b3d6a`) và `Web/.env.example` (`96b3d6a`, `4097ebf`, `8c1f5d1`). Không phát hiện file `.env` thật, `.pfx`, `.pem`, `.key` nào từng được commit.
- **Kết luận quét secret:** **KHÔNG phát hiện lộ secret production** trong working tree hay lịch sử Git. Tuy nhiên cần gỡ `Tools/LmsServer/data/lms.db*` và `Release/` khỏi Git ở Prompt 2.

---

## 5. Xếp hạng Top 15 Rủi ro (ưu tiên: Không mất bài > Chấm đúng > Tương thích > Code đẹp)

| Hạng | Rủi ro | Tác động | Khả năng | Công sức | Bằng chứng (`file:dòng`) |
|---:|---|---|---|---|---|
| 1 | **Nộp bài bỏ qua `ApiClient.Shared` & offline queue + `catch {}` nuốt lỗi** → mất điểm khi Render ngủ (>15s) hoặc mất mạng | Rất cao (mất bài) | Rất cao | Trung bình | `Desktop/MosPractice.Desktop/BottomExamBarForm.cs:1864-1878`, `SecureAuthStore.cs:29,190-200`, `Core/ApiClient.cs:321-374` |
| 2 | **Tách đôi thư mục lưu `MosPractice\` vs `CertiLab\`** → WebView2 Home không thấy lịch sử & bài làm dở mới; `auth.dpapi` không được migrate | Rất cao (mất lịch sử/tiến độ hiển thị) | Chắc chắn (100%) | Nhỏ | `BottomExamBarForm.cs:180-183,1884,2040`, `SecureAuthStore.cs:25-27`, `CertiLabWebHomeForm.cs:30-31`, `AppBrand.cs:122-134` |
| 3 | **Hết giờ Testing không chụp snapshot Office trước khi chấm** → mất toàn bộ bài làm chưa Ctrl+S trên project đang mở | Rất cao (mất bài thi thật) | Cao | Nhỏ | `BottomExamBarForm.cs:2023-2027` |
| 4 | **Phiên mở từ LMS / "Bài của tôi" không lưu `saved-session.json` + Autosave ghi 1 file không atomic và không có cơ chế đọc khôi phục** | Rất cao (mất bài khi crash) | Cao | Trung bình | `BottomExamBarForm.cs:551,567,1079,1398,2035-2044` |
| 5 | **Snapshot lỗi khi bấm "Nộp project" bị `catch {}` nuốt im lặng** (vd Excel đang sửa ô) → chấm 0 điểm trên file starter | Rất cao (chấm sai / mất bài) | Trung bình | Nhỏ | `BottomExamBarForm.cs:1733-1741` |
| 6 | **Backend tin tuyệt đối điểm số client gửi lên** ở `/api/attempts/.../submit` và `/api/sessions/{id}/sync-result` → học sinh dễ gian lận 1000/1000 | Cao (toàn vẹn chấm điểm) | Trung bình | Lớn | `Tools/LmsServer/attempts_routes.py:336-360`, `session_package_routes.py:417-469` |
| 7 | **10 test backend fail có sẵn + 2 lỗi collection + CI không chạy `pytest`** → lỗi thật (vd xóa tài khoản không xóa file storage) lọt qua phát hành | Cao (regression âm thầm) | Chắc chắn (100%) | Trung bình | `test_prelaunch_qa.py:149`, `test_server.py:5,19`, `tests/load_test.py`, `.github/workflows/ci-cross-os-grader.yml` |
| 8 | **Đăng nhập Google/MSSV/Deep-link dùng `HttpClient` 15–20s riêng**, bỏ qua `EnsureBackendAwakeAsync()` → lỗi timeout khi Render ngủ | Cao (không đăng nhập / không mở bài được) | Cao | Nhỏ | `SecureAuthStore.cs:29,131-143`, `LoopbackAuthListener.cs:74`, `BottomExamBarForm.cs:1322,1360` |
| 9 | **Race condition (TOCTOU) ở `/sync-result` & không có bảng `Idempotency-Key`** → nộp trùng làm nhân đôi `task_results` và lệch mastery | Cao (sai thống kê/điểm) | Trung bình | Trung bình | `Tools/LmsServer/session_package_routes.py:429-486`, `attempts_routes.py:336-487` |
| 10 | **`requirements.txt` không pin version** → build Docker trên Render có thể vỡ bất ngờ khi thư viện phát hành bản mới (vd `fastapi`/`psycopg`/`boto3`) | Cao (sập deploy backend) | Trung bình | Nhỏ | `Tools/LmsServer/requirements.txt:1-9`, `Tools/LmsServer/Dockerfile:15` |
| 11 | **Hơn 330 file artifact (`bin/`, `obj/`, `__pycache__/`, `Release/`, `lms.db*`) đang bị track trong Git** → git bẩn sau mỗi lần build/test, repo phình to, lộ `answers/*.answer.json` trong `Release/` | Trung bình | Chắc chắn (100%) | Nhỏ | `git ls-files` (196 `bin/obj`, 30 `.pyc`, 3 `lms.db*`, 102 `Release/`) |
| 12 | **Lệch phiên bản giữa `VERSION` (`2.0.0`), `MosPractice.CrossPlatform` (`1.3.0`), `Web/package.json` (`0.1.0`) và CI không chạy self-test trước release** | Trung bình (tương thích/cập nhật) | Cao | Nhỏ | `VERSION:1`, `MosPractice.CrossPlatform.csproj`, `Web/package.json:3`, `.github/workflows/build-addin.yml:52-95` |
| 13 | **`BottomExamBarForm.cs` (2,058 dòng) & `lms_routes.py` (2,009 dòng) quá lớn**, song song 2 UI WinForms/WebView2 không chung controller → sửa một bên quên bên kia | Trung bình (dễ sinh bug) | Cao | Lớn | `BottomExamBarForm.cs:1-2058`, `lms_routes.py:1-2009`, `DesktopHomeForm.cs:1-1283` |
| 14 | **Hàng đợi offline không gắn `userId` + không tự flush trên `CertiLabWebHomeForm`** → rủi ro đồng bộ nhầm tài khoản trên máy phòng lab dùng chung | Cao (trên máy dùng chung) | Trung bình | Nhỏ | `Core/ApiClient.cs:321-374`, `CertiLabWebHomeForm.cs:1-330` |
| 15 | **Cảnh báo build `.NET` (`MSB3277`, `CS8604`, `CS8602`) & test Web `quizState.test.ts` bị bỏ quên không chạy** | Thấp–Trung bình | Cao | Nhỏ | `Core/XlsxBook.cs:294`, `OfficeComHost.cs:124,257,258`, `AddIn/LiveSession.cs:177-181`, `Web/src/utils/quizState.test.ts:9` |

---

## 6. Đề xuất thứ tự thực hiện & Điều chỉnh cho Prompt 2–6 theo thực tế

### 6.1. Thứ tự ưu tiên đề xuất (đặt tiêu chí "không mất bài" lên hàng đầu)

1. **Prompt 2 (Dọn nền tảng & phiên bản)** — Làm trước để repo sạch (`git status` không bị bẩn mỗi lần build/test) và cảnh báo build về 0.
2. **Hotfix mất dữ liệu (nên tách 1 nhánh ngắn ngay sau Prompt 2 hoặc đẩy sớm vào đầu Prompt 6)** — Sửa ngay 4 lỗi mất dữ liệu rõ ràng:
   - Thống nhất đường dẫn `AppBrand.DataDir` (`saved-session.json`, `history.jsonl`, `auth.dpapi` có migrate an toàn).
   - Chụp snapshot trước khi hết giờ Testing (`BottomExamBarForm.cs:2023-2027`) và không nuốt lỗi snapshot khi nộp project (`:1733-1741`).
   - Đưa `SyncResultAsync` và các lời gọi auth về `ApiClient.Shared` (`queueOnFailure: true`) + gọi `FlushPendingPostsAsync` trên `CertiLabWebHomeForm`.
3. **Prompt 3 (Lưới an toàn, CI và cổng phát hành)** — Khóa chất lượng bằng Golden Test Core, OpenAPI snapshot, sửa/phân loại 10 test backend đang đỏ, thêm CI chạy `pytest` + `Web test` + `WebView2 smoke` + cổng release.
4. **Prompt 4 (Tách `BottomExamBarForm.cs` & `lms_routes.py`)** — Chỉ chạy khi CI ở Prompt 3 đã xanh hoàn toàn.
5. **Prompt 5 (Bảo mật & độ tin cậy backend)** — Threat model, khóa gian lận điểm phía client, rate limit chịu tải 40 học sinh chung IP, idempotency nguyên tử, hướng dẫn backup/restore Neon & B2.
6. **Prompt 6 (UX thi thật & chống mất bài đầy đủ)** — Auto-snapshot 3 bản có checksum + atomic rename + khôi phục crash giữ nguyên đồng hồ Testing, UI hàng đợi offline gắn `userId`, trang quản trị quota Neon/B2.

### 6.2. Những điểm Prompt 2–6 CẦN CHỈNH theo thực tế repo

- **Prompt 2 (Dọn nền tảng & phiên bản):**
  - *Mục 1:* Cần gỡ không chỉ `bin/`/`obj/` (196 file) mà còn **30 file `__pycache__/*.pyc`**, **3 file `Tools/LmsServer/data/lms.db*`** và **102 file trong `Release/`** (hỏi bạn xác nhận trước khi gỡ `Release/` vì có sẵn `ExcelPractice-Student.zip`).
  - *Mục 2 (`requirements.txt`):* Máy cục bộ **không có Docker** (`docker` không cài) và repo không có log build Render → **CẦN BẠN CUNG CẤP** output `pip freeze` từ Render Shell hoặc log build Docker gần nhất của Render (hoặc cho phép pin theo phiên bản ổn định đang chạy và kiểm thử pass ở Python 3.11 cục bộ rồi verify khi push Render).
  - *Mục 3 (`VERSION`):* Cần bổ sung truyền `-p:Version` cho bước publish `MosPractice.CrossPlatform` trong `.github/workflows/build-addin.yml:62` (hiện đang là `1.3.0`) và đồng bộ `Web/package.json`.
  - *Mục 6 (warnings):* Ngoài `MSB3277` và `CS8602`/`CS8604` ở `Core` + `Desktop`, còn thêm 3 dòng `CS8602` ở `AddIn/LiveSession.cs:177,180,181` (nên sửa cùng lượt).
- **Prompt 3 (Lưới an toàn & CI):**
  - **10 test backend đang fail + 2 lỗi collection ở baseline** cần quyết định rõ trước khi dựng CI xanh: sửa test cũ bị drift (`test_phase1_data.py`, `test_security_and_live.py`, `tests/test_*.py`) và sửa bug thật (`test_prelaunch_qa.py:149` — xóa tài khoản chưa xóa file storage) hay tách thành 1 bước riêng trước Prompt 3.
  - `Tests/MosGraderTests`, `Tests/CheckerSmoke`, `Tests/ReaderSmoke` là console `Exe` (chạy bằng `dotnet run`), chưa dùng xUnit/NUnit — có thể giữ nguyên hoặc chuẩn hóa thêm golden suite trong `Tests/MosGraderTests`.
  - `Web/src/utils/quizState.test.ts` đang là file TypeScript thuần chưa có test runner (cần chạy qua `tsc` biên dịch ra JS tạm rồi `node` thực thi để **không cần thêm dependency mới** — tuân thủ Luật 7).
  - `.github/workflows/build-addin.yml` hiện tách rời với `ci-cross-os-grader.yml`: để "Release chỉ chạy khi mọi job xanh", cần gộp hoặc dùng `workflow_call` / `needs:` giữa CI và job publish Release.
- **Prompt 4 (Tách file lớn):**
  - Ngoài `BottomExamBarForm.cs` và `lms_routes.py`, lưu ý `BottomExamBarForm.cs` còn đang giữ cả `InitDockWebViewAsync` lẫn toàn bộ control WinForms cũ — cần tách hẳn `DockWebViewBridge` khỏi `LegacyWinFormsDockView` để giảm mạnh độ dài file mà không phá fallback `--legacy-ui`.
- **Prompt 5 (Bảo mật & độ tin cậy):**
  - Cần đặc biệt nhấn mạnh 2 điểm thật tìm thấy trong audit: (a) `/api/sessions/{attempt_id}/sync-result` và `/api/attempts/{attempt_id}/tasks/{task_id}/submit` đang tin điểm số client gửi lên; (b) `/api/admin/ops/quota-status` đã có sẵn ở `ops_routes.py:29` nhưng `test_qa6_account_deletion_clean_neon_and_b2` đang chứng minh việc xóa dữ liệu người dùng trên storage bị sót.
- **Prompt 6 (UX thi thật & chống mất bài):**
  - `BottomExamBarForm.cs:2035-2043` **đã có sẵn** khung timer 45 giây chụp autosave nhưng bị lỗi đường dẫn (`MosPractice\Autosave`), ghi đè không atomic và không có luồng phục hồi → Prompt 6 nên nâng cấp trực tiếp từ đây thay vì viết 1 timer thứ hai tranh COM với Office!
  - `Core/ApiClient.cs:321-374` **đã có sẵn** `pending-sync.jsonl` + `FlushPendingPostsAsync()`, nhưng chưa có trường `userId`, chưa dùng trong `SyncResultAsync`, và chưa gọi trong `CertiLabWebHomeForm.cs` → Prompt 6 cần nối dây hoàn chỉnh vào `ApiClient.Shared` thay vì tạo hàng đợi song song.
