# CertiLab — Threat Model & Kiểm toán Bảo mật Backend (Prompt 5 — Bước 1)

## 1. Threat Model ngắn (3 kịch bản tấn công chính)

### Kịch bản A — Học sinh gian lận điểm / bài thi
- **Tác nhân:** Học sinh có tài khoản hợp lệ (JWT `role=student`).
- **Bề mặt tấn công:**
  1. Gửi thẳng điểm giả (`score1000: 1000`, `passed: true`) lên `POST /api/sessions/{attempt_id}/sync-result` (`session_package_routes.py:417-469`) hoặc `POST /api/attempts/{attempt_id}/tasks/{task_id}/submit` (`attempts_routes.py:336-360`).
  2. Gửi trùng request nộp bài đồng thời (race condition) để nhân đôi điểm mastery (`session_package_routes.py:429-486`).
  3. Dùng JWT của mình gọi endpoint của học sinh khác (IDOR) hoặc endpoint giáo viên/admin.
- **Hiện trạng & hướng xử lý:**
  - IDOR trên `attempts` / `sessions` / `ops` đã có kiểm tra `user_id` (`attempts_routes.py:313,342,428`, `session_package_routes.py:425`, `ops_routes.py:88-95`).
  - **Cần vá ngay trong Prompt 5:** Idempotency nguyên tử (`014_idempotency_keys` + `UPDATE ... WHERE status != 'submitted'`), giữ tương thích 100% với Desktop hiện hành.
  - **Đề xuất giai đoạn tiếp theo (không làm vỡ Desktop hiện hành):** Yêu cầu gửi kèm bản chụp OOXML và chấm lại server-side bằng `mospractice-cli` (gắn cờ `scoreVerifiedByServer: true/false` trong `attempts` thay vì từ chối client cũ đột ngột).

### Kịch bản B — Người ngoài đoán PIN phòng Live Quiz / brute-force tài khoản
- **Tác nhân:** Người không thuộc lớp quét PIN 6 chữ số tại `POST /api/live/rooms/join` (`live_routes.py:136`) hoặc dò mật khẩu tại `POST /api/lms/auth/login` (`lms_routers/auth_users.py`).
- **Ràng buộc phòng máy:** 40 học sinh ngồi cùng 1 phòng máy trường học dùng chung **1 địa chỉ IP NAT** → rate limit thô theo IP sẽ chặn nhầm cả lớp!
- **Hiện trạng & hướng xử lý:**
  - `server.py:92-119` hiện chỉ có 1 ngưỡng tổng 240 req/min/IP và **chưa miễn trừ `/health`** (khi 40 máy cùng mở app sẽ tốn quota ngay).
  - **Vá trong Prompt 5:**
    - Miễn trừ `/health`, `/healthz`, `/readyz`.
    - Tách rate limit cấu hình được cho **auth fail** (`RATE_LIMIT_AUTH_FAIL_PER_MIN`, bucket theo `(ip, username)`) và **PIN join fail** (`RATE_LIMIT_PIN_FAIL_PER_MIN`, bucket theo `(ip, pin)` + ngưỡng IP cao thân thiện phòng máy `RATE_LIMIT_PER_MIN` mặc định `600`).
    - 40 học sinh hợp lệ cùng 1 IP đăng nhập + vào phòng + nộp cùng lúc **không ai bị 429**; kẻ brute-force 1 tài khoản hoặc dò PIN sai liên tục bị chặn `429` kèm `Retry-After` và `request_id`.

