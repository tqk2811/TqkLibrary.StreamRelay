using System;
using System.Buffers.Binary;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using TqkLibrary.StreamRelay.Buffers;
using TqkLibrary.StreamRelay.Demux.FFmpeg.Helpers;
using TqkLibrary.StreamRelay.Demux.FFmpeg.Process;
using TqkLibrary.StreamRelay.Interfaces;
using TqkLibrary.StreamRelay.Models;
using SysProcess = System.Diagnostics.Process;

namespace TqkLibrary.StreamRelay.Demux.FFmpeg
{
    /// <summary>
    /// Out-of-process FFmpeg demuxer: drives a native worker process over stdin/stdout with the
    /// length-prefixed protocol in <c>Worker.cpp</c>. A worker crash (corrupt/hostile stream) takes down only
    /// that process; the host and other streams keep running. The worker is normally supplied by
    /// <see cref="DemuxWorkerSupervisor"/> (cap + warm pool + OS orphan protection); a standalone constructor
    /// spawns its own worker for tests/simple hosts.
    /// </summary>
    public sealed class OutOfProcessFFmpegDemuxer : IStreamDemuxer
    {
        // Host -> worker commands.
        const byte CmdPushBytes = 1;
        const byte CmdSignalEof = 2;
        const byte CmdOpen = 3;
        // Worker -> host frame types.
        const byte TypeInit = 1;
        const byte TypePacket = 2;
        const byte TypeEof = 3;
        const byte TypeError = 4;
        // Upper bound for one worker frame; anything larger means the stream from the worker is corrupt.
        const int MaxFrameLength = 64 * 1024 * 1024;
        // [i32 streamIndex][u8 keyframe][i64 pts][i64 dts][i32 duration][i32 size]
        const int PacketHeaderLength = 4 + 1 + 8 + 8 + 4 + 4;
        // How long CompleteInput waits for the EOF command to reach a worker before killing it.
        static readonly TimeSpan CompleteInputTimeout = TimeSpan.FromSeconds(5);

        readonly WorkerHandle _worker;
        readonly Stream _toWorker;
        readonly Stream _fromWorker;
        readonly SemaphoreSlim _writeLock = new SemaphoreSlim(1, 1);

        MediaInit? _init;
        int _disposed;
        bool _openSent;
        // Set once the worker->host byte stream can no longer be trusted (a read was cancelled or failed
        // mid-way, or a frame header was invalid); every later read reports end of stream.
        volatile bool _broken;

        /// <summary>Drive a worker supplied by the supervisor (preferred path).</summary>
        public OutOfProcessFFmpegDemuxer(WorkerHandle worker)
        {
            _worker = worker ?? throw new ArgumentNullException(nameof(worker));
            _toWorker = worker.Input;
            _fromWorker = worker.Output;
        }

        /// <summary>Spawn a standalone worker (no supervisor); used by tests/simple hosts.</summary>
        public OutOfProcessFFmpegDemuxer(string? formatName, string workerPath, string[]? nativeSearchDirectories = null)
            : this(SpawnStandalone(formatName, workerPath))
        {
        }

        static WorkerHandle SpawnStandalone(string? formatName, string workerPath)
        {
            if (string.IsNullOrEmpty(workerPath) || !File.Exists(workerPath))
                throw new FileNotFoundException("Demux worker executable not found.", workerPath);

            var psi = new ProcessStartInfo
            {
                FileName = workerPath,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetDirectoryName(workerPath) ?? Environment.CurrentDirectory,
            };
            if (!string.IsNullOrEmpty(formatName))
                psi.ArgumentList.Add(formatName!);

            var process = new SysProcess { StartInfo = psi, EnableRaisingEvents = true };
            if (!process.Start())
                throw new InvalidOperationException("Failed to start the demux worker process.");
            // stderr is redirected (keeps FFmpeg's log off the host console) and must be drained: a full
            // pipe would block the worker on its next log write and stall the stream.
            process.ErrorDataReceived += static (_, _) => { };
            process.BeginErrorReadLine();
            return new WorkerHandle(process);
        }

        public MediaInit? Init => _init;

