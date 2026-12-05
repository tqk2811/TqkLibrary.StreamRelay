using System;
using System.Threading;
using System.Threading.Tasks;
using TqkLibrary.StreamRelay.Models;
using Xunit;

namespace TqkLibrary.StreamRelay.Test
{
    public class StreamRegistryTests
    {
        [Fact]
        public void AcquireIngest_WhileActive_ReplacesOldIngest_AndOldReleaseDoesNotEndSession()
        {
            // Regression: two ingests shared one session and whichever finished first ended it.
            using var scope = new RegistryScope(new RelaySessionOptions());
            StreamRegistry registry = scope.Registry;

            Guid id = Guid.NewGuid();
            IngestLease first = registry.AcquireIngest(id);
            StreamSession.Subscriber viewer = first.Session.AddSubscriber(Guid.NewGuid());
            IngestLease second = registry.AcquireIngest(id);

            Assert.Same(first.Session, second.Session); // session + viewers kept
            Assert.Equal(1, registry.Count);
            Assert.True(first.Token.IsCancellationRequested);
            Assert.True(first.IsSuperseded);
            Assert.False(second.Token.IsCancellationRequested);

            first.Dispose(); // old ingest finishing late
            Assert.False(second.Session.IsEnded);
            Assert.False(viewer.Reader.Completion.IsCompleted);

            second.Dispose();
            Assert.True(second.Session.IsEnded);
        }

        [Fact]
        public void AcquireIngest_AfterSessionEnded_CreatesFreshSession()
        {
            // Regression: a reconnecting device got the ended session back, so new viewers completed at once.
            using var scope = new RegistryScope(new RelaySessionOptions());
            StreamRegistry registry = scope.Registry;

            Guid id = Guid.NewGuid();
            IngestLease first = registry.AcquireIngest(id);
            StreamSession oldSession = first.Session;
            first.Dispose();
            Assert.True(oldSession.IsEnded);

            using IngestLease second = registry.AcquireIngest(id);
            Assert.NotSame(oldSession, second.Session);
            Assert.False(second.Session.IsEnded);
            Assert.True(registry.TryGet(id, out StreamSession current));
            Assert.Same(second.Session, current);

            StreamSession.Subscriber viewer = current.AddSubscriber(Guid.NewGuid());
            Assert.False(viewer.Reader.Completion.IsCompleted);
        }

        [Fact]
        public async Task SupersededDemuxLoop_StopsPublishing_AndDoesNotEndSession()
        {
            await using var registry = new StreamRegistry(new RelaySessionOptions());
            Guid id = Guid.NewGuid();
            MediaInit init = Fakes.TestPacketFactory.VideoInit();

            IngestLease first = registry.AcquireIngest(id);
            var oldDemuxer = new Fakes.FakeStreamDemuxer(init);
            Task oldLoop = first.RunDemuxLoopAsync(oldDemuxer, CancellationToken.None);
            oldDemuxer.Produce(Fakes.TestPacketFactory.Packet(0, true, 0));

            using IngestLease second = registry.AcquireIngest(id);
            StreamSession.Subscriber viewer = second.Session.AddSubscriber(Guid.NewGuid());

            // A late packet from the replaced device must not reach viewers, and its loop end must not end the session.
            oldDemuxer.Produce(Fakes.TestPacketFactory.Packet(0, true, 999));
            oldDemuxer.Finish();
            await oldLoop;
            Assert.False(second.Session.IsEnded);

            var newDemuxer = new Fakes.FakeStreamDemuxer(init);
            Task newLoop = second.RunDemuxLoopAsync(newDemuxer, CancellationToken.None);
            newDemuxer.Produce(Fakes.TestPacketFactory.Packet(0, true, 5));
            newDemuxer.Finish();
            await newLoop;

            var pts = new System.Collections.Generic.List<long>();
            while (viewer.Reader.TryRead(out SubscriberMessage message))
            {
                if (message.Kind == Enums.SubscriberMessageKind.Packet)
                {
                    pts.Add(message.Packet!.Pts);
                    message.Packet.Release();
                }
            }
            Assert.Equal(new long[] { 5 }, pts);
            Assert.True(second.Session.IsEnded); // the current ingest ending does end it
        }

        [Fact]
        public void TryGet_ReturnsFalse_WhenNoStream()
        {
            using var scope = new RegistryScope(new RelaySessionOptions());
            Assert.False(scope.Registry.TryGet(Guid.NewGuid(), out _));
        }

