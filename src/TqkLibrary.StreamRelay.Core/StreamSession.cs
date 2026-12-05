using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using TqkLibrary.StreamRelay.Enums;
using TqkLibrary.StreamRelay.Interfaces;
using TqkLibrary.StreamRelay.Models;

namespace TqkLibrary.StreamRelay
{
    /// <summary>
    /// One live stream: a single producer (the demux loop that pulls <see cref="RelayPacket"/>s out of an
    /// <see cref="IStreamDemuxer"/>) fanning out to N subscribers. Packets are retained once in a
    /// <see cref="GopBuffer"/> and shared zero-copy via <see cref="Buffers.RefCountedBuffer"/> ref counting.
    /// </summary>
    /// <remarks>
    /// Threading model:
    /// <list type="bullet">
    /// <item>Exactly one demux loop (started by <see cref="RunDemuxLoopAsync"/>) publishes packets. Every
    /// write to the GOP buffer and to subscriber channels (including the immediate prime done by
    /// <see cref="AddSubscriber"/>) is serialized by an internal write lock.</item>
    /// <item><see cref="AddSubscriber"/>/<see cref="RemoveSubscriber"/> mutate the subscriber set under a
    /// short lock; the demux loop snapshots the set per publish.</item>
    /// <item>Each subscriber is drained by exactly one external send loop (one per connection), most simply
    /// via <see cref="WriteToSinkAsync"/>; that loop owns releasing each packet after it is sent.</item>
    /// </list>
    /// Refcount ownership: a packet enqueued to a subscriber channel carries one ref owned by that
    /// subscriber. Whoever removes it from the channel (send loop on success, or this class on flush/drop)
    /// releases it.
    /// </remarks>
    public sealed partial class StreamSession : IAsyncDisposable
    {
        readonly RelaySessionOptions _options;
        readonly GopBuffer _gop = new GopBuffer();
        readonly object _subLock = new object();
        // Serializes every write to the GOP buffer and to subscriber channels (Publish fan-out vs the
        // immediate prime in AddSubscriber), plus the Primed/NeedsResync/ResyncCount bookkeeping. Without
        // it a packet already captured in a prime snapshot could also be enqueued live, or two primes could
        // interleave. Lock order: _writeLock -> _subLock (never the reverse).
        readonly object _writeLock = new object();
        readonly Dictionary<Guid, Subscriber> _subscribers = new Dictionary<Guid, Subscriber>();
        readonly CancellationTokenSource _cts = new CancellationTokenSource();
        // Captured up front: CancellationTokenSource.Token throws once the source is disposed, and a viewer
        // can still look the session up (TryGet) right before an idle sweep disposes it.
        readonly CancellationToken _sessionToken;

        MediaInit? _init;
        // Bumped (under _writeLock) each time a new ingest takes over this session; a demux loop only
        // publishes / ends the session while its generation is current.
        long _ingestGeneration;
        volatile bool _ended;
        long _lastActivityTicks;
        int _disposed;

        public StreamSession(Guid streamId, RelaySessionOptions? options = null)
        {
            StreamId = streamId;
            _options = (options ?? new RelaySessionOptions()).Normalized();
            _sessionToken = _cts.Token;
            Touch();
        }

        /// <summary>Stream identifier shared by the ingest device and all viewers.</summary>
        public Guid StreamId { get; }

        /// <summary>The media init discovered when the container was opened; null until the demuxer opens.</summary>
        public MediaInit? Init => _init;

        /// <summary>True once ingest has finished or the session faulted; viewers get a completion signal.</summary>
        public bool IsEnded => _ended;

        /// <summary>Current number of attached viewers.</summary>
        public int SubscriberCount
        {
            get { lock (_subLock) return _subscribers.Count; }
        }

        /// <summary>Token cancelled when the session is disposed; used to stop the demux loop. Safe to read after disposal.</summary>
        public CancellationToken SessionToken => _sessionToken;

        /// <summary>UTC ticks of the last ingest/subscriber activity, for idle GC.</summary>
        public long LastActivityTicks => Interlocked.Read(ref _lastActivityTicks);

        void Touch() => Interlocked.Exchange(ref _lastActivityTicks, DateTime.UtcNow.Ticks);

        // -----------------------------------------------------------------------------------------------
        // Producer side: the demux loop.
        // -----------------------------------------------------------------------------------------------

