# Prompt 6 — Đặc tả UX Thi thật, Tự lưu Chống mất bài & Hàng đợi Đồng bộ Offline

## 1. Bảng máy trạng thái bài làm & đồng bộ

| Trạng thái | Nhãn hiển thị (VI) | Màu / Biểu tượng | Ý nghĩa & Hành động của hệ thống |
|---|---|---|---|
| `in_progress` | **Đang làm** | Xanh dương / chấm tròn | Đang thao tác trên Office; auto-snapshot chạy mỗi **45 giây** và **ngay sau mỗi lần chuyển câu / chấm câu**. |
| `saved_local` | **Đã lưu máy** | Xanh ngọc / ✓ đĩa | Bản chụp nguyên tử (`.tmp` → đổi tên) + SHA-256 đã lưu an toàn vào vòng xoay 3 bản (`%LOCALAPPDATA%\CertiLab\Recovery`). |
| `pending` | **Chờ gửi** | Vàng cam / ⏳ | Đã nộp & lưu kết quả cục bộ nhưng mất mạng / Render ngủ; nằm bền trong `pending-sync.jsonl` gắn `userId` + `Idempotency-Key`, tự thử lại giãn dần (`5s → 15s → 45s → 120s → 300s`). |
| `syncing` | **Đang gửi** | Xanh dương / ↻ | Đang gọi `EnsureBackendAwakeAsync()` và gửi `POST /api/sessions/{id}/sync-result` kèm `Idempotency-Key`. |
| `synced` | **Đã gửi** | Xanh lá / ✓✓ | Server xác nhận `200 OK` (hoặc `idempotent: true`), gỡ khỏi hàng đợi và cập nhật link báo cáo Web. |
| `error` | **Lỗi** | Đỏ / ⚠ | Quá thời gian chờ hoặc lỗi xác thực (`401` hết phiên → nhắc đăng nhập lại) / lỗi đĩa; giữ nguyên dữ liệu cục bộ, hiện nút **Đồng bộ ngay** / **Thử lại**. |

## 2. Thiết kế Mockup UX (Header Desktop WebView2 + Admin Quota)

```text
+----------------------------------------------------------------------------------+
| CertiLab   [Tất cả] [Excel] [Word] [PPT]    [⏳ 2 bài chờ gửi | Đồng bộ ngay]  👤 |
+----------------------------------------------------------------------------------+
| ⚠ Phát hiện bài Testing bị gián đoạn (còn 34:12 · Dự án 2/7)     [Khôi phục ngay] |
+----------------------------------------------------------------------------------+
| Hàng đợi đồng bộ cục bộ (tài khoản: Lê Đình Phúc)                                |
| • Đề mẫu Excel MO-210 · 840/1000   [Chờ gửi · thử lại sau 15s]    [Đồng bộ ngay] |
| • Đề mẫu Word MO-110  · 760/1000   [Lỗi · Cần đăng nhập lại]      [Đăng nhập]    |
+----------------------------------------------------------------------------------+
```

```text
+----------------------------------------------------------------------------------+
| Dung lượng hệ thống (Chỉ Quản trị viên)                 [Làm mới]  (Cập nhật HH:mm)
| Neon PostgreSQL:  [████████████░░░░░░] 62.4%  (639 MB / 1.0 GB)   [Ổn định]      |
| Backblaze B2:     [███████████████░░░] 78.1%  (7.81 GB / 10.0 GB) [⚠ Cảnh báo ≥75%]
+----------------------------------------------------------------------------------+
```

## 3. Quy tắc toàn vẹn chế độ Testing & Máy dùng chung
1. **Khôi phục sau crash ở chế độ Testing:**
   - Khôi phục đúng `remainingSec` và `elapsedSec` từ bản snapshot hợp lệ mới nhất (tuyệt đối **không đặt lại đồng hồ** về 50 phút).
   - Giữ nguyên `attemptId` (không tạo lượt thi mới).
   - Ghi nhận `recoveredAfterCrash: true` và `recoveryCount` vào payload đồng bộ để giáo viên biết bài đã được khôi phục sau sự cố.
2. **Cô lập tài khoản trên máy phòng lab dùng chung:**
   - Cả `Recovery/` và `pending-sync.jsonl` đều lưu `userId`.
   - Khi học sinh B đăng nhập trên cùng máy, chỉ thấy và chỉ đồng bộ bài của học sinh B; bài chờ gửi của học sinh A được giữ nguyên an toàn cho đến khi học sinh A đăng nhập lại.
3. **Bảo vệ chống lỗi đĩa / file hỏng:**
   - Ghi nguyên tử `tmp -> rename`, giữ xoay vòng **3 thế hệ** (`v1`, `v2`, `v3`) kèm SHA-256.
   - Nếu bản mới nhất hỏng checksum, tự động lùi sang bản hợp lệ liền trước.
   - Nếu hết đĩa hoặc thư mục chỉ đọc, không làm treo hay sập app; hiện thông báo tiếng Việt thân thiện.
