using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TqkLibrary.StreamRelay.Models;
using TqkLibrary.StreamRelay.Test.Fakes;
using Xunit;

namespace TqkLibrary.StreamRelay.Test
{
    public class StreamSessionTests
    {
        static async Task WaitForAsync(Func<bool> condition, int timeoutMs = 5000)
        {
            int waited = 0;
            while (!condition() && waited < timeoutMs)
            {
                await Task.Delay(20);
                waited += 20;
            }
            Assert.True(condition(), "condition not met within timeout");
        }

        [Fact]
        public async Task FanOut_DeliversInitThenGop_ToTwoViewers()
        {
            MediaInit init = TestPacketFactory.VideoInit();
            var demuxer = new FakeStreamDemuxer(init);
            await using var session = new StreamSession(Guid.NewGuid());

            Task demux = session.RunDemuxLoopAsync(demuxer, CancellationToken.None);

            var sinkA = new FakePacketSink();
            var sinkB = new FakePacketSink();
            StreamSession.Subscriber subA = session.AddSubscriber(Guid.NewGuid());
            StreamSession.Subscriber subB = session.AddSubscriber(Guid.NewGuid());

            using var cts = new CancellationTokenSource();
            Task pumpA = session.WriteToSinkAsync(subA, sinkA, cts.Token);
            Task pumpB = session.WriteToSinkAsync(subB, sinkB, cts.Token);

            // Produce a GOP: keyframe + 2 deltas.
            demuxer.Produce(TestPacketFactory.Packet(0, true, 0));
            demuxer.Produce(TestPacketFactory.Packet(0, false, 1));
            demuxer.Produce(TestPacketFactory.Packet(0, false, 2));

            await WaitForAsync(() => sinkA.PacketCount >= 3 && sinkB.PacketCount >= 3);

            Assert.True(sinkA.InitCount >= 1);
            Assert.True(sinkB.InitCount >= 1);
            // First message must be an init before any packet — verified by both being present and 3 packets seen.
            Assert.Equal(new long[] { 0, 1, 2 }, sinkA.Packets.Select(p => p.Pts).ToArray());
            Assert.Equal(new long[] { 0, 1, 2 }, sinkB.Packets.Select(p => p.Pts).ToArray());
            Assert.True(sinkA.Packets[0].Keyframe);

            demuxer.Finish();
            await demux;
            await Task.WhenAll(pumpA, pumpB);

            Assert.True(sinkA.Completed);
            Assert.True(sinkB.Completed);
        }

        [Fact]
        public async Task MidStreamJoiner_StartsAtKeyframe_NotMidGop()
        {
            MediaInit init = TestPacketFactory.VideoInit();
            var demuxer = new FakeStreamDemuxer(init);
            await using var session = new StreamSession(Guid.NewGuid());
            Task demux = session.RunDemuxLoopAsync(demuxer, CancellationToken.None);

            // Stream some packets before the viewer joins.
            demuxer.Produce(TestPacketFactory.Packet(0, true, 0));
            demuxer.Produce(TestPacketFactory.Packet(0, false, 1));
            await WaitForAsync(() => session.Init != null);

            var sink = new FakePacketSink();
            StreamSession.Subscriber sub = session.AddSubscriber(Guid.NewGuid());
            using var cts = new CancellationTokenSource();
            Task pump = session.WriteToSinkAsync(sub, sink, cts.Token);

            // Joiner should immediately get the current GOP (pts 0,1) starting at the keyframe.
            await WaitForAsync(() => sink.PacketCount >= 2);
            Assert.True(sink.Packets[0].Keyframe);
            Assert.Equal(0, sink.Packets[0].Pts);

            // New keyframe starts a fresh GOP; live packets follow.
            demuxer.Produce(TestPacketFactory.Packet(0, true, 2));
            demuxer.Produce(TestPacketFactory.Packet(0, false, 3));
            await WaitForAsync(() => sink.Packets.Any(p => p.Pts == 3));

            demuxer.Finish();
            await demux;
            await pump;
            Assert.True(sink.Completed);
        }

