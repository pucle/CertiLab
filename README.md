# CertiLab — Nền tảng luyện thi MOS 3 môn (Word MO-110, Excel MO-210, PowerPoint MO-310)

> **Phiên bản:** `v2.0.0` (tên cũ: `MosPractice` / `ExcelPractice` — giữ tương thích ngược với giao thức `mospractice://`, đuôi tệp `.mospractice`/`.expractice`, assembly `MosPractice.*` và `mospractice-cli`). Chi tiết lộ trình di chuyển thương hiệu: [`docs/BRAND_MIGRATION.md`](docs/BRAND_MIGRATION.md).
>
> **Miễn trừ thương hiệu (Trademark Disclaimer):** CertiLab là nền tảng giáo dục độc lập, **không liên kết, không được tài trợ hay chứng nhận bởi Microsoft Corporation hoặc GMetrix**. Microsoft, Microsoft 365, Office, Excel, Word, PowerPoint và MOS là nhãn hiệu đã đăng ký của các chủ sở hữu tương ứng.

**CertiLab** là nền tảng luyện thi, mô phỏng kỳ thi, soạn đề và tổ chức đấu trường realtime cho 3 môn **Microsoft Word (MO-110), Microsoft Excel (MO-210) và Microsoft PowerPoint (MO-310)**, dùng chung **một lõi chấm điểm OOXML độc lập** (không phụ thuộc Microsoft Office trên server, 0 gói NuGet trong `Core/`).

---

## Mục lục

