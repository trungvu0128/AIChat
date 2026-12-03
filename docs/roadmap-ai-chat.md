# Kế hoạch phát triển AIChat thành chatbot bán hàng nhúng website

## Mục tiêu bản pilot

Chủ shop nhập catalog, nhận mã nhúng hoặc link chat mang thương hiệu của shop. Khách hỏi theo tên, SKU hoặc nhu cầu, xem sản phẩm kèm link mua, và gửi yêu cầu báo giá vào hộp thư của cửa hàng. Shop có catalog ảnh có thể bật tìm mẫu tương tự bằng ảnh.

Kế hoạch giả định **một người phát triển, mỗi sprint 1–2 tuần**. Mốc đầu là demo nội bộ trên hai website thử. Mốc tiếp theo là pilot với hai shop thật. Sprint tích hợp nền tảng bắt đầu sau khi có kết quả pilot và quyền truy cập nền tảng được chọn.

App hiện có xử lý chat dạng stream, tra catalog JSON theo tên/SKU và ảnh, thẻ sản phẩm, biểu mẫu báo giá và hộp thư lưu file. Lịch sử chat hiện nằm trong trình duyệt. Các điểm bắt đầu khi triển khai nằm ở [WebChat.cs](../AIChat/WebChat.cs), [ChatReplyService.cs](../AIChat/ChatReplyService.cs), [CatalogSearch.cs](../AIChat/CatalogSearch.cs), [QuoteInbox.cs](../AIChat/QuoteInbox.cs) và [Showroom.jsx](../AIChat.Web/src/Showroom.jsx).

## Kiến trúc đích

### Hợp đồng dữ liệu chat v1

Đặt `AICHAT_CATALOG_PATH` thành đường dẫn tuyệt đối tới [catalog v1 mẫu](catalog-v1.example.json), sau đó khởi động backend. JSON dạng mảng cũ vẫn dùng được. Một file v1 có `schemaVersion: 1` và mảng `records`.

| Trường | Cách dùng |
|---|---|
| `id`, `kind`, `title` | ID ổn định, duy nhất trong file. Loại nhận `product`, `service` hoặc `knowledge`. Mỗi bản ghi cần `text` hoặc ảnh hợp lệ. |
| `sku`, `category`, `attributes` | SKU bắt buộc cho sản phẩm và duy nhất trong file. Mỗi biến thể dùng một ID và SKU, có thể dùng chung thuộc tính như `styleId`. Thuộc tính là khóa và giá trị dạng chuỗi, ví dụ size hoặc thời lượng. |
| `price`, `availability` | Giá gồm `amount` và mã `currency` ba chữ cái. Bỏ trống nếu chưa có giá hoặc tồn. Trạng thái nhận `in_stock`, `out_of_stock`, `available`, `unavailable`, `on_request`. |
| `sourceUrl`, `productUrl`, `imageUrl` | Link nguồn, trang sản phẩm và ảnh. Với tài liệu dài, xuất mỗi mục thành bản ghi có ID cố định, tối đa 3.000 ký tự trong `text`. Dùng URL gốc hoặc URL có fragment để dẫn tới đúng mục. |

Backend dùng lại bản catalog đã nạp và đọc lại khi file đổi thời gian sửa hoặc kích thước. Khi tra cứu, backend áp dụng bộ lọc trước. Với câu hỏi văn bản, nó tra ID/SKU/tên và từ khóa, sau đó dùng embedding nếu chưa có kết quả từ khóa và đã cấu hình dịch vụ. Tìm ảnh dùng bộ lọc riêng. API chat trả `sources` theo kết quả tool để giao diện có thể hiển thị nguồn tra cứu.

- `Catalog-ReadCatalog` liệt kê theo loại và phân trang.
- `Catalog-SearchCatalog` tìm theo nội dung và lọc theo loại, danh mục, giá kèm tiền tệ, trạng thái và thuộc tính.
- `Catalog-GetRecord` trả chi tiết theo ID, SKU hoặc tên chính xác.
- `Catalog-FindRelatedImages` đối chiếu ảnh đính kèm khi có ảnh trong lượt chat.

Mỗi instance hiện đọc một catalog do backend cấu hình. Phần bên dưới mô tả cách mở rộng sang dữ liệu lưu trong PostgreSQL và cách ly từng shop.

```mermaid
flowchart LR
  Site[Website của shop] --> Widget[Widget trong iframe]
  Link[Link chat của shop] --> Widget
  Widget --> API[ASP.NET Core API]
  Admin[Trang quản trị của shop] --> API
  CSV[Nhập CSV] --> API
  Connector[Connector nền tảng bán hàng] --> API
  API --> DB[(PostgreSQL theo shop)]
  API --> AI[Model chat và embedding]
```

