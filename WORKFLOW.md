# Nghiệp vụ phân công nhân viên duyệt bằng chứng và xử lý khiếu nại

> Cập nhật: 02/12/2026 · Phạm vi: TrustSim admin dashboard và backend liên quan.  
> Đây là tài liệu mô tả nghiệp vụ và yêu cầu UI vận hành, **không phải xác nhận đã triển khai hoặc đã triển khai an toàn trên môi trường chạy thật**. Không thay đổi code trong lần viết tài liệu này.

## 1. Mục tiêu

Hai hàng đợi độc lập giúp ADMIN và CONSULTANT biết hồ sơ nào chưa có người nhận, ai đang xử lý, đã quá hạn hay cần ưu tiên. Mỗi hồ sơ có một người chịu trách nhiệm tại một thời điểm; mọi quyết định phải có lịch sử và chống ghi đè khi hai nhân viên làm việc đồng thời.

| Hàng đợi | Đơn vị phân công | Công việc chính | Điều kiện kết thúc |
| --- | --- | --- | --- |
| Bằng chứng chuyển nhượng SIM | Một **bộ `TransferProof`** (nhiều ảnh, loại `SELLER_HANDOVER` hoặc `BUYER_RECEIPT`) | Kiểm tra giấy tờ/bằng chứng, duyệt hoặc từ chối bộ hồ sơ | `APPROVED`, `REJECTED` hoặc người nộp rút hồ sơ (`WITHDRAWN`) |
| Khiếu nại giao dịch | Một **`DisputeTicket`** theo `TradeTransaction` | Thu thập thông tin hai bên, ghi chú nội bộ, kết luận | Có lợi bên mua, có lợi bên bán hoặc bác phản ánh; việc xử lý hold/tiền có thể vẫn đang chờ |

Không dùng một cờ “đã xử lý” chung cho hai hàng đợi. Cùng một giao dịch có thể có cả bằng chứng và khiếu nại; khi có hold do khiếu nại, luồng duyệt/hoàn tất chuyển nhượng phải tôn trọng hold đó.

## 2. Vai trò và quyền

| Vai trò | Bằng chứng chuyển nhượng | Khiếu nại | Tiền/hold |
| --- | --- | --- | --- |
| CONSULTANT | Xem queue, nhận hồ sơ chưa gán, duyệt/từ chối **hồ sơ mình được gán** | Xem queue, nhận ticket, ghi chú, ghi kết luận **ticket mình được gán** | Không giải ngân/hoàn ký quỹ, không tự gỡ hold |
| ADMIN | Các quyền như CONSULTANT; thêm chuyển người xử lý, bỏ gán, đặt ưu tiên | Các quyền như CONSULTANT; thêm chuyển người, bỏ gán, đặt ưu tiên | Xem hold; sau kết luận mới chủ động quyết định tiếp tục giao dịch hoặc gọi API xử lý ký quỹ theo điều kiện backend |
| Người mua/người bán | Nộp bằng chứng đúng bên, xem tiến độ được phép; người nộp có thể rút hồ sơ hợp lệ | Tạo phản ánh/bổ sung bằng chứng, xem tiến độ và kết luận công khai | Không tự phê duyệt hoặc quyết định tiền |

**Nguyên tắc bắt buộc:** ADMIN cũng phải nhận hoặc được chuyển hồ sơ về mình trước khi duyệt/kết luận. Nhân viên là người mua hoặc người bán của giao dịch không được nhận, được gán hoặc duyệt hồ sơ của chính giao dịch đó. Backend phải kiểm tra lại quyền, trạng thái, assignee và xung đột lợi ích tại thời điểm ghi; ẩn nút trên UI không đủ.

## 3. Quy trình phân công chung

```text
Hồ sơ mới → Chưa phân công → Nhân viên A nhận xử lý → Của tôi
                                      │
                                      ├─ ADMIN chuyển cho B → Của B
                                      ├─ ADMIN bỏ gán → Chưa phân công
                                      └─ A ra quyết định → Lịch sử
```

