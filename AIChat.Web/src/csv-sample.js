export function buildSampleCsv(industry = "") {
  const normalized = industry.toLowerCase();
  if (/điện tử|công nghệ|\btech\b|laptop|điện thoại/.test(normalized)) {
    return [
      "id,kind,sku,title,text,category,price,currency,availability,dimensions,imageUrl,productUrl,chip,ram,storage,warranty",
      'nova-book-14,product,NB-14M3,"Laptop NovaBook 14 Pro","Laptop mỏng nhẹ vỏ nhôm nguyên khối, màn hình OLED 2.8K chống chói.",Laptop,26990000,VND,in_stock,"312 x 221 x 14.9 mm","https://example.com/images/novabook-14.jpg","https://example.com/p/novabook-14","Apple M3 / Ultra 7","16GB","512GB SSD","24 tháng"',
      'nova-earbuds-anc,product,EB-210,"Tai nghe NovaBuds ANC Pro","Tai nghe chống ồn chủ động 45dB, sạc nhanh 10 phút dùng 4 giờ.",Âm thanh,2490000,VND,in_stock,,"https://example.com/images/novabuds.jpg","https://example.com/p/novabuds",,,"Bluetooth 5.4","12 tháng"',
      'dv-cai-dat-tan-noi,service,DV-TECH-01,"Gói cài đặt & chuyển dữ liệu","Hỗ trợ sao lưu dữ liệu cũ, cài phần mềm văn phòng bản quyền và vệ sinh máy.",Dịch vụ kỹ thuật,0,VND,available,,,,,,,',
      'kb-bao-hanh-tech,knowledge,KB-TECH-01,"Chính sách 1 đổi 1 trong 30 ngày","Đổi mới máy trong 30 ngày đầu nếu phát sinh lỗi phần cứng từ nhà sản xuất.",Chính sách,,VND,available,,,,,,,"1 đổi 1 30 ngày"'
    ].join("\n") + "\n";
  }

  if (/spa|làm đẹp|clinic|thẩm mỹ/.test(normalized)) {
    return [
      "id,kind,sku,title,text,category,price,currency,availability,dimensions,imageUrl,productUrl,duration,area,suitable_for",
      'dv-phuc-hoi-da,service,SPA-101,"Liệu trình Phục hồi da B5 chuyên sâu","Làm dịu da nhạy cảm, cấp ẩm đa tầng và điện di tinh chất phục hồi hàng rào bảo vệ da.",Chăm sóc da,890000,VND,available,,"https://example.com/images/spa-b5.jpg","https://example.com/s/spa-b5","60 phút","Toàn mặt","Da khô, da nhạy cảm"',
      'dv-goi-thao-duoc,service,SPA-205,"Gội đầu dưỡng sinh thảo dược","Kết hợp tinh dầu bưởi, sả chanh và bấm huyệt thư giãn vùng cổ vai gáy.",Thư giãn,320000,VND,available,,"https://example.com/images/spa-hair.jpg","https://example.com/s/spa-hair","45 phút","Đầu, cổ vai gáy","Mọi loại da đầu"',
      'sp-serum-b5,product,MP-302,"Serum B5 + Hyaluronic 30ml","Tinh chất cấp ẩm phục hồi dùng tại nhà sau liệu trình treatment.",Mỹ phẩm,650000,VND,in_stock,"30 ml","https://example.com/images/serum-b5.jpg","https://example.com/p/serum-b5",,"Toàn mặt","Da thiếu ẩm, phục hồi"',
      'kb-dat-lich-spa,knowledge,KB-SPA-01,"Quy định đặt lịch & giữ chỗ","Khách hàng vui lòng đặt trước ít nhất 2 giờ; hỗ trợ dời lịch miễn phí 1 lần.",Chính sách,,VND,available,,,'
    ].join("\n") + "\n";
  }

  if (/thời trang|fashion|quần áo|giày|túi/.test(normalized)) {
    return [
      "id,kind,sku,title,text,category,price,currency,availability,dimensions,imageUrl,productUrl,size,color,material",
      'ao-linen-co-tru,product,LN-204,"Áo sơ mi Linen cổ trụ","Áo sơ mi linen dệt thoáng mát, phom suông nhẹ phù hợp đi làm và dạo phố.",Áo sơ mi,590000,VND,in_stock,,"https://example.com/images/ao-linen-204.jpg","https://example.com/p/ao-linen-204","S, M, L, XL","Trắng kem, Xanh rêu","Linen tự nhiên"',
      'quan-tay-ong-suong,product,QT-108,"Quần tây ống suông cạp cao","Quần tây cạp cao tôn dáng, ít nhăn, dễ phối cùng áo sơ mi hoặc blazer.",Quần tây,750000,VND,in_stock,"Dài 98 cm","https://example.com/images/quan-tay-108.jpg","https://example.com/p/quan-tay-108","S, M, L","Đen, Be","Vải tuyết mưa"',
      'dv-sua-lai-quan,service,DV-001,"Dịch vụ cắt gấu & chỉnh sửa phom","Hỗ trợ đo và chỉnh chiều dài quần áo miễn phí cho đơn từ 500.000đ.",Dịch vụ cửa hàng,0,VND,available,,,,,,',
      'kb-doi-size-fashion,knowledge,KB-001,"Chính sách đổi size trong 7 ngày","Hỗ trợ đổi size miễn phí trong 7 ngày với sản phẩm còn nguyên tem mác.",Chính sách,,VND,available,,,'
    ].join("\n") + "\n";
  }

  return [
    "id,kind,sku,title,text,category,price,currency,availability,dimensions,imageUrl,productUrl,size,color,material,warranty",
    'ao-linen-co-tru,product,LN-204,"Áo sơ mi Linen cổ trụ","Áo sơ mi linen dệt thoáng mát, phom suông nhẹ phù hợp đi làm và dạo phố.",Áo sơ mi,590000,VND,in_stock,,"https://example.com/images/ao-linen-204.jpg","https://example.com/p/ao-linen-204","S, M, L, XL","Trắng kem, Xanh rêu","Linen tự nhiên",',
    'quan-tay-ong-suong,product,QT-108,"Quần tây ống suông cạp cao","Quần tây nữ cạp cao tôn dáng, ít nhăn, phối hợp tốt với áo sơ mi.",Quần tây,750000,VND,in_stock,"Dài 98 cm","https://example.com/images/quan-tay-108.jpg","https://example.com/p/quan-tay-108","S, M, L","Đen, Be","Vải tuyết mưa",',
    'dv-sua-lai-quan,service,DV-001,"Dịch vụ cắt gấu & chỉnh sửa phom","Hỗ trợ đo và chỉnh chiều dài quần áo miễn phí cho đơn hàng trên 500.000đ, lấy ngay trong ngày.",Dịch vụ cửa hàng,0,VND,available,,,,,,,',
    'chinh-sach-doi-tra,knowledge,KB-001,"Chính sách đổi trả trong 7 ngày","Hỗ trợ đổi size hoặc đổi mẫu trong vòng 7 ngày kể từ khi nhận hàng với sản phẩm còn nguyên tem mác.",Chính sách,,VND,available,,,,,,"Đổi size 7 ngày"'
  ].join("\n") + "\n";
}

export function downloadSampleCsv(shop) {
  const csv = buildSampleCsv(shop?.industry ?? "");
  const blob = new Blob(["\uFEFF" + csv], { type: "text/csv;charset=utf-8;" });
  const url = URL.createObjectURL(blob);
  const link = document.createElement("a");
  link.href = url;
  link.download = shop?.siteKey ? `catalog-mau-${shop.siteKey}.csv` : "catalog-v1.example.csv";
  document.body.appendChild(link);
  link.click();
  document.body.removeChild(link);
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}
