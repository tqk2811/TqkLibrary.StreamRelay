# Backlog TqkLibrary.StreamRelay

Mục `[Cao]` xếp trước. Xem việc nặng: grep `^### \[Cao\]`.

### [Cao] Channel của subscriber khai `SingleReader`/`SingleWriter` nhưng bị đọc/ghi từ nhiều thread

- **Vấn đề**: channel tạo với `SingleReader = true, SingleWriter = true`. Nhưng ghi xảy ra cả ở thread demux (`Publish` → `EnqueueLive`/`TryPrime`) lẫn thread gọi `AddSubscriber` (`TryPrime` ngay sau khi thêm vào dictionary, lúc `Publish` có thể đang chạy với cùng subscriber). Đọc xảy ra ở `WriteToSinkAsync` (thread viewer) đồng thời với `FlushChannel` từ thread demux (`EnqueueLive`, `TryPrime`) và từ `RemoveSubscriber`/`DisposeAsync`. Cờ `Primed`/`NeedsResync` cũng bị ghi từ hai thread không khoá.
- **Vị trí**: `src/TqkLibrary.StreamRelay.Core/StreamSession.cs:242-267`, `:157-161`, `:170-188`, `:224-231`, `:276-289`.
- **Vì sao**: bản channel tối ưu single-reader/single-writer không an toàn khi dùng đồng thời; có thể mất/nhân đôi message, dẫn tới `RefCountedBuffer.Release()` hai lần (trả mảng về `ArrayPool` khi viewer khác còn đọc → gửi dữ liệu hỏng) hoặc rò buffer; AddSubscriber đua với Publish còn có thể đẩy init + GOP hai lần. Cần bỏ hai cờ Single* hoặc đưa mọi thao tác lên một thread/khoá theo subscriber.
- **Ngày ghi**: 2026-11-30

### [Cao] Hai ingest cùng `streamId` chạy chung một session, và session đã kết thúc không dùng lại được

- **Vấn đề**: `GetOrCreateForIngest` không từ chối ingest thứ hai đang hoạt động; `_activeIngests` là `HashSet` nên ingest nào kết thúc trước cũng xoá cờ và gọi `MarkEnded()` trong khi ingest kia vẫn chạy. Ngược lại, thiết bị kết nối lại với cùng id sau khi ingest cũ kết thúc thì nhận lại session đã `_ended = true` (không bao giờ reset), nên viewer mới vào bị `TryComplete` ngay ở `AddSubscriber`.
- **Vị trí**: `src/TqkLibrary.StreamRelay.Core/StreamRegistry.cs:39-55`, `src/TqkLibrary.StreamRelay.Core/StreamSession.cs:269-270`, `:353-365`.
- **Vì sao**: hai vòng demux cùng `Publish` vào một session trộn hai luồng video và làm trầm trọng race ở mục trên; endpoint ingest không có xác thực mặc định nên ai biết GUID cũng chen được luồng. Reconnect thì viewer xem không được cho tới khi sweep idle xoá session.
- **Ngày ghi**: 2026-11-30

### [Cao] GOP dài hơn `SubscriberChannelCapacity` thì viewer không bao giờ được prime

- **Vấn đề**: `TryPrime` phải ghi init + toàn bộ GOP hiện tại vào channel trong một lượt; GOP có nhiều packet hơn sức chứa (mặc định 256) thì luôn trả false, viewer chờ keyframe sau rồi lại fail, mãi mãi không nhận live. Lần fail còn để lại init + một phần GOP trong channel (không flush), viewer nhận một đoạn GOP cụt. Lần fail này cũng không tính vào `ResyncCount` nên viewer treo vô hạn.
- **Vị trí**: `src/TqkLibrary.StreamRelay.Core/StreamSession.cs:194-221`, `src/TqkLibrary.StreamRelay.Core/Models/RelaySessionOptions.cs:15`.
- **Vì sao**: encoder phổ biến (x264 mặc định keyint 250 ở 25fps, cộng packet audio) cho GOP ~400 packet > 256, nên dùng bình thường viewer chỉ thấy màn hình đen. Sửa: cho phép prime vượt capacity (ghi GOP vào hàng đợi không giới hạn riêng, hoặc capacity động = max(cấu hình, cỡ GOP + dư)), và flush khi prime dở.
- **Ngày ghi**: 2026-11-30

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

### [Vừa] Sweep idle đua với ingest/viewer mới: dùng session đã dispose

- **Vấn đề**: `SweepIdleAsync` kiểm `HasActiveIngest` + `SubscriberCount` rồi mới `TryRemove`, không giữ khoá xuyên suốt. Giữa hai bước, `GetOrCreateForIngest` có thể trả đúng session đó (và thêm cờ ingest, rồi sweep `Remove` mất cờ), hoặc viewer `TryGet` được nó; sau đó session bị dispose. Truy cập `session.SessionToken` trên `CancellationTokenSource` đã dispose ném `ObjectDisposedException` ngay trong handler.
- **Vị trí**: `src/TqkLibrary.StreamRelay.Core/StreamRegistry.cs:39-45`, `:86-98`, `src/TqkLibrary.StreamRelay.Core/StreamSession.cs:67`, `src/TqkLibrary.StreamRelay.AspNetCore/RelayConnectionHandler.cs:76`, `:157`.
- **Vì sao**: thiết bị kết nối lại đúng lúc sweep chạy thì ingest chết với exception, hoặc đẩy vào session đã bị gỡ khỏi registry (viewer không tìm thấy). Sửa: thực hiện kiểm idle + remove dưới `_ingestLock` và để `GetOrCreateForIngest` tạo session mới nếu session lấy được đã dispose.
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
