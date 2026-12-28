# CertiLab — Backlog (Edge Cases & Future Improvements)

## Các luồng có thể gặp `403` do siết chặt kiểm tra chủ sở hữu (`sync-result`)

Kể từ nhánh `fix/blockers`, endpoint `POST /api/sessions/{attemptId}/sync-result` luôn kiểm tra chặt quyền sở hữu (`attempt.user_id == current_user.id`) và từ chối `403` nếu phiên thuộc tài khoản khác hoặc không có chủ. Ba tình huống hợp lệ dưới đây được ghi nhận để thiết kế và triển khai ở đợt sau (**chưa sửa trong đợt `fix/blockers`**):

### 1. Học sinh đăng nhập MSSV nhưng có mặt ở nhiều lớp
- **Nguyên nhân:** `Tools/LmsServer/lms_routers/auth_users.py` tạo `user_id` dạng `stu_{class_id}_{student_code}`. Khi học sinh không truyền `classCode`, backend tự chọn lớp mới nhất (`ORDER BY c.created_at DESC`). Nếu bài thi được mở ở lớp A nhưng sau khi đăng nhập lại hệ thống trả lớp B, `sync-result` sẽ trả `403` vì `stu_{class_B}_{mssv} != stu_{class_A}_{mssv}`.
- **Phương án đề xuất:**
  1. Bổ sung API trả danh sách lớp khớp MSSV (hoặc trả mã `409 Conflict` kèm mảng `classes[]` khi MSSV xuất hiện ở >1 lớp và chưa truyền `classCode`).
  2. Trên Desktop & Web, hiển thị bước chọn lớp ngắn gọn khi gặp nhiều lớp.
  3. Gắn `classId` / `classCode` vào gói `.mospractice` hoặc `RecoveryManifest` để gợi ý đúng lớp khi đồng bộ lại bài dở.

### 2. Liên kết tài khoản Google khi đang làm bài dở (chuyển từ MSSV sang Google)
- **Nguyên nhân:** Trước khi liên kết, `attempt.user_id` là `stu_{class_id}_{student_code}`; sau khi đăng nhập Google, `user.id` là tài khoản Google khác (`g_...`). Nếu backend không hợp nhất hoặc không chuyển quyền sở hữu các phiên `in_progress`, lần `sync-result` tiếp theo sẽ trả `403`.
- **Phương án đề xuất:**
  1. Khi hoàn tất luồng liên kết tài khoản ở backend, chạy giao dịch nguyên tử ghi bảng ánh xạ `user_aliases(legacy_user_id -> canonical_user_id)` và/hoặc cập nhật `attempts.user_id` cho các phiên `in_progress`/`paused` kèm audit log.
  2. Giữ `sync-result` cho phép khi `attempt.user_id` nằm trong tập `canonical + verified_aliases` của người dùng hiện tại.
  3. Không tự động nhận lại chỉ dựa vào chuỗi MSSV/email chưa xác minh.

### 3. Dùng chung file `.mospractice` có nhúng `attemptId` giữa nhiều học sinh
- **Nguyên nhân:** Nếu giáo viên hoặc học sinh gửi trực tiếp file gói `.mospractice` đã xuất từ một phiên cụ thể (có `manifest.json` chứa `attemptId` của học sinh A) cho học sinh B mở và nộp bài, học sinh B sẽ gửi `sync-result` lên `attemptId` của A và bị từ chối `403`.
- **Phương án đề xuất:**
  1. Phân tách rõ **gói đề dùng chung** (template/sample/assignment không nhúng `attemptId` cá nhân) và **gói phiên cá nhân** (có `attemptId` + `ownerHint`).
  2. Khi Desktop mở gói `.mospractice` có `attemptId` không thuộc tài khoản đang đăng nhập, tự động hỏi: *"Gói này thuộc một phiên khác — tạo lượt làm mới cho tài khoản của bạn?"* và gọi `POST /api/attempts/start` (hoặc chế độ luyện offline) thay vì tái sử dụng `attemptId` cũ.
  3. Trên trang xuất gói của giáo viên, mặc định chỉ xuất gói đề sạch (không đính kèm `attemptId`).
