# Backlog TqkLibrary.StreamRelay

Mục `[Cao]` xếp trước. Xem việc nặng: grep `^### \[Cao\]`.

### [Vừa] `InProcessFFmpegDemuxer`: gọi native đua với `DisposeAsync` (use-after-free)

- **Vấn đề**: `WriteAsync` (`Demux_PushBytes`), `CompleteInput`/huỷ open (`Demux_SignalEof`) và `OpenAsync` (`Demux_Open`) gọi native ngoài `_nativeLock`, chỉ kiểm `_disposed` trước khi gọi; `DisposeAsync` có thể `Demux_Free` ngay giữa lúc đó. Không thể đơn giản bọc chung `_nativeLock` vì `ReadPacketAsync` giữ khoá trong lúc native chặn chờ byte (sẽ deadlock với `PushBytes`). `DisposeAsync` cũng gọi `Demux_SignalEof` bên trong khoá, nên nếu một read đang chặn chờ byte mà chưa ai `CompleteInput` thì dispose kẹt.
- **Vị trí**: `src/TqkLibrary.StreamRelay.Demux.FFmpeg/InProcessFFmpegDemuxer.cs:39-80`, `:123-137`.
- **Vì sao**: `RelayConnectionHandler` hiện đợi pump và open xong rồi mới dispose nên chưa lộ, nhưng host tự dùng demuxer (dispose khi đang ghi/open) sẽ crash process. Hướng sửa: đếm tham chiếu số lời gọi native đang chạy (dispose: SignalEof trước, chờ đếm về 0 rồi mới Free), cần thiết kế cẩn thận.
- **Ngày ghi**: 2026-12-06

### [Vừa] GOP buffer không có trần

- **Vấn đề**: `GopBuffer.Append` chỉ xả khi gặp keyframe video; không có giới hạn số packet/byte.
- **Vị trí**: `src/TqkLibrary.StreamRelay.Core/GopBuffer.cs:43-61`.
- **Vì sao**: luồng intra-refresh / GOP vô hạn, hoặc client cố ý không gửi keyframe, làm bộ nhớ mỗi session tăng không giới hạn (DoS). Sửa: giới hạn byte/packet, vượt thì bỏ GOP và đợi keyframe.
- **Ngày ghi**: 2026-11-30

### [Thấp] `Subscriber.ResyncCount` không bao giờ reset

- **Vấn đề**: mỗi lần viewer bị đầy hàng đợi thì `++sub.ResyncCount`, nhưng không có chỗ nào đặt lại về 0 (kể cả sau một thời gian dài theo kịp live). Viewer resync lẻ tẻ trong nhiều giờ cuối cùng vượt `MaxResyncBeforeDrop` và bị drop như client chậm.
- **Vị trí**: `src/TqkLibrary.StreamRelay.Core/StreamSession.Subscriber.cs:45`, `src/TqkLibrary.StreamRelay.Core/StreamSession.cs:291`.
- **Vì sao**: ngưỡng drop nên phản ánh client chậm kéo dài, không phải tổng số lần trượt trong cả đời kết nối. Sửa: đếm theo cửa sổ thời gian (vd reset khi đã theo kịp liên tục N GOP/giây) hoặc giảm dần.
- **Ngày ghi**: 2026-12-06

### [Thấp] Endpoint ingest: demuxer rò khi `HandleIngestAsync` ném trước khối `try`

- **Vấn đề**: endpoint chỉ bọc `AcceptWebSocketAsync` để dispose demuxer khi accept lỗi; sau đó giao demuxer cho `HandleIngestAsync`. Nếu `HandleIngestAsync` ném trước khi vào khối `try` của nó (vd `AcquireIngest` khi registry đã dispose) thì không ai dispose demuxer, worker process bị rò.
- **Vị trí**: `src/TqkLibrary.StreamRelay.AspNetCore/Extensions/StreamRelayEndpointRouteBuilderExtensions.cs:45-58`.
- **Vì sao**: chỉ lộ khi host tắt trùng lúc có kết nối ingest mới. Sửa: bọc cả lời gọi `HandleIngestAsync` (hoặc đưa `AcquireIngest` vào trong `try` của handler) để dispose demuxer khi ném trước điểm nhận quyền sở hữu.
- **Ngày ghi**: 2026-12-06

### [Thấp] `DemuxWorkerSupervisor.Spawn` (`CreateStandalone`): process mồ côi khi `BeginErrorReadLine` ném

- **Vấn đề**: sau `process.Start()` thành công, `ErrorDataReceived +=` / `BeginErrorReadLine()` có thể ném; lúc đó chưa có `WorkerHandle` nào sở hữu process nên worker đã chạy không bị kill/dispose.
- **Vị trí**: `src/TqkLibrary.StreamRelay.Demux.FFmpeg/DemuxWorkerSupervisor.cs:122-138`.
- **Vì sao**: hiếm gặp nhưng làm rò process FFmpeg worker. Sửa: bọc từ sau `Start()` tới lúc tạo `WorkerHandle` trong try/catch, lỗi thì `Kill`/`Dispose` process rồi ném lại.
- **Ngày ghi**: 2026-12-06
