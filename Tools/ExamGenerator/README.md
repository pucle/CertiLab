# Bộ sinh đề CertiLab (`Tools/ExamGenerator`)

Mô tả đề bằng Python: dữ liệu, đề bài (EN + VI), phép chấm điểm **và đáp án của từng task**. Nhờ có đáp án, mỗi đề tự kiểm định được: file mẫu (chưa làm) **không được đạt**, file đáp án (đã làm đúng) **phải đạt trọn điểm**.

Hiện thư mục `AddIn/Exams/` có **36 tệp đề JSON** (gồm **31 đề buổi 1–7** do bộ sinh đề này tạo ra cùng **5 đề cơ bản / thi thử** bổ sung: `buoi3.json`, `excel-basics-01.json`, `mock-exam-01.json`, `mock-exam-02-mo210.json`, `mock-exam-03-mo211.json`).

## Sinh lại bộ đề buổi 1–7

```powershell
python build_exams.py          # ghi AddIn/Exams/*.json và AddIn/Exams/answers/*.answer.json
```

## Kiểm định ngay trong Excel (khuyên dùng)

Exam Builder > **Kiểm định TẤT CẢ đề (đáp án JSON)…**: dựng file mẫu và đáp án bằng bộ dựng của ứng dụng, Excel tính công thức, chấm bằng bộ chấm thật rồi báo task nào sai.

## Kiểm định ngoài Excel (tùy chọn)

- Qua CLI chính thức (`mospractice-cli`):
  ```powershell
  dotnet mospractice-cli.dll validate --exam ../../AddIn/Exams --check-zero
  ```
- Qua script kiểm định của generator (`run_all.py` + `verify.py`): cần `openpyxl`, `lxml`, LibreOffice và `.NET 8 SDK` để dựng workbook, tính công thức và chấm bằng lõi `Core/`.

## Quy tắc khi viết thêm đề (để chấm không sai oan)

- Chấm theo **trạng thái cuối**: tránh viết hai task có check mâu thuẫn trên cùng ô (vd task 1 tính tổng ở `E4` rồi task 2 sắp xếp lại bảng). Mỗi việc làm đổi vị trí dữ liệu (sort, xóa trùng, chèn) nên đặt trên **một worksheet riêng**.
- Mỗi biểu đồ nên ở một worksheet riêng (check chart dùng số thứ tự chart trên sheet).
- Định dạng số dùng **loại** (`@currency:2`, `@percent:0`, `@date`, ...) thay vì mã chữ; màu dùng Standard Colors.
- Không đổi tên worksheet đang được các check khác dùng.
