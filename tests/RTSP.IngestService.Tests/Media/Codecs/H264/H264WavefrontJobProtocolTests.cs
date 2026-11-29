// The real encoder job protocol (Phase 8 Stage 3c): H264WavefrontJob served by the threaded pool scheduler
// (H264WavefrontScheduler) through the encoder's internal scheduler parameter (H264EncoderParallelism, every picture
// size eligible), with the probe and dependency lag of H264EncoderTestHooks. Attachment is validated on
// slot incarnation and picture generation before any picture state is touched; HasClaimableWork is a read of the
// job's own counters; the encoder's membership enforces publish/unpublish, then unpublish, slot release and owner
// deregistration; and the output equals serial coding (and therefore the accepted Stage 2 output) under helpers that
// join, leave, migrate and rejoin at unit boundaries. Deterministic checks run on the encoding thread inside the
// wavefront probe, with a scheduler whose budget is zero so no pool helper interferes; concurrency checks use real
// helpers, barriers and events, and timeouts only turn a hang into a failure.

using System.Collections.Concurrent;
using System.Diagnostics;
using RTSP.IngestService.Media.Codecs.Video.H264.Encoder;

namespace RTSP.IngestService.Tests.Media.Codecs.H264;

/// <summary>Real-job protocol, lifecycle, output and allocation tests for the pool scheduler.</summary>
[Collection(H264WavefrontTestGroup.Name)]
public sealed class H264WavefrontJobProtocolTests
{
    /// <summary>Serialises evidence appends.</summary>
    private static readonly Lock EvidenceGate = new();

    /// <summary>Bytes the current helper thread had allocated when it attached (allocation test).</summary>
    [ThreadStatic]
    private static long _threadAttachBytes;

    /// <summary>Gets the slot caps of the output matrix.</summary>
    public static TheoryData<int> Caps => [1, 2, 3, 7];

    /// <summary>Gets the perturbation seeds of the migration test; recorded so any failure reproduces.</summary>
    public static TheoryData<int> Seeds => [1, 7, 42];

    /// <summary>Attachment succeeds only for the bound incarnation and the open picture's generation, up to the cap and the job's contexts; refusals touch nothing; a detached worker can neither run nor detach again; a helper may rejoin the same picture.</summary>
    [Fact]
    public void Attach_ValidatesIncarnationGenerationAndCap()
    {
        var options = H264EncoderTestSupport.Options(96, 64);
        using var scheduler = Idle();
        H264WavefrontJob job = null!;
        var checkedPictures = 0;
        void Check(H264WavefrontPoint point, int worker, int row, int column)
        {
            if (worker != 0 || point != H264WavefrontPoint.RowClaim || row != 0)
            {
                return;
            }

            var v = job.Version;
            var g = job.Generation;
            Assert.True(v > 0, "the job is bound to its slot incarnation");
            Assert.True(job.TryAttach(v, g, 2, out var a) && a == 1, "the first attachment takes worker 1");
            Assert.True(job.TryAttach(v, g, 2, out var b) && b == 2, "the second takes worker 2");
            Assert.False(job.TryAttach(v, g, 2, out var refused), "the cap refuses a third");
            Assert.Equal(0, refused);
            Assert.False(job.TryAttach(v, g, 5, out _), "the job's two helper contexts bound a larger cap");
            job.Detach(a);
            var before = job.Workers[1];
            Assert.False(job.TryAttach(v + 1, g, 2, out _), "a later incarnation is refused");
            Assert.False(job.TryAttach(v - 1, g, 2, out _), "an earlier incarnation is refused");
            Assert.False(job.TryAttach(0, g, 2, out _), "no incarnation is refused");
            Assert.False(job.TryAttach(v, g - 1, 2, out _), "an earlier generation is refused");
            Assert.False(job.TryAttach(v, g + 1, 2, out _), "a later generation is refused");
            Assert.Equal(1, job.Attached);
            Assert.Equal(before, job.Workers[1]);
            Assert.True(job.TryAttach(v, g, 2, out var rejoined) && rejoined == 1, "a helper may rejoin the open picture on the freed worker");
            job.Detach(rejoined);
            job.Detach(b);
            Assert.Throws<InvalidOperationException>(() => job.RunUnit(b));
            Assert.Throws<InvalidOperationException>(() => job.Detach(b));
            Assert.Throws<InvalidOperationException>(() => job.RunUnit(0));
            Assert.Equal(0, job.Attached);
            checkedPictures++;
        }

        using var encoder = Encoder(options, scheduler, 2, Check);
        job = encoder.Wavefront!;
        Assert.False(job.HasClaimableWork);
        var units = new List<H264EncodedAccessUnit>();
        var actual = new List<EncodedFrame>();
        var version = job.Version;
        for (var i = 0; i < 4; i++)
        {
            using var frame = H264EncoderTestSupport.CreateFrame(SyntheticPattern.Motion, 96, 64, i);
            encoder.Encode(frame, units, cancellationToken: TestContext.Current.CancellationToken);
            actual.Add(H264EncoderTestSupport.Take(encoder, units));
            Assert.False(job.TryAttach(job.Version, job.Generation, 2, out _), "a grant replayed after the picture closed is refused");
            Assert.True(job.IsBetweenPictures);
            Assert.Equal(version, job.Version);
            Assert.Equal(i + 1, job.Generation);
            Assert.Equal(H264WavefrontMembershipState.Slot, encoder.WavefrontMembership!.State);
        }

        Assert.Equal(4, checkedPictures);
        AssertSame(Serial(options, SyntheticPattern.Motion, 4), actual);
        var generation = job.Generation;
        encoder.Dispose();
        Assert.Equal(0, job.Version);
        Assert.False(job.TryAttach(version, generation, 2, out _), "a grant after the owner left is refused");
        Finish(scheduler);
    }

    /// <summary>After unpublication, slot release and owner deregistration, the old identity attaches nowhere; the slot's next incarnation refuses it too.</summary>
    [Fact]
    public void Attach_RefusedAfterUnpublishSlotReuseAndDeregistration()
    {
        var options = H264EncoderTestSupport.Options(96, 64);
        using var scheduler = Idle(1);
        using var first = Encoder(options, scheduler, 1);
        var job1 = first.Wavefront!;
        var m1 = first.WavefrontMembership!;
        _ = H264EncoderTestSupport.EncodeAll(first, SyntheticPattern.Motion, 2);
        var (slot, v1, g1) = (m1.Slot, job1.Version, job1.Generation);
        Assert.Equal(v1, m1.Version);
        Assert.False(job1.TryAttach(v1, g1, 1, out _), "unpublished and closed");
        first.Dispose();
        Assert.Equal(H264WavefrontMembershipState.Ended, m1.State);
        Assert.Equal(0, job1.Version);
        Assert.False(job1.TryAttach(v1, g1, 1, out _), "unbound");
        Assert.False(m1.Publish(g1 + 1), "no publication after deregistration");
        Assert.False(scheduler.Inspect(a => a.GetSlot(slot).Registered));

        H264WavefrontJob job2 = null!;
        var seen = 0;
        using var second = Encoder(options, scheduler, 1, (point, worker, row, column) =>
        {
            if (worker == 0 && point == H264WavefrontPoint.RowClaim && row == 0)
            {
                Assert.False(job2.TryAttach(v1, job2.Generation, 1, out _), "the earlier incarnation of the reused slot is refused");
                Assert.True(job2.TryAttach(job2.Version, job2.Generation, 1, out var k));
                job2.Detach(k);
                seen++;
            }
        });

        job2 = second.Wavefront!;
        Assert.Equal(slot, second.WavefrontMembership!.Slot);
        Assert.True(job2.Version > v1, "the reused slot has a later incarnation");
        AssertSame(Serial(options, SyntheticPattern.Motion, 2), H264EncoderTestSupport.EncodeAll(second, SyntheticPattern.Motion, 2));
        Assert.Equal(2, seen);
        second.Dispose();
        Finish(scheduler);
    }

