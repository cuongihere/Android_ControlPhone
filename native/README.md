# ControlPhone 2 (native)

ControlPhone viết lại thành ứng dụng Windows chạy trực tiếp (C# / WPF), không cần web server hay trình duyệt. Có đầy đủ chức năng của bản web 1.x.

- Kết nối adb trực tiếp qua socket (127.0.0.1:5037), không sinh tiến trình adb.exe cho từng lệnh.
- Mỗi máy một phiên scrcpy-server 5.0; video H.264 được đọc và giải mã trên luồng riêng của máy đó.
- Giải mã bằng FFmpeg native (`avcodec`/`avutil` đi kèm scrcpy), đổi YUV → BGRA bằng bảng tra, vẽ bằng WPF (Direct3D). Ô ngoài vùng nhìn thấy không giải mã.
- Dùng chung `data/config.json` (tên, số thứ tự, nhóm, cài đặt) và bản dịch `public/js/lang/*.js` với bản web.

## Cấu trúc

| Thư mục | Nội dung |
|---|---|
| `ControlPhone/Adb` | client adb (track-devices, shell, exec, cấy khoá, tắt adb khi thoát) |
| `ControlPhone/Scrcpy` | phiên scrcpy (video / chỉ điều khiển), lệnh điều khiển |
| `ControlPhone/Video` | FFmpeg P/Invoke, bộ giải mã H.264, bộ đệm khung hình kép |
| `ControlPhone/Core` | quản lý thiết bị, thao tác hàng loạt, lưu trữ, đa ngôn ngữ |
| `ControlPhone/UI`, `MainWindow.*.cs` | giao diện: lưới, chọn/đồng bộ, phóng to, menu, hộp thoại, tiến trình |
| `keyboard` | ControlPhone Keyboard — bàn phím Android không giao diện cho chế độ "chỉ nhập từ PC" (build: `keyboard/build.ps1`; khoá ký ở `%USERPROFILE%\.controlphone\keyboard.jks`, không đưa lên git) |
| `CoreTest` | kiểm thử lõi trên điện thoại thật (chỉ lệnh chỉ đọc), luôn dùng **bản sao** của `data/` trong thư mục tạm: `dotnet run -c Release [-- kbd \| store \| xaml backup \| grid \| keepalive <serial>]` (grid: sắp xếp lưới chỉ dời ô đổi chỗ, WPF giữ nguyên ô) (keepalive: 1 phiên trên 1 máy, kiểm tra đường USB luôn có lưu lượng khi màn hình đứng yên) |

Tự kiểm tra giao diện (không cần thao tác): đặt `CP_SELFTEST=<thư mục>` rồi chạy app — app tự mở từng hộp thoại / màn hình, chụp ảnh vào thư mục đó và thoát.

## Build

```bash
dotnet build native/ControlPhone.Native.sln -c Release
```

Cần thư mục `vendor/scrcpy-win64-v5.0` (chạy `npm run setup` ở thư mục gốc) để có FFmpeg, scrcpy-server và adb.

Đóng gói bản chạy độc lập:

```bash
dotnet publish native/ControlPhone/ControlPhone.csproj -c Release -r win-x64 --self-contained true -o dist/ControlPhone-v2-win64
```


## UHID — chuột và bàn phím vật lý (2.2.6)

Dành cho Xiaomi/Redmi/POCO hoặc máy chặn điều khiển SDK khi chỉ bật USB debugging thông thường.
- Chọn một hoặc nhiều máy, bấm **HID/SDK** trên thanh thao tác (hoặc menu chuột phải / màn hình lớn), chọn **UHID**. Lưu riêng theo từng máy trong data/config.json.
- Click màn hình một máy UHID để giữ chuột PC; cú click đầu chỉ bắt đầu điều khiển. Con trỏ thật xuất hiện trên điện thoại. Chuột trái/phải/giữa, cuộn, kéo, phím vật lý, Ctrl+C/V được gửi trên socket điều khiển scrcpy đang có. **Esc** trả chuột về Windows, **F3** thoát và đổi đồng bộ.
- Nhóm phải cùng chế độ SDK hoặc UHID. Không đồng bộ chuột tương đối với cảm ứng tuyệt đối trong một nhóm; chọn cùng chế độ hoặc tắt sync.
- Không cần khởi chạy scrcpy.exe riêng. UHID qua ADB USB hoặc Wi-Fi, không dùng AOA. Tuỳ kernel/ROM Android có hỗ trợ /dev/uhid hay không; không đảm bảo mọi Xiaomi. Nếu thất bại xem data/logs/uhid.log, chuyển lại SDK nếu cần.
- Chọn layout bàn phím vật lý trong Android cho đúng với PC. Trong UHID, ưu tiên thao tác trực tiếp và Ctrl+V khi đang giữ chuột; các nút SDK (Home/Back/Power, gửi văn bản ngoài capture...) không được thay thế hoàn toàn bằng HID.
- Mỗi capture tạo và huỷ hai thiết bị HID trên chính control socket; khi mất focus, mất phiên, đổi chế độ hoặc thoát app, gửi trạng thái nhả phím/chuột rồi huỷ. Nếu hai con trỏ Android bắt đầu ở vị trí khác nhau hoặc có gia tốc khác nhau, thao tác tương đối có thể lệch — căn chỉnh trước khi đồng bộ.
- Kiểm thử gói tin không cần điện thoại: sau khi chuẩn bị vendor/scrcpy, chạy từ thư mục gốc: dotnet run --project native/CoreTest/CoreTest.csproj -c Release -- hidunit.


## Tắt panel nhưng giữ Android thức (2.2.7)

- Khi bật tùy chọn tự tắt màn hình thật hoặc bấm nút tắt panel, ControlPhone sao lưu và kiểm tra hai thiết lập nguồn của Android trước: stay_on_while_plugged_in (AC/USB/Wireless) và screen_off_timeout (thời gian chờ dài trong phiên, cả USB lẫn Wi-Fi). Chỉ sau khi đọc lại thành công và Android báo Awake mới gửi SET_DISPLAY_POWER(false) trên scrcpy.
- Không gửi POWER/SLEEP để tắt panel. Không đổi PIN, mật khẩu, khóa màn hình hay chính sách quản trị thiết bị. Nếu Android đã khóa, cần mở khóa hợp lệ trước.
- Nếu ROM không áp dụng thiết lập, báo ngủ/khóa sau khi tắt panel hoặc không duy trì Awake, app yêu cầu bật lại panel và tạm ngừng tự blank máy đó; người dùng có thể thử lại bằng nút tắt panel. Có kiểm tra ngay sau lệnh và trong chu kỳ đọc thông tin máy (20 giây).
- Lưu bản sao tại data/screen-guard/ theo từng điện thoại (không đưa lên Git). Khôi phục các thiết lập còn thuộc quyền phiên khi bật lại panel/thoát app; máy đã mất ADB thì giữ bản sao để khôi phục khi kết nối lại và không yêu cầu blank. Nếu tiếp tục blank, dùng lại bản sao ban đầu, không ghi đè. Không thay đổi cài đặt khác.
- Kiểm tra ở hộp Thông tin: trạng thái màn hình vật lý, Awake/Sleep và giữ máy thức. Nhật ký lỗi: data/logs/screen-guard.log.
- Kiểm thử parser/policy không cần thiết bị: dotnet run --project native/CoreTest/CoreTest.csproj -c Release -- screenunit.
- Tùy MIUI/HyperOS hoặc chính sách nguồn, không thể đảm bảo ROM luôn cho tắt riêng panel; ưu tiên giữ kết nối và hiển thị cảnh báo hơn là cố tắt/khóa.


## Launcher Windows portable (cập nhật không khóa file)

Chạy CHAY_APP_PORTABLE.bat ở thư mục gốc. App không đổi tên hoặc xóa thư mục build cũ, vì ADB server có thể còn chạy từ đó sau khi đóng giao diện. Khi mã nguồn đổi, publish thẳng vào thư mục riêng dist/builds/build-<fingerprint>-<id>; chỉ mở khi manifest đủ file. Lần chạy sau dùng lại bản đúng fingerprint, không build lại nếu đủ tài nguyên.

Dữ liệu được giữ ở một thư mục cố định (CP_DATA_DIR), ưu tiên data/config.json của bản cũ trong dist/ControlPhone nếu đó là dữ liệu đang dùng, nếu không dùng data/ ở thư mục gốc. Lựa chọn lưu ở dist/.portable-data-location. Không di chuyển, ghi đè hoặc xóa thư mục dữ liệu cũ. Các bản build trước được giữ lại để không làm gián đoạn ADB; chỉ dọn thủ công khi chắc chắn không còn tiến trình dùng chúng và không chứa dữ liệu đang dùng.
