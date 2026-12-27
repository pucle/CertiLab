# CertiLab — Hướng dẫn Backup & Khôi phục Neon PostgreSQL + Backblaze B2

## 1. Chiến lược sao lưu định kỳ (không downtime)

### 1.1. Neon PostgreSQL
1. **Point-in-Time Restore (PITR) của Neon:** Neon lưu lịch sử nhánh (branch history) tối thiểu 24h (gói Free) — có thể tạo nhánh khôi phục tại mốc thời gian bất kỳ trước sự cố mà không ghi đè nhánh `main`.
2. **Logical Dump định kỳ (`pg_dump` → Backblaze B2):**
   - Dùng script có sẵn [Tools/LmsServer/scripts/backup_neon_to_b2.py](../Tools/LmsServer/scripts/backup_neon_to_b2.py) hoặc chạy trực tiếp:
   ```bash
   # Dùng UNPOOLED connection string của Neon để chạy pg_dump sạch
   pg_dump "$NEON_DIRECT_URL" --format=custom --no-owner --no-acl -f certilab_$(date +%Y%m%d_%H%M).dump
   ```
   - Nén và đẩy vào bucket B2 private dưới prefix `backups/neon/YYYY-MM/`.

### 1.2. Backblaze B2
- Bật **Bucket Versioning** (hoặc giữ tối thiểu 30 ngày cho object xóa nhầm) đối với prefix `excel/submissions/`, `word/submissions/`, `powerpoint/submissions/`, `*/archives/`.
- Chỉ áp dụng Lifecycle Rule tự xóa cho prefix tạm (`*/exports/`, `*/tmp/`).

---

## 2. Quy trình khôi phục khi gặp sự cố

### 2.1. Khôi phục Neon PostgreSQL từ file `.dump`
```bash
# Bước 1: Tạo nhánh mới hoặc DB trống để kiểm chứng trước (KHÔNG ghi đè production ngay)
pg_restore --clean --if-exists --no-owner --no-acl --dbname="$RESTORE_DATABASE_URL" certilab_YYYYMMDD_HHMM.dump

# Bước 2: Kiểm tra migration & số dòng bảng chính
cd Tools/LmsServer
DATABASE_URL="$RESTORE_DATABASE_URL" python migrate.py status
```

### 2.2. Khôi phục bản cục bộ (SQLite + LocalStorage) — Drill kiểm thử tự động
- Được kiểm thử tự động trong `Tools/LmsServer/tests/test_security_p5.py::test_local_backup_and_restore_drill`:
  1. Tạo bản sao nhất quán của `lms.db` bằng `sqlite3.Connection.backup(...)` (an toàn ngay cả khi WAL đang mở) + nén thư mục `storage/` thành `.tar.gz` kèm SHA-256 manifest.
  2. Mô phỏng mất hoàn toàn thư mục dữ liệu (`lms.db` + `storage/`).
  3. Phục hồi từ bản backup, kiểm tra SHA-256 từng file và đối chiếu toàn bộ bản ghi `users`, `attempts`, `task_results` khớp 100%.

### 2.3. Lùi migration an toàn khi deploy lỗi
```bash
cd Tools/LmsServer
python migrate.py status
python migrate.py downgrade --steps 1
```
Mọi migration (`001`..`014`) đều có cặp `.up.sql` và `.down.sql` đối xứng.
