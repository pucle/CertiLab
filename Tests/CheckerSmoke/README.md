# Bộ kiểm thử nhanh cho các checker (`Tests/CheckerSmoke`)

Mục đích: kiểm tra các checker OOXML của **CertiLab** (`Core/Grader.cs`, `Core/Adv*.cs`, `Core/XlsxBook.cs`) trên một file Excel thật có đủ tính năng (table, chart, conditional formatting, data validation, page setup, hyperlink, note, sparkline, PivotTable, kết nối dữ liệu, macro VBA...).

```powershell
pip install openpyxl
python make_fixture.py         # tạo test.xlsx + out.csv
python make_macro_fixture.py   # (tùy chọn) macro.xlsm: VBA thật + nút gán macro + text box
dotnet run                     # chấm các check trong checks_xml.json, checks_cells.json và checks_macro.json
```

- Mỗi check có thể đánh dấu `"hint": "FAIL"` để khẳng định check này **phải sai** (kiểm tra cả chiều âm).
- Khi thêm checker mới: thêm tính năng tương ứng vào `make_fixture.py` và 1–2 check vào `checks_*.json`.
- Xem thêm các phép chấm hiện hành trong [`../../Core/CheckSpecs.cs`](../../Core/CheckSpecs.cs) (catalog hợp nhất 86 phép chấm).
