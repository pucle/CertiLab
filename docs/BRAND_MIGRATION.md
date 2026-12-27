# CertiLab — Phân loại & Lộ trình Di chuyển Thương hiệu (`MosPractice` / `ExcelPractice` → `CertiLab`)

> Nguyên tắc: **không làm hỏng bản đã cài** của học sinh/giáo viên, không mất dữ liệu cục bộ, không đứt link tải hay auto-update.

## 1. Bảng phân loại toàn bộ định danh cũ

| Hạng mục | Vị trí (`file:dòng`) | Phân loại | Hành động |
|---|---|---|---|
| Tiêu đề cửa sổ, tray tooltip, hộp thoại chọn đề, thông báo cập nhật | `Desktop/MosPractice.Desktop/BottomExamBarForm.cs:213,625,903,1145,1355,1359,1369,1410-1411`, `Desktop/MosPractice.Setup/SetupForm.cs:86,160-162` | **Đổi an toàn** | Đã đổi sang `CertiLab` (giữ hỗ trợ `*.certilab;*.mospractice;*.expractice;*.json`). |
| Metadata `<Product>`, `<Description>` trong `Setup.csproj` | `Desktop/MosPractice.Setup/MosPractice.Setup.csproj:10-11` | **Đổi an toàn** | Đã đổi sang `CertiLab Installer`. |
| `AssemblyName` (`MosPractice.Desktop`, `MosPractice-Setup`, `MosPractice.Runner`, `mospractice-cli`) | Các file `.csproj`, `Installer/Build-Release.ps1:84-118`, `Installer/Install-MosPractice.ps1:202-226`, `.github/workflows/build-addin.yml:45-87` | **Cần migration** | **Giữ nguyên hiện tại.** Đổi tên `.exe` sẽ làm vỡ auto-update từ bản v2.0.x đang tìm `MosPractice-Setup.exe` và đóng tiến trình `MosPractice.Desktop`. |
| Thư mục cài đặt `%LOCALAPPDATA%\MosPractice\App` & Registry `HKCU\...\Excel\Security\Trusted Locations` | `Desktop/MosPractice.Setup/SetupForm.cs:82-84,187-189`, `Installer/Install-MosPractice.ps1:27,201-307` | **Cần migration** | **Giữ nguyên hiện tại.** Cần trình cài bản mới copy/gỡ song song để tránh tạo 2 app trên cùng máy. |
| Thư mục dữ liệu người dùng `%LOCALAPPDATA%\MosPractice` vs `%LOCALAPPDATA%\CertiLab` | `AppBrand.cs:27-45,122-177`, `SecureAuthStore.cs:25-27`, `BottomExamBarForm.cs:180-183,1884,2040`, `CertiLabWebHomeForm.cs:30-31` | **Cần migration** | Thống nhất đọc/ghi về `AppBrand.DataDir` (`CertiLab`) kèm copy một chiều có kiểm tra tồn tại (gồm cả `auth.dpapi`) ở Prompt 6 / hotfix dữ liệu. |
| Dịch vụ Render `excelpractice-lms-api`, DB `excelpractice-db`, domain `excel-practice-lms.vercel.app`, fallback `https://excelpractice.onrender.com` | `render.yaml:3,40`, `AppBrand.cs:25`, `SecureAuthStore.cs:96`, `Installer/Install-MosPractice.ps1:214` | **Cần migration** | **Giữ nguyên.** Đổi tên dịch vụ/URL phải đi kèm redirect 301 ở DNS/Vercel/Render và tối thiểu 1 bản phát hành chuyển tiếp. |
| Package name `Web/package.json` (`mospractice-web`) | `Web/package.json:2` | **Cần migration nhẹ** | Giữ nguyên trong `package.json` (private package, không hiển thị tới người dùng); có thể đổi kèm lockfile khi cần. |
| C# Namespace (`MosPractice.Desktop`, `MosPractice`, `MosPractice.Setup`) | Toàn bộ `Desktop/`, `AddIn/` | **Giữ nguyên** | Không hiển thị tới người dùng; đổi gây nhiễu git diff và phá EmbeddedResource manifest name nếu quên. |
| Giao thức cũ `mospractice://`, đuôi tệp `.mospractice`, `.expractice` | `AppBrand.cs:16-19,92-97`, `Desktop/MosPractice.Setup/SetupForm.cs:12` | **Giữ nguyên (tương thích ngược)** | Luôn giữ song song với `certilab://` và `.certilab` để mọi bài tập/link cũ vẫn mở được. |
| JWT `iss` (`"mospractice"`, `"excelpractice"`), biến môi trường (`EXPRACTICE_CLI`, `MOSPRACTICE_CLI`, `MOSPRACTICE_DOCK_MODE`), OOXML property `MosPracticeSessionId` | `Tools/LmsServer/auth.py:52,60`, `Tools/LmsServer/Dockerfile:21-23`, `Desktop/MosPractice.Desktop/OfficeComHost.cs:125-129` | **Giữ nguyên (tương thích ngược)** | Đảm bảo token cũ, tài liệu đang mở, biến môi trường Render không bị gãy khi nâng cấp không downtime. |

## 2. Đề xuất lộ trình migration cho nhóm "Cần migration"

1. **Giai đoạn A (không downtime — sẵn sàng làm ngay ở Prompt 6):**
   - Thống nhất toàn bộ dữ liệu người dùng (`auth.dpapi`, `history.jsonl`, `saved-session.json`, `desktop-prefs.json`, `Autosave/`, `pending-sync.jsonl`) đọc/ghi tại `AppBrand.DataDir` (`%LOCALAPPDATA%\CertiLab`), tự động migrate từ `%LOCALAPPDATA%\MosPractice` nếu chưa có.
2. **Giai đoạn B (khi đổi tên bộ cài & tên miền production):**
   - Publish song song cả `CertiLab-Setup.exe` lẫn alias `MosPractice-Setup.exe` trên GitHub Release trong tối thiểu 2 phiên bản.
   - `CertiLab-Setup.exe` tự phát hiện và gỡ/chuyển `%LOCALAPPDATA%\MosPractice\App` → `%LOCALAPPDATA%\CertiLab\App`, cập nhật shortcut Desktop/Start Menu và registry `certilab://` + `mospractice://`.
   - Cấu hình custom domain `certilab.*` trên Vercel/Render và giữ redirect từ `excel-practice-lms.vercel.app` & `excelpractice.onrender.com` tối thiểu 6 tháng.
