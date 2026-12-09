# Dữ liệu quay demo TrustSim

## Chạy bằng Docker

Từ thư mục TrustSimBackend, chạy:

    docker compose up -d --build
    docker compose logs -f backend

Compose chính dùng PostgreSQL trustsim_demo_recording, Redis DB 2, MinIO trustsim-demo-files và API cổng 5130. Lần đầu seeder tạo dữ liệu, khóa tiền và ký hợp đồng mẫu nên cần vài phút. Khi thấy “TrustSim demo dataset ready.”, API sẽ tiếp tục khởi động. Những lần khởi động sau giữ nguyên các mốc đã thao tác.

Web dùng NEXT_PUBLIC_API_URL=http://localhost:5130/api. Điện thoại dùng URL ngrok chuyển tiếp về cổng 5130 hoặc địa chỉ LAN phù hợp. Hồ sơ ảnh dùng địa chỉ Minio__PublicUrl, cấu hình theo đường truy cập từ thiết bị nếu mở trên mobile.

DB cũ trustsim_db vẫn có trong PostgreSQL. Để xem bộ mới ở pgAdmin, chọn database trustsim_demo_recording.

## Cập nhật cấu trúc DB

    dotnet ef migrations add TenThayDoi --project TrustSimBackend.Infrastructure --startup-project TrustSimBackend.API
    ./scripts/update-local-db.ps1
    docker compose up -d --build backend

Script update mặc định dùng trustsim_demo_recording tại localhost:5433. Muốn cập nhật DB cũ, truyền -Database trustsim_db. Giữ migration Initial và tạo migration bổ sung cho các lần thay đổi sau.

## Danh sách tài khoản quay

Mật khẩu tất cả tài khoản demo là `Password123@`. Mã PIN của tài khoản ký số là `123456`. Tài khoản dùng tên đăng nhập ở bảng, hoặc thêm `@trustsim.demo` để đăng nhập bằng email. Với chữ ký vẽ tay mẫu, vẽ một nét **vòm hướng lên rồi xuống** từ trái sang phải.

| Tài khoản | Dùng cho |
|---|---|
| `demo_seller` | A, tạo P01 bằng SIM còn trống, ký và duyệt chuyển quyền cho á quân. |
| `demo_buyer` | B, có 700.000 trước khi bấm đặt cọc ở phiên mới. |
| `demo_buyer_ready` | Bản P01 đã có người đặt cọc. |
| `demo_buyer_payment` | Bản P01 thắng 2.000.000, có 500.000 khả dụng và 200.000 cọc, thiếu 1.300.000. |
| `demo_bidder`, `demo_bid_limit` | Hai người tham gia P02. Tài khoản giới hạn có 100.000 khả dụng và 200.000 cọc. |
| `demo_bidder_retry`, `demo_bid_limit_retry` | Bản P02 đã có giá 2.600.000 để thử 3.100.000 và 3.000.000 ngay. |
| `demo_winner`, `demo_runnerup` | P03, người thắng ban đầu 3.000.000 và á quân 2.600.000. |
| `demo_runner_seller`, `demo_runner_offer` | Các bản P03 chờ người bán quyết định và chờ á quân phản hồi. |
| `demo_expiry`, `demo_expired` | P04 trước và sau khi xử lý quá hạn. |
| `demo_dutch`, `demo_dutch_ready` | Hà Lan đang diễn ra và bản sắp mở đã có cọc. |
| `demo_staff` | Nhân viên duyệt bằng chứng và tiếp nhận khiếu nại. |
| `demo_admin` | Quản trị hệ thống demo. |

## Tìm nhanh phiên và hợp đồng