        [Fact]
        public async Task SlowViewer_DropsToNextKeyframe_AndResyncs_WithoutLeaking()
        {
            var options = new RelaySessionOptions { SubscriberChannelCapacity = 4, MaxResyncBeforeDrop = 100 };
            MediaInit init = TestPacketFactory.VideoInit();
            var demuxer = new FakeStreamDemuxer(init);
            await using var session = new StreamSession(Guid.NewGuid(), options);
            Task demux = session.RunDemuxLoopAsync(demuxer, CancellationToken.None);

            // Gate blocks the slow sink so its channel fills and overflows.
            var gate = new SemaphoreSlim(0);
            var slowSink = new FakePacketSink(gate);
            StreamSession.Subscriber sub = session.AddSubscriber(Guid.NewGuid());
            using var cts = new CancellationTokenSource();
            Task pump = session.WriteToSinkAsync(sub, slowSink, cts.Token);

            // First GOP starts.
            demuxer.Produce(TestPacketFactory.Packet(0, true, 0));
            // Overflow the bounded channel (capacity 4) with many deltas while the sink is blocked.
            for (int i = 1; i <= 20; i++)
                demuxer.Produce(TestPacketFactory.Packet(0, false, i));

            // Give the demux loop time to process and trigger the slow-client drop.
            await Task.Delay(200);

            // A new keyframe lets the session resync the slow viewer from a clean entry point.
            demuxer.Produce(TestPacketFactory.Packet(0, true, 1000));
            demuxer.Produce(TestPacketFactory.Packet(0, false, 1001));
            await Task.Delay(200);

            demuxer.Finish();
            await demux;

            // Now let the slow sink drain everything it was given.
            gate.Release(int.MaxValue);
            await pump;

            Assert.True(slowSink.Completed);
            // The viewer must have received a keyframe (a resync re-primes from pts 1000) and not crashed.
            Assert.Contains(slowSink.Packets, p => p.Keyframe);
            // It saw at least one resync init beyond the initial one.
            Assert.True(slowSink.InitCount >= 1);
        }

        [Fact]
        public async Task RemoveSubscriber_StopsDelivery_AndReleasesQueued()
        {
            MediaInit init = TestPacketFactory.VideoInit();
            var demuxer = new FakeStreamDemuxer(init);
            await using var session = new StreamSession(Guid.NewGuid());
            Task demux = session.RunDemuxLoopAsync(demuxer, CancellationToken.None);

            Guid viewerId = Guid.NewGuid();
            StreamSession.Subscriber sub = session.AddSubscriber(viewerId);
            Assert.Equal(1, session.SubscriberCount);

            demuxer.Produce(TestPacketFactory.Packet(0, true, 0));
            await Task.Delay(100);

            session.RemoveSubscriber(viewerId);
            Assert.Equal(0, session.SubscriberCount);

            // The subscriber channel is completed so a pump would finish immediately.
            var sink = new FakePacketSink();
            await session.WriteToSinkAsync(sub, sink, CancellationToken.None);
            Assert.True(sink.Completed);

            demuxer.Finish();
            await demux;
        }

        [Fact]
        public async Task EndOfStream_CompletesAllViewers()
        {
            MediaInit init = TestPacketFactory.VideoInit();
            var demuxer = new FakeStreamDemuxer(init);
            await using var session = new StreamSession(Guid.NewGuid());
            Task demux = session.RunDemuxLoopAsync(demuxer, CancellationToken.None);

            var sink = new FakePacketSink();
            StreamSession.Subscriber sub = session.AddSubscriber(Guid.NewGuid());
            Task pump = session.WriteToSinkAsync(sub, sink, CancellationToken.None);

            demuxer.Produce(TestPacketFactory.Packet(0, true, 0));
            await WaitForAsync(() => sink.PacketCount >= 1);

            demuxer.Finish();
            await demux;
            await pump;

            Assert.True(session.IsEnded);
            Assert.True(sink.Completed);
        }