1. **Tạo hồ sơ:** xuất hiện trong hàng đợi “Chưa phân công”; chưa có assignee, chưa chạy SLA theo người nhận.
2. **Nhận xử lý (`claim`):** ADMIN/CONSULTANT lấy một hồ sơ còn mở. Backend ghi assignee, thời điểm nhận, hạn xử lý và audit; nếu hai người nhấn cùng lúc chỉ một người thắng. Người thua thấy bản mới nhất và thông báo “đã được nhân viên khác nhận”.
3. **Đang xử lý:** người khác vẫn được xem theo quyền nhưng không được duyệt/thay kết luận. Đóng tab, đăng xuất hoặc quá hạn không tự giải phóng hồ sơ. Nhân viên có thể ghi chú nội bộ trong khiếu nại.
4. **Điều phối:** ADMIN chuyển nhân viên, bỏ gán hoặc đặt ưu tiên với lý do; giữ lịch sử người cũ/người mới. Không chuyển cho người không hoạt động, sai role hoặc liên quan trực tiếp giao dịch.
5. **Ra quyết định:** chỉ assignee hiện tại, với `expectedVersion` mới nhất. Nếu trạng thái/version đã đổi, trả `409` cùng snapshot được phép xem; UI giữ bản nháp lý do, tải lại và yêu cầu nhân viên quyết định lại. Không tự gửi lại quyết định với version mới.
6. **Hồ sơ kết thúc:** rời các queue đang chờ; assignment và hạn xử lý giữ lại để tra cứu. Không biến một hồ sơ terminal về `PENDING`/`OPEN` bằng thao tác “bỏ gán”. Nộp lại bằng chứng tạo bộ hồ sơ mới theo quy tắc hiện có.

Hạn xử lý hiện được cấu hình riêng: bằng chứng theo cấu hình `TransferProofReview` (đề xuất/đặc tả ban đầu 24 giờ), khiếu nại `DisputeReview:SlaHours=48` giờ liên tục từ lúc claim. UI phải đọc `ReviewDueAt` từ server; không tự tính hạn cố định từ giờ của máy nhân viên. Quá hạn chỉ là tín hiệu điều phối, không tự phán quyết hoặc đổi assignee.

## 4. Duyệt bằng chứng chuyển nhượng

### 4.1. Bên bán: `SELLER_HANDOVER`

Sau khi hợp đồng đã ký theo luồng hiện hành, bên bán làm thủ tục chuyển quyền sử dụng SIM tại nhà mạng và nộp bộ ảnh/giấy tờ bàn giao. Hàng đợi hiển thị **một dòng cho một bộ hồ sơ**, không một dòng cho từng ảnh. Nhân viên nhận bộ hồ sơ, mở ảnh, đối chiếu số SIM, giao dịch, bên bán và tài liệu liên quan, rồi duyệt hoặc từ chối với lý do cụ thể. Từ chối trả hồ sơ cho bên bán bổ sung/nộp lại theo luồng cho phép; không xóa lịch sử bộ cũ.

### 4.2. Bên mua: `BUYER_RECEIPT`

Chỉ khi bằng chứng bên bán đã được duyệt, bên mua mới nộp bộ xác nhận đã nhận và sử dụng SIM. Nhân viên nhận và kiểm tra riêng bộ này. UI phải nêu rõ phụ thuộc “đang chờ duyệt hồ sơ bên bán” và không hiển thị nút duyệt buyer khi backend chưa cho phép.

Duyệt bộ bên mua có thể kích hoạt hoàn tất chuyển nhượng, niêm phong biên bản/thanh lý và giải ngân theo nghiệp vụ hiện hữu. Đây là quyết định có tác động tài chính: màn xác nhận phải cho thấy bên bán, bên mua, SIM, trạng thái seller proof, tình trạng khiếu nại/hold và tác động dự kiến; backend kiểm tra lại tất cả trong cùng luồng giao dịch. Không hứa đã giải ngân hoặc có PDF khi tác vụ hậu xử lý còn chờ/lỗi.

### 4.3. Trạng thái và ngoại lệ

| Trạng thái | Ý nghĩa/UI |
| --- | --- |
| `PENDING` | Còn chờ, có thể nhận xử lý/duyệt theo quyền và điều kiện giao dịch |
| `APPROVED` | Đã duyệt, chỉ đọc và xem người duyệt/thời điểm |
| `REJECTED` | Đã từ chối; hiển thị lý do và lịch sử, có thể có bộ nộp lại riêng |
| `WITHDRAWN` | Người nộp rút hồ sơ đúng điều kiện; nhân viên dừng xử lý bản này |

Nếu khiếu nại đang giữ giao dịch, UI ghi rõ “Giao dịch đang tạm dừng do khiếu nại” và vô hiệu hóa hành động dẫn tới hoàn tất/giải ngân theo capability backend. Không chỉ dựa vào màu badge hoặc trạng thái hiển thị cũ. Kiểm tra lại hồ sơ khi tab lấy focus hoặc trước thao tác quyết định.