| Mã phiên | Tài khoản người mua | Trạng thái chuẩn bị |
|---|---|---|
| DEMO-P01-READY | demo_buyer_ready | Phiên Anh sắp mở, đã có hai người đặt cọc. Với cảnh tạo và đặt cọc thật, dùng A và B tạo phiên mới từ kho SIM. |
| DEMO-P01-PAY | demo_buyer_payment | Đã chốt, ví thiếu tiền ký quỹ. |
| DEMO-P01-SIGN | demo_stage_01 | Đủ ký quỹ, chờ hai bên ký. |
| DEMO-P01-PARTIAL | demo_stage_02 | Người mua đã ký, chờ người bán ký trong thời gian bản PDF gốc còn lưu 24 giờ. |
| DEMO-P01-TRANSFER | demo_stage_03 | Ký đủ, chờ người bán gửi bằng chứng. |
| DEMO-P01-SELLER-PROOF | demo_stage_04 | Chờ nhân viên duyệt bằng chứng người bán. |
| DEMO-P01-BUYER-PROOF | demo_stage_05 | Chờ nhân viên duyệt bằng chứng người mua. |
| DEMO-P01-DONE | demo_stage_06 | Giao dịch hoàn tất, đã giải ngân. |
| DEMO-P02 / DEMO-P02-RETRY | demo_bid_limit / demo_bid_limit_retry | Kiểm tra bảo đảm 10% ở giá 1.900.000 hoặc 2.600.000. |
| DEMO-P03 / DEMO-P03-SELLER / DEMO-P03-RUNNER | demo_winner / demo_runner_seller / demo_runner_offer | Người thắng chưa thanh toán, chờ người bán đồng ý, chờ á quân nhận đề nghị. |
| DEMO-P04 / DEMO-P04-EXPIRED | demo_expiry / demo_expired | Trước và sau quá hạn ký quỹ. |
| DEMO-P05 / DEMO-P05-HOLD | demo_stage_07 / demo_stage_08 | Giao dịch có thể gửi khiếu nại và hồ sơ tranh chấp đã giữ ký quỹ. |
| DEMO-P06 / DEMO-P06-READY | demo_dutch / demo_dutch_ready | Kiểu Hà Lan đang chạy và sắp mở. |

Mã giao dịch có hợp đồng là `TRD-` ghép trước mã phiên, ví dụ `TRD-DEMO-P01-SIGN`. Mỗi mốc dự phòng có SIM và giao dịch riêng. Khi dùng để dựng nối cảnh, chú thích trên video nếu đổi mã phiên hoặc mã giao dịch.


## ID để mở trực tiếp

Dùng ID phiên ở đường dẫn `/auctions/{id}` và ID giao dịch ở `/trades/{id}`.

| Mã phiên | ID phiên | ID giao dịch |
|---|---|---|
| DEMO-P01-BUYER-PROOF | `1b412e60-578a-484d-ff4b-e194a9963099` | `bb4e3467-6048-b41a-cfe0-5c09d883f0b5` |
| DEMO-P01-DONE | `67165d9f-4666-8367-5899-7e25c1d4b278` | `8f7c3ac1-0398-d033-8b0e-f28689797aeb` |
| DEMO-P01-PARTIAL | `3243e068-4d64-5a1f-9282-47ad0f24e31b` | `dddfb583-d47f-fac3-c4ca-2760ccd56288` |
| DEMO-P01-PAY | `36237404-aaf6-7bdc-b7c9-7cd0c4e17dac` | — |
| DEMO-P01-READY | `2da2929a-69c2-ee41-0340-b7a4e276c8b2` | — |
| DEMO-P01-SELLER-PROOF | `3c9057be-8e2e-d468-f5fe-f5052836ca8d` | `5003340f-ef1d-4ec4-a3d5-dccfe29668a6` |
| DEMO-P01-SIGN | `e26a5fe9-df3d-894a-ce53-12537290b275` | `867bdc3b-2e4b-8d07-f28c-62ebec95025a` |
| DEMO-P01-TRANSFER | `be235ebf-92fd-132e-9a11-533a0b8b1bae` | `328224b2-2a6f-2c67-1490-8f8d828f5938` |
| DEMO-P02 | `7a91b17d-ad5b-60ec-f1fd-c0c4fd010478` | — |
| DEMO-P02-RETRY | `6b8717de-1dc3-c4cb-5f5d-c107c56d5923` | — |
| DEMO-P03 | `cff540d5-042f-4c2f-38b1-f3a5c0d1531f` | — |
| DEMO-P03-RUNNER | `959fc173-79bd-9825-31ab-a83cc1a23a9f` | — |
| DEMO-P03-SELLER | `628a9b87-70e6-9829-7808-cdec4801cdbb` | — |
| DEMO-P04 | `498c8211-a07c-b374-e7da-723c2c62ad8a` | — |
| DEMO-P04-EXPIRED | `5a69a172-4803-2b92-4f87-990c4e60f1d0` | — |
| DEMO-P05 | `6e80d3d5-c78e-3f65-2c0f-f4782c3a6b2c` | `7671643c-312a-a118-df39-2df11fb33c5f` |
| DEMO-P05-HOLD | `f67b7566-eece-a092-cef6-8ed800b8dc0d` | `1f76cfd0-5073-b4df-d9d7-1611800f2e59` |
| DEMO-P06 | `1987c0f8-6047-1c04-e7e7-36e694975ff7` | — |
| DEMO-P06-READY | `c5e2d4bd-42d8-56f8-90bc-a74fced2c582` | — |