        [Fact]
        public async Task SweepIdle_RemovesEndedIdleSession_WithNoViewers()
        {
            var options = new RelaySessionOptions { IdleTimeout = TimeSpan.FromMilliseconds(50) };
            await using var registry = new StreamRegistry(options);

            Guid id = Guid.NewGuid();
            registry.AcquireIngest(id).Dispose(); // ingest done -> session may be GC'd once idle

            await Task.Delay(120); // exceed idle timeout
            int removed = await registry.SweepIdleAsync();

            Assert.Equal(1, removed);
            Assert.Equal(0, registry.Count);
            Assert.False(registry.TryGet(id, out _));
        }

        [Fact]
        public async Task SweepIdle_KeepsSession_WhileIngestActive()
        {
            var options = new RelaySessionOptions { IdleTimeout = TimeSpan.FromMilliseconds(50) };
            await using var registry = new StreamRegistry(options);

            Guid id = Guid.NewGuid();
            registry.AcquireIngest(id); // active ingest, never released

            await Task.Delay(120);
            int removed = await registry.SweepIdleAsync();

            Assert.Equal(0, removed);
            Assert.Equal(1, registry.Count);
        }

        [Fact]
        public async Task SweepIdle_KeepsSession_WhileViewersAttached()
        {
            var options = new RelaySessionOptions { IdleTimeout = TimeSpan.FromMilliseconds(50) };
            await using var registry = new StreamRegistry(options);

            Guid id = Guid.NewGuid();
            IngestLease lease = registry.AcquireIngest(id);
            lease.Session.AddSubscriber(Guid.NewGuid());
            lease.Dispose(); // ingest gone but a viewer remains

            await Task.Delay(120);
            int removed = await registry.SweepIdleAsync();

            Assert.Equal(0, removed); // viewer keeps it alive
            Assert.Equal(1, registry.Count);
        }

        [Fact]
        public async Task SweepIdle_RacingAcquireIngest_DoesNotDropNewLease()
        {
            // Regression: the sweep removed the ended session, then deleted _activeIngests[id] by key, wiping
            // the lease a concurrent AcquireIngest had just created for the fresh session of the same id.
            var options = new RelaySessionOptions { IdleTimeout = TimeSpan.FromMilliseconds(50) };
            await using var registry = new StreamRegistry(options);

            Guid id = Guid.NewGuid();
            registry.AcquireIngest(id).Dispose(); // ended session, idle once the timeout passes
            await Task.Delay(120);

            IngestLease? fresh = null;
            registry.OnSweptSessionRemoved = key => fresh ??= registry.AcquireIngest(key);
            Assert.Equal(1, await registry.SweepIdleAsync());
            registry.OnSweptSessionRemoved = null;

            Assert.NotNull(fresh);
            IngestLease third = registry.AcquireIngest(id); // must still supersede the fresh lease
            Assert.True(fresh!.Token.IsCancellationRequested);
            Assert.True(fresh.IsSuperseded);

            third.Dispose(); // active lease -> ends the session
            Assert.True(third.Session.IsEnded);
            fresh.Dispose();
        }

        [Fact]
        public void AcquireIngest_AfterSessionEndedWithoutRelease_MarksOldLeaseSuperseded()
        {
            // Regression: when the old lease's session had ended (demux finished, lease not yet disposed) the
            // registry replaced the session; the old lease's token was cancelled but IsSuperseded stayed false.
            using var scope = new RegistryScope(new RelaySessionOptions());
            StreamRegistry registry = scope.Registry;

            Guid id = Guid.NewGuid();
            IngestLease first = registry.AcquireIngest(id);
            first.Session.MarkEnded(); // e.g. the demux loop reached end of stream

            using IngestLease second = registry.AcquireIngest(id);
            Assert.NotSame(first.Session, second.Session);
            Assert.True(first.Token.IsCancellationRequested);
            Assert.True(first.IsSuperseded);
            Assert.False(second.IsSuperseded);

            first.Dispose();
            Assert.False(second.Session.IsEnded);
        }

        /// <summary>Disposable wrapper so synchronous tests can use a registry without async-using.</summary>
        sealed class RegistryScope : IDisposable
        {
            public StreamRegistry Registry { get; }
            public RegistryScope(RelaySessionOptions options) => Registry = new StreamRegistry(options);
            public void Dispose() => Registry.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
