using System;
using System.Threading;
using System.Threading.Tasks;
using TqkLibrary.StreamRelay.Interfaces;

namespace TqkLibrary.StreamRelay
{
    /// <summary>
    /// The claim one ingest connection holds on a stream id, obtained from
    /// <see cref="StreamRegistry.AcquireIngest"/>. Only the newest lease of a stream id is active: acquiring a
    /// new one supersedes the previous lease (its <see cref="Token"/> is cancelled and its demux loop stops
    /// publishing) while the session and its viewers are kept. Disposing the active lease ends the session;
    /// disposing a superseded lease does nothing to the session.
    /// </summary>
    public sealed class IngestLease : IDisposable
    {
        readonly StreamRegistry _registry;
        readonly CancellationTokenSource _cts = new CancellationTokenSource();
        int _disposed;
        volatile bool _superseded;

        internal IngestLease(StreamRegistry registry, StreamSession session, long generation)
        {
            _registry = registry;
            Session = session;
            Generation = generation;
        }

        /// <summary>Stream identifier this lease publishes to.</summary>
        public Guid StreamId => Session.StreamId;

        /// <summary>The session this ingest publishes into.</summary>
        public StreamSession Session { get; }

        /// <summary>Cancelled when this lease is superseded by a newer ingest, disposed, or the registry is disposed.</summary>
        public CancellationToken Token => _cts.Token;

        /// <summary>True once a newer ingest for the same stream id replaced this one.</summary>
        /// <remarks>
        /// Also true when the replacement got a fresh session because this lease's session had already
        /// ended, so it cannot be derived from the session generation alone.
        /// </remarks>
        public bool IsSuperseded => _superseded || !Session.IsCurrentIngest(Generation);

        internal long Generation { get; }

        /// <summary>
        /// Run the session's demux loop on behalf of this ingest. Packets are only published while this lease
        /// is the active ingest; once superseded the loop stops without ending the session.
        /// </summary>
        public Task RunDemuxLoopAsync(IStreamDemuxer demuxer, CancellationToken cancellationToken)
            => Session.RunDemuxLoopCoreAsync(demuxer, Generation, cancellationToken);

        /// <summary>Called by the registry when a newer ingest replaces this lease.</summary>
        internal void Supersede()
        {
            _superseded = true;
            Cancel();
        }

        internal void Cancel()
        {
            try { _cts.Cancel(); } catch (ObjectDisposedException) { /* already disposed */ }
        }

        /// <summary>Release the claim. Ends the session only if this lease is still the active ingest.</summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
                return;
            _registry.ReleaseIngest(this);
            Cancel();
            _cts.Dispose();
        }
    }
}