        /// <summary>
        /// Drive the demux loop until end of stream, cancellation, or fault. The demuxer must already be
        /// open (its <see cref="IStreamDemuxer.Init"/> populated) and have bytes flowing in on another task;
        /// this method does not own writing bytes into the demuxer — the ingest connection does.
        /// </summary>
        /// <remarks>
        /// Bound to the ingest generation current at call time. When ingest goes through
        /// <see cref="StreamRegistry.AcquireIngest"/>, prefer <see cref="IngestLease.RunDemuxLoopAsync"/>, which
        /// is bound to the lease's own generation.
        /// </remarks>
        public Task RunDemuxLoopAsync(IStreamDemuxer demuxer, CancellationToken cancellationToken)
            => RunDemuxLoopCoreAsync(demuxer, Interlocked.Read(ref _ingestGeneration), cancellationToken);

        internal async Task RunDemuxLoopCoreAsync(IStreamDemuxer demuxer, long generation, CancellationToken cancellationToken)
        {
            if (demuxer == null) throw new ArgumentNullException(nameof(demuxer));

            using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _sessionToken);
            CancellationToken token = linked.Token;

            try
            {
                if (demuxer.Init != null && !TrySetInit(demuxer.Init, generation))
                    return;

                while (!token.IsCancellationRequested)
                {
                    RelayPacket? packet = await demuxer.ReadPacketAsync(token).ConfigureAwait(false);
                    if (packet == null)
                        break; // end of stream

                    bool published;
                    lock (_writeLock)
                    {
                        published = generation == _ingestGeneration;
                        if (published)
                        {
                            if (_init == null && demuxer.Init != null)
                                SetInitLocked(demuxer.Init);
                            PublishLocked(packet);
                        }
                    }
                    packet.Release(); // release the ref returned by the demuxer
                    if (!published)
                        break; // superseded by a newer ingest
                    Touch();
                }
            }
            finally
            {
                // A superseded loop must not end the session the newer ingest is now feeding.
                lock (_writeLock)
                {
                    if (generation == _ingestGeneration)
                        MarkEnded();
                }
            }
        }

        /// <summary>True if <paramref name="generation"/> is the ingest currently allowed to publish.</summary>
        internal bool IsCurrentIngest(long generation) => Interlocked.Read(ref _ingestGeneration) == generation;

        /// <summary>
        /// Hand the session to a new ingest: later publishes from older generations are ignored, the GOP and
        /// init of the previous producer are dropped, every viewer's queue is flushed, and every viewer resyncs from the new ingest's first
        /// keyframe. Returns the new generation. Returns null if the session already ended.
        /// </summary>
        internal long? BeginIngest()
        {
            lock (_writeLock)
            {
                if (_ended)
                    return null;
                long generation = Interlocked.Increment(ref _ingestGeneration);
                if (generation > 1)
                {
                    // Replacing a live ingest: the old stream's GOP/init must not be mixed with the new one.
                    _init = null;
                    _gop.Reset();
                    Subscriber[] subs;
                    lock (_subLock)
                    {
                        subs = new Subscriber[_subscribers.Count];
                        _subscribers.Values.CopyTo(subs, 0);
                    }
                    foreach (Subscriber sub in subs)
                    {
                        // Drop the old ingest's tail so the viewer does not play it before the new init.
                        FlushChannel(sub);
                        sub.Primed = false;
                        sub.NeedsResync = true;
                    }
                }
                Touch();
                return generation;
            }
        }

        /// <summary>End the session on behalf of an ingest, only if that ingest is still the current one.</summary>
        internal void EndIngest(long generation)
        {
            lock (_writeLock)
            {
                if (generation == _ingestGeneration)
                    MarkEnded();
            }
        }

        bool TrySetInit(MediaInit init, long generation)
        {
            lock (_writeLock)
            {
                if (generation != _ingestGeneration)
                    return false;
                SetInitLocked(init);
                return true;
            }
        }

        /// <summary>Record (or replace) the media init and propagate it to the GOP buffer.</summary>
        public void SetInit(MediaInit init)
        {
            if (init == null) throw new ArgumentNullException(nameof(init));
            lock (_writeLock)
                SetInitLocked(init);
        }

        void SetInitLocked(MediaInit init)
        {
            _init = init;
            _gop.SetInit(init);
            Touch();
        }

        /// <summary>
        /// Append a packet to the GOP buffer and fan it out to every subscriber. The caller keeps ownership
        /// of the reference it passed in (this method takes its own refs as needed).
        /// </summary>
        public void Publish(RelayPacket packet)
        {
            if (packet == null) throw new ArgumentNullException(nameof(packet));

            lock (_writeLock)
                PublishLocked(packet);
        }

