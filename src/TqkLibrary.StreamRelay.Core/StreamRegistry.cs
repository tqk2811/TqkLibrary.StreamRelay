using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;
using TqkLibrary.StreamRelay.Models;

namespace TqkLibrary.StreamRelay
{
    /// <summary>
    /// The set of live <see cref="StreamSession"/>s keyed by stream id. An ingest device claims a session via
    /// <see cref="AcquireIngest"/> (one active ingest per stream id: a newer one replaces the older one);
    /// viewers attach via <see cref="TryGet"/>. A
    /// background sweep disposes sessions that have been ended (or idle with no ingest and no viewers) for
    /// longer than <see cref="RelaySessionOptions.IdleTimeout"/>.
    /// </summary>
    public sealed class StreamRegistry : IAsyncDisposable
    {
        readonly ConcurrentDictionary<Guid, StreamSession> _sessions = new ConcurrentDictionary<Guid, StreamSession>();
        readonly RelaySessionOptions _options;
        readonly object _ingestLock = new object();
        readonly Dictionary<Guid, IngestLease> _activeIngests = new Dictionary<Guid, IngestLease>();
        int _disposed;

        /// <summary>Test seam: invoked by <see cref="SweepIdleAsync"/> right after a swept session left the map.</summary>
        internal Action<Guid>? OnSweptSessionRemoved;

        public StreamRegistry(RelaySessionOptions? options = null)
        {
            _options = (options ?? new RelaySessionOptions()).Normalized();
        }

        /// <summary>Number of live sessions.</summary>
        public int Count => _sessions.Count;

        /// <summary>Snapshot of the current stream ids.</summary>
        public IReadOnlyCollection<Guid> StreamIds => new List<Guid>(_sessions.Keys);

        /// <summary>
        /// Claim <paramref name="streamId"/> for an ingest connection. The returned lease is the only active
        /// ingest for that id (keeping the session alive regardless of viewer count) until it is disposed or
        /// superseded:
        /// <list type="bullet">
        /// <item>If another ingest is still active for the id, it is replaced: its lease token is cancelled,
        /// its demux loop stops publishing, and the existing session and viewers are kept (viewers resync on
        /// the new ingest's first keyframe). The old ingest finishing later does not end the session.</item>
        /// <item>If the existing session has already ended, a fresh session replaces it.</item>
        /// </list>
        /// Dispose the lease when the ingest connection finishes.
        /// </summary>
        public IngestLease AcquireIngest(Guid streamId)
        {
            ThrowIfDisposed();
            IngestLease? superseded = null;
            StreamSession? endedSession = null;
            IngestLease lease;
            lock (_ingestLock)
            {
                while (true)
                {
                    StreamSession session = _sessions.GetOrAdd(streamId, id => new StreamSession(id, _options));
                    long? generation = session.BeginIngest();
                    if (generation == null)
                    {
                        // Ended (or disposed) session: replace it with a fresh one for the reconnecting device.
                        if (_sessions.TryRemove(new KeyValuePair<Guid, StreamSession>(streamId, session)))
                            endedSession = session;
                        continue;
                    }

                    lease = new IngestLease(this, session, generation.Value);
                    _activeIngests.TryGetValue(streamId, out superseded);
                    _activeIngests[streamId] = lease;
                    break;
                }
            }

            superseded?.Supersede(); // outside the lock: cancellation callbacks run synchronously
            if (endedSession != null)
                _ = endedSession.DisposeAsync().AsTask();
            return lease;
        }

        /// <summary>Called by <see cref="IngestLease.Dispose"/>: release the claim and end the session if still active.</summary>
        internal void ReleaseIngest(IngestLease lease)
        {
            lock (_ingestLock)
            {
                if (!_activeIngests.TryGetValue(lease.StreamId, out IngestLease? current) || !ReferenceEquals(current, lease))
                    return; // superseded: the newer ingest owns the session now
                _activeIngests.Remove(lease.StreamId);
            }
            lease.Session.EndIngest(lease.Generation);
        }

        /// <summary>Look up the session for a viewer; returns false if no device is streaming this id.</summary>
        public bool TryGet(Guid streamId, out StreamSession session)
        {
            ThrowIfDisposed();
            return _sessions.TryGetValue(streamId, out session!);
        }

        /// <summary>
        /// Remove and dispose sessions that are idle: no active ingest, no viewers, and last activity older
        /// than <see cref="RelaySessionOptions.IdleTimeout"/>. Returns the number removed. Call periodically
        /// (e.g. from a hosted timer) or rely on <see cref="StartIdleSweep"/>.
        /// </summary>
        public async Task<int> SweepIdleAsync()
        {
            if (_options.IdleTimeout <= TimeSpan.Zero)
                return 0;

            long cutoff = DateTime.UtcNow.Ticks - _options.IdleTimeout.Ticks;
            int removed = 0;

            foreach (KeyValuePair<Guid, StreamSession> kv in _sessions)
            {
                StreamSession session = kv.Value;
                bool swept;
                // Idle check, map removal and lease cleanup happen atomically w.r.t. AcquireIngest, so a lease
                // just created for a fresh session of the same id is never removed by key.
                lock (_ingestLock)
                {
                    // An active lease always points at the session currently mapped for its id, so "no lease
                    // for this id" means there is no lease entry left to clean up either.
                    bool idle = !_activeIngests.ContainsKey(kv.Key)
                                && session.SubscriberCount == 0
                                && session.LastActivityTicks < cutoff;
                    swept = idle && _sessions.TryRemove(new KeyValuePair<Guid, StreamSession>(kv.Key, session));
                }
                if (!swept)
                    continue;

                OnSweptSessionRemoved?.Invoke(kv.Key);
                await session.DisposeAsync().ConfigureAwait(false);
                removed++;
            }
            return removed;
        }

        /// <summary>
        /// Start a fire-and-forget loop that calls <see cref="SweepIdleAsync"/> on a fixed period until the
        /// registry is disposed. The period defaults to the idle timeout.
        /// </summary>
        public Task StartIdleSweep(TimeSpan? period = null, CancellationToken cancellationToken = default)
        {
            TimeSpan interval = period ?? (_options.IdleTimeout > TimeSpan.Zero ? _options.IdleTimeout : TimeSpan.FromSeconds(30));
            return Task.Run(async () =>
            {
                while (!cancellationToken.IsCancellationRequested && Volatile.Read(ref _disposed) == 0)
                {
                    try
                    {
                        await Task.Delay(interval, cancellationToken).ConfigureAwait(false);
                        await SweepIdleAsync().ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        break;
                    }
                    catch
                    {
                        // Never let a sweep failure kill the loop.
                    }
                }
            }, cancellationToken);
        }

        void ThrowIfDisposed()
        {
            if (Volatile.Read(ref _disposed) != 0)
                throw new ObjectDisposedException(nameof(StreamRegistry));
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;

            foreach (KeyValuePair<Guid, StreamSession> kv in _sessions)
            {
                if (_sessions.TryRemove(kv.Key, out StreamSession? session))
                    await session.DisposeAsync().ConfigureAwait(false);
            }
            _sessions.Clear();
            IngestLease[] leases;
            lock (_ingestLock)
            {
                leases = new IngestLease[_activeIngests.Count];
                _activeIngests.Values.CopyTo(leases, 0);
                _activeIngests.Clear();
            }
            foreach (IngestLease lease in leases)
                lease.Cancel();
        }
    }
}