## Tài khoản mặc định từ DB cũ

Khi reset `trustsim_demo_recording`, Compose tự tạo tài khoản mặc định, hồ sơ eKYC, SIM sở hữu và kết quả xác minh mẫu từ seeder. Cấu hình `TRUSTSIM_DEMO_LEGACY_DATABASE` chỉ dùng khi chủ động muốn nhập thêm dữ liệu từ một DB cũ. Khi chạy lại, seeder giữ hồ sơ eKYC và SIM đã có.

Các tài khoản gồm admin, consultant_01, nguyenquan, seller_vip_phuquy, seller_daiphat, bidder_dai_gia, bidder_kinh_doanh, bidder_phong_thuy, bidder_alpha, bidder_beta, bidder_moderate_funds, user_ekyc_pending, user_ekyc_rejected và user_suspicious_bot. Tạo `draflame` trực tiếp qua màn hình đăng ký ở đầu buổi demo, sau đó thực hiện eKYC và thêm SIM sở hữu.

Ví được khởi tạo với số dư mẫu từ danh mục tài khoản cũ thông qua bút toán nạp trong sổ cái demo. Các khoản cọc của phiên cũ thuộc về DB cũ. Hồ sơ khóa ký số cần được thiết lập trên ứng dụng nếu tài khoản chưa có hồ sơ ký hợp lệ ở DB demo.

Nếu cấu hình nguồn tùy chọn, seeder ưu tiên nhập lịch sử eKYC, dữ liệu OCR, kết quả duyệt, đường dẫn ảnh, SIM sở hữu và kết quả xác minh SIM từ DB đó. Sau đó nó bổ sung dữ liệu mẫu còn thiếu cho các tài khoản mặc định. Để quay về chế độ tự tạo mẫu, bỏ `TRUSTSIM_DEMO_LEGACY_DATABASE` khỏi môi trường hoặc file env đang dùng.

Việc bổ sung chạy cả khi tài khoản đã có trong demo và giữ các bản ghi đã tồn tại. Bộ SIM mẫu giữ trạng thái gốc trong fixture, kể cả IN_AUCTION hoặc TRANSFERRED. Ảnh eKYC nhập từ DB cũ dùng đường dẫn nguồn; bộ mẫu tạo từ code dùng đường dẫn minh họa.

Kiểm tra dữ liệu đã nhập bằng `.\scripts\verify-legacy-assets.ps1`. Script so sánh các trường nghiệp vụ với DB nguồn; các ngày audit ghi nhận lần nhập được loại khỏi phép so sánh. Nếu đã chỉnh dữ liệu tài khoản cũ trong demo sau khi nhập, sai khác được báo để kiểm tra, seeder không tự ghi đè thay đổi đó.

`trustsim_legacy_recovery_20261206` là nguồn phục hồi tùy chọn đã dựng ngày 08/12/2026. Reset dữ liệu demo bằng cách xóa riêng DB `trustsim_demo_recording`, sau đó khởi động lại Compose. Giữ các volume để lưu DB khác, tệp và khóa ký. Kiểm tra tên đăng nhập `draflame` còn trống trước buổi quay. Nếu DB đã được seed bằng phiên bản cũ, tài khoản đã tạo vẫn tồn tại cho đến khi chuyển sang DB demo mới hoặc reset DB demo. Script đối chiếu theo bản ghi nguồn chỉ dành cho trường hợp nhập từ DB cũ, vì dữ liệu mẫu mới có ID lịch sử và thời điểm tạo riêng.
