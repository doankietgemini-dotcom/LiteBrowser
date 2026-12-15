# ⚡ LiteBrowser — Trình duyệt cá nhân siêu nhẹ (Portable 100% ổ D)

## 1. Cách chạy ngay
Mở trực tiếp file:
- `D:\03_Du-An\LiteBrowser\App\LiteBrowser.exe`

*(Bạn có thể chuột phải vào `LiteBrowser.exe` → **Pin to taskbar** hoặc **Send to → Desktop (create shortcut)** để bật nhanh hàng ngày).*

---

## 2. Cấu trúc Portable trên ổ D (0 MB rác sang ổ C)
- `App\LiteBrowser.exe`: File chạy chính thức bản Release đơn gọn nhẹ.
- `Data\WebView2Profile\`: Cookies, tài khoản đăng nhập, cache duyệt web.
- `Data\Downloads\`: Nơi lưu file tải về, video MP4/MP3, ảnh chụp màn hình, PDF, mã QR.
- `Data\Tools\`: Nơi chứa `yt-dlp.exe`, `ffmpeg.exe` và `Readability.js` (chỉ chạy đúng lúc cần, bình thường tốn **0 MB RAM**).
- `Data\adblock.txt`: Danh sách domain chặn quảng cáo/tracker (có thể tự sửa bằng Notepad hoặc bấm nút **Cập nhật HaGeZi Light** trong Cài đặt).
- `Data\notes.md`: Nội dung Ghi chú nhanh (Scratchpad).
- `Data\settings.json`, `session.json`, `bookmarks.json`, `history.json`, `userscripts.json`.

---

## 3. Bảng Phím Tắt Nhanh
| Phím tắt | Chức năng |
| :--- | :--- |
| `Ctrl + K` | **Command Palette**: Tìm nhanh mọi tab, dấu trang, gõ URL hoặc chạy lệnh |
| `Ctrl + T` | Mở Tab mới |
| `Ctrl + Shift + N` | Mở **Tab Ẩn danh** ngay trong cùng cửa sổ |
| `Ctrl + W` / `Chuột giữa` | Đóng tab |
| `Ctrl + Shift + T` | Mở lại tab vừa đóng |
| `Ctrl + Tab` / `Ctrl + Shift + Tab` | Chuyển qua lại giữa các tab |
| `Ctrl + 1..9` | Nhảy nhanh tới tab 1..9 |
| `Ctrl + B` | Thu gọn / Mở rộng thanh **Tab dọc** |
| `Ctrl + L` hoặc `Alt + D` | Nhảy vào thanh URL / Tìm kiếm (`Alt + Enter` để mở sang tab mới) |
| `Shift + Click vào link` | **Peek Preview**: Xem nhanh trang web trong cửa sổ nổi (`Esc` để đóng & xả RAM) |
| `Ctrl + D` | Lưu / Bỏ Dấu trang (Bookmark) |
| `Ctrl + Shift + C` | Copy **URL sạch** (tự động cắt bỏ `fbclid`, `utm_*`, `si`, `gclid`...) |
| `Ctrl + Shift + S` | Chụp nhanh vùng web đang xem → Copy thẳng vào Clipboard & lưu PNG |
| `Ctrl + Shift + M` | Mở / Ẩn **Ghi chú nhanh (Scratchpad)** |
| `Ctrl + J` | Mở / Ẩn **Quản lý Tải xuống** |
| `Ctrl + Shift + L` | **Khóa màn hình trình duyệt** bằng mã PIN (tự che web & tắt âm thanh) |
| `Alt + Shift + X` *(Toàn cục)* | **Boss Key**: Ẩn tức thì trình duyệt xuống khay hệ thống & tắt tiếng từ bất cứ đâu |
| `F11` / `F12` | Toàn màn hình / Mở DevTools |

---

## 4. Mẹo sử dụng tối ưu RAM
- **Click nút `❄ Ngủ nền`** ở đáy thanh tab dọc: Đóng băng nhẹ (`TrySuspend`) mọi tab nền — giữ nguyên vị trí cuộn trang mà gần như không tốn CPU.
- **Giữ `Shift` + Click nút `❄ Ngủ nền`** (hoặc chuột phải vào tab → `🧹 Xả sạch 100% RAM`): Giải phóng hoàn toàn WebView2 của tab nền về **0 MB RAM**, khi bấm lại tab sẽ tải lại.
- **Tải Video lần đầu:** Bấm nút **`🎬 Video`** trên thanh công cụ → bấm **`⬇ Cài tự động`** 1 lần duy nhất để trình duyệt tự tải `yt-dlp.exe` + `ffmpeg.exe` chính chủ vào `Data\Tools\`.