- Dùng React cho widget và trang quản trị, ASP.NET Core cho API và PostgreSQL cho dữ liệu. Một `Shop` có nhiều `Website`. `ProductVariant`, `Conversation`, `Message` và `QuoteRequest` mang phạm vi shop. `Membership` xác định nhân viên thuộc shop nào.
- `siteKey` dùng để nhận diện website khi khởi tạo widget. Backend cấp phiên khách và tự xác định shop từ phiên. Quyền nhân viên được xác định qua tài khoản và `Membership`. Mọi truy vấn sản phẩm, lịch sử, ảnh và báo giá chạy trong phạm vi tương ứng.
- Thẻ sản phẩm lấy giá, tiền tệ, trạng thái hàng và URL mua từ catalog. Khi thiếu giá hoặc tồn kho đáng tin cậy, dùng thông tin shop có thể xác nhận. Ô liên hệ chỉ gửi dữ liệu tới hộp thư khi khách xác nhận biểu mẫu.

## Sprint 1 — Luồng xuyên suốt cho hai cửa hàng

**Mục tiêu.** Từ hai website thử, khách tra được đúng SKU và gửi báo giá về đúng shop.

- [ ] S1.1 Tạo migration cho `Shop`, `Website`, `ProductVariant`, `Conversation`, `Message` và `QuoteRequest`. Seed Shop A và Shop B có cùng một SKU nhưng khác tên, giá, link mua.
- [ ] S1.2 Thêm phiên khách theo `siteKey`, lưu tin nhắn theo phiên và áp dụng phạm vi shop ở lớp truy cập dữ liệu. Kiểm tra SKU thuộc shop khi ghi báo giá.
- [ ] S1.3 Nối tra theo SKU vào catalog trong PostgreSQL. Chuyển ghi báo giá qua kho dữ liệu mới, giữ cơ chế gửi lại cùng `requestId` chỉ tạo một bản ghi.
- [ ] S1.4 Tạo widget tối giản dùng lại thẻ sản phẩm và biểu mẫu đang có. Nhúng lên hai trang mẫu trên hai origin khác nhau. Dùng tài khoản thử hoặc dữ liệu kiểm thử để xác nhận hộp thư.
- [ ] S1.5 Thêm test đổi `siteKey`, tra bằng ID của shop khác và gửi lại cùng yêu cầu. Ghi cách dựng môi trường thử và nạp dữ liệu mẫu.

**Nghiệm thu.** Hai trang cùng tra một SKU nhưng trả đúng giá và link mua của từng shop. Hai yêu cầu báo giá xuất hiện đúng hộp thư. Đổi mã sản phẩm, mã hội thoại hoặc mã yêu cầu sang của shop khác sẽ bị chặn. Khởi động lại backend, dữ liệu đã tạo vẫn đọc được.

## Sprint 2 — Widget cài được trên website thật

**Mục tiêu.** Chủ website có thể thử cài widget bằng một đoạn mã rồi xem chat trên desktop và điện thoại.