        void PublishLocked(RelayPacket packet)
        {
            // Retain in the GOP buffer first so a resync triggered below sees this keyframe.
            _gop.Append(packet);

            Subscriber[] subs;
            lock (_subLock)
            {
                if (_subscribers.Count == 0)
                    return;
                subs = new Subscriber[_subscribers.Count];
                _subscribers.Values.CopyTo(subs, 0);
            }

            bool isKeyframe = packet.IsKeyframe;

            for (int i = 0; i < subs.Length; i++)
            {
                Subscriber sub = subs[i];
                if (sub.IsFaulted)
                    continue;

                if (!sub.Primed || sub.NeedsResync)
                {
                    // Wait for a clean entry point, then replay init + GOP (which already includes this keyframe).
                    if (!isKeyframe)
                        continue;
                    if (TryPrime(sub))
                    {
                        sub.Primed = true;
                        sub.NeedsResync = false;
                    }
                    continue;
                }

                EnqueueLive(sub, packet);
            }
        }

        /// <summary>Enqueue one live packet to a primed subscriber; on backpressure, schedule a resync.</summary>
        void EnqueueLive(Subscriber sub, RelayPacket packet)
        {
            // The channel itself is unbounded; the backpressure limit is enforced here so a prime may exceed
            // the configured capacity (see TryPrime). Writes are serialized by _writeLock, so Count can only
            // shrink (reader side) between this check and the write.
            if (sub.Channel.Reader.Count < sub.QueueLimit)
            {
                RelayPacket retained = packet.AddRef();
                if (sub.Channel.Writer.TryWrite(SubscriberMessage.ForPacket(retained)))
                    return;
                retained.Release(); // channel completed (viewer removed / session ended)
                if (sub.IsFaulted)
                    return;
            }

            // Queue full -> slow client. Drop everything queued and resync from the next keyframe.
            FlushChannel(sub);

            if (_options.MaxResyncBeforeDrop > 0 && ++sub.ResyncCount > _options.MaxResyncBeforeDrop)
            {
                DropSubscriber(sub);
                return;
            }

            sub.Primed = false;
            sub.NeedsResync = true;
        }

        /// <summary>
        /// Stage init + the current GOP for a subscriber so it (re)enters at a keyframe. Returns false if no
        /// init or keyframe-anchored GOP exists yet (caller retries on next keyframe) or the channel is already completed. The
        /// whole GOP is always staged even when it is longer than
        /// <see cref="RelaySessionOptions.SubscriberChannelCapacity"/>; the live backpressure limit is then
        /// raised to capacity + the staged backlog so the viewer is not immediately treated as slow.
        /// </summary>
        bool TryPrime(Subscriber sub)
        {
            GopSnapshot? snapshot = _gop.Snapshot();
            if (snapshot == null)
                return false;
            if (snapshot.Packets.Count == 0)
            {
                // Init known but no keyframe yet: priming now would let the following deltas go live
                // without a reference frame. Wait for the keyframe instead.
                snapshot.Release();
                return false;
            }

            // Drop any stale queued items first so the replay is clean.
            FlushChannel(sub);

            if (!sub.Channel.Writer.TryWrite(SubscriberMessage.ForInit(snapshot.Init)))
            {
                snapshot.Release();
                return false;
            }

            for (int i = 0; i < snapshot.Packets.Count; i++)
            {
                // Each snapshot packet already carries a ref for us; hand that ref to the channel.
                if (!sub.Channel.Writer.TryWrite(SubscriberMessage.ForPacket(snapshot.Packets[i])))
                {
                    // Only possible if the channel was completed meanwhile: release the remaining snapshot
                    // refs and flush the partial replay so no truncated GOP stays queued.
                    for (int j = i; j < snapshot.Packets.Count; j++)
                        snapshot.Packets[j].Release();
                    FlushChannel(sub);
                    return false;
                }
            }

            sub.QueueLimit = _options.SubscriberChannelCapacity + snapshot.Packets.Count + 1;
            return true;
        }

        /// <summary>Release and discard every message currently queued for a subscriber.</summary>
        static void FlushChannel(Subscriber sub)
        {
            while (sub.Channel.Reader.TryRead(out SubscriberMessage queued))
            {
                if (queued.Kind == SubscriberMessageKind.Packet)
                    queued.Packet!.Release();
            }
        }

        // -----------------------------------------------------------------------------------------------
        // Consumer side: subscribers and the send loop.
        // -----------------------------------------------------------------------------------------------

