# Backlog TqkLibrary.StreamRelay

Mục `[Cao]` xếp trước. Xem việc nặng: grep `^### \[Cao\]`.

### [Vừa] Viewer được prime bằng GOP không bắt đầu bằng keyframe

- **Vấn đề**: `GopBuffer.Append` thêm cả packet không phải keyframe khi GOP chưa có keyframe nào (đầu luồng, hoặc ngay sau khi ingest mới thay ingest cũ). `TryPrime` chỉ trả false khi chưa có init, nên viewer vào lúc đó (`AddSubscriber`) được đánh dấu `Primed` với init + toàn delta frame, rồi nhận live tiếp mà không chờ keyframe.
- **Vị trí**: `src/TqkLibrary.StreamRelay.Core/GopBuffer.cs:43-59`, `src/TqkLibrary.StreamRelay.Core/StreamSession.cs:306-309`.
- **Vì sao**: decoder phía viewer nhận delta không có keyframe tham chiếu, hiện hình hỏng/xanh cho tới keyframe kế. Sửa: `Append` bỏ packet khi GOP chưa có keyframe video, hoặc `TryPrime` trả false khi snapshot rỗng/không mở đầu bằng keyframe.
- **Ngày ghi**: 2026-12-06

### [Vừa] `OpenTimeout` không có hiệu lực ở cả hai demuxer

- **Vấn đề**: in-process: `Demux_Open` chạy trong `Task.Run` và chặn trên `ByteFifo::Read` (chờ byte/EOF); token chỉ được kiểm trước khi gọi native nên hết giờ không cắt được. Out-of-process: `ReadExactAsync` nuốt `OperationCanceledException` và trả false, `OpenAsync` trả về bình thường với `Init == null`, handler vẫn chạy tiếp demux loop như chưa có gì; nếu huỷ rơi giữa một frame thì các byte đã đọc bị mất, luồng frame từ worker lệch từ đó.
- **Vị trí**: `src/TqkLibrary.StreamRelay.Demux.FFmpeg/InProcessFFmpegDemuxer.cs:39-51`, `src/TqkLibrary.StreamRelay.Demux.FFmpeg/OutOfProcessFFmpegDemuxer.cs:94-108`, `:216-221`, `src/TqkLibrary.StreamRelay.AspNetCore/RelayConnectionHandler.cs:84-88`.
- **Vì sao**: client mở ingest rồi gửi nhỏ giọt/không gửi giữ được demuxer (và slot worker) vô hạn, là kênh DoS; timeout không kết thúc ingest. Sửa: khi `openCts` hết giờ thì `CompleteInput`/kill worker và ném `TimeoutException`; không nuốt huỷ giữa frame (đánh dấu stream hỏng).
- **Ngày ghi**: 2026-11-30

### [Vừa] `DemuxWorkerSupervisor.Acquire` rò slot khi spawn worker lỗi

- **Vấn đề**: `_activeCount` được tăng trước, rồi `TakeWarmOrSpawn()` có thể ném (`Process.Start` lỗi, `Win32Exception`, hết handle) mà không có `try/catch` giảm lại.
- **Vị trí**: `src/TqkLibrary.StreamRelay.Demux.FFmpeg/DemuxWorkerSupervisor.cs:67-75`.
- **Vì sao**: mỗi lần spawn lỗi mất vĩnh viễn một slot; vài lần lỗi tạm thời là ingest bị 503 mãi tới khi restart host. Sửa: bọc `TakeWarmOrSpawn` trong try/catch, `Interlocked.Decrement` rồi ném lại.
- **Ngày ghi**: 2026-11-30

### [Vừa] Sweep idle đua với viewer mới: dùng session đã dispose

- **Vấn đề**: phần ingest đã sửa (2026-12-06: kiểm idle + `TryRemove` nay chạy dưới `_ingestLock`, `AcquireIngest` không còn nhận phải session sắp bị sweep, lease mới không bị xoá nhầm). Còn phía viewer: `TryGet` không đi qua `_ingestLock`, nên viewer có thể lấy được session ngay trước khi sweep `TryRemove` + dispose nó; truy cập `session.SessionToken` trên `CancellationTokenSource` đã dispose ném `ObjectDisposedException` trong handler.
- **Vị trí**: `src/TqkLibrary.StreamRelay.Core/StreamRegistry.cs:97-101`, `:108-139`, `src/TqkLibrary.StreamRelay.Core/StreamSession.cs:76`, `src/TqkLibrary.StreamRelay.AspNetCore/RelayConnectionHandler.cs:158`.
- **Vì sao**: viewer vào đúng lúc sweep chạy thì handler chết với exception hoặc gắn vào session đã bị gỡ. Sửa: viewer attach (TryGet + AddSubscriber) dưới cùng khoá với sweep, hoặc sweep kiểm lại `SubscriberCount` sau khi gỡ và trả session lại map.
- **Ngày ghi**: 2026-11-30

### [Vừa] GOP buffer không có trần

- **Vấn đề**: `GopBuffer.Append` chỉ xả khi gặp keyframe video; không có giới hạn số packet/byte.
- **Vị trí**: `src/TqkLibrary.StreamRelay.Core/GopBuffer.cs:43-61`.
- **Vì sao**: luồng intra-refresh / GOP vô hạn, hoặc client cố ý không gửi keyframe, làm bộ nhớ mỗi session tăng không giới hạn (DoS). Sửa: giới hạn byte/packet, vượt thì bỏ GOP và đợi keyframe.
- **Ngày ghi**: 2026-11-30

