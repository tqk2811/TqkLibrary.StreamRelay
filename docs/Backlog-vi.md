# Backlog TqkLibrary.StreamRelay

Mục `[Cao]` xếp trước. Xem việc nặng: grep `^### \[Cao\]`.

### [Vừa] GOP buffer không có trần

- **Vấn đề**: `GopBuffer.Append` chỉ xả khi gặp keyframe video; không có giới hạn số packet/byte.
- **Vị trí**: `src/TqkLibrary.StreamRelay.Core/GopBuffer.cs:43-61`.
- **Vì sao**: luồng intra-refresh / GOP vô hạn, hoặc client cố ý không gửi keyframe, làm bộ nhớ mỗi session tăng không giới hạn (DoS). Sửa: giới hạn byte/packet, vượt thì bỏ GOP và đợi keyframe.
- **Ngày ghi**: 2026-11-30

### [Vừa] Demuxer rò khi `AcceptWebSocketAsync` lỗi

- **Vấn đề**: endpoint ingest tạo demuxer (spawn worker / giữ slot capacity) TRƯỚC khi upgrade WebSocket; nếu `AcceptWebSocketAsync` ném (client huỷ giữa chừng) thì không có `try/finally` dispose demuxer, vì chỉ `HandleIngestAsync` mới dispose.
- **Vị trí**: `src/TqkLibrary.StreamRelay.AspNetCore/Extensions/StreamRelayEndpointRouteBuilderExtensions.cs:39-46`.
- **Vì sao**: mỗi lần rò là một process worker + một slot của giới hạn số worker, lâu dần ingest mới bị 503.
- **Ngày ghi**: 2026-11-30

### [Thấp] `MapRelayView` ghi trong doc là trả 404 nhưng thực tế upgrade rồi đóng socket

- **Vấn đề**: endpoint gọi `AcceptWebSocketAsync` trước, rồi mới `HandleViewAsync` tra registry; không có stream thì đóng socket với "no such stream", không phải HTTP 404 như doc comment.
- **Vị trí**: `src/TqkLibrary.StreamRelay.AspNetCore/Extensions/StreamRelayEndpointRouteBuilderExtensions.cs:51`, `:68-73`.
- **Vì sao**: client dựa vào mã HTTP để phân biệt "chưa có stream" không nhận được 404. Sửa: `TryGet` trước khi accept, trả 404.
- **Ngày ghi**: 2026-11-30

### [Thấp] Lỗi của pump ingest bị nuốt không log

- **Vấn đề**: `try { await pump; } catch { }` bỏ qua mọi ngoại lệ từ `PumpIngestBytesAsync` (vd `demuxer.WriteAsync` ném).
- **Vị trí**: `src/TqkLibrary.StreamRelay.AspNetCore/RelayConnectionHandler.cs:105`.
- **Vì sao**: luồng ingest dừng mà log không có dấu vết nguyên nhân.
- **Ngày ghi**: 2026-11-30

### [Thấp] `Subscriber.ResyncCount` không bao giờ reset

- **Vấn đề**: mỗi lần viewer bị đầy hàng đợi thì `++sub.ResyncCount`, nhưng không có chỗ nào đặt lại về 0 (kể cả sau một thời gian dài theo kịp live). Viewer resync lẻ tẻ trong nhiều giờ cuối cùng vượt `MaxResyncBeforeDrop` và bị drop như client chậm.
- **Vị trí**: `src/TqkLibrary.StreamRelay.Core/StreamSession.Subscriber.cs:45`, `src/TqkLibrary.StreamRelay.Core/StreamSession.cs:291`.
- **Vì sao**: ngưỡng drop nên phản ánh client chậm kéo dài, không phải tổng số lần trượt trong cả đời kết nối. Sửa: đếm theo cửa sổ thời gian (vd reset khi đã theo kịp liên tục N GOP/giây) hoặc giảm dần.
- **Ngày ghi**: 2026-12-06
