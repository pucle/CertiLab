# Prompt 4 — Bản đồ Tách Module (`BottomExamBarForm.cs` & `lms_routes.py`)

> Nguyên tắc: tách thuần cấu trúc theo trách nhiệm, **không sửa bug, không đổi tính năng, không đổi URL/JSON contract/quy tắc chấm**.

---

## 1. Phân tích `Desktop/MosPractice.Desktop/BottomExamBarForm.cs` (2,058 dòng)

### 1.1. Trách nhiệm hiện đang trộn chung
1. **Quản lý cửa sổ dock & màn hình (`DockWindowController`)**: chuẩn hóa chế độ `float` / `appbar` / `off`, tính hình chữ nhật đáy theo DPI (`AppBarHelper`), debounce đổi độ phân giải (`SystemEvents.DisplaySettingsChanged`), đăng ký/hủy phím tắt toàn cục (`RegisterHotKey` `Ctrl+Alt+Shift+M`), icon khay hệ thống (`NotifyIcon`), lưu/đọc chiều cao (`desktop-prefs.json`), `EmergencyReleaseDock()`.
2. **Cầu nối WebView2 hai chiều (`DockWebViewBridge`)**: nạp HTML nhúng `exam-bar.html`, khởi tạo `CoreWebView2Environment` + `WebView2`, nhận `WebMessageReceived` (dispatch sang `IDockBridgeHost`), đẩy state JSON `window.certilabExamBar(...)` mỗi 350ms (`_webSyncTimer`) hoặc theo sự kiện, ẩn/hiện fallback WinForms chrome.
3. **Luồng chấm điểm & lập báo cáo (`ExamGradingWorkflow`)**: chụp snapshot tài liệu từ `OfficeComHost`, kiểm tra bộ đệm băm SHA-256 (`SnapshotHashCache`), chấm 1 câu (`Grader.GradeTaskAuto`), ghi `GradingTelemetry`, chấm toàn bộ project cuối bài, dựng `AttemptReportData`, xuất `.zip` chế độ `assignment`, ghi `history.jsonl`.
4. **Điều phối phiên bài làm dùng chung (`ExamSessionController`)**: giữ state bài đang làm (`Exam`, `_projIdx`, `_activeTab`, `_elapsedSec`, `_remainingSec`, `_flaggedTasks`, `_doneTasks`, `_skippedTasks`, `_lastResults`, `_projectWorkFiles`, `_submittedProjectSnapshots`), điều hướng câu, đọc/lưu `saved-session.json` dùng chung với `DesktopHomeForm` & `CertiLabWebHomeForm`.
5. **UI WinForms dự phòng & tương tác phụ**: giữ lại trong `BottomExamBarForm.cs` cho chế độ `--legacy-ui` hoặc máy thiếu WebView2 Runtime.

### 1.2. State dùng chung, Event, Timer, Thread & COM Office
- **Thread model:** Toàn bộ WinForms controls, `WebView2`, `Timer` (`_clock` 1000ms, `_webSyncTimer` 350ms, `_dockDebounce` 200ms), và lời gọi COM Office (`OfficeComHost` + `OleMessageFilter`) **PHẢI chạy trên STA UI thread**.
- **Async background tasks** (`CheckRemoteClientConfigAndUpdatesAsync`, `HandleLaunchUriAsync`, `SyncResultAsync`): `await` trả về UI thread qua WinForms `SynchronizationContext`; luôn kiểm `IsDisposed` trước khi cập nhật UI hoặc đẩy message WebView2.
- **Thứ tự khởi tạo (Constructor → `Shown`):**
  1. Đọc prefs + `SecureAuthStore.Load()` → dựng layout WinForms dự phòng → dựng Tray + Hotkey.
  2. `Shown`: đăng ký `SystemEvents.DisplaySettingsChanged`, `RegisterHotKey`, áp dock ban đầu (`ApplyBottomDock`), khởi chạy `InitDockWebViewAsync()` (ẩn WinForms chrome khi sẵn sàng), kiểm tra cập nhật nền, nạp đề ban đầu / deep link.
- **Thứ tự giải phóng (`FormClosing` → `ProcessExit`):**
  1. Dừng 3 timer (`_clock`, `_webSyncTimer`, `_dockDebounce`).
  2. Lưu tiến độ (`SaveSessionProgress()`).
  3. Gỡ event tĩnh (`SystemEvents.DisplaySettingsChanged`, `AppDomain.ProcessExit`).
  4. `EmergencyReleaseDock()` (gỡ AppBar + khôi phục WorkArea + hủy hotkey).
  5. Giải phóng `DockWebViewBridge`, `NotifyIcon`, và cuối cùng `_office.Dispose()` (đóng COM sạch, không treo `EXCEL.EXE`/`WINWORD.EXE`/`POWERPNT.EXE`).

---

## 2. Phân tích `Tools/LmsServer/lms_routes.py` (2,009 dòng)

Tách thành gói `Tools/LmsServer/lms_routers/` gồm các `APIRouter` độc lập (mỗi file < 500 dòng), giữ nguyên thứ tự đăng ký và OpenAPI snapshot 100% khớp:

| Module mới | Đường dẫn phụ trách | Dòng ước lượng |
|---|---|---:|
| `lms_routers/common.py` | Hằng số `VALID_*`, `_now`, `_now_iso`, `_parse_iso`, `_data_dir`, `_audit`, `_require_class_access`, `_infer_*`, `_format_question`, `_format_exam_set`, `compute_policy_score` | ~150 |
| `lms_routers/auth_users.py` | `/auth/login`, `/auth/me`, `/users` | ~200 |
| `lms_routers/classes.py` | `/classes`, `/classes/{id}/students`, `/classes/{id}/import-csv` | ~175 |
| `lms_routers/exams.py` | `/questions` CRUD + `import-exam-json` + `bulk-delete`, `/exam-sets` CRUD + `bulk-delete` + `import-package` | ~470 |
| `lms_routers/questions_import.py` | Parser CSV/JSON & `/questions/import-bulk` | ~340 |
| `lms_routers/assignments.py` | `/assignments/configure`, `/classes/{id}/assignments` CRUD | ~225 |
| `lms_routers/submissions.py` | `/exams/start`, `/exams/submit` | ~275 |
| `lms_routers/reports.py` | `/reports/*`, `/student/overview` | ~315 |
| `lms_routes.py` (aggregator) | Gắn toàn bộ sub-router vào `APIRouter(prefix="/api/lms", tags=["lms"])` theo đúng thứ tự cũ & re-export `compute_policy_score` | ~35 |
