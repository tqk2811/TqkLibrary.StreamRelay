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