## 5. Xử lý khiếu nại

1. Người mua hoặc bên bán của giao dịch gửi phản ánh và có thể thêm bằng chứng. Giao dịch đang bàn giao được giữ bằng `hold` trong luồng tạo ticket; giao dịch đã hoàn tất là xử lý hậu mãi, không thu hồi tiền đã giải ngân tự động.
2. Ticket `OPEN` vào “Chưa phân công”. Nhân viên nhận → `INVESTIGATING`, có hạn xử lý. Nhân viên kiểm tra lý do, ảnh, tiến trình trade, hồ sơ chuyển nhượng và phản hồi hai bên; ghi chú nội bộ phải tách khỏi kết luận công khai.
3. Assignee ghi một trong ba kết quả: `RESOLVED_FAVOR_BUYER`, `RESOLVED_FAVOR_SELLER`, `REJECTED`. Cần lý do rõ ràng, được hai bên nhìn thấy; không tự suy diễn kết luận là tiền đã chuyển.
4. Nếu ticket có `hold` còn hiệu lực sau kết luận, nó vẫn nằm ở màn **Giao dịch đang tạm giữ** của ADMIN dù không còn trong queue “đang xử lý”. ADMIN quyết định bước tiếp: `REJECTED` hoặc kết luận có lợi seller có thể cho giao dịch tiếp tục khi đủ điều kiện; xử lý hoàn/giải ngân escrow là API tài chính riêng, có preview và xác nhận.
5. CONSULTANT không thao tác tiền. Với kết luận có lợi buyer, không tự gỡ hold để tiếp tục chuyển nhượng; ADMIN xác minh điều kiện và thực hiện `BUYER_REFUND` khi API cho phép. `SELLER_PAYOUT` chỉ sau kết luận có lợi seller và điều kiện bàn giao/hợp đồng hợp lệ.

**Trạng thái tài chính cần hiển thị riêng:** “Chờ ADMIN xử lý”, “Chờ cho giao dịch tiếp tục”, “Đã xử lý vào ví TrustSim” hoặc “Không áp dụng”. Chỉ hiển thị số tiền thực nhận khi có receipt `COMPLETED`; không ghi “đã về ngân hàng”. Xem [contract API tài chính](../dispute-workflow/FINANCIAL-API.md) để lấy đúng số tiền, người nhận và điều kiện.

## 6. Bố cục admin đề xuất

Giữ **hai tab điều hành riêng**: “Duyệt bằng chứng” và “Khiếu nại”. Có thể đặt chung trong nhóm menu “Kiểm duyệt”, nhưng không gộp thành một bảng vì đơn vị hồ sơ, điều kiện quyết định và tác động tiền khác nhau.

Mỗi tab dùng cùng khung **bảng + inbox**:

- Hàng bộ lọc: `Chưa phân công`, `Của tôi`, `Quá hạn`, `Ưu tiên`, `Lịch sử`; khiếu nại thêm `Giao dịch đang tạm giữ` cho ADMIN. Bộ lọc trạng thái/loại hồ sơ/ngày/SIM hoặc mã giao dịch; tìm kiếm và phân trang trên server.
- Bảng gọn: mã giao dịch và SIM; loại/bên liên quan; người gửi; thời điểm nộp; người xử lý; hạn/SLA; trạng thái; thao tác mở. Không nhồi ảnh hay toàn bộ nội dung khiếu nại vào dòng bảng.
- Inbox/chi tiết: danh sách hồ sơ bên trái, vùng xem ảnh và dữ kiện giao dịch ở giữa, panel quyết định và lịch sử bên phải. Trên màn hẹp chuyển thành các bước/drawer, vẫn giữ vị trí nút quyết định rõ ràng.
- Badge trạng thái dùng từ tiếng Việt, màu semantic nhất quán; `Quá hạn` và `Ưu tiên` là nhãn phụ, không thay thế trạng thái nghiệp vụ. Nêu “Đang do [nhân viên] xử lý” khi đã có assignee.
- Nút “Nhận xử lý” hiện chỉ khi server cho phép. Sau claim chuyển thẳng sang `Của tôi`; lỗi 409 cập nhật hồ sơ hiện tại mà không mất vùng đang xem. Các nút Duyệt/Từ chối/Kết luận dựa vào capabilities từ backend.
- ADMIN có cụm điều phối tách khỏi quyết định chuyên môn: chuyển người, bỏ gán, ưu tiên. Tránh đặt sát nút duyệt để giảm nhầm thao tác.