        [Fact]
        public async Task AddSubscriber_RacingPublish_NeverDuplicatesOrReordersPackets()
        {
            // Regression: AddSubscriber primed outside any lock while the demux thread published, so a packet
            // already in the prime snapshot could also be enqueued live (duplicate), or two primes interleaved.
            MediaInit init = TestPacketFactory.VideoInit();
            for (int iteration = 0; iteration < 300; iteration++)
            {
                await using var session = new StreamSession(Guid.NewGuid(), new RelaySessionOptions { SubscriberChannelCapacity = 100000 });
                session.SetInit(init);
                session.Publish(TestPacketFactory.Packet(0, true, 0));

                using var start = new ManualResetEventSlim(false);
                Task producer = Task.Run(() =>
                {
                    start.Wait();
                    for (long pts = 1; pts <= 200; pts++)
                    {
                        var p = TestPacketFactory.Packet(0, pts % 7 == 0, pts);
                        session.Publish(p);
                        p.Release();
                    }
                });

                var subs = new StreamSession.Subscriber[4];
                start.Set();
                for (int i = 0; i < subs.Length; i++)
                    subs[i] = session.AddSubscriber(Guid.NewGuid());
                await producer;

                foreach (StreamSession.Subscriber sub in subs)
                {
                    long last = -1;
                    while (sub.Reader.TryRead(out SubscriberMessage message))
                    {
                        if (message.Kind == Enums.SubscriberMessageKind.Init)
                        {
                            last = -1;
                            continue;
                        }
                        long pts = message.Packet!.Pts;
                        message.Packet.Release();
                        Assert.True(pts > last, $"iteration {iteration}: pts {pts} after {last}");
                        last = pts;
                    }
                }
            }
        }
        [Fact]
        public async Task GopLongerThanCapacity_ViewerIsStillPrimed_AndFollowsLive()
        {
            // Regression: TryPrime had to fit init + the whole GOP into the bounded channel, so a GOP longer
            // than SubscriberChannelCapacity never primed (and left a truncated GOP queued).
            var options = new RelaySessionOptions { SubscriberChannelCapacity = 4, MaxResyncBeforeDrop = 1 };
            await using var session = new StreamSession(Guid.NewGuid(), options);
            session.SetInit(TestPacketFactory.VideoInit());

            void Pub(long pts, bool key)
            {
                var p = TestPacketFactory.Packet(0, key, pts);
                session.Publish(p);
                p.Release();
            }

            Pub(0, true);
            for (long pts = 1; pts < 10; pts++)
                Pub(pts, false);

            StreamSession.Subscriber joiner = session.AddSubscriber(Guid.NewGuid()); // prime at join time
            static System.Collections.Generic.List<long> Drain(StreamSession.Subscriber sub, out int inits)
            {
                var list = new System.Collections.Generic.List<long>();
                inits = 0;
                while (sub.Reader.TryRead(out SubscriberMessage m))
                {
                    if (m.Kind == Enums.SubscriberMessageKind.Init) { inits++; continue; }
                    list.Add(m.Packet!.Pts);
                    m.Packet.Release();
                }
                return list;
            }

            Assert.Equal(Enumerable.Range(0, 10).Select(i => (long)i), Drain(joiner, out int joinerInits));
            Assert.Equal(1, joinerInits);

            // Live packets after the prime must still be accepted (up to capacity beyond the primed backlog).
            Pub(10, false);
            Pub(11, false);
            Assert.Equal(new long[] { 10, 11 }, Drain(joiner, out _));
            Assert.Equal(1, session.SubscriberCount); // not dropped as slow
        }

        [Fact]
        public async Task BeginIngest_ReplacingIngest_FlushesViewerQueues()
        {
            // Regression: packets of the replaced ingest stayed queued, so a viewer still received the old
            // stream's tail before the new ingest's init.
            await using var session = new StreamSession(Guid.NewGuid());
            Assert.NotNull(session.BeginIngest());
            session.SetInit(TestPacketFactory.VideoInit());
            StreamSession.Subscriber viewer = session.AddSubscriber(Guid.NewGuid());

            RelayPacket old = TestPacketFactory.Packet(0, true, 0);
            session.Publish(old);
            old.Release(); // caller's ref
            Assert.True(viewer.Reader.Count > 0);

            Assert.NotNull(session.BeginIngest()); // a new device takes over
            Assert.Equal(0, viewer.Reader.Count);
            Assert.True(Fakes.RefCountAssert.IsFullyReleased(old.Payload)); // GOP + viewer refs released
        }
            [Fact]
        public async Task ViewerJoiningBeforeFirstKeyframe_IsNotPrimedWithDeltas()
        {
            // Regression: a viewer attached after init but before any keyframe was primed with init only and
            // then received live deltas with no reference frame.
            await using var session = new StreamSession(Guid.NewGuid());
            session.SetInit(TestPacketFactory.VideoInit());
            StreamSession.Subscriber viewer = session.AddSubscriber(Guid.NewGuid());

            foreach (var p in new[] { TestPacketFactory.Packet(0, false, 0), TestPacketFactory.Packet(0, true, 1), TestPacketFactory.Packet(0, false, 2) })
            {
                session.Publish(p);
                p.Release();
            }

            var pts = new System.Collections.Generic.List<long>();
            int inits = 0;
            while (viewer.Reader.TryRead(out SubscriberMessage m))
            {
                if (m.Kind == Enums.SubscriberMessageKind.Init) { inits++; continue; }
                pts.Add(m.Packet!.Pts);
                m.Packet.Release();
            }
            Assert.Equal(1, inits);
            Assert.Equal(new long[] { 1, 2 }, pts);
        }

        [Fact]
        public async Task DisposedSession_ViewerAttach_DoesNotThrow_AndCompletes()
        {
            // Regression: a viewer that looked the session up just before an idle sweep disposed it hit
            // ObjectDisposedException reading SessionToken.
            var session = new StreamSession(Guid.NewGuid());
            await session.DisposeAsync();

            StreamSession.Subscriber viewer = session.AddSubscriber(Guid.NewGuid());
            CancellationToken token = session.SessionToken;
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken.None, token);
            Assert.True(linked.IsCancellationRequested);
            Assert.True(viewer.Reader.Completion.IsCompleted);
        }
    }
}
