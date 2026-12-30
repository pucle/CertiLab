# mospractice-cli (CertiLab CLI Grader & Authoring Tool)

Công cụ dòng lệnh dùng chung cho giáo viên, tác giả đề và server LMS (`Tools/GradeCli/MosPractice.Cli.csproj`, assembly name `mospractice-cli` để giữ tương thích ngược với Dockerfile/script/auto-update).

Chạy trên **Windows / Linux / macOS**, **không cần Microsoft Office** (`Core/` không phụ thuộc thư viện NuGet ngoài).

```powershell
dotnet publish -c Release            # hoặc: Installer\Build-Release.ps1
dotnet mospractice-cli.dll <lệnh> [tham số]
```

## Danh sách 15 lệnh

| Lệnh | Tham số chính | Chức năng |
|---|---|---|
| `grade` | `--submission x.zip --exams <thư mục\|file.json> [--json]` | Chấm lại một bài nộp, kiểm tra toàn vẹn, so sánh với điểm khai báo, trả chi tiết theo project & task. |
| `grade-task` | `(--exam e.json --project p1 --task p1t1 \| --spec task.json) --file f.xlsx [--app excel\|word\|powerpoint] [--json]` | Chấm 1 task đơn lẻ (dùng cho Live Game thực hành và Authoring audit), trả `criteriaPassed / criteriaTotal`. |
| `grade-folder` | `--dir <thư mục zip> --exams <thư mục đề> [--csv out.csv] [--leaderboard]` | Chấm hàng loạt cả thư mục bài nộp, xuất CSV và/hoặc bảng xếp hạng. |
| `make-submission` | `--exam e.json --output p1=file.xlsx [--output p2=...] --student-id ID --student-name TEN [--class LOP] --out x.zip` | Tạo bài nộp mô phỏng từ các file output (dùng để kiểm thử LMS). |
| `pack` | `--exam e.json --out x.certilab [--server URL --assignment ID --submit-url URL --token T --due ISO --version N --title T] [--key private.pem]` | Đóng gói bài giao (`.certilab` / `.mospractice` / `.expractice`), ký ECDSA P-256 nếu có khóa riêng. |
| `verify` | `--package x.certilab [--trust public.pem]` | Kiểm tra mã băm SHA-256 và chữ ký của gói giao bài. |
| `keygen` | `--out <thư mục>` | Tạo cặp khóa ký đề (`private.pem` giữ bí mật / `public.pem` phát cho học viên & LMS). |
| `csv-export` | `--exam e.json --out exam.csv` | Xuất đề ra CSV (mỗi dòng một check). |
| `csv-import` | `--in exam.csv\|exam.xlsx --out exam.json [--id ID --title T --minutes N]` | Nhập đề từ CSV/Excel và kiểm tra cấu trúc. |
| `print` | `--exam e.json --out exam.html [--solutions] [--lang vi\|en]` | Xuất bản đề in HTML (tùy chọn kèm lời giải và ngôn ngữ). |
| `build-workbook` | `--exam e.json --project p1 --out file.xlsx` | Dựng file Excel ban đầu của một project (từ `WorkbookSpec` hoặc copy template). |
| `build-spec` | `--spec workbook.json --out file.xlsx` | Dựng file `.xlsx` từ một `WorkbookSpec` JSON. |
| `validate` | `--exam <exam.json\|thư mục> [--check-zero] [--json]` | Kiểm tra cấu trúc đề và (tùy chọn) xác nhận file gốc đạt 0 điểm. |
| `diff-suggest` | `--before start.xlsx --after solved.xlsx [--app excel\|word\|powerpoint]` | Gợi ý danh sách phép chấm tự động bằng cách so sánh file gốc và file đáp án. |
| `seed-variant` | `--exam e.json --seed <chuỗi> [--out out.json]` | Sinh biến thể đề thi tất định theo `seed`. |

## Lưu ý

- File `.xlsx` có công thức cần có sẵn giá trị tính toán (cached value); bài học viên nộp từ CertiLab / Excel Add-in luôn đáp ứng điều kiện này.
- Chi tiết lộ trình giữ tên `mospractice-cli`: xem [`../../docs/BRAND_MIGRATION.md`](../../docs/BRAND_MIGRATION.md).