    /// <summary>Workers attaching with current or stale identities while the owner closes, completes and begins pictures only ever join the picture they named, and the work they do is legal and exact.</summary>
    [Fact]
    public void Attach_RacingWithdrawalNeverReachesAnotherPicture()
    {
        var options = H264EncoderTestSupport.Options(176, 112) with { SlicesPerPicture = 2, MaxReferenceFrames = 2 };
        using var scheduler = Idle(1);
        var shadow = new H264EncoderWavefrontTests.WavefrontShadow(options, legalOnly: true);
        using var requested = new ThreadLocal<long>();
        H264WavefrontJob job = null!;
        var mismatches = 0;
        using var encoder = Encoder(options, scheduler, 3, (point, worker, row, column) =>
        {
            shadow.Observe(point, worker, row, column);
            if (point == H264WavefrontPoint.HelperAttach && worker > 0 && requested.IsValueCreated && requested.Value != job.Generation)
            {
                Interlocked.Increment(ref mismatches);
            }
        });

        job = encoder.Wavefront!;
        var stop = 0;
        long accepted = 0, refused = 0;
        var failures = new ConcurrentQueue<Exception>();
        var workers = Enumerable.Range(0, 3).Select(i => new Thread(() =>
        {
            try
            {
                var random = new Random(1000 + i);
                while (Volatile.Read(ref stop) == 0)
                {
                    var g = job.Generation - (random.Next(4) == 0 ? 1 : 0);
                    requested.Value = g;
                    if (!job.TryAttach(job.Version, g, 3, out var k))
                    {
                        Interlocked.Increment(ref refused);
                        continue;
                    }

                    Interlocked.Increment(ref accepted);
                    while (job.RunUnit(k) >= 0 && random.Next(8) != 0)
                    {
                    }

                    job.Detach(k);
                }
            }
            catch (Exception e)
            {
                failures.Enqueue(e);
            }
        })).ToArray();

        foreach (var thread in workers)
        {
            thread.Start();
        }

        List<EncodedFrame> actual;
        try
        {
            actual = H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Cuts, 12);
        }
        finally
        {
            Volatile.Write(ref stop, 1);
            foreach (var thread in workers)
            {
                Assert.True(thread.Join(SchedulerLedger.Patience));
            }
        }