1. [Tổng quan tính năng](#1-tổng-quan-tính-năng)
2. [Kiến trúc hệ thống & cấu trúc thư mục](#2-kiến-trúc-hệ-thống--cấu-trúc-thư-mục)
3. [Bộ lõi chấm điểm OOXML & Catalog 86 phép chấm](#3-bộ-lõi-chấm-điểm-ooxml--catalog-86-phép-chấm)
4. [Ứng dụng Desktop & Excel Add-in](#4-ứng-dụng-desktop--excel-add-in)
5. [Authoring Studio (Zero-AI) & Xuất bản bài tập](#5-authoring-studio-zero-ai--xuất-bản-bài-tập)
6. [Web LMS, Tự học, Cộng đồng & Đấu trường Live Game (6 chế độ)](#6-web-lms-tự-học-cộng-đồng--đấu-trường-live-game-6-chế-độ)
7. [Bộ 36 đề thực hành trong `AddIn/Exams/`](#7-bộ-36-đề-thực-hành-trong-addinexams)
8. [Công cụ dòng lệnh `mospractice-cli` (15 lệnh)](#8-công-cụ-dòng-lệnh-mospractice-cli-15-lệnh)
9. [Cài đặt & chạy môi trường local](#9-cài-đặt--chạy-môi-trường-local)
10. [Đóng gói, Tự động cập nhật & Triển khai Production](#10-đóng-gói-tự-động-cập-nhật--triển-khai-production)
11. [Kiểm thử & Tài liệu liên quan](#11-kiểm-thử--tài-liệu-liên-quan)
12. [Nguồn Asset & Bản quyền](#12-nguồn-asset--bản-quyền)

---

## 1. Tổng quan tính năng

| Phân hệ | Tính năng chính |
|---|---|
| **Luyện tập (Training)** | Làm trực tiếp trên **Word / Excel / PowerPoint**, bấm kiểm tra ngay từng câu (không cần nhấn `Ctrl+S`), xem đúng/sai, gợi ý và lời giải chi tiết (song ngữ VI/EN). |
| **Thi thử (Testing)** | Mô phỏng thi thật **50 phút** trên thang **1000 điểm**, đồng hồ đồng bộ server khi online, theo dõi mất focus (>3s ra khỏi cửa sổ Office), khóa bài sau khi nộp và tự quay về Trang chủ. |
| **Tổng quan bài thi** | Hộp thoại `ExamSummaryDialog` dùng chung cho Desktop & Excel Add-in, kết hợp `ExamProgressTracker` (`SessionState.Viewed`) giúp xem nhanh trạng thái từng câu (đã xem / đã làm / đúng / sai). |
| **Bài tập lớp (Assignment)** | Giáo viên giao qua Web LMS hoặc gói ký số `.certilab` (tương thích ngược `.mospractice`/`.expractice`), giới hạn số lần nộp, hạn nộp, quy tắc tính điểm (`highest` / `latest` / `average`). Học viên nộp trực tiếp lên server (luôn giữ bản sao `.zip` cục bộ). |
| **Authoring Studio (Zero-AI)** | Soạn đề **không dùng AI** theo 3 chế độ (Form / Outline / Prompt có cấu trúc), kèm bộ đề mẫu 3 môn, kiểm định cặp file starter/solved **`audit-pair`** theo từng project (ràng buộc `starter_sha256`), lưu trữ starter assets có phiên bản và xuất bản qua **`PublishToClassPanel`**. |
| **Đấu trường Live Game** | Phòng thi đấu realtime bằng **PIN 6 số** (WebSocket + đồng bộ `serverNow`), **6 chế độ chơi** (`classic`, `self_paced`, `team_pk`, `pvp_1v1`, `race`, `survival`), trang hướng dẫn **`QuizModesPage`**, 5 loại Quiz + câu thực hành chấm trực tiếp trên server, avatar mở khóa, âm thanh Web Audio, pháo giấy Top 3, huy hiệu & chống gian lận. |
| **Tự học & Cộng đồng** | Study Guide theo mục tiêu MOS (`SelfStudyPage`), bảng phân tích tiến độ học viên (`StudentMosDashboard`) & giáo viên (`TeacherMosAnalytics`), chia sẻ cộng đồng & quyền riêng tư (`CommunityPage`), OAuth & Onboarding. |
| **Cài đặt & Auto-Update** | Bộ cài Windows **Inno Setup** (`CertiLab-Setup.exe`, không cần quyền admin, đăng ký sẵn `CertiLab.xll` & protocol `certilab://` + `mospractice://`), tự kiểm tra & nhắc cập nhật khi khởi động, **cập nhật im lặng tại chỗ** giữ nguyên dữ liệu học tập `%LOCALAPPDATA%\CertiLab`. |

---

## 2. Kiến trúc hệ thống & cấu trúc thư mục

```text
ExcelPractice/
├── Core/                     # Lõi ExamEngine.Core (.NET 8, 0 NuGet ngoài): OOXML reader/writer, Grader 3 môn, CheckSpecs (86 check)
├── Shared/                   # Thành phần UI dùng chung (ExamSummaryDialog)
├── AddIn/                    # Excel-DNA Add-in (CertiLab.xll) + Exams/ (36 tệp đề JSON + answers/)
├── Desktop/
│   ├── MosPractice.Desktop/  # Ứng dụng Desktop WinForms + WebView2 (dock thi, Home, Auto-Update, crash.log)
│   ├── MosPractice.Setup/    # Bộ cài WinForms legacy (MosPractice-Setup.exe) & hỗ trợ --quiet --update-from
│   └── MosPractice.CrossPlatform/  # Bản đa nền tảng (macOS / Linux)
├── Tools/
│   ├── GradeCli/             # Công cụ CLI mospractice-cli (15 lệnh, chạy không cần Office)
│   ├── LmsServer/            # Backend FastAPI + WebSocket (SQLite/PostgreSQL, migrations 001..015, Docker)
│   └── ExamGenerator/        # Bộ sinh đề Python (31 đề buổi 1–7 + answers/)
├── Web/                      # Web LMS & Arena (React 18 + Vite + TypeScript, deploy Vercel)
├── Installer/                # CertiLab.iss (Inno Setup), certilab.ico, Build-Release.ps1, README-HocVien.txt
├── Tests/                    # CheckerSmoke, ReaderSmoke và các bộ kiểm thử
├── docs/                     # Toàn bộ tài liệu kiến trúc, deploy, brand migration, coverage MOS (docs/INDEX.md)
├── render.yaml               # Render Blueprint (Backend Docker + PostgreSQL)
└── VERSION                   # Phiên bản hiện tại: 2.0.0
```

---

## 3. Bộ lõi chấm điểm OOXML & Catalog 86 phép chấm

- **Độc lập hoàn toàn với Office & ClosedXML:** `Core/` tự đọc/ghi OOXML bằng trình đọc riêng (`Core/XlsxBook.cs`, `Core/XlsxWriter.cs`, `Core/Pkg.cs`) — xử lý giá trị đã tính, bung shared formula, màu theme + tint, ô gộp, và hỗ trợ cả 3 môn:
  - **Excel:** `Core/Grader.cs`, `Core/Adv*.cs`, `Core/ExcelExtendedChecks.cs`, `Core/ChartXml.cs`, `Core/Vba.cs`
  - **Word:** `Core/Word/WordGrader.cs`, `Core/Word/WordExtendedChecks.cs`
  - **PowerPoint:** `Core/PowerPoint/PptGrader.cs`, `Core/PowerPoint/PptExtendedChecks.cs`
- **Chấm định dạng theo loại (tránh chấm sai oan):** hỗ trợ token `@currency`, `@accounting`, `@percent`, `@comma`, `@number`, `@date`, `@time`, `@text`, `@scientific`, `@fraction` (kèm `:n` số chữ số thập phân, vd `@currency:2`, `@percent:0`). Màu so với sai số 2/kênh để bù làm tròn màu theme.
- **Catalog hợp nhất 86 phép chấm (`Core/CheckSpecs.cs`):** dùng chung giữa Core, CLI và Backend Authoring Studio (Docker copy trực tiếp `Core/CheckSpecs.cs` vào runtime image và fail loudly nếu thiếu). Trong đó **31 phép đã kiểm chứng cặp file starter/solved** qua `audit-pair`.
- **An toàn giá trị công thức:** file do Excel lưu luôn có sẵn cached value; file dựng từ JSON được tính lại trước khi chấm khi tự kiểm định.
- **Ký số gói bài giao:** mỗi gói `.certilab` có mã băm SHA-256 từng tệp và chữ ký ECDSA P-256. Điểm học viên tự báo **không được tin** — server và giáo viên luôn chấm lại từ file bài làm gốc.

---

## 4. Ứng dụng Desktop & Excel Add-in

- **Màn hình Trang chủ (`CertiLabWebHomeForm`):** giao diện WebView2 (HTML nhúng sẵn trong `.exe` để không bao giờ lỗi `ERR_FILE_NOT_FOUND`), tự động kiểm tra & nhắc cập nhật khi khởi động, hiển thị bài tập lớp, tự học và đề trong **Bài của tôi**.
- **Thanh dock bài thi (`BottomExamBarForm`) & Excel Add-in (`AddIn/`):**
  - Mở bài trực tiếp từ Web LMS qua deep-link **`certilab://`** (hoặc link cũ `mospractice://`), hoặc mở gói **`.certilab`** (tương thích ngược `.mospractice`, `.expractice`, `.json`).
  - Nút đổi ngôn ngữ **VI/EN** trên dock, đổi giao diện Sáng/Tối, đổi cỡ chữ, cửa sổ **Tổng quan bài thi (`ExamSummaryDialog`)** dùng chung.
  - Tự động lưu bản snapshot an toàn (không cần nhấn `Ctrl+S`), khóa bài sau khi nộp và tự quay về Trang chủ.
  - Thoát sạch tiến trình khi đóng và ghi nhận lỗi toàn cục vào **`crash.log`**.
  - Lưu dữ liệu người dùng tập trung tại **`%LOCALAPPDATA%\CertiLab`** (tự động migrate một chiều từ `%LOCALAPPDATA%\MosPractice` và `\ExcelPractice`).
- **Tích hợp Live Game thực hành 3 môn (Word · Excel · PowerPoint):**
  - Trong **CertiLab Desktop**: nút **Thi đấu (PIN)** mở thẳng **`LiveDesktopForm`** (dock đáy `250px`), tự tải tài liệu mẫu `.docx` / `.pptx` / `.xlsx` của phòng, mở bằng `OfficeComHost.OpenDocumentBottomDocked`, chụp bản sao RAM trực tiếp (`SaveSnapshot`, **không cần nhấn `Ctrl+S`**) và gửi chấm server realtime kèm đồng bộ đồng hồ & bảng xếp hạng.
  - Trong **Excel Add-in**: tab **Practice → Thi đấu (PIN)** mở khung dock phải `370px`, tự tải workbook mẫu `.xlsx`, tự mở đúng sheet và nộp trực tiếp qua `SaveCopyAs` để server chấm.

---

## 5. Authoring Studio (Zero-AI) & Xuất bản bài tập

Phân hệ soạn đề dành cho giáo viên (`AuthoringStudioPage`, `StrictAuthoringPanel`, `PublishToClassPanel`, `Tools/LmsServer/authoring_routes.py`, `authoring_outline.py`):

- **3 chế độ soạn đề nghiêm ngặt không dùng AI:** **Form**, **Outline** và **Prompt có cấu trúc**, kèm bộ **sample bundles** sẵn cho Word, Excel, PowerPoint (`Tools/LmsServer/authoring_samples/`).
- **Cổng kiểm định trên server (`POST /api/authoring/audit-pair`):**
  - Kiểm định **theo từng project (per-project)** bằng cặp file `starter` (chưa làm → phải không đạt) và `solved` (đã làm → phải đạt điểm tối đa).
  - Ràng buộc `auditToken` với **`starter_sha256`** và bắt buộc **tất cả project** trong đề phải vượt qua audit trước khi xuất bản.
- **Starter assets có phiên bản (migration `015_authoring_starter_assets`):** upload qua `POST /api/authoring/exams/{exam_id}/upload-starter` và phân phối qua `GET /api/authoring/exams/{exam_id}/projects/{project_id}/starter`.
- **Xuất bản từng bước (`PublishToClassPanel`):** UI dẫn dắt trực tiếp 3 bước **Audit → Upload Starter → Publish sang Exam Set** (`publish-to-exam-set`).
- **Nhập/xuất CSV & in đề HTML:** hỗ trợ qua `mospractice-cli csv-export`, `csv-import` và `print` (có bản giáo viên kèm lời giải).

---

## 6. Web LMS, Tự học, Cộng đồng & Đấu trường Live Game (6 chế độ)

Frontend React 18 + Vite + TypeScript (`Web/src/pages/`):

- **Trang công khai & Tài khoản:** `LandingPage`, `LoginPage`, `AppLoginPage`, `OnboardingPage`, `ProfilePage`, `AddinPage` (tải bộ cài), `DesignSystemPage`.
- **Quản lý lớp & Học tập:** `HomePage`, `ClassesPage` (import CSV UTF-8 BOM), `QuestionsPage`, `ExamSetsPage`, `ReportsPage`, `StudentPortalPage`, `AttemptReportPage`, `SelfStudyPage`, `CommunityPage`, `OfficeAddinPane`.
- **Authoring & Phân tích MOS:** `AuthoringStudioPage`, `StudentMosDashboard`, `TeacherMosAnalytics`.
- **Đấu trường Live Game (`LiveHostPage`, `LivePlayPage`, `QuizModesPage`):**
  - **6 chế độ chơi (`Tools/LmsServer/game_modes/`):**
    1. `classic` — Cổ điển (đồng bộ theo giáo viên)
    2. `self_paced` — Tự chọn nhịp (kiểu Quizizz)
    3. `team_pk` — PK Đồng đội (2–4 đội, `avg`/`sum`)
    4. `pvp_1v1` — Đối kháng 1v1 loại trực tiếp
    5. `race` — Đua tiến độ (kiểu Blooket)
    6. `survival` — Sinh tồn (loại sau mỗi vòng)
  - **5 loại Quiz chấm trên server** (`mcq_single`, `mcq_multi`, `true_false`, `short_text`, `order`) + **thực hành `excel_task`** (`mospractice-cli grade-task`).
  - **3 Preset điểm:** `classic`, `fair`, `speed`; chống dò PIN (`PinRateLimiter`), `UNIQUE(room_id, player_id, question_index)`, kiểm tra ZIP/OOXML trước khi chấm, không lộ đáp án trước khi khóa câu.
  - **Trải nghiệm:** avatar mở khóa (`student_profiles`), âm thanh Web Audio API, pháo giấy Top 3, huy hiệu, màu + hình khối tiếp cận (`▲ ◆ ● ■`), chế độ Sáng/Tối và xuất báo cáo CSV UTF-8 BOM.

---

## 7. Bộ 36 đề thực hành trong `AddIn/Exams/`

Hiện có **36 tệp đề JSON** (gồm **31 đề buổi 1–7** do [`Tools/ExamGenerator`](Tools/ExamGenerator/README.md) sinh kèm đáp án trong `AddIn/Exams/answers/`, và **5 đề cơ bản / thi thử** bổ sung):

| Nhóm | Tệp đề |
|---|---|
| **Buổi 1 — Nhập liệu, kiểu dữ liệu** | `buoi1-nhap-lieu-mini`, `buoi1-thi-dua-tong-hop`, `buoi1-thi-dua-tong-hop-moi`, `buoi1-tim-loi-kieu-du-lieu` |
| **Buổi 2 — Định dạng, Table** | `buoi2-fill-dinh-dang-mini`, `buoi2-thi-dua-table-dinh-dang` (`-moi`), `buoi2-tim-loi-bao-cao` |
| **Buổi 3 — Hàm cơ bản, tham chiếu** | `buoi3`, `buoi3-mock-mini-exam`, `buoi3-tham-chieu-ham-tong-hop-mini`, `buoi3-thi-dua-ham-co-ban`, `buoi3-tim-loi-cong-thuc` |
| **Buổi 4 — Quản lý dữ liệu, CF, Validation** | `buoi4-paste-sort-find-mini`, `buoi4-thi-dua-quan-ly-du-lieu` (`-moi`), `buoi4-thu-thach-cf-validation` |
| **Buổi 5 — Hàm điều kiện, tra cứu, văn bản, ngày** | `buoi5-ham-dieu-kien-mini`, `buoi5-mock-mini-exam`, `buoi5-thi-dua-tra-cuu`, `buoi5-thu-thach-van-ban-ngay-thang` |
| **Buổi 6 — Biểu đồ, PivotTable** | `buoi6-bieu-do-co-ban-mini`, `buoi6-thi-dua-du-lieu-bieu-do`, `buoi6-thi-dua-pivot-moi`, `buoi6-thu-thach-bieu-do-cap` (`-moi`) |
| **Buổi 7 — Hoàn thiện báo cáo, view, sửa lỗi** | `buoi7-mock-mini-exam` (`-moi`), `buoi7-thi-dua-sua-file-loi`, `buoi7-thu-thach-hoan-thien-bao-cao` (`-moi`), `buoi7-view-freeze-mini` |
| **Cơ bản & Đề thi thử bổ sung** | `excel-basics-01`, `mock-exam-01`, `mock-exam-02-mo210`, `mock-exam-03-mo211` |

---

## 8. Công cụ dòng lệnh `mospractice-cli` (15 lệnh)

Chạy đa nền tảng Windows / Linux / macOS, **không cần Office**. Chi tiết tham số xem tại [`Tools/GradeCli/README.md`](Tools/GradeCli/README.md):

`grade` · `grade-task` · `grade-folder` · `make-submission` · `pack` · `verify` · `keygen` · `csv-export` · `csv-import` · `print` · `build-workbook` · `build-spec` · `validate` · `diff-suggest` · `seed-variant`

---

## 9. Cài đặt & chạy môi trường local

### Yêu cầu môi trường
- **Backend & Grader:** Python `3.11+`, `.NET 8.0 SDK`
- **Web Frontend:** Node.js `18+`
- **Desktop & Excel Add-in:** Windows 10/11 + Excel Desktop 64-bit (Office 365 / 2016+)
- *Lưu ý build .NET trên VS Code:* repo đã có [`Directory.Build.targets`](Directory.Build.targets) ở thư mục gốc để tránh lỗi `MSB4062` của C# Dev Kit.

### Bước 1: Build CLI Grader & Desktop / Add-in
```powershell
dotnet publish Tools/GradeCli/MosPractice.Cli.csproj -c Release -o Release/GradeCli
dotnet build Desktop/MosPractice.Desktop/MosPractice.Desktop.csproj -c Debug
dotnet build AddIn -c Debug
```

### Bước 2: Chạy Backend FastAPI + WebSocket (`Tools/LmsServer/`)
```powershell
cd Tools/LmsServer
pip install -r requirements.txt
copy .env.example .env   # điền JWT_SECRET, ADMIN_TOKEN, ... (không commit .env)

$env:MOSPRACTICE_CLI="dotnet D:\Downloads\ExcelPractice\Release\GradeCli\mospractice-cli.dll"
python migrate.py upgrade
uvicorn server:app --host 0.0.0.0 --port 8000
```
Chi tiết router, 15 cặp migration (`001` → `015`) và endpoint Authoring Studio: [`Tools/LmsServer/README.md`](Tools/LmsServer/README.md).

### Bước 3: Chạy Web LMS (`Web/`)
```powershell
cd Web
npm install
npm run dev              # mặc định http://localhost:5173
```

---

## 10. Đóng gói, Tự động cập nhật & Triển khai Production

### Đóng gói cho học viên
- **Bộ cài Inno Setup (Windows):** [`Installer/CertiLab.iss`](Installer/CertiLab.iss) xuất ra `CertiLab-Setup.exe` (icon `certilab.ico`, không cần quyền admin, đăng ký `CertiLab.xll`, `certilab://` + `mospractice://`).
- **Build release tổng thể:** chạy `Installer\Build-Release.ps1` (hoặc workflow GitHub Actions `.github/workflows/build-addin.yml`).
- **Hướng dẫn nhanh cho học viên:** [`Installer/README-HocVien.txt`](Installer/README-HocVien.txt).

### Tự động cập nhật nhanh & đầy đủ (Hybrid Delta + Full Installer Fallback)
- **Kiểm tra & xác minh:** `UpdateService` gọi `/api/addin/update-manifest`, xác minh **SHA-256** mọi tệp tải về và ghi log tại `%LOCALAPPDATA%\CertiLab\logs\update.log`.
- **Nhánh nhanh (Delta Updater — `DeltaUpdater.cs`):**
  - CI (`Installer/Generate-UpdateManifest.ps1`) tự sinh **`update-files.json`** (SHA-256 & dung lượng từng tệp + `removedFiles[]`) và gói **`CertiLab-AppPatch.zip`** lên GitHub Release `addin-latest`.
  - Khi có URL trực tiếp cho từng tệp, client **chỉ tải các tệp đổi `SHA-256`** (dùng khi tổng dung lượng đổi `< 60%` bộ cài full). Nếu dùng GitHub Releases (`CertiLab-AppPatch.zip`), client **chỉ giải nén đúng các tệp khác `SHA-256`** vào `%LOCALAPPDATA%\CertiLab\update-staging\<ver>\`.
  - Helper ngoài thư mục `App/` (`update-helper.ps1`) chờ PID cha thoát, **sao lưu file cũ** vào `update-backup\<prevVer>\`, ghi đè nguyên tử, dọn `removedFiles[]`, tự động **hoàn nguyên (rollback)** nếu lỗi và mở lại app với `--home --post-update-verify <ver>`.
  - Nếu **Excel đang mở**, tệp add-in `.xll` được để tạm tại `%LOCALAPPDATA%\CertiLab\pending-xll\` (gắn cờ `pending-excel-restart.flag`) và tự động áp dụng ở lần mở app kế tiếp khi Excel đã đóng.
- **Nhánh dự phòng (Full Installer Fallback):** tự động chuyển sang bộ cài full chạy ngầm nếu thiếu `update-files.json`, cờ `requiresFullInstaller: true`, vượt ngưỡng `60%`, phiên bản quá cũ (`minDeltaVersion`), hoặc tải/verify delta thất bại:
  - `CertiLab-Setup.exe` (Inno Setup): chạy với `/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CLOSEAPPLICATIONS /LOG=... --update-from <pid> <ver>` (bỏ qua ghi đè ngôn ngữ người dùng).
  - `MosPractice-Setup.exe` (legacy): chạy với `--quiet --update-from <pid> <ver>`.

### Triển khai Production (Render + Vercel + Neon + Backblaze B2)
- **Backend:** Render Docker dùng [`Tools/LmsServer/Dockerfile`](Tools/LmsServer/Dockerfile) (kèm `.NET 8 Runtime`, `mospractice-cli` và `Core/CheckSpecs.cs`) và Blueprint [`render.yaml`](render.yaml).
- **Web Frontend:** Vercel SPA (`Web/vercel.json`), mặc định trỏ tới `https://excel-practice-lms.vercel.app`.
- **Database & Storage:** PostgreSQL (Neon/Render Postgres) + S3-compatible (Backblaze B2).
- Hướng dẫn từng bước chi tiết: [`docs/HUONG-DAN-DEPLOY.md`](docs/HUONG-DAN-DEPLOY.md) và [`docs/DEPLOY_AND_INSTALL.md`](docs/DEPLOY_AND_INSTALL.md).

### Hợp đồng API tương thích LMS cơ bản
| Endpoint | Mục đích |
|---|---|
| `GET /api/assignments?studentId=` | Danh sách bài tập được giao |
| `GET {packageUrl}` | Tải gói `.certilab` / `.mospractice` / `.expractice` |
| `POST /api/submissions` | Nộp bài (multipart `.zip`), server chấm lại bằng `mospractice-cli` |
| `GET /api/leaderboard/{id}` | Bảng xếp hạng |
| `GET /api/publickey` | Khóa công khai PEM xác thực chữ ký gói |
| `GET /health`, `/healthz`, `/readyz` | Kiểm tra trạng thái sống / sẵn sàng |

---

## 11. Kiểm thử & Tài liệu liên quan

### Các lệnh kiểm thử nhanh
```powershell
# 1) Kiểm định cấu trúc đề & xác nhận 0 điểm file gốc
dotnet Release/GradeCli/mospractice-cli.dll validate --exam AddIn/Exams --check-zero

# 2) Smoke test các checker OOXML
cd Tests/CheckerSmoke && dotnet run

# 3) Toàn bộ test Backend (contracts, authoring strict, E2E delivery, live modes...)
cd Tools/LmsServer && pytest

# 4) Typecheck, test & build Web LMS
cd Web && npm run typecheck && npm test && npm run build
```

### Mục lục tài liệu trong `docs/`
Xem đầy đủ tại [`docs/INDEX.md`](docs/INDEX.md), gồm:
- [`docs/BRAND_MIGRATION.md`](docs/BRAND_MIGRATION.md) — Lộ trình chuyển đổi thương hiệu `MosPractice`/`ExcelPractice` → `CertiLab`
- [`docs/AUDIT.md`](docs/AUDIT.md) — Kiểm toán nền tảng & bảo mật
- [`docs/CAI-DAT.md`](docs/CAI-DAT.md) — Hướng dẫn cài đặt phòng máy / học viên
- [`docs/HUONG-DAN-DEPLOY.md`](docs/HUONG-DAN-DEPLOY.md) & [`docs/DEPLOY_AND_INSTALL.md`](docs/DEPLOY_AND_INSTALL.md) — Triển khai production
- [`docs/PHASE1_DATA_ARCHITECTURE.md`](docs/PHASE1_DATA_ARCHITECTURE.md) — Kiến trúc dữ liệu Neon + Backblaze B2
- [`docs/coverage-mo110.md`](docs/coverage-mo110.md), [`docs/coverage-mo210.md`](docs/coverage-mo210.md), [`docs/coverage-mo310.md`](docs/coverage-mo310.md) — Ma trận phủ mục tiêu MOS 3 môn
- [`docs/TEST_MATRIX_AND_LIMITS.md`](docs/TEST_MATRIX_AND_LIMITS.md) — Ma trận kiểm thử & giới hạn hệ thống
- [`docs/exam.schema.json`](docs/exam.schema.json) — JSON Schema chuẩn cho tệp đề thi

---

## 12. Nguồn Asset & Bản quyền

Tất cả tài nguyên giao diện và âm thanh trong chế độ Live Quiz (`ArenaDS`) đều là tài nguyên nguyên bản hoặc mã nguồn mở hợp lệ (không sao chép tài sản độc quyền từ Kahoot hay bên thứ ba):
- **Biểu tượng hình học đáp án (`AnswerShapes.tsx`) & Hình minh họa biểu đồ (`chart-compare.svg`):** SVG tự thiết kế nguyên bản.
- **Mã QR phòng chờ (`QrCodeBox.tsx`):** Thuật toán tạo ma trận QR SVG thuần TypeScript tự viết, không phụ thuộc thư viện ngoài.
- **Âm thanh (`Web/src/utils/sound.ts`):** Tổng hợp trực tiếp bằng Web Audio API (`OscillatorNode` + `GainNode`), không dùng tệp âm thanh có bản quyền.
- **Phông chữ tự host (`Web/public/fonts/`):**
  - **Be Vietnam Pro** (SIL Open Font License 1.1 — Fontsource)
  - **JetBrains Mono** (SIL Open Font License 1.1 — Fontsource)