- [ ] S2.1 Tách script nhúng thành tệp tĩnh có phiên bản. Nạp iframe khi mở chat và hỗ trợ tùy chỉnh tên, màu, lời chào của shop.
- [ ] S2.2 Thêm quy trình để quản trị viên hỗ trợ shop đăng ký và xác minh tên miền bằng file hoặc TXT. Áp dụng `frame-ancestors` theo website. Giới hạn `postMessage` vào các tác vụ giao diện như mở, đóng và đổi kích thước, với kiểm tra origin và cửa sổ gửi. [MDN về frame-ancestors](https://developer.mozilla.org/en-US/docs/Web/HTTP/Reference/Headers/Content-Security-Policy/frame-ancestors) · [MDN về postMessage](https://developer.mozilla.org/en-US/docs/Web/API/Window/postMessage)
- [ ] S2.3 Thêm vòng đời phiên khách, giới hạn lượt gọi và ảnh tải lên theo website. Kiểm tra việc chat khi trình duyệt chặn cookie bên thứ ba.
- [ ] S2.4 Làm trang chat có link riêng cho shop, hướng dẫn cài và nút kiểm tra trạng thái nhúng.

**Nghiệm thu.** Hai site thử mở widget qua HTTPS. Màn hình rộng 360 px vẫn nhập được tin nhắn và mở thẻ sản phẩm. Tên miền chưa xác minh bị chặn khi nhúng. Khách mở link riêng nhận đúng thương hiệu và catalog của shop.

## Sprint 3 — Chủ shop tự quản lý catalog

**Mục tiêu.** Chủ shop nhập và cập nhật sản phẩm từ CSV trên trang quản trị.

- [ ] S3.1 Thêm đăng nhập và quyền chủ shop, nhân viên. Tạo trang quản lý website, catalog và hộp thư. Áp dụng phân quyền cho từng thao tác.
- [ ] S3.2 Tạo CSV mẫu và màn xem trước. Kiểm tra SKU, tên, biến thể, giá, mã tiền tệ, tồn kho, ảnh và URL mua. Báo lỗi theo dòng trước khi áp dụng.
- [ ] S3.3 Nhập lại cùng SKU trong một shop để cập nhật. Mỗi biến thể giữ định danh riêng. Hỗ trợ ẩn sản phẩm, lưu lịch sử lần nhập và thời điểm dữ liệu được cập nhật.
- [ ] S3.4 Cho phép thuộc tính theo ngành như kích thước, chất liệu hoặc màu. Đưa giá, trạng thái hàng và các thuộc tính đã nhập vào bộ lọc có cấu trúc.

**Nghiệm thu.** Shop nhập được catalog có biến thể, sửa giá một SKU bằng lần nhập tiếp theo và thấy giá mới trong chat. CSV lỗi chỉ rõ dòng cần sửa. Sản phẩm ẩn biến mất khỏi kết quả. Nhân viên tra và xem hộp thư trong shop mình được cấp quyền.

## Sprint 4 — Tìm kiếm theo nhu cầu, ảnh và báo giá

**Mục tiêu.** Khách tìm được mẫu phù hợp và nhân viên nhận đủ thông tin để phản hồi.

- [ ] S4.1 Tìm theo tên/SKU, lọc giá và biến thể từ dữ liệu đã nhập. Xếp hạng theo nhu cầu khi có mô tả. Sinh thẻ từ bản ghi catalog đã chọn.
- [ ] S4.2 Nối tìm ảnh vào widget. Chỉ xếp hạng ảnh trong shop hiện tại. Tái sử dụng embedding cho ảnh không đổi và xử lý trường hợp ảnh nguồn lỗi hoặc độ tương tự thấp.
- [ ] S4.3 Hoàn thiện báo giá với mẫu, số lượng, ngân sách, ảnh tham khảo và thông tin liên hệ. Hộp thư có trạng thái mới, đang xử lý và hoàn tất.
- [ ] S4.4 Kiểm thử chat dài, lỗi model, ảnh hỏng, dữ liệu hết hàng và mạng gián đoạn. Khi model chậm hoặc không có kết quả phù hợp, giao diện vẫn cho khách xem catalog hoặc mở yêu cầu tư vấn.

**Nghiệm thu.** Bộ tình huống kiểm thử có tìm theo ngân sách, ảnh giống, ảnh ngoài catalog và ảnh lỗi. Ca tra được SKU luôn hiển thị giá từ nguồn catalog. Gửi báo giá khi gateway chat gián đoạn vẫn lưu được. Nhân viên mở được mẫu và ảnh khách đã gửi.

## Sprint 5 — Pilot với hai shop và đo hiệu quả

**Mục tiêu.** Xác định shop có thể triển khai, tra đúng và nhận được yêu cầu có ích với chi phí đo được.

- [ ] S5.1 Chọn hai shop có catalog sẵn thuộc hai ngành khác nhau. Nhờ mỗi shop chuẩn bị khoảng 30 tình huống, gồm ca hỏi SKU, ngân sách/biến thể, ảnh tìm được mẫu và ảnh ngoài catalog.
- [ ] S5.2 Triển khai qua HTTPS và ghi sự kiện tối thiểu cho cài widget, tra cứu, bấm link sản phẩm, gửi báo giá và lỗi. Đo thời gian phản hồi và chi phí model/embedding theo shop.
- [ ] S5.3 Cùng nhân viên chấm kết quả, kiểm tra báo giá có đủ thông tin để xử lý và ghi lại thời gian họ cần để phản hồi.
- [ ] S5.4 Chào gói pilot trả phí theo website. Dùng chi phí thực tế và lượng yêu cầu để đề xuất hạn mức của gói tháng.

**Nghiệm thu đề xuất.** Cả hai shop chạy được trên site thật. Toàn bộ ca có giá xác định hiển thị đúng giá nguồn. Tối thiểu 80% ca ảnh có đáp án có một mẫu được shop chấp nhận trong ba kết quả đầu. Có số lượt người dùng thật, số báo giá hợp lệ, chi phí AI và phản hồi của ít nhất một shop về việc trả phí. Các ngưỡng này là mục tiêu pilot, được chốt lại với shop khi có dữ liệu.

### Cách đo trong pilot

| Chỉ số | Cách tính |
|---|---|
| Tìm ảnh đúng trong top 3 | Số ca ảnh có đáp án với ít nhất một mẫu được chấp nhận trong top 3 chia cho số ca ảnh có đáp án. Báo riêng số ca ảnh ngoài catalog bị gợi ý sai. |
| Tỷ lệ gửi báo giá | Số phiên có báo giá lưu thành công chia cho số phiên đã hiển thị sản phẩm. |
| Báo giá hợp lệ | Số yêu cầu nhân viên xác nhận đủ dữ liệu để phản hồi. |
| Chi phí AI mỗi phiên | Tổng chi phí model và embedding, gồm cả lượt lỗi, chia cho số phiên dùng AI của shop. |

## Sprint 6 — Đồng bộ nền tảng đầu tiên

**Điều kiện bắt đầu.** Có shop xác nhận muốn đồng bộ, có quyền kết nối thử và đã đo chi phí pilot.

- [ ] S6.1 Chọn **một** nền tảng theo shop đầu tiên. Shopify có Admin GraphQL cho sản phẩm và biến thể. WooCommerce có REST API cho sản phẩm và biến thể. [Shopify Product](https://shopify.dev/docs/api/admin-graphql/latest/objects/product) · [WooCommerce REST API](https://developer.woocommerce.com/docs/apis/rest-api/v3/)
- [ ] S6.2 Nhập catalog lần đầu và ánh xạ định danh ngoài vào sản phẩm nội bộ. Lưu trạng thái, thời gian đồng bộ và lỗi để shop có thể kiểm tra, thử lại hoặc ngắt kết nối.
- [ ] S6.3 Xác thực webhook, chống sự kiện trùng, xử lý cập nhật đến lệch thứ tự và đối soát định kỳ. Ưu tiên tạo, sửa, ẩn sản phẩm, cập nhật biến thể và giá/tồn theo nguồn. [Shopify webhooks](https://shopify.dev/docs/api/webhooks/latest) · [WooCommerce webhooks](https://developer.woocommerce.com/docs/apis/rest-api/v3/webhooks/)
- [ ] S6.4 Chốt gói theo website và hạn mức sử dụng. Tính chi phí theo số phiên, lượt tìm ảnh, lưu trữ và hỗ trợ dựa trên dữ liệu từ pilot.

**Nghiệm thu.** Shop đổi giá, tồn hoặc trạng thái sản phẩm trên nền tảng nguồn và widget hiển thị đúng sau đồng bộ. Gửi trùng webhook tạo một thay đổi thực tế. Một lần lỗi có thể thử lại từ trang quản trị.

## Lịch làm Sprint 1

| Ngày | Công việc | Kết quả cuối ngày |
|---|---|---|
| 1 | S1.1. Chốt bảng, migration và ràng buộc shop/SKU. | Chạy seed tạo được hai catalog khác nhau với cùng SKU. |
| 2 | S1.2. Cấp phiên khách và nối phạm vi shop vào API. | Hai phiên nhìn thấy đúng catalog của mình. |
| 3 | S1.3. Nối tra SKU và ghi báo giá. | Tra được đúng link mua và gửi báo giá idempotent. |
| 4 | S1.4. Nhúng widget thử và xác nhận hộp thư. | Demo toàn bộ luồng trên hai website. |
| 5 | S1.5. Kiểm thử cách ly, restart và ghi cách dựng. | Có kịch bản demo lặp lại được và danh sách việc cho Sprint 2. |

## Điều kiện đóng sprint

- Demo được luồng chính với dữ liệu được phép dùng. Tiêu chí nghiệm thu có kết quả kiểm tra ghi lại.
- Build frontend và backend thành công. Các bài test hiện có cùng test mới của sprint chạy qua. Khi sửa widget, kiểm tra thêm trên hai origin và màn hình hẹp.
- Có cách tái hiện tình huống lỗi. Log kỹ thuật đủ để tra request. Catalog, nội dung chat và thông tin liên hệ có phạm vi lưu trữ và quyền xem được xác định trước pilot.
- Đưa các việc phát sinh vào sprint sau cùng mô tả tác động và mức ưu tiên. Chốt demo tiếp theo dựa trên kết quả thực tế của sprint.