        Assert.True(failures.IsEmpty, string.Join(Environment.NewLine, failures));
        Assert.True(shadow.Errors.IsEmpty, string.Join("; ", shadow.Errors.Take(5)));
        Assert.Equal(12, shadow.Pictures);
        Assert.Equal(0, mismatches);
        Assert.True(accepted > 0 && refused > 0, $"accepted {accepted}, refused {refused}");
        Assert.True(shadow.HelperMacroblocks > 0, "the racing workers coded macroblocks");
        Assert.Equal(0, job.Attached);
        AssertSame(Serial(options, SyntheticPattern.Cuts, 12), actual);
        Report($"racing attach/withdrawal: 3 workers, 12 pictures, {accepted} attachments accepted, {refused} refused, {shadow.HelperMacroblocks} worker macroblocks, 0 identity mismatches, 0 shadow errors");
        encoder.Dispose();
        Finish(scheduler);
    }

    /// <summary>HasClaimableWork follows the phases: none between pictures, bands and rows while coding, none once every row is claimed and deblocking is not open, deblock rows once it is, none when exhausted; it allocates nothing and needs no progress from the owner.</summary>
    [Fact]
    public void ClaimableWork_FollowsThePictureThroughItsPhases()
    {
        var options = H264EncoderTestSupport.Options(160, 96) with { MaxReferenceFrames = 1 };
        const int Rows = 6;
        using var scheduler = Idle(1);
        H264WavefrontJob job = null!;
        var seen = new ConcurrentQueue<(long Generation, string Point, bool Claimable)>();
        long readBytes = -1;
        using var paused = new ManualResetEventSlim(false);
        using var resume = new ManualResetEventSlim(false);
        void Observe(H264WavefrontPoint point, int worker, int row, int column)
        {
            if (worker != 0)
            {
                return;
            }

            var g = job.Generation;
            switch (point)
            {
                case H264WavefrontPoint.BandClaim when row == 0:
                    seen.Enqueue((g, "band 0", job.HasClaimableWork));
                    break;
                case H264WavefrontPoint.RowClaim when row == 0:
                    seen.Enqueue((g, "row 0", job.HasClaimableWork));
                    if (g == 3)
                    {
                        var start = GC.GetAllocatedBytesForCurrentThread();
                        var any = false;
                        for (var i = 0; i < 100_000; i++)
                        {
                            any |= job.HasClaimableWork;
                        }

                        readBytes = GC.GetAllocatedBytesForCurrentThread() - start;
                        Assert.True(any);
                        paused.Set();
                        Assert.True(resume.Wait(SchedulerLedger.Patience), "resumed");
                    }

                    break;
                case H264WavefrontPoint.RowComplete when row == Rows - 1:
                    seen.Enqueue((g, "rows claimed, deblocking closed", job.HasClaimableWork));
                    break;
                case H264WavefrontPoint.DeblockStart when column == 0 && row == 0:
                    seen.Enqueue((g, "deblocking open", job.HasClaimableWork));
                    break;
                case H264WavefrontPoint.DeblockStart when column == 0 && row == Rows - 1:
                    seen.Enqueue((g, "deblock rows claimed", job.HasClaimableWork));
                    break;
            }
        }

        using var encoder = Encoder(options, scheduler, 2, Observe);
        job = encoder.Wavefront!;
        Assert.False(job.HasClaimableWork, "nothing before the first picture");
        var underLock = false;
        var reader = new Thread(() =>
        {
            Assert.True(paused.Wait(SchedulerLedger.Patience));
            underLock = scheduler.Inspect(_ => job.HasClaimableWork);
            resume.Set();
        });

        reader.Start();
        var units = new List<H264EncodedAccessUnit>();
        for (var i = 0; i < 3; i++)
        {
            using var frame = H264EncoderTestSupport.CreateFrame(SyntheticPattern.Motion, 160, 96, i);
            encoder.Encode(frame, units, cancellationToken: TestContext.Current.CancellationToken);
            units.ForEach(static u => u.Dispose());
            units.Clear();
            Assert.False(job.HasClaimableWork, "nothing once the picture completed and was withdrawn");
        }

        Assert.True(reader.Join(SchedulerLedger.Patience));
        Assert.True(underLock, "read under the scheduler lock while the owner was paused inside a picture");
        Assert.Equal(0, readBytes);
        var expected = new List<(long, string, bool)>();
        for (var g = 1; g <= 3; g++)
        {
            if (g > 1)
            {
                expected.Add((g, "band 0", true));
            }

            expected.Add((g, "row 0", true));
            expected.Add((g, "rows claimed, deblocking closed", false));
            expected.Add((g, "deblocking open", true));
            expected.Add((g, "deblock rows claimed", false));
        }

        Assert.Equal(expected, seen.ToList());

        using var cancellation = new CancellationTokenSource();
        using var cancelled = Encoder(options, scheduler, 2, (point, worker, row, column) =>
        {
            if (worker == 0 && point == H264WavefrontPoint.RowClaim && row == 2)
            {
                cancellation.Cancel();
            }
        });

        using (var frame = H264EncoderTestSupport.CreateFrame(SyntheticPattern.Motion, 160, 96, 0))
        {
            Assert.ThrowsAny<OperationCanceledException>(() => cancelled.Encode(frame, units, cancellationToken: cancellation.Token));
        }

        Assert.False(cancelled.Wavefront!.HasClaimableWork, "nothing once a cancelled picture was withdrawn");
        encoder.Dispose();
        cancelled.Dispose();
        Report($"HasClaimableWork: 100000 reads on the encoding thread allocated {readBytes} B; read under the scheduler lock while the owner was paused");
        Finish(scheduler);
    }

    /// <summary>The membership enforces its order: no slot release or deregistration while published, no deregistration while a slot is held, no publication after release or deregistration, and every step is exact-once; after leaving early the encoder codes alone with the same output.</summary>
    [Fact]
    public void Lifecycle_OrderIsEnforcedAndExactOnce()
    {
        var options = H264EncoderTestSupport.Options(96, 64);
        using var scheduler = Idle(1);
        using var other = Encoder(options, scheduler, 1);
        H264WavefrontMembership membership = null!;
        H264WavefrontJob job = null!;
        var inPicture = 0;
        using var encoder = Encoder(options, scheduler, 1, (point, worker, row, column) =>
        {
            if (worker != 0 || point != H264WavefrontPoint.RowClaim || row != 0 || membership.State != H264WavefrontMembershipState.Published)
            {
                return;
            }

            Assert.False(membership.ReleaseSlot(), "no slot release while published");
            Assert.False(membership.DeregisterOwner(), "no deregistration while published");
            Assert.False(membership.Publish(job.Generation + 1), "one publication at a time");
            Assert.True(scheduler.Inspect(a => a.GetSlot(membership.Slot).Registered));
            inPicture++;
        });

        membership = encoder.WavefrontMembership!;
        job = encoder.Wavefront!;
        Assert.Equal(H264WavefrontMembershipState.Slot, membership.State);
        Assert.Equal(WavefrontRegistrationOutcome.Registered, membership.Outcome);
        Assert.Equal(2, scheduler.Inspect(static a => a.ActiveOwners));
        var frames = H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 2);
        Assert.Equal(2, inPicture);
        Assert.Equal(H264WavefrontMembershipState.Slot, membership.State);
        Assert.False(membership.DeregisterOwner(), "no deregistration while the slot is held");

        var slot = membership.Slot;
        Assert.True(membership.ReleaseSlot());
        Assert.Equal(H264WavefrontMembershipState.Owner, membership.State);
        Assert.Equal(0, job.Version);
        Assert.False(scheduler.Inspect(a => a.GetSlot(slot).Registered));
        Assert.False(membership.ReleaseSlot(), "released once");
        Assert.False(membership.Publish(job.Generation + 1), "no publication without a slot");
        frames.AddRange(H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 2, 2));
        Assert.Equal(2, inPicture);

        Assert.True(membership.DeregisterOwner());
        Assert.Equal(H264WavefrontMembershipState.Ended, membership.State);
        Assert.False(membership.DeregisterOwner(), "deregistered once");
        Assert.False(membership.Publish(job.Generation + 1), "no publication after deregistration");
        Assert.Equal(1, scheduler.Inspect(static a => a.ActiveOwners));
        frames.AddRange(H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 2, 4));
        encoder.Dispose();
        encoder.Dispose();
        Assert.Equal(1, scheduler.Inspect(static a => a.ActiveOwners));
        Assert.Equal(H264WavefrontMembershipState.Slot, other.WavefrontMembership!.State);
        AssertSame(Serial(options, SyntheticPattern.Motion, 6), frames);

        // Reconfiguration releases the slot, then registers the new job's slot with a new incarnation; the owner stays registered.
        var membershipBefore = other.WavefrontMembership!;
        var oldJob = other.Wavefront!;
        var (oldSlot, oldVersion) = (membershipBefore.Slot, membershipBefore.Version);
        other.Reconfigure(options);
        var after = other.WavefrontMembership!;
        Assert.Same(membershipBefore, after);
        Assert.Equal(0, oldJob.Version);
        Assert.Equal(H264WavefrontMembershipState.Slot, after.State);
        Assert.True(after.Slot != oldSlot || after.Version > oldVersion);
        Assert.Equal(1, scheduler.Inspect(static a => a.ActiveOwners));
        other.Dispose();
        Assert.Equal(H264WavefrontMembershipState.Ended, after.State);
        Finish(scheduler);
    }

    /// <summary>An encoder created after shutdown, or without a free slot, codes alone with the same output and leaves nothing behind.</summary>
    [Fact]
    public void Lifecycle_NoSlotOrStoppedSchedulerCodesSerially()
    {
        var options = H264EncoderTestSupport.Options(96, 64);
        var expected = Serial(options, SyntheticPattern.Motion, 3);
        using var scheduler = new H264WavefrontScheduler(1, 2, 64, 0, 4);
        using var holder = Encoder(options, scheduler, 1);
        using var full = Encoder(options, scheduler, 1);
        Assert.Equal(WavefrontRegistrationOutcome.RegistryFull, full.WavefrontMembership!.Outcome);
        Assert.Equal(H264WavefrontMembershipState.Owner, full.WavefrontMembership.State);
        AssertSame(expected, H264EncoderTestSupport.EncodeAll(full, SyntheticPattern.Motion, 3));
        full.Dispose();
        holder.Dispose();
        scheduler.Shutdown();
        using var stopped = Encoder(options, scheduler, 1);
        Assert.Equal(WavefrontRegistrationOutcome.Stopping, stopped.WavefrontMembership!.Outcome);
        Assert.Equal(H264WavefrontMembershipState.Ended, stopped.WavefrontMembership.State);
        AssertSame(expected, H264EncoderTestSupport.EncodeAll(stopped, SyntheticPattern.Motion, 3));
        stopped.Dispose();
        Finish(scheduler);
    }

    /// <summary>Cancellation at the owner's and at helpers' points, with real helpers, drops the picture, unpublishes it and leaves no helper attached; the stream continues exactly.</summary>
    [Fact]
    public void Lifecycle_CancellationDuringPublicationLeavesNothingAttached()
    {
        var options = H264EncoderTestSupport.Options(320, 176) with { MaxReferenceFrames = 2 };
        using var scheduler = new H264WavefrontScheduler(4, 3, 64, 0, 4);
        var points = new[] { (H264WavefrontPoint.RowClaim, 0), (H264WavefrontPoint.MacroblockStart, 1), (H264WavefrontPoint.DeblockStart, 0), (H264WavefrontPoint.BandClaim, 1) };
        var cancellations = 0;
        foreach (var (point, worker) in points)
        {
            using var cancellation = new CancellationTokenSource();
            var armed = 0;
            using var encoder = Encoder(options, scheduler, 3, (p, w, row, column) =>
            {
                if (Volatile.Read(ref armed) != 0 && p == point && (worker == 0 ? w == 0 : w > 0))
                {
                    cancellation.Cancel();
                }
            });

            using var reference = new H264Encoder(options);
            var frames = H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 2);
            var expected = H264EncoderTestSupport.EncodeAll(reference, SyntheticPattern.Motion, 2);
            var units = new List<H264EncodedAccessUnit>();
            Volatile.Write(ref armed, 1);
            var index = 2;
            for (; index < 20 && !cancellation.IsCancellationRequested; index++)
            {
                using var frame = H264EncoderTestSupport.CreateFrame(SyntheticPattern.Motion, 320, 176, index);
                try
                {
                    encoder.Encode(frame, units, cancellationToken: cancellation.Token);
                    frames.Add(H264EncoderTestSupport.Take(encoder, units));
                    expected.AddRange(H264EncoderTestSupport.EncodeAll(reference, SyntheticPattern.Motion, 1, index));
                }
                catch (OperationCanceledException)
                {
                    cancellations++;
                    Assert.Empty(units);
                }

                Assert.Equal(0, encoder.Wavefront!.Attached);
                Assert.True(encoder.Wavefront.IsBetweenPictures);
                Assert.Equal(H264WavefrontMembershipState.Slot, encoder.WavefrontMembership!.State);
            }

            Volatile.Write(ref armed, 0);
            Assert.False(encoder.IsFaulted);
            frames.AddRange(H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 2, index));
            expected.AddRange(H264EncoderTestSupport.EncodeAll(reference, SyntheticPattern.Motion, 2, index));
            AssertSame(expected, frames);
            encoder.Dispose();
        }

        Assert.True(cancellations >= 3, $"{cancellations} of 4 cancellation points reached");
        Report($"cancellation during publication: {cancellations} of 4 points (owner row claim, helper macroblock, owner deblock, helper band) cancelled a picture; nothing left attached; stream exact");
        Finish(scheduler);
    }

    /// <summary>A scheduler fault retires a helper attached to a real picture while owners keep publishing: it detaches first, its pending service is discarded once, the owners' output is exact, and the other helpers keep serving.</summary>
    [Fact]
    public void Lifecycle_RetirementRacingPublication()
    {
        var options = H264EncoderTestSupport.Options(320, 176);
        var faults = new RetiringProbe();
        using var scheduler = new H264WavefrontScheduler(4, 3, 64, 0, 1, faults);
        var counter = new LaneProbe(options);
        var expected = Serial(options, SyntheticPattern.Motion, 10);
        var results = new List<EncodedFrame>[2];
        var failures = new ConcurrentQueue<Exception>();
        var threads = Enumerable.Range(0, 2).Select(i => new Thread(() =>
        {
            try
            {
                using var encoder = Encoder(options, scheduler, 3, counter.Observe);
                results[i] = H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 10);
            }
            catch (Exception e)
            {
                failures.Enqueue(e);
            }
        })).ToArray();

        foreach (var thread in threads)
        {
            thread.Start();
        }

        foreach (var thread in threads)
        {
            Assert.True(thread.Join(SchedulerLedger.Patience));
        }

        Assert.True(failures.IsEmpty, string.Join(Environment.NewLine, failures));
        AssertSame(expected, results[0]);
        AssertSame(expected, results[1]);
        Assert.Equal(1, faults.Fired);
        Assert.Equal(1, scheduler.SchedulerFaults);
        Assert.Equal(2, scheduler.Inspect(static a => a.RunningHelpers));
        Assert.True(counter.HelperMacroblocks > 0);
        Report($"retirement racing publication: 2 owners x 10 pictures, 1 helper retired while attached, {scheduler.DiscardedPendingMacroblocks} pending macroblocks discarded, {counter.HelperMacroblocks} helper macroblocks");
        Finish(scheduler, counter.HelperMacroblocks, schedulerFaults: 1);
    }

    /// <summary>Encoders created, used for one or two pictures and disposed at once, on two threads, race the helpers their publications woke; nothing throws, every output is exact and accounting balances.</summary>
    [Fact]
    public void Lifecycle_OwnerDisposalRacingHelperWake()
    {
        var iterations = Iterations(100);
        var options = H264EncoderTestSupport.Options(176, 112);
        var expected = Serial(options, SyntheticPattern.Motion, 2);
        using var scheduler = new H264WavefrontScheduler(4, 3, 64, 0, 4);
        var counter = new LaneProbe(options);
        var failures = new ConcurrentQueue<Exception>();
        var threads = Enumerable.Range(0, 2).Select(t => new Thread(() =>
        {
            try
            {
                for (var i = 0; i < iterations; i++)
                {
                    using var encoder = Encoder(options, scheduler, 3, counter.Observe);
                    var count = 1 + ((i + t) % 2);
                    AssertSame(expected.Take(count).ToList(), H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, count));
                }
            }
            catch (Exception e)
            {
                failures.Enqueue(e);
            }
        })).ToArray();

        foreach (var thread in threads)
        {
            thread.Start();
        }

        foreach (var thread in threads)
        {
            Assert.True(thread.Join(TimeSpan.FromMinutes(5)));
        }

        Assert.True(failures.IsEmpty, string.Join(Environment.NewLine, failures));
        Report($"owner disposal racing helper wake: 2 threads x {iterations} encoders, {counter.Attaches} helper attachments, {counter.HelperMacroblocks} helper macroblocks, 0 failures");
        Finish(scheduler, counter.HelperMacroblocks);
    }

    /// <summary>Owners register, code, and leave while the scheduler shuts down and disposes at a seeded point: nothing throws, output is exact, every helper joins and the events are disposed once the last owner leaves.</summary>
    [Fact]
    public void Lifecycle_OwnerCleanupRacingSchedulerShutdown()
    {
        var iterations = Iterations(40);
        var options = H264EncoderTestSupport.Options(96, 64);
        var expected = Serial(options, SyntheticPattern.Motion, 4);
        var random = new Random(3);
        int byDispose = 0, byOwner = 0, stopped = 0;
        for (var i = 0; i < iterations; i++)
        {
            var scheduler = new H264WavefrontScheduler(4, 3, 64, 0, 4);
            using var barrier = new Barrier(3);
            var failures = new ConcurrentQueue<Exception>();
            var delay = random.Next(0, 4) * Stopwatch.Frequency / 1000;
            var lateOwner = random.Next(2) == 0;
            var owners = Enumerable.Range(0, 2).Select(t => new Thread(() =>
            {
                try
                {
                    if (t == 1 && lateOwner)
                    {
                        barrier.SignalAndWait(TestContext.Current.CancellationToken);
                    }

                    using var encoder = Encoder(options, scheduler, 2);
                    if (encoder.WavefrontMembership!.State == H264WavefrontMembershipState.Ended)
                    {
                        Interlocked.Increment(ref stopped);
                    }

                    if (t == 0 || !lateOwner)
                    {
                        barrier.SignalAndWait(TestContext.Current.CancellationToken);
                    }

                    AssertSame(expected, H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 4));
                }
                catch (Exception e)
                {
                    failures.Enqueue(e);
                }
            })).ToArray();

            var disposer = new Thread(() =>
            {
                try
                {
                    barrier.SignalAndWait(TestContext.Current.CancellationToken);
                    SchedulerLedger.Spin(delay);
                    scheduler.Dispose();
                    if (scheduler.EventsDisposed)
                    {
                        Interlocked.Increment(ref byDispose);
                    }
                    else
                    {
                        Interlocked.Increment(ref byOwner);
                    }
                }
                catch (Exception e)
                {
                    failures.Enqueue(e);
                }
            });

            disposer.Start();
            foreach (var thread in owners)
            {
                thread.Start();
            }

            Assert.True(disposer.Join(SchedulerLedger.Patience));
            foreach (var thread in owners)
            {
                Assert.True(thread.Join(SchedulerLedger.Patience));
            }

            Assert.True(failures.IsEmpty, $"iteration {i}: {string.Join(Environment.NewLine, failures)}");
            Assert.True(scheduler.Joined, $"iteration {i}: every helper joined");
            Assert.Equal(0, scheduler.LiveHelperThreads);
            Assert.True(scheduler.EventsDisposed, $"iteration {i}: events disposed after the last owner left");
            Assert.Equal(0, scheduler.Inspect(static a => a.ActiveOwners));
            Assert.Equal(0, scheduler.SchedulerFaults);
        }

        Report($"owner cleanup racing scheduler shutdown: {iterations} iterations (seed 3), {stopped} owners registered after stopping, {byOwner} event disposals by the last owner, {byDispose} by Dispose, 0 failures");
    }

    /// <summary>Every slot cap reproduces serial coding and the Stage 2 helper output exactly across odd sizes, slices, I_PCM, references and rate-control retries; each picture is coded and deblocked once, the job is idle between pictures and its generation advances per attempt.</summary>
    /// <param name="cap">The slot cap.</param>
    [Theory]
    [MemberData(nameof(Caps))]
    public void Output_MatchesSerialAndStage2(int cap)
    {
        var cases = new (H264EncoderOptions Options, SyntheticPattern Pattern, Func<long, H264PictureControl?>? Control)[]
        {
            (H264EncoderTestSupport.Options(200, 120) with { MaxReferenceFrames = 2 }, SyntheticPattern.Motion, null),
            (H264EncoderTestSupport.Options(176, 144) with { SlicesPerPicture = 3 }, SyntheticPattern.Cuts, null),
            (H264EncoderTestSupport.Options(100, 52) with { SlicesPerPicture = 4 }, SyntheticPattern.Noise, static i => i % 3 == 1 ? new H264PictureControl { ForcePcm = static mb => mb % 7 == 3 } : null),
            (H264EncoderTestSupport.Options(240, 136) with { MaxBitrateKilobits = 250 }, SyntheticPattern.Noise, null),
            (H264EncoderTestSupport.Options(16, 16), SyntheticPattern.Detail, null),
            (H264EncoderTestSupport.Options(48, 320), SyntheticPattern.Motion, null),
        };

        using var scheduler = new H264WavefrontScheduler(4, 7, 64, 0, 4);
        using var helpers = new H264WavefrontHelpers(cap);
        long helperRows = 0, helperMacroblocks = 0;
        var attaches = 0;
        foreach (var (options, pattern, control) in cases)
        {
            var counter = new LaneProbe(options);
            var serial = Serial(options, pattern, 8, control);
            List<EncodedFrame> stage2;
            using (var encoder = new H264Encoder(options, new H264EncoderTestHooks { Wavefront = helpers, Control = control }))
            {
                stage2 = H264EncoderTestSupport.EncodeAll(encoder, pattern, 8);
            }

            using var pooled = Encoder(options, scheduler, cap, counter.Observe, control: control);
            var job = pooled.Wavefront!;
            var version = job.Version;
            var actual = new List<EncodedFrame>();
            var units = new List<H264EncodedAccessUnit>();
            var rows = (options.Height + 15) / 16;
            long generation = 0;
            for (var i = 0; i < 8; i++)
            {
                using var frame = H264EncoderTestSupport.CreateFrame(pattern, options.Width, options.Height, i);
                pooled.Encode(frame, units, cancellationToken: TestContext.Current.CancellationToken);
                actual.Add(H264EncoderTestSupport.Take(pooled, units));
                int coded = 0, deblocked = 0, bands = 0;
                for (var w = 0; w < job.Workers.Length; w++)
                {
                    var worker = job.Workers[w];
                    coded += worker.Rows;
                    deblocked += worker.DeblockRows;
                    bands += worker.Bands;
                    helperRows += w > 0 ? worker.Rows : 0;
                }

                Assert.Equal(rows, coded);
                Assert.Equal(rows, deblocked);
                Assert.Equal(job.Bands, bands);
                Assert.Equal(0, job.Attached);
                Assert.True(job.IsBetweenPictures);
                Assert.Equal(version, job.Version);
                Assert.True(job.Generation > generation, "the generation advances with every attempt");
                generation = job.Generation;
            }

            AssertSame(serial, actual);
            AssertSame(stage2, actual);
            H264EncoderTestSupport.AssertMatchesReconstruction(actual, H264EncoderTestSupport.DecodeManaged(pooled.DecoderConfigurationRecord, actual));
            pooled.Dispose();
            helperMacroblocks += counter.HelperMacroblocks;
            attaches += counter.Attaches;
        }

        Assert.True(helperRows > 0, "pool helpers coded rows");
        Report($"output matrix cap {cap}: 6 cases x 8 pictures identical to serial and Stage 2 helpers; {helperRows} helper-coded rows, {attaches} attachments");
        Finish(scheduler, helperMacroblocks);
    }

    /// <summary>Three sessions share two helpers with a one-unit quantum, so helpers detach, migrate and rejoin at unit boundaries under seeded perturbation; the shadow checker sees only legal execution and every output is exact.</summary>
    /// <param name="seed">The perturbation seed.</param>
    [Theory]
    [MemberData(nameof(Seeds))]
    public void Output_MigratingHelpersUnderPerturbationMatchSerial(int seed)
    {
        var options = H264EncoderTestSupport.Options(176, 112) with { SlicesPerPicture = 2, MaxReferenceFrames = 2 };
        var expected = Serial(options, SyntheticPattern.Cuts, 6);
        var sections = new CountingProbe();
        using var scheduler = new H264WavefrontScheduler(4, 2, 64, 0, 1, sections);
        var probes = Enumerable.Range(0, 3).Select(i => new LaneProbe(options, new H264EncoderWavefrontTests.WavefrontShadow(options, legalOnly: true), new H264EncoderWavefrontTests.Perturbation((seed * 10) + i, (seed + i) % 2 == 0))).ToArray();
        var results = new List<EncodedFrame>[3];
        var failures = new ConcurrentQueue<Exception>();
        var threads = Enumerable.Range(0, 3).Select(i => new Thread(() =>
        {
            try
            {
                using var encoder = Encoder(options, scheduler, 2, probes[i].Observe);
                results[i] = H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Cuts, 6);
            }
            catch (Exception e)
            {
                failures.Enqueue(e);
            }
        })).ToArray();

        foreach (var thread in threads)
        {
            thread.Start();
        }

        foreach (var thread in threads)
        {
            Assert.True(thread.Join(TimeSpan.FromMinutes(2)));
        }

        Assert.True(failures.IsEmpty, string.Join(Environment.NewLine, failures));
        long helperMacroblocks = 0;
        var attaches = 0;
        for (var i = 0; i < 3; i++)
        {
            var shadow = probes[i].Shadow!;
            Assert.True(shadow.Errors.IsEmpty, $"seed {seed}, session {i}: {string.Join("; ", shadow.Errors.Take(5))}");
            Assert.Equal(6, shadow.Pictures);
            AssertSame(expected, results[i]);
            helperMacroblocks += probes[i].HelperMacroblocks;
            attaches += probes[i].Attaches;
        }

        Assert.True(helperMacroblocks > 0, $"seed {seed}: no helper coded a macroblock");
        Assert.True(sections.Commits > 0, $"seed {seed}: no migration committed");
        Report($"migration perturbation seed {seed}: 3 sessions x 6 pictures, 2 helpers, Q 1, {attaches} attachments to 18 pictures, {sections.Commits} committed migrations, {sections.Detached} plain detaches, {helperMacroblocks} helper macroblocks, 0 shadow errors");
        Finish(scheduler, helperMacroblocks);
    }

    /// <summary>The negative control: with pool helpers, a one-macroblock lag is illegal and the shadow checker detects it in both passes.</summary>
    [Fact]
    public void Output_OneMacroblockLagIsDetected()
    {
        var options = H264EncoderTestSupport.Options(160, 96);
        var shadow = new H264EncoderWavefrontTests.WavefrontShadow(options, legalOnly: false);
        using var scheduler = new H264WavefrontScheduler(4, 3, 64, 0, 4);
        using var encoder = Encoder(
            options,
            scheduler,
            3,
            (point, worker, row, column) =>
            {
                // Rows above run slowly, so a row whose wait is one macroblock short overtakes the top-right neighbour; a
                // helper finishing the last code row lingers so it is still attached when deblocking opens.
                if (point is H264WavefrontPoint.MacroblockStart or H264WavefrontPoint.DeblockStart && row % 2 == 0)
                {
                    Thread.Sleep(1);
                }

                if (point == H264WavefrontPoint.RowComplete && worker > 0 && row == 5)
                {
                    Thread.Sleep(20);
                }

                shadow.Observe(point, worker, row, column);
            },
            dependencyLag: 1);

        var pictures = 0;
        for (; pictures < 30 && !(HasError(shadow, "code dependency") && HasError(shadow, "deblock dependency")); pictures++)
        {
            _ = H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 1, pictures);
        }

        Assert.True(HasError(shadow, "code dependency"));
        Assert.True(HasError(shadow, "deblock dependency"));
        Report($"lag-1 negative control: code and deblock dependency violations detected within {pictures} pictures ({shadow.Errors.Count} shadow errors)");
        encoder.Dispose();
        Finish(scheduler);
    }

    /// <summary>Sessions of different sizes share one scheduler; faulting one inside its picture and cancelling another leaves the others exact and the helpers serving.</summary>
    [Fact]
    public void Output_SessionsSharingTheSchedulerAreIsolated()
    {
        var small = H264EncoderTestSupport.Options(176, 112);
        var large = H264EncoderTestSupport.Options(320, 176) with { SlicesPerPicture = 2 };
        var expectedSmall = Serial(small, SyntheticPattern.Motion, 8);
        var expectedLarge = Serial(large, SyntheticPattern.Cuts, 8);
        using var scheduler = new H264WavefrontScheduler(8, 3, 64, 0, 4);
        using var cancellation = new CancellationTokenSource();
        var results = new ConcurrentDictionary<string, List<EncodedFrame>>();
        var failures = new ConcurrentQueue<Exception>();
        void Run(string name, Action body)
        {
            try
            {
                body();
            }
            catch (Exception e)
            {
                failures.Enqueue(new InvalidOperationException(name, e));
            }
        }

        var threads = new[]
        {
            new Thread(() => Run("large", () =>
            {
                using var encoder = Encoder(large, scheduler, 3);
                results["large"] = H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Cuts, 8);
            })),
            new Thread(() => Run("small", () =>
            {
                using var encoder = Encoder(small, scheduler, 2);
                results["small"] = H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 8);
            })),
            new Thread(() => Run("faulted", () =>
            {
                using var encoder = Encoder(large, scheduler, 3, static (point, worker, row, column) =>
                {
                    if (point == H264WavefrontPoint.MacroblockStart && worker > 0 && row == 3)
                    {
                        throw new H264EncoderWavefrontTests.InjectedException("session fault");
                    }
                });

                var units = new List<H264EncodedAccessUnit>();
                for (var i = 0; i < 500; i++)
                {
                    using var frame = H264EncoderTestSupport.CreateFrame(SyntheticPattern.Cuts, 320, 176, i);
                    try
                    {
                        encoder.Encode(frame, units, cancellationToken: TestContext.Current.CancellationToken);
                        units.ForEach(static u => u.Dispose());
                        units.Clear();
                    }
                    catch (H264EncoderWavefrontTests.InjectedException)
                    {
                        Assert.True(encoder.IsFaulted);
                        Assert.Equal(0, encoder.Wavefront!.Attached);
                        return;
                    }
                }

                Assert.Fail("no helper reached row 3");
            })),
            new Thread(() => Run("cancelled", () =>
            {
                using var encoder = Encoder(small, scheduler, 2);
                var units = new List<H264EncodedAccessUnit>();
                for (var i = 0; ; i++)
                {
                    using var frame = H264EncoderTestSupport.CreateFrame(SyntheticPattern.Motion, 176, 112, i);
                    if (i == 3)
                    {
                        cancellation.CancelAfter(1);
                    }

                    try
                    {
                        encoder.Encode(frame, units, cancellationToken: cancellation.Token);
                        units.ForEach(static u => u.Dispose());
                        units.Clear();
                    }
                    catch (OperationCanceledException)
                    {
                        Assert.False(encoder.IsFaulted);
                        return;
                    }
                }
            })),
        };

        foreach (var thread in threads)
        {
            thread.Start();
        }

        foreach (var thread in threads)
        {
            Assert.True(thread.Join(TimeSpan.FromMinutes(2)));
        }

        Assert.True(failures.IsEmpty, string.Join(Environment.NewLine, failures));
        AssertSame(expectedLarge, results["large"]);
        AssertSame(expectedSmall, results["small"]);
        Assert.True(scheduler.JobFaults >= 1, "the session fault was recorded in its job");
        Assert.Equal(0, scheduler.SchedulerFaults);
        Assert.Equal(3, scheduler.LiveHelperThreads);
        Finish(scheduler);
    }

    /// <summary>The protocol allocates nothing per attachment or unit after warm-up: helper threads between attach and leave, the encoding thread per picture (equal to the Stage 2 wavefront path), and attach/detach cycles; the membership itself is one object per configuration.</summary>
    [Fact]
    public void Allocation_ProtocolAllocatesNothingPerUnitOrAttachment()
    {
        var options = H264EncoderTestSupport.Options(320, 176);
        using var scheduler = new H264WavefrontScheduler(4, 3, 64, 0, 4);
        var measuring = 0;
        long helperBytes = 0, attachments = 0, cycleBytes = -1;
        H264WavefrontJob job = null!;
        void Measure(H264WavefrontPoint point, int worker, int row, int column)
        {
            // A thread's first write to the thread-static allocates its storage, so warm-up writes it outside the measured windows.
            if (worker > 0 && Volatile.Read(ref measuring) == 0 && point == H264WavefrontPoint.HelperAttach)
            {
                _threadAttachBytes = 0;
            }

            if (worker > 0 && Volatile.Read(ref measuring) != 0)
            {
                if (point == H264WavefrontPoint.HelperAttach)
                {
                    _threadAttachBytes = GC.GetAllocatedBytesForCurrentThread();
                }
                else if (point == H264WavefrontPoint.HelperLeave && _threadAttachBytes != 0)
                {
                    Interlocked.Add(ref helperBytes, GC.GetAllocatedBytesForCurrentThread() - _threadAttachBytes);
                    Interlocked.Increment(ref attachments);
                    _threadAttachBytes = 0;
                }
            }

            // The cycles run in the last warm-up picture so their probe callbacks stay out of the measured window.
            if (worker == 0 && job.Generation == 8 && cycleBytes < 0)
            {
                var (v, g) = (job.Version, job.Generation);
                _threadAttachBytes = 0;
                var start = GC.GetAllocatedBytesForCurrentThread();
                for (var i = 0; i < 10_000; i++)
                {
                    if (job.TryAttach(v, g, 3, out var k))
                    {
                        job.Detach(k);
                    }
                }

                cycleBytes = GC.GetAllocatedBytesForCurrentThread() - start;
            }
        }

        using var encoder = Encoder(options, scheduler, 3, Measure);
        job = encoder.Wavefront!;
        using var serial = new H264Encoder(options);
        var units = new List<H264EncodedAccessUnit>();
        long OwnerBytes(H264Encoder e, int index)
        {
            using var frame = H264EncoderTestSupport.CreateFrame(SyntheticPattern.Motion, 320, 176, index);
            var start = GC.GetAllocatedBytesForCurrentThread();
            e.Encode(frame, units, cancellationToken: TestContext.Current.CancellationToken);
            var bytes = GC.GetAllocatedBytesForCurrentThread() - start;
            units.ForEach(static u => u.Dispose());
            units.Clear();
            return bytes;
        }

        for (var i = 0; i < 8; i++)
        {
            _ = OwnerBytes(encoder, i);
            _ = OwnerBytes(serial, i);
        }

        using var stage2Helpers = new H264WavefrontHelpers(3);
        using var stage2 = new H264Encoder(options, new H264EncoderTestHooks { Wavefront = stage2Helpers });
        using var idleScheduler = Idle();
        using var idle = Encoder(options, idleScheduler, 3);
        for (var i = 0; i < 8; i++)
        {
            _ = OwnerBytes(stage2, i);
            _ = OwnerBytes(idle, i);
        }

        Volatile.Write(ref measuring, 1);
        long pooledOwner = 0, serialOwner = 0, stage2Owner = 0, idleOwner = 0;
        for (var i = 8; i < 24; i++)
        {
            pooledOwner += OwnerBytes(encoder, i);
            serialOwner += OwnerBytes(serial, i);
            stage2Owner += OwnerBytes(stage2, i);
            idleOwner += OwnerBytes(idle, i);
        }

        Volatile.Write(ref measuring, 0);
        Assert.True(cycleBytes >= 0, "the attach/detach cycles ran");
        encoder.Dispose();
        var membershipStart = GC.GetAllocatedBytesForCurrentThread();
        var membership = new H264WavefrontMembership(scheduler, job, 3);
        var membershipBytes = GC.GetAllocatedBytesForCurrentThread() - membershipStart;
        membership.Dispose();

        Assert.True(attachments > 0, "helpers attached while measuring");
        Assert.Equal(0, helperBytes);
        Assert.Equal(0, cycleBytes);
        // The wavefront owner path itself costs more than serial coding (Stage 2, unchanged); the protocol adds nothing to it.
        Assert.Equal(stage2Owner, pooledOwner);
        Assert.Equal(stage2Owner, idleOwner);
        Report($"allocation: helper threads {helperBytes} B over {attachments} attachments (16 pictures after 8 warm-up); 10000 attach/detach cycles {cycleBytes} B; encoding thread per 16 pictures: {pooledOwner} B with the scheduler and helpers, {idleOwner} B with the scheduler and no helpers, {stage2Owner} B with Stage 2 helpers, {serialOwner} B serial; membership construction {membershipBytes} B once per configuration");
        Finish(scheduler);
    }

    /// <summary>Returns a scheduler whose helper budget is zero once an owner registers, so no pool helper ever attaches.</summary>
    /// <param name="helpers">The helper threads.</param>
    /// <returns>The scheduler.</returns>
    private static H264WavefrontScheduler Idle(int helpers = 2) => new(4, helpers, 1, 0, 4);

    /// <summary>Creates an encoder on the scheduler lane.</summary>
    private static H264Encoder Encoder(H264EncoderOptions options, H264WavefrontScheduler scheduler, int cap, H264WavefrontProbe? probe = null, int dependencyLag = 2, Func<long, H264PictureControl?>? control = null) =>
        new(options, new H264EncoderTestHooks { WavefrontProbe = probe, WavefrontDependencyLag = dependencyLag, Control = control }, Parallel(scheduler, cap));

    /// <summary>The encoder's scheduler parameter with every picture size eligible, so small test pictures run in parallel.</summary>
    private static H264EncoderParallelism Parallel(H264WavefrontScheduler scheduler, int cap) => new(scheduler, cap, minParallelMacroblocks: 1);

    /// <summary>Encodes frames serially.</summary>
    private static List<EncodedFrame> Serial(H264EncoderOptions options, SyntheticPattern pattern, int count, Func<long, H264PictureControl?>? control = null)
    {
        using var encoder = new H264Encoder(options, control is null ? null : new H264EncoderTestHooks { Control = control });
        return H264EncoderTestSupport.EncodeAll(encoder, pattern, count);
    }

    /// <summary>Asserts identical access units, reconstructions and statistics.</summary>
    private static void AssertSame(List<EncodedFrame> expected, List<EncodedFrame> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.True(expected[i].Data.AsSpan().SequenceEqual(actual[i].Data), $"access unit {i} differs");
            Assert.True(expected[i].Reconstruction.AsSpan().SequenceEqual(actual[i].Reconstruction), $"reconstruction {i} differs");
            Assert.Equal(expected[i].Timestamp, actual[i].Timestamp);
            Assert.Equal(expected[i].IsKeyframe, actual[i].IsKeyframe);
            Assert.Equal(expected[i].Statistics, actual[i].Statistics);
        }
    }

    /// <summary>Returns whether the shadow recorded an error of a kind.</summary>
    private static bool HasError(H264EncoderWavefrontTests.WavefrontShadow shadow, string kind) => shadow.Errors.Any(e => e.StartsWith(kind, StringComparison.Ordinal));

    /// <summary>Returns the iteration count, from RTSP_WAVEFRONT_PROTOCOL_ITERATIONS when set.</summary>
    private static int Iterations(int fallback) => int.TryParse(Environment.GetEnvironmentVariable("RTSP_WAVEFRONT_PROTOCOL_ITERATIONS"), out var n) && n > 0 ? n : fallback;

    /// <summary>Checks the allocator invariants, then disposes the scheduler and checks that it ended clean, with exact-once accounting when the helper-coded macroblocks are known.</summary>
    private static void Finish(H264WavefrontScheduler scheduler, long helperMacroblocks = -1, int schedulerFaults = 0)
    {
        Assert.Null(scheduler.Inspect(static a => SchedulerChecks.Check(a, new SchedulerLedger())));
        var (owners, registered, charged, discarded) = scheduler.Inspect(static a =>
        {
            int r = 0;
            long c = 0;
            for (var s = 0; s < a.SlotCount; s++)
            {
                var slot = a.GetSlot(s);
                r += slot.Registered ? 1 : 0;
                c += slot.Registered ? slot.Charged : 0;
            }

            return (a.ActiveOwners, r, c, a.DiscardedCharge);
        });

        Assert.Equal(0, owners);
        Assert.Equal(0, registered);
        scheduler.Dispose();
        Assert.True(scheduler.Joined);
        Assert.Equal(0, scheduler.LiveHelperThreads);
        Assert.True(scheduler.EventsDisposed);
        Assert.Equal(schedulerFaults, scheduler.SchedulerFaults);
        Assert.Equal(0, scheduler.DetachFaults);
        Assert.Equal(0, scheduler.Inspect(static a => a.Busy));
        if (helperMacroblocks >= 0)
        {
            Assert.Equal(helperMacroblocks, charged + scheduler.EndedCharged() + discarded + scheduler.DiscardedPendingMacroblocks);
        }
    }

    /// <summary>Appends an evidence line to the file named by RTSP_WAVEFRONT_PROTOCOL_EVIDENCE, if set.</summary>
    private static void Report(string line)
    {
        var path = Environment.GetEnvironmentVariable("RTSP_WAVEFRONT_PROTOCOL_EVIDENCE");
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        lock (EvidenceGate)
        {
            File.AppendAllText(path, $"{line} ({Configuration}){Environment.NewLine}");
        }
    }

    /// <summary>Gets the build configuration of the test assembly.</summary>