### Kịch bản C — Tài khoản bị lộ JWT token hoặc lộ log/dữ liệu xóa
- **Tác nhân:** Máy tính phòng lab dùng chung còn lưu token, hoặc log máy chủ vô tình ghi mật khẩu/PIN/Authorization header, hoặc tài khoản đã xóa còn sót file bài làm.
- **Hiện trạng & hướng xử lý:**
  - JWT TTL = 8 giờ (`auth.py:50`), thuật toán cố định `HS256` (`auth.py:58`), không hardcoded secret (`auth.py:22-30`).
  - **Lỗi thật phát hiện:** `community_routes.py:459-460` gọi `get_storage()` thiếu `LMS_DATA`, khiến `DELETE /api/account/me` không xóa được file trên storage khi cấu hình `LMS_DATA` tùy biến (`test_prelaunch_qa.py:149` fail).
  - **Vá trong Prompt 5:** Sửa `community_routes.py:459-460`; bổ sung structured logging sanitizer chặn tuyệt đối `password`, `token`, `authorization`, `pin`, `secret`, `code` khỏi log; thêm `request_id` vào mọi JSON lỗi (chỉ THÊM field, giữ nguyên `detail`).

---

## 2. Rà soát từng nhóm Route (`file:dòng`)

| Hạng mục kiểm tra | Kết quả rà soát | Bằng chứng (`file:dòng`) |
|---|---|---|
| **Xác thực & Hạn JWT** | HS256 cố định, TTL 8h, mật khẩu PBKDF2-SHA256 200,000 vòng (`hmac.compare_digest`). Thiếu cơ chế revoke/refresh. | `Tools/LmsServer/auth.py:33-66` |
| **Phân quyền đối tượng (IDOR)** | `attempts_routes.py`, `session_package_routes.py`, `ops_routes.py`, `lms_routers/classes.py` đều kiểm `user_id` hoặc `teacher_id`/`role == admin`. | `attempts_routes.py:313,342,428`, `ops_routes.py:88-95`, `lms_routers/common.py` (`_require_class_access`) |
| **Validate input** | Pydantic `BaseModel` với `Field(ge=..., le=...)` cho phần lớn POST/PUT; `score1000` kẹp `[0, 1000]`. | `attempts_routes.py:163-208`, `session_package_routes.py:409-415` |
| **Upload file** | `server.py` / `live_routes.py` kiểm đuôi `.xlsx`/`.zip`; nên duy trì giới hạn dung lượng trên Render Free. | `live_routes.py:427` |
| **CORS** | Whitelist từ env `CORS_ORIGINS` + regex tùy chọn `CORS_ORIGIN_REGEX`, không wildcard `*` khi `allow_credentials=True`. | `Tools/LmsServer/server.py:74-88` |
| **SQL ghép chuỗi** | Đã quét toàn bộ `execute(f...)` / `fetchone(f...)` / `fetchall(f...)`: 100% chỉ nội suy tên bảng từ whitelist cố định trong code hoặc placeholder `?,?,?` cho `IN (...)` — **0 lỗi SQL Injection**. | `community_routes.py:494`, `ops_routes.py:45`, `teacher_analytics_routes.py:96,352,439`, `lms_routers/assignments.py:153` |
| **Tin điểm số từ client** | **CÓ RỦI RO:** `/api/attempts/.../submit` và `/api/sessions/{id}/sync-result` hiện tin `earnedPoints`/`score1000` client gửi. Không thay đổi breaking ở bước này để giữ Desktop v2.0.x hoạt động; ghi nhận ưu tiên chuyển sang server re-grade kèm cờ xác thực. | `attempts_routes.py:336-360`, `session_package_routes.py:417-469` |
| **Idempotency & Transaction** | `sync-result` check `status == 'submitted'` không atomic (TOCTOU); `/api/attempts/start` và `/finish` chưa đọc header `Idempotency-Key`. **Vá trong Prompt 5.** | `session_package_routes.py:429-457`, `attempts_routes.py:227-263,422-488` |
| **Xóa dữ liệu người dùng (GDPR/Privacy)** | **LỖI THẬT:** `community_routes.py:459-460` không truyền `LMS_DATA` cho `get_storage()`. **Vá trong Prompt 5.** | `community_routes.py:459-476`, `test_prelaunch_qa.py:149` |