        public async Task OpenAsync(CancellationToken cancellationToken)
        {
            if (!_openSent)
            {
                _openSent = true;
                await SendCommandAsync(CmdOpen, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
            }

            // Drive the reader until the Init frame arrives (the worker emits it right after Open succeeds).
            // The same sequential stream is then read by ReadPacketAsync for the packets that follow.
            while (true)
            {
                (byte type, byte[] payload)? frame = await ReadFrameAsync(cancellationToken).ConfigureAwait(false);
                if (frame == null)
                {
                    // Timed out / cancelled: surface it so the caller ends the ingest instead of running on
                    // with a null Init.
                    cancellationToken.ThrowIfCancellationRequested();
                    return; // worker closed/crashed before init
                }
                (byte type, byte[] payload) = frame.Value;
                if (type == TypeInit)
                {
                    _init = WorkerInitSerializer.Deserialize(payload);
                    return;
                }
                if (type == TypeError || type == TypeEof)
                    return; // open failed; Init stays null, ingest ends
                // Ignore any stray frame and keep waiting for Init.
            }
        }

        public async ValueTask WriteAsync(ReadOnlyMemory<byte> containerBytes, CancellationToken cancellationToken)
        {
            if (containerBytes.IsEmpty || Volatile.Read(ref _disposed) != 0)
                return;
            await SendCommandAsync(CmdPushBytes, containerBytes, cancellationToken).ConfigureAwait(false);
        }

        public void CompleteInput()
        {
            if (Volatile.Read(ref _disposed) != 0)
                return;
            // Bounded: a hung worker (stdin pipe full) must not block the caller (the ingest pump's finally)
            // forever, or the demuxer is never disposed and the worker slot never released.
            // The token must outlive the Wait deadline: if it fired first, the cancelled write would make Wait throw
            // and the catch below would skip the kill, so a hung worker would survive past the timeout.
            using var cts = new CancellationTokenSource(CompleteInputTimeout + CompleteInputTimeout);
            Task send = SendCommandAsync(CmdSignalEof, ReadOnlyMemory<byte>.Empty, cts.Token);
            bool completed;
            try
            {
                completed = send.Wait(CompleteInputTimeout);
            }
            catch
            {
                return; // worker may already be gone
            }
            if (!completed)
            {
                // Pipe writes may ignore the token; killing the worker breaks the pipe and ends the stream.
                _ = send.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
                _worker.Dispose();
            }
        }

        public async ValueTask<RelayPacket?> ReadPacketAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                (byte type, byte[] payload)? frame = await ReadFrameAsync(cancellationToken).ConfigureAwait(false);
                if (frame == null)
                    return null; // worker closed / crashed -> end this stream

                (byte type, byte[] payload) = frame.Value;
                switch (type)
                {
                    case TypeInit:
                        _init ??= WorkerInitSerializer.Deserialize(payload); // late init (rare); keep reading
                        continue;
                    case TypePacket:
                        RelayPacket? packet = ParsePacket(payload);
                        if (packet == null)
                            _broken = true; // malformed packet frame: stop trusting the stream
                        return packet;
                    case TypeEof:
                    case TypeError:
                        return null;
                    default:
                        continue;
                }
            }
            return null;
        }

        static RelayPacket? ParsePacket(byte[] payload)
        {
            // [i32 streamIndex][u8 keyframe][i64 pts][i64 dts][i32 duration][i32 size][data]
            if (payload.Length < PacketHeaderLength)
                return null;
            ReadOnlySpan<byte> span = payload;
            int o = 0;
            int streamIndex = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(o, 4)); o += 4;
            bool keyframe = span[o] != 0; o += 1;
            long pts = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(o, 8)); o += 8;
            long dts = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(o, 8)); o += 8;
            int duration = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(o, 4)); o += 4;
            int size = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(o, 4)); o += 4;
            if (size < 0 || size > payload.Length - o)
                return null;

            RefCountedBuffer buffer = RefCountedBuffer.Rent(size);
            if (size > 0)
                span.Slice(o, size).CopyTo(buffer.WritableSpan);

            return new RelayPacket(streamIndex, keyframe, pts, dts, duration, buffer);
        }

        async Task SendCommandAsync(byte cmd, ReadOnlyMemory<byte> payload, CancellationToken cancellationToken)
        {
            byte[] header = new byte[5];
            header[0] = cmd;
            BinaryPrimitives.WriteInt32LittleEndian(header.AsSpan(1, 4), payload.Length);

            await _writeLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await _toWorker.WriteAsync(header, cancellationToken).ConfigureAwait(false);
                if (!payload.IsEmpty)
                    await _toWorker.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                await _toWorker.FlushAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _writeLock.Release();
            }
        }

        async Task<(byte type, byte[] payload)?> ReadFrameAsync(CancellationToken cancellationToken)
        {
            if (_broken)
                return null;
            byte[] header = new byte[5];
            if (!await ReadExactAsync(header, headerConsumed: false, cancellationToken).ConfigureAwait(false))
                return null;

            byte type = header[0];
            int len = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(1, 4));
            if (len < 0 || len > MaxFrameLength)
            {
                _broken = true; // desynchronised or crashed worker: do not allocate an arbitrary size
                return null;
            }
            byte[] payload = len > 0 ? new byte[len] : Array.Empty<byte>();
            if (len > 0 && !await ReadExactAsync(payload, headerConsumed: true, cancellationToken).ConfigureAwait(false))
                return null;
            return (type, payload);
        }

        async Task<bool> ReadExactAsync(byte[] buffer, bool headerConsumed, CancellationToken cancellationToken)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read;
                try
                {
                    read = await _fromWorker.ReadAsync(buffer.AsMemory(offset), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!headerConsumed && offset == 0)
                {
                    // Cancelled before any byte of this frame was consumed: the frame boundary is intact, so the
                    // stream stays usable. Do not mark it broken; the caller just sees "no frame".
                    return false;
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
                {
                    // Bytes of a partially read frame are lost, so the frame boundary is gone for good.
                    _broken = true;
                    return false;
                }
                if (read == 0)
                    return false; // worker closed stdout
                offset += read;
            }
            return true;
        }

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return ValueTask.CompletedTask;

            _worker.Dispose(); // kills the worker (best effort) and notifies the supervisor
            _writeLock.Dispose();
            return ValueTask.CompletedTask;
        }
    }
}