        /// <summary>
        /// Attach a new viewer. If a GOP already exists the viewer is primed immediately; otherwise it is
        /// primed on the next keyframe by the demux loop. The returned <see cref="Subscriber"/> is drained
        /// by the caller's send loop (typically <see cref="WriteToSinkAsync"/>).
        /// </summary>
        public Subscriber AddSubscriber(Guid subscriberId)
        {
            // Unbounded on purpose: the capacity limit is enforced by EnqueueLive (sub.QueueLimit) so that a
            // prime can stage a GOP longer than SubscriberChannelCapacity.
            var channel = Channel.CreateUnbounded<SubscriberMessage>(new UnboundedChannelOptions
            {
                // Not single-reader: the send loop and FlushChannel (demux thread / RemoveSubscriber / dispose)
                // both read. Writes are serialized by _writeLock, but completion comes from other threads too.
                SingleReader = false,
                SingleWriter = false,
            });

            var sub = new Subscriber(subscriberId, channel)
            {
                QueueLimit = _options.SubscriberChannelCapacity,
                NeedsResync = true, // prime on the next keyframe (or immediately if a GOP already exists)
            };

            lock (_subLock)
            {
                _subscribers[subscriberId] = sub;
            }
            Touch();

            // Prime immediately if a GOP already exists, so a mid-stream joiner doesn't wait a whole GOP.
            // Under _writeLock so it cannot interleave with Publish (which may already have primed it).
            lock (_writeLock)
            {
                if (!sub.Primed && !sub.IsFaulted && TryPrime(sub))
                {
                    sub.Primed = true;
                    sub.NeedsResync = false;
                }
            }

            if (_ended)
                sub.Channel.Writer.TryComplete();

            return sub;
        }

        /// <summary>Detach a viewer, releasing every message still queued for it.</summary>
        public void RemoveSubscriber(Guid subscriberId)
        {
            Subscriber? sub;
            lock (_subLock)
            {
                if (!_subscribers.TryGetValue(subscriberId, out sub))
                    return;
                _subscribers.Remove(subscriberId);
            }
            sub.TryMarkFaulted();
            sub.Channel.Writer.TryComplete();
            FlushChannel(sub);
            Touch();
        }

        /// <summary>Forcefully drop a slow subscriber: mark faulted, complete its channel, flush its queue.</summary>
        void DropSubscriber(Subscriber sub)
        {
            lock (_subLock)
            {
                _subscribers.Remove(sub.Id);
            }
            sub.TryMarkFaulted();
            sub.Channel.Writer.TryComplete();
            FlushChannel(sub);
        }

        /// <summary>
        /// The canonical send loop for one viewer: drains the subscriber channel to a sink, sending init
        /// messages via <see cref="IPacketSink.SendInitAsync"/> and packets via
        /// <see cref="IPacketSink.SendPacketAsync"/>, releasing each packet after it is sent, and signalling
        /// completion at end of stream. Exactly one of these should run per connection.
        /// </summary>
        public async Task WriteToSinkAsync(Subscriber subscriber, IPacketSink sink, CancellationToken cancellationToken)
        {
            if (subscriber == null) throw new ArgumentNullException(nameof(subscriber));
            if (sink == null) throw new ArgumentNullException(nameof(sink));

            ChannelReader<SubscriberMessage> reader = subscriber.Reader;
            try
            {
                while (await reader.WaitToReadAsync(cancellationToken).ConfigureAwait(false))
                {
                    while (reader.TryRead(out SubscriberMessage message))
                    {
                        if (message.Kind == SubscriberMessageKind.Init)
                        {
                            await sink.SendInitAsync(message.Init!, cancellationToken).ConfigureAwait(false);
                        }
                        else
                        {
                            RelayPacket packet = message.Packet!;
                            try
                            {
                                await sink.SendPacketAsync(packet, cancellationToken).ConfigureAwait(false);
                            }
                            finally
                            {
                                packet.Release();
                            }
                        }
                    }
                }
                await sink.CompleteAsync(cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                // Drain anything still queued (e.g. on cancellation) so no buffer leaks.
                while (reader.TryRead(out SubscriberMessage leftover))
                {
                    if (leftover.Kind == SubscriberMessageKind.Packet)
                        leftover.Packet!.Release();
                }
            }
        }

        /// <summary>Mark the stream ended and complete every subscriber channel so send loops finish.</summary>
        public void MarkEnded()
        {
            _ended = true;
            Subscriber[] subs;
            lock (_subLock)
            {
                subs = new Subscriber[_subscribers.Count];
                _subscribers.Values.CopyTo(subs, 0);
            }
            for (int i = 0; i < subs.Length; i++)
                subs[i].Channel.Writer.TryComplete();
            Touch();
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            _ended = true;
            try { _cts.Cancel(); } catch { /* ignore */ }

            Subscriber[] subs;
            lock (_subLock)
            {
                subs = new Subscriber[_subscribers.Count];
                _subscribers.Values.CopyTo(subs, 0);
                _subscribers.Clear();
            }
            for (int i = 0; i < subs.Length; i++)
            {
                subs[i].TryMarkFaulted();
                subs[i].Channel.Writer.TryComplete();
                FlushChannel(subs[i]);
            }

            lock (_writeLock)
                _gop.Dispose();
            _cts.Dispose();
            await Task.CompletedTask.ConfigureAwait(false);
        }
    }
}
