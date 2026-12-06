# ESP32-2432S028R (CYD 2.8") — Stream Deck & PC Hardware Monitor

> 🌐 **Language / Ngôn ngữ:** [English](#english) | [Tiếng Việt](#tiếng-việt)

---

## 📸 Hardware & 3D-Printed Case Demo / Ảnh Demo Thực Tế

| Front View (CYD 2.8" Mounted) | 42° Side Profile |
| :---: | :---: |
| ![Front View](assets/demo-front.jpg) | ![Side Profile](assets/demo-side.jpg) |

| Dual-Side Port Access (USB-C / Micro-USB / JST) | Bottom Ballast & Anti-Slip Pads |
| :---: | :---: |
| ![Port Access](assets/demo-ports.jpg) | ![Bottom View](assets/demo-bottom.jpg) |

---

<a name="english"></a>
## 🇬🇧 English

A zero-dependency Windows **Stream Deck** + **AIDA64-style PC Hardware Monitor** + **3D-Printable 180°-Reversible Desk Case** built for the **ESP32-2432S028R** (*Cheap Yellow Display*, 2.8" `320×240` ILI9341 + XPT2046 resistive touch).

### ✨ Features

- **Stream Deck Mode**
  - **Customizable Grid**: `1×4`, `2×3`, `2×4`, `3×4`, `3×5`, `4×4`, up to `4×5` (`20` buttons).
  - **Real Windows App Icons**: Automatically extracts `32×32` icons from `.exe` / `.lnk` shortcuts (or custom `.png` / `.ico`) and uploads over USB Serial (`ARGB4444` + NVS Flash persistence).
  - **Smart Window Focus**: Focuses already-running windows instead of spawning duplicate instances.
  - **180° Screen Flip (`Xoay 180°`)**: Flips both TFT display and resistive touch coordinates (`+2 % 4`) and saves to NVS.
  - **Zero-Freeze Async Serial Sync**: Background `ThreadPool` sync with real-time `ACK` handling (`< 1s` sync, no buffered key spam).
- **PC Monitor Mode (4 Built-in UI Styles)**
  1. **AIDA64 Rings & Graphs** — Pure black `#000000` dashboard with circular arc gauges (`CPU`, `RAM`, `Storage`), live sparkline graphs (`LOAD - %`, `GPU TEMP`), GPU usage bar, Clock, and Net rate.
  2. **Cyberpunk Neon HUD** — Cyan/Purple/Pink neon rings with HUD frame and Disk/Net bar.
  3. **Big Desk Clock** — Large centered digital clock + date with 4 color-coded stat pills (`CPU`, `RAM`, `GPU`, `NET`).
  4. **Minimal Cards** — Dark-slate rounded cards with progress bars.
- **3D-Printable Reversible Desk Case (`Case/cyd_desk_case.scad`)**
  - **Screwless Slide-In U-Dovetail**: Zero screws, zero fragile snap-tabs, `0%` support FDM printing.
  - **180° Reversible**: Symmetrical `faceplate` and dual-sided USB-C / Micro-USB / microSD cutouts work in either orientation.
  - **Resistive-Touch Ready**: `42°` ergonomic tilt, extended rear heel, `5.5 mm` bottom ballast pocket, and `4× Ø14 mm` anti-slip silicone pad recesses.

### 🔌 Pinout (`ESP32-2432S028R`)

| Peripheral | Pins |
| :--- | :--- |
| **TFT (ILI9341_2)** | `CS 15`, `MOSI 13`, `SCLK 14`, `MISO 12`, `DC 2`, `RST -1`, `BL 21` |
| **Touch (XPT2046, VSPI)** | `CS 33`, `IRQ 36`, `MOSI 32`, `MISO 39`, `CLK 25` |

### 🚀 Quick Start

1. **Flash ESP32 Firmware (`deck/deck.ino`)** — Requires `TFT_eSPI` & `XPT2046_Touchscreen`:
   ```powershell
   arduino-cli compile --fqbn esp32:esp32:esp32 --upload -p COM5 ./deck
   ```
2. **Build & Run Windows Host (`deck.cs`)** — Zero external NuGet packages:
   ```powershell
   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /optimize+ /out:deck.exe deck.cs
   .\deck.exe
   ```
3. **Print the 3D Case (`Case/cyd_desk_case.scad`)** in **OpenSCAD**:
   - Export `part_to_render = "dock_body"` (print upright, `0%` supports).
   - Export `part_to_render = "faceplate"` (print **face-down** on textured PEI, `0%` supports).

---

<a name="tiếng-việt"></a>
## 🇻🇳 Tiếng Việt

Bộ giải pháp **Stream Deck** + **PC Hardware Monitor (kiểu AIDA64)** + **Case để bàn in 3D đảo chiều 180°** chạy hoàn toàn độc lập cho **ESP32-2432S028R** (*CYD 2.8"* `320×240` ILI9341 + cảm ứng điện trở XPT2046), không cần cài thêm thư viện ngoài trên Windows.

### ✨ Tính năng nổi bật

- **Chế độ Stream Deck**
  - **Tùy biến lưới nút**: `1×4`, `2×3`, `2×4`, `3×4`, `3×5`, `4×4`, tối đa `4×5` (`20` nút).
  - **Tự trích xuất Icon ứng dụng Windows**: Lấy icon `32×32` trực tiếp từ file `.exe` / `.lnk` (hoặc ảnh `.png` / `.ico` tự chọn), nén `ARGB4444` và lưu vào Flash NVS của ESP32.
  - **Gọi cửa sổ đang mở**: Nếu ứng dụng đã chạy sẵn, bấm nút sẽ đưa cửa sổ đó lên trước thay vì mở thêm bản mới.
  - **Xoay màn hình 180°**: Đảo chiều cả hiển thị và cảm ứng trực tiếp từ app Windows (`Xoay 180°`), lưu vào NVS.
  - **Đồng bộ bất đồng bộ không đơ**: Chạy sync trên luồng nền (`ThreadPool`) giúp đồng bộ dưới `1 giây`, bấm nút nhận tức thì không bị dồn lệnh.
- **Chế độ PC Monitor (4 giao diện có sẵn)**
  *(Đổi nhanh trong `⚙ Mon` trên Windows hoặc chạm vào tiêu đề góc trên-trái màn hình ESP32)*
  1. **AIDA64 (Vòng tròn & Đồ thị)**: Nền đen tuyền `#000000`, đồng hồ kim vòng cung **CPU / Storage**, vòng tròn **RAM**, **Đồng hồ số** và **2 đồ thị đường chạy real-time** (`CPU LOAD %` & `GPU TEMP °C`).
  2. **Cyberpunk Neon HUD**: 3 vòng tròn neon Cyan / Tím / Hồng kèm thanh Disk & Net.
  3. **Đồng hồ lớn + Thông số**: Đồng hồ số cỡ đại giữa màn hình + 4 thẻ nhỏ CPU / RAM / GPU / NET.
  4. **Thẻ tối giản (Minimal)**: Các thẻ bo tròn tối giản kèm thanh mức đổi màu.
- **Case để bàn in 3D đảo chiều 180° (`Case/cyd_desk_case.scad`)**
  - **Không ốc vít, không support**: Khóa trượt rãnh chữ U vát 45° chắc chắn.
  - **Đảo chiều 2 bên**: Mặt nạ `faceplate` đối xứng và khoét sẵn lỗ USB-C / Micro-USB / thẻ SD ở **cả 2 hông**, xoay bo sang trái hay phải đều vừa khít.
  - **Chống trượt khi ấn cảm ứng điện trở**: Góc nghiêng `42°`, gót đế dài chống lật, khoang nhồi tạ đáy `5.5 mm` và `4×` hốc dán đệm silicon `Ø14 mm`.

### 🚀 Hướng dẫn cài đặt nhanh

1. **Nạp Firmware ESP32 (`deck/deck.ino`)** — Cần thư viện `TFT_eSPI` và `XPT2046_Touchscreen`:
   ```powershell
   arduino-cli compile --fqbn esp32:esp32:esp32 --upload -p COM5 ./deck
   ```
2. **Biên dịch & chạy App Windows (`deck.cs`)**:
   ```powershell
   C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe /nologo /target:winexe /optimize+ /out:deck.exe deck.cs
   .\deck.exe
   ```
3. **In 3D phần vỏ (`Case/cyd_desk_case.scad`)** bằng **OpenSCAD**:
   - Đổi `part_to_render = "dock_body"` → Render (**F6**) → Export STL (in đứng, `0%` support).
   - Đổi `part_to_render = "faceplate"` → Render (**F6**) → Export STL (in **úp mặt xuống bàn PEI**, `0%` support).