### [Vừa] stderr của worker được redirect nhưng không ai đọc

- **Vấn đề**: cả `DemuxWorkerSupervisor` lẫn `OutOfProcessFFmpegDemuxer.SpawnStandalone` đặt `RedirectStandardError = true` nhưng không có `BeginErrorReadLine`/đọc `StandardError` ở đâu. Worker native không gọi `av_log_set_callback`/`av_log_set_level`, nên log mặc định của FFmpeg (cảnh báo khi input hỏng) ghi ra stderr.
- **Vị trí**: `src/TqkLibrary.StreamRelay.Demux.FFmpeg/DemuxWorkerSupervisor.cs:105`, `src/TqkLibrary.StreamRelay.Demux.FFmpeg/OutOfProcessFFmpegDemuxer.cs:68`, `src/TqkLibrary.StreamRelay.Demux.FFmpeg.Native/Worker.cpp`.
- **Vì sao**: pipe stderr đầy (vài KB) thì worker block khi ghi log, luồng ngừng mà process vẫn sống. Nên drain stderr (vào `ILogger`) hoặc không redirect.
- **Ngày ghi**: 2026-11-30

### [Vừa] `CompleteInput` của demuxer out-of-process là sync-over-async không timeout

- **Vấn đề**: `SendCommandAsync(CmdSignalEof, ..., CancellationToken.None).GetAwaiter().GetResult()` chặn thread, chờ `_writeLock` và ghi pipe stdin không giới hạn.
- **Vị trí**: `src/TqkLibrary.StreamRelay.Demux.FFmpeg/OutOfProcessFFmpegDemuxer.cs:118-127`, gọi từ `src/TqkLibrary.StreamRelay.AspNetCore/RelayConnectionHandler.cs:136`.
- **Vì sao**: worker treo (stdin đầy, xem mục stderr) thì `finally` của pump kẹt, `HandleIngestAsync` kẹt ở `await pump` (`RelayConnectionHandler.cs:105`) nên demuxer không bao giờ dispose, slot worker không nhả. Nên có `CompleteInputAsync` với timeout, hoặc kill worker trước khi chờ.
- **Ngày ghi**: 2026-11-30

### [Vừa] Demuxer rò khi `AcceptWebSocketAsync` lỗi

- **Vấn đề**: endpoint ingest tạo demuxer (spawn worker / giữ slot capacity) TRƯỚC khi upgrade WebSocket; nếu `AcceptWebSocketAsync` ném (client huỷ giữa chừng) thì không có `try/finally` dispose demuxer, vì chỉ `HandleIngestAsync` mới dispose.
- **Vị trí**: `src/TqkLibrary.StreamRelay.AspNetCore/Extensions/StreamRelayEndpointRouteBuilderExtensions.cs:39-46`.
- **Vì sao**: mỗi lần rò là một process worker + một slot của giới hạn số worker, lâu dần ingest mới bị 503.
- **Ngày ghi**: 2026-11-30

### [Thấp] Warm pool có thể spawn vượt `WarmPoolSize`/`MaxWorkers`

- **Vấn đề**: `RefillWarmPool` được gọi 2 lần mỗi `Acquire` và mỗi lần worker dispose, mỗi lần queue một vòng lặp riêng; điều kiện `_warmCount < _warmPoolSize` và `active + warm >= max` là check-then-act không nguyên tử.
- **Vị trí**: `src/TqkLibrary.StreamRelay.Demux.FFmpeg/DemuxWorkerSupervisor.cs:126-151`.
- **Vì sao**: nhiều vòng chạy song song cùng thấy còn chỗ và cùng spawn, số process thực tế vượt cấu hình. Sửa: chỉ cho một vòng refill chạy (cờ `Interlocked`) hoặc giữ chỗ bằng `Interlocked.Increment` trước khi spawn.
- **Ngày ghi**: 2026-11-30

### [Thấp] `MapRelayView` ghi trong doc là trả 404 nhưng thực tế upgrade rồi đóng socket

- **Vấn đề**: endpoint gọi `AcceptWebSocketAsync` trước, rồi mới `HandleViewAsync` tra registry; không có stream thì đóng socket với "no such stream", không phải HTTP 404 như doc comment.
- **Vị trí**: `src/TqkLibrary.StreamRelay.AspNetCore/Extensions/StreamRelayEndpointRouteBuilderExtensions.cs:51`, `:68-73`.
- **Vì sao**: client dựa vào mã HTTP để phân biệt "chưa có stream" không nhận được 404. Sửa: `TryGet` trước khi accept, trả 404.
- **Ngày ghi**: 2026-11-30

### [Thấp] Frame từ worker không kiểm độ dài

- **Vấn đề**: `len` trong header frame và `size` trong payload packet đọc thẳng từ worker, không kiểm âm/quá lớn/vượt payload.
- **Vị trí**: `src/TqkLibrary.StreamRelay.Demux.FFmpeg/OutOfProcessFFmpegDemuxer.cs:201-202`, `:165-170`.
- **Vì sao**: worker crash giữa chừng hoặc lệch frame thì `new byte[len]` có thể cấp phát rất lớn (OOM) hoặc ném `ArgumentOutOfRangeException` không mong đợi thay vì kết thúc luồng gọn gàng.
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