Trong UI hiện tại, [AdminTransferReviewTab](../../TrustSimFrontEnd/trustsim-frontend/components/admin/AdminTransferReviewTab.tsx) đã có bảng/inbox và vùng xem bằng chứng; cần đối chiếu việc **hiển thị claim, assignee, SLA, 409/latest** với API mới thay vì mặc định UI đã hoàn tất. [DisputeWorkspace](../../TrustSimFrontEnd/trustsim-frontend/components/disputes/DisputeWorkspace.tsx) đã có các view queue và thao tác nhân viên. Tài liệu này mô tả đích nghiệp vụ thống nhất, không xác nhận mọi chi tiết UI đã hiện diện.

## 7. Quy tắc cạnh tranh, an toàn và truy vết

- Assignment là khóa mềm lưu trong database theo từng hồ sơ; không khóa cả giao dịch hoặc giữ lock theo tab trình duyệt. Thao tác nhận/chuyển/duyệt phải kiểm tra `Version` và assignee mới nhất.
- Timeline lưu ai mở/nhận/chuyển/bỏ gán/đổi ưu tiên/duyệt/từ chối; khiếu nại thêm ghi chú, bằng chứng, kết luận và thay đổi hold/tiền. Ghi chú nội bộ và actor nội bộ không được lộ trong timeline người dùng.
- Ảnh bằng chứng/khiếu nại là dữ liệu nhạy cảm: chỉ đọc qua API kiểm tra quyền, không dùng URL công khai lâu dài. Không ghi bytes/token/ảnh vào audit hoặc notification.
- Kết luận tranh chấp và duyệt proof không được vượt qua hold. Bất kỳ đường hoàn tất, deadline worker, giải ngân hoặc hủy giao dịch nào đều phải kiểm tra trạng thái mới nhất trong backend.
- Lỗi 400/401/403/404/409/5xx có ý nghĩa khác nhau; UI không tự coi mọi lỗi là “hồ sơ đã được người khác xử lý”. Người quản trị chỉ retry mutation khi đã tải lại và xem dữ kiện mới.

## 8. Các điểm chưa đạt / cần kiểm chứng trước vận hành

- **P1 bảo mật — TransferProof:** [bản audit 02/12](../evidence-approval-review/REVIEW.md) đã tái hiện nhân viên là seller có thể tự claim và approve proof của giao dịch mình. Cần chặn xung đột lợi ích tại claim, reassign, review và capabilities, gồm ADMIN lẫn CONSULTANT; kiểm thử lại trên backend.
- **Migration/build:** cùng bản audit ghi nhận nhiều migration đang bị xóa trong working tree backend, khiến solution test không biên dịch. Không tự khôi phục/xóa các thay đổi đó từ tài liệu này; kiểm tra trạng thái migration và build gate trước deploy.
- **UI bằng chứng:** xác minh `AdminTransferReviewTab` đã thực sự gọi các API phân công, đọc version/capability, hiện assignee/SLA và xử lý 409; nếu thiếu, triển khai UI trước khi coi đây là workflow phân theo nhân viên hoàn chỉnh.
- **Rollout:** kiểm tra quy tắc strict version/assignment đang bật trên môi trường mục tiêu, migration đã áp, queue/polling và tác vụ outbox hoạt động. Thử hai nhân viên claim cùng hồ sơ, quyết định đồng thời và có khiếu nại hold ngay trước duyệt buyer proof.

## 9. Nguồn mã và tài liệu đối chiếu

- [API duyệt bằng chứng](../../TrustSimBackend/TrustSimBackend.API/Controllers/SimTransfersController.cs), [entity TransferProof](../../TrustSimBackend/TrustSimBackend.Domain/Entities/Trade/TransferProof.cs), [contract phân công](../backend-proof-review/CONTRACT.md).
- [API khiếu nại](../../TrustSimBackend/TrustSimBackend.API/Controllers/DisputesController.cs), [entity DisputeTicket](../../TrustSimBackend/TrustSimBackend.Domain/Entities/Dispute/DisputeTicket.cs), [bàn giao workflow](../dispute-workflow/IMPLEMENTATION.md).
- [Audit backend mới nhất](../evidence-approval-review/REVIEW.md) được ưu tiên khi có khác biệt với ghi chú nghiệm thu cũ.