#if DEBUG
    private const string Configuration = "Debug";
#else
    private const string Configuration = "Release";
#endif

    /// <summary>A wavefront probe that counts helper-coded macroblocks and attachments, optionally checking and perturbing.</summary>
    /// <param name="options">The encoder options, for the row width.</param>
    /// <param name="shadow">An optional shadow checker.</param>
    /// <param name="perturbation">An optional perturbation.</param>
    private sealed class LaneProbe(H264EncoderOptions options, H264EncoderWavefrontTests.WavefrontShadow? shadow = null, H264EncoderWavefrontTests.Perturbation? perturbation = null)
    {
        /// <summary>The row width in macroblocks: the service a completed helper row is charged.</summary>
        private readonly int _width = (options.Width + 15) / 16;

        /// <summary>Helper-coded macroblocks.</summary>
        private long _helperMacroblocks;

        /// <summary>Helper attachments.</summary>
        private int _attaches;

        /// <summary>Gets the shadow checker, or null.</summary>
        public H264EncoderWavefrontTests.WavefrontShadow? Shadow => shadow;

        /// <summary>Gets the macroblocks of rows completed by helpers.</summary>
        public long HelperMacroblocks => Interlocked.Read(ref _helperMacroblocks);

        /// <summary>Gets the helper attachments.</summary>
        public int Attaches => Volatile.Read(ref _attaches);

        /// <summary>Observes a wavefront point.</summary>
        /// <param name="point">The point.</param>
        /// <param name="worker">The worker.</param>
        /// <param name="row">The row.</param>
        /// <param name="column">The column.</param>
        public void Observe(H264WavefrontPoint point, int worker, int row, int column)
        {
            perturbation?.Delay(point, worker, row, column);
            shadow?.Observe(point, worker, row, column);
            if (point == H264WavefrontPoint.RowComplete && worker > 0)
            {
                Interlocked.Add(ref _helperMacroblocks, _width);
            }
            else if (point == H264WavefrontPoint.HelperAttach)
            {
                Interlocked.Increment(ref _attaches);
            }
        }
    }

    /// <summary>A scheduler probe counting committed migrations and plain detaches.</summary>
    private sealed class CountingProbe : IH264WavefrontSchedulerProbe
    {
        /// <summary>Committed migrations.</summary>
        private int _commits;

        /// <summary>Plain detaches.</summary>
        private int _detached;

        /// <summary>Gets the committed migrations.</summary>
        public int Commits => Volatile.Read(ref _commits);

        /// <summary>Gets the plain detaches.</summary>
        public int Detached => Volatile.Read(ref _detached);

        /// <inheritdoc/>
        public void OnSection(int helper, H264WavefrontSection section, WavefrontInstructionKind result, long requested, long acquired, long released, bool contended)
        {
            if (section == H264WavefrontSection.Commit && result == WavefrontInstructionKind.Attach)
            {
                Interlocked.Increment(ref _commits);
            }
            else if (section == H264WavefrontSection.Detached)
            {
                Interlocked.Increment(ref _detached);
            }
        }

        /// <inheritdoc/>
        public void OnMailAbsorbed(int helper, long latency)
        {
        }

        /// <inheritdoc/>
        public void OnHelperActivity(int helper, H264WavefrontHelperActivity activity, long ticks)
        {
        }

        /// <inheritdoc/>
        public void OnFault(int helper, Exception error, bool retired)
        {
        }
    }

    /// <summary>A scheduler probe that faults helper 0 once, after a unit it completed while attached (pending service not yet reported).</summary>
    private sealed class RetiringProbe : IH264WavefrontSchedulerProbe
    {
        /// <summary>Units seen on helper 0.</summary>
        private int _units;

        /// <summary>1 once the fault fired.</summary>
        private int _fired;

        /// <summary>Gets 1 once the fault fired.</summary>
        public int Fired => Volatile.Read(ref _fired);

        /// <inheritdoc/>
        public void OnSection(int helper, H264WavefrontSection section, WavefrontInstructionKind result, long requested, long acquired, long released, bool contended)
        {
        }

        /// <inheritdoc/>
        public void OnMailAbsorbed(int helper, long latency)
        {
        }

        /// <inheritdoc/>
        public void OnHelperActivity(int helper, H264WavefrontHelperActivity activity, long ticks)
        {
            if (helper == 0 && activity == H264WavefrontHelperActivity.Unit && Interlocked.Increment(ref _units) == 5 && Interlocked.Exchange(ref _fired, 1) == 0)
            {
                throw new InvalidOperationException("Injected scheduler fault while attached to a real picture.");
            }
        }

        /// <inheritdoc/>
        public void OnFault(int helper, Exception error, bool retired)
        {
        }
    }
}
