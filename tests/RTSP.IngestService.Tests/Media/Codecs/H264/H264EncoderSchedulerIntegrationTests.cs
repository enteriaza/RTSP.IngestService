// Phase 8 Stage 3d: the pool scheduler integrated into H264Encoder through its internal parameter
// (H264EncoderParallelism). Without the parameter nothing reaches a scheduler; with it the encoder registers as an
// owner once, registers a slot for each eligible configuration (Macroblocks >= MinParallelMacroblocks, design §6.2)
// after the stubbed helper-memory reservation, releases the slot on Reconfigure and leaves in order on Dispose. These
// tests cover registration, the eligibility boundary, reconfiguration, disposal, slot reuse, registration failure, the
// per-session cap as the job enforces it, and PictureBytes against the design formula (§10.1). Schedulers whose
// budget is zero (one processor) keep pool helpers away where a check must be deterministic.

using System.Collections.Concurrent;
using RTSP.IngestService.Media.Codecs.Video.H264.Encoder;

namespace RTSP.IngestService.Tests.Media.Codecs.H264;

/// <summary>Stage 3d single-session integration of the pool scheduler into <see cref="H264Encoder"/>.</summary>
[Collection(H264WavefrontTestGroup.Name)]
public sealed class H264EncoderSchedulerIntegrationTests
{
    /// <summary>Serialises evidence appends.</summary>
    private static readonly Lock EvidenceGate = new();

    /// <summary>Gets the per-session caps of the cap test.</summary>
    public static TheoryData<int> Caps => [1, 2, 3, 7];

    /// <summary>Gets pictures around the default threshold of 3600 macroblocks: width, height, macroblocks, eligible.</summary>
    public static TheoryData<int, int, int, bool> Boundary => new()
    {
        { 944, 976, 3599, false },
        { 1264, 720, 3555, false },
        { 1280, 720, 3600, true },
        { 1266, 706, 3600, true },
        { 1088, 848, 3604, true },
    };

    /// <summary>Gets the PictureBytes cases: width, height, cap.</summary>
    public static TheoryData<int, int, int> PictureBytesCases => new()
    {
        { 1280, 720, 1 }, { 1280, 720, 2 }, { 1280, 720, 3 }, { 1280, 720, 7 }, { 1280, 720, 15 },
        { 1920, 1080, 1 }, { 1920, 1080, 2 }, { 1920, 1080, 3 }, { 1920, 1080, 7 }, { 1920, 1080, 15 },
        { 4096, 2304, 1 }, { 4096, 2304, 3 }, { 4096, 2304, 15 },
        { 1266, 706, 3 }, { 944, 976, 3 }, { 1264, 720, 7 },
    };

    /// <summary>Without the parameter the encoder never touches a scheduler, even at an eligible size: no owner, no slot, no job, no reservation, and PictureBytes is the serial one.</summary>
    [Fact]
    public void WithoutParallelism_NothingReachesTheScheduler()
    {
        var options = H264EncoderTestSupport.Options(1280, 720);
        using var scheduler = new H264WavefrontScheduler(4, 2, 64, 0, 4);
        using var encoder = new H264Encoder(options);
        Assert.Null(encoder.WavefrontMembership);
        Assert.Null(encoder.Wavefront);
        Assert.Equal(0, encoder.HelperReservationBytes);
        Assert.Equal(SerialPictureBytes(options), encoder.PictureBytes);
        var frames = H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 2);
        encoder.Reconfigure(H264EncoderTestSupport.Options(320, 176));
        Assert.Null(encoder.Wavefront);
        _ = H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 1);
        encoder.Dispose();
        AssertSame(Serial(options, SyntheticPattern.Motion, 2), frames);
        Assert.Equal(0, scheduler.Inspect(static a => a.ActiveOwners));
        Assert.Equal(0, scheduler.Inspect(static a => Enumerable.Range(0, a.SlotCount).Sum(s => a.GetSlot(s).Version)));
        Assert.Throws<ArgumentException>(() => new H264Encoder(options, new H264EncoderTestHooks { Wavefront = new H264WavefrontHelpers(0) }, new H264EncoderParallelism(scheduler, 1)));
        Assert.Equal(0, scheduler.Inspect(static a => a.ActiveOwners));
        Finish(scheduler);
    }

    /// <summary>The parameter's bounds: cap 1 to 15 and threshold 1 to 36864.</summary>
    [Fact]
    public void Parameter_ValidatesItsBounds()
    {
        using var scheduler = Idle();
        Assert.Throws<ArgumentOutOfRangeException>(() => new H264EncoderParallelism(scheduler, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new H264EncoderParallelism(scheduler, 16));
        Assert.Throws<ArgumentOutOfRangeException>(() => new H264EncoderParallelism(scheduler, 3, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new H264EncoderParallelism(scheduler, 3, 36865));
        Assert.Throws<ArgumentNullException>(() => new H264EncoderParallelism(null!, 3));
        var p = new H264EncoderParallelism(scheduler, 15, 36864);
        Assert.Equal(15, p.Cap);
        Assert.Equal(H264EncoderParallelism.DefaultMinParallelMacroblocks, new H264EncoderParallelism(scheduler, 3).MinParallelMacroblocks);
        Finish(scheduler);
    }

    /// <summary>At the default threshold (3600 macroblocks) an eligible encoder registers a slot during construction with the exact cap and reserves its helper bytes; an ineligible one registers only as an owner, builds no job and codes serially; both match serial output.</summary>
    /// <param name="width">The width.</param>
    /// <param name="height">The height.</param>
    /// <param name="macroblocks">The expected macroblocks.</param>
    /// <param name="eligible">Whether the picture is eligible.</param>
    [Theory]
    [MemberData(nameof(Boundary))]
    public void Eligibility_DefaultThresholdBoundary(int width, int height, int macroblocks, bool eligible)
    {
        var options = H264EncoderTestSupport.Options(width, height);
        Assert.Equal(macroblocks, ((width + 15) / 16) * ((height + 15) / 16));
        using var scheduler = Idle();
        using var encoder = new H264Encoder(options, null, new H264EncoderParallelism(scheduler, 3));
        var membership = encoder.WavefrontMembership!;
        Assert.Equal(1, scheduler.Inspect(static a => a.ActiveOwners));
        if (eligible)
        {
            Assert.NotNull(encoder.Wavefront);
            Assert.Equal(H264WavefrontMembershipState.Slot, membership.State);
            Assert.Equal(WavefrontRegistrationOutcome.Registered, membership.Outcome);
            Assert.Equal(membership.Version, encoder.Wavefront.Version);
            var slot = scheduler.Inspect(a => a.GetSlot(membership.Slot));
            Assert.True(slot.Registered);
            Assert.Equal(3, slot.Cap);
            Assert.Equal(membership.Version, slot.Version);
            Assert.True(encoder.HelperReservationBytes > 0);
        }
        else
        {
            Assert.Null(encoder.Wavefront);
            Assert.Equal(H264WavefrontMembershipState.Owner, membership.State);
            Assert.Equal(0, encoder.HelperReservationBytes);
            Assert.Equal(0, RegisteredSlots(scheduler));
        }

        AssertSame(Serial(options, SyntheticPattern.Motion, 2), H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 2));
        Assert.Equal(eligible ? 1 : 0, RegisteredSlots(scheduler));
        Assert.Equal(eligible, encoder.Wavefront is not null);
        encoder.Dispose();
        Report($"eligibility {width}x{height} = {macroblocks} macroblocks, threshold 3600: {(eligible ? "slot registered, cap 3, wavefront job" : "owner only, no job, serial")}; output identical to serial");
        Finish(scheduler);
    }

    /// <summary>The threshold itself and its neighbours against a 3600-macroblock picture: 3599 and 3600 admit it, 3601 does not. (3601 macroblocks is not a valid frame: 3601 = 13 x 277 and 277 macroblocks exceed 4096 samples.)</summary>
    [Fact]
    public void Eligibility_ThresholdAndNeighbours()
    {
        var options = H264EncoderTestSupport.Options(1280, 720);
        using var scheduler = Idle();
        foreach (var (min, eligible) in new[] { (3599, true), (3600, true), (3601, false), (1, true), (36864, false) })
        {
            using var encoder = new H264Encoder(options, null, new H264EncoderParallelism(scheduler, 2, min));
            Assert.Equal(eligible, encoder.Wavefront is not null);
            Assert.Equal(eligible ? H264WavefrontMembershipState.Slot : H264WavefrontMembershipState.Owner, encoder.WavefrontMembership!.State);
            Assert.Equal(eligible ? 1 : 0, RegisteredSlots(scheduler));
            encoder.Dispose();
            Assert.Equal(0, RegisteredSlots(scheduler));
        }

        Report("eligibility threshold neighbours on 1280x720 (3600 macroblocks): minimum 3599 eligible, 3600 eligible, 3601 serial, 1 eligible, 36864 serial");
        Finish(scheduler);
    }

    /// <summary>Reconfiguring across the default threshold releases the old slot and reservation (the old job refuses its identity) and later acquires a new incarnation; the owner stays registered once; the stream matches a serial encoder reconfigured the same way.</summary>
    [Fact]
    public void Reconfigure_AcrossTheEligibilityBoundary()
    {
        var eligible = H264EncoderTestSupport.Options(1280, 720);
        var ineligible = H264EncoderTestSupport.Options(1264, 720);
        using var scheduler = Idle();
        using var encoder = new H264Encoder(eligible, null, new H264EncoderParallelism(scheduler, 3));
        using var serial = new H264Encoder(eligible);
        var membership = encoder.WavefrontMembership!;
        var actual = H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 1);
        var expected = H264EncoderTestSupport.EncodeAll(serial, SyntheticPattern.Motion, 1);
        var job = encoder.Wavefront!;
        var (slot, version, generation) = (membership.Slot, membership.Version, job.Generation);

        encoder.Reconfigure(ineligible);
        serial.Reconfigure(ineligible);
        Assert.Same(membership, encoder.WavefrontMembership);
        Assert.Equal(H264WavefrontMembershipState.Owner, membership.State);
        Assert.Null(encoder.Wavefront);
        Assert.Equal(0, encoder.HelperReservationBytes);
        Assert.Equal(0, job.Version);
        Assert.False(job.TryAttach(version, generation, 3, out _), "the released job refuses its old identity");
        Assert.False(scheduler.Inspect(a => a.GetSlot(slot).Registered));
        Assert.Equal(1, scheduler.Inspect(static a => a.ActiveOwners));
        Assert.Equal(SerialPictureBytes(ineligible), encoder.PictureBytes);
        actual.AddRange(H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 1, 1));
        expected.AddRange(H264EncoderTestSupport.EncodeAll(serial, SyntheticPattern.Motion, 1, 1));

        encoder.Reconfigure(eligible);
        serial.Reconfigure(eligible);
        Assert.Equal(H264WavefrontMembershipState.Slot, membership.State);
        Assert.NotNull(encoder.Wavefront);
        Assert.NotSame(job, encoder.Wavefront);
        Assert.True(membership.Slot != slot || membership.Version > version, "a new slot incarnation");
        Assert.Equal(membership.Version, encoder.Wavefront.Version);
        Assert.False(encoder.Wavefront.TryAttach(version, 1, 3, out _), "the new job refuses the old incarnation");
        Assert.Equal(1, RegisteredSlots(scheduler));
        Assert.Equal(1, scheduler.Inspect(static a => a.ActiveOwners));
        actual.AddRange(H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 1, 2));
        expected.AddRange(H264EncoderTestSupport.EncodeAll(serial, SyntheticPattern.Motion, 1, 2));
        AssertSame(expected, actual);
        encoder.Dispose();
        Report("reconfigure 1280x720 (eligible) -> 1264x720 (3555, ineligible) -> 1280x720: slot released then a new incarnation acquired; one owner throughout; output identical to serial");
        Finish(scheduler);
    }

    /// <summary>Repeated reconfiguration (eligible to eligible at the same and other sizes, and through ineligible) never holds more than one slot or one owner registration, always advances the incarnation, and leaves nothing on Dispose; repeated Dispose is harmless.</summary>
    [Fact]
    public void Reconfigure_RepeatedNeverLeaksOrDuplicates()
    {
        var sizes = new[] { (96, 64), (96, 64), (160, 96), (48, 32), (160, 96), (96, 64) };
        using var scheduler = Idle(1);
        var parallelism = new H264EncoderParallelism(scheduler, 2, 24);
        using var encoder = new H264Encoder(H264EncoderTestSupport.Options(96, 64), null, parallelism);
        using var serial = new H264Encoder(H264EncoderTestSupport.Options(96, 64));
        var actual = new List<EncodedFrame>();
        var expected = new List<EncodedFrame>();
        var membership = encoder.WavefrontMembership!;
        var lastVersion = membership.Version;
        var reconfigurations = 0;
        for (var round = 0; round < 5; round++)
        {
            foreach (var (w, h) in sizes)
            {
                var options = H264EncoderTestSupport.Options(w, h);
                var previous = encoder.Wavefront;
                encoder.Reconfigure(options);
                serial.Reconfigure(options);
                reconfigurations++;
                Assert.Equal(0, previous?.Version ?? 0);
                Assert.Equal(1, scheduler.Inspect(static a => a.ActiveOwners));
                var eligible = ((w + 15) / 16) * ((h + 15) / 16) >= 24;
                Assert.Equal(eligible ? 1 : 0, RegisteredSlots(scheduler));
                Assert.Equal(eligible, encoder.Wavefront is not null);
                if (eligible)
                {
                    Assert.True(membership.Version > lastVersion || membership.Slot != 0, "each registration is a new incarnation");
                    lastVersion = membership.Version;
                }

                actual.AddRange(H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 1, reconfigurations));
                expected.AddRange(H264EncoderTestSupport.EncodeAll(serial, SyntheticPattern.Motion, 1, reconfigurations));
            }
        }

        AssertSame(expected, actual);
        encoder.Dispose();
        encoder.Dispose();
        Assert.Equal(H264WavefrontMembershipState.Ended, membership.State);
        Assert.Equal(0, scheduler.Inspect(static a => a.ActiveOwners));
        encoder.Dispose();
        Report($"repeated reconfiguration: {reconfigurations} reconfigurations (eligible->eligible same and other size, through ineligible 48x32); at most one slot and one owner at every step; incarnation advanced each time; Dispose x3 harmless");
        Finish(scheduler);
    }

    /// <summary>Disposal asked for while a picture is published (from inside the picture, on the encoding thread, with real helpers) is deferred: the slot stays registered until the picture has closed and been unpublished, then the slot is released and the owner deregistered, in that order; the encoder then codes alone with the same output.</summary>
    [Fact]
    public void Dispose_InsidePublishedPictureCompletesInOrderAfterUnpublish()
    {
        var options = H264EncoderTestSupport.Options(320, 176);
        using var scheduler = new H264WavefrontScheduler(4, 3, 64, 0, 4);
        H264Encoder encoder = null!;
        var requested = 0;
        var observations = new List<string>();
        void Probe(H264WavefrontPoint point, int worker, int row, int column)
        {
            var membership = encoder.WavefrontMembership!;
            if (worker != 0 || requested != 0 || encoder.Wavefront!.Generation != 3 || membership.State != H264WavefrontMembershipState.Published)
            {
                return;
            }

            membership.Dispose();
            requested++;
            Assert.True(membership.DisposeDeferred);
            Assert.Equal(H264WavefrontMembershipState.Published, membership.State);
            Assert.True(scheduler.Inspect(a => a.GetSlot(membership.Slot).Registered), "the slot stays registered while the picture is open");
            Assert.Equal(1, scheduler.Inspect(static a => a.ActiveOwners));
            Assert.False(membership.ReleaseSlot(), "no release while published");
            Assert.False(membership.DeregisterOwner(), "no deregistration while the slot is held");
            observations.Add($"deferred at owner {point} row {row} of picture 3");
        }

        encoder = new H264Encoder(options, new H264EncoderTestHooks { WavefrontProbe = Probe }, new H264EncoderParallelism(scheduler, 3, 1));
        var job = encoder.Wavefront!;
        var slot = encoder.WavefrontMembership!.Slot;
        var actual = H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 3);
        Assert.Equal(1, requested);
        Assert.Equal(H264WavefrontMembershipState.Ended, encoder.WavefrontMembership!.State);
        Assert.False(encoder.WavefrontMembership.DisposeDeferred);
        Assert.Equal(0, job.Version);
        Assert.Equal(0, job.Attached);
        Assert.False(scheduler.Inspect(a => a.GetSlot(slot).Registered));
        Assert.Equal(0, scheduler.Inspect(static a => a.ActiveOwners));
        actual.AddRange(H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 2, 3));
        Assert.False(encoder.WavefrontMembership.Publish(job.Generation + 1), "no publication after deregistration");
        AssertSame(Serial(options, SyntheticPattern.Motion, 5), actual);
        encoder.Dispose();
        encoder.Dispose();
        Report($"dispose inside a published picture: {string.Join("; ", observations)}; completed after Close and Unpublish (slot released, owner deregistered); later pictures coded by the owner alone; output identical to serial");
        Finish(scheduler);
    }

    /// <summary>Encoders created, coding with real helpers (Q = 1) and disposed one after another on a one-slot registry reuse the slot; no helper ever attaches to an encoder after it was disposed, and each stream is exact.</summary>
    [Fact]
    public void SlotReuse_NeverExposesAnEarlierEncodersPicture()
    {
        var options = H264EncoderTestSupport.Options(320, 176);
        var expected = Serial(options, SyntheticPattern.Motion, 3);
        using var scheduler = new H264WavefrontScheduler(1, 3, 64, 0, 1);
        var versions = new List<int>();
        var late = 0;
        long attaches = 0;
        H264WavefrontJob? previous = null;
        var previousVersion = 0;
        for (var i = 0; i < 20; i++)
        {
            var disposed = 0;
            using var encoder = new H264Encoder(options, new H264EncoderTestHooks
            {
                WavefrontProbe = (point, worker, row, column) =>
                {
                    if (point == H264WavefrontPoint.HelperAttach)
                    {
                        Interlocked.Increment(ref attaches);
                        if (Volatile.Read(ref disposed) != 0)
                        {
                            Interlocked.Increment(ref late);
                        }
                    }
                },
            }, new H264EncoderParallelism(scheduler, 3, 1));
            var membership = encoder.WavefrontMembership!;
            Assert.Equal(0, membership.Slot);
            if (previous is not null)
            {
                Assert.False(previous.TryAttach(membership.Version, 1, 3, out _), "the earlier job refuses the slot's new incarnation");
                Assert.False(encoder.Wavefront!.TryAttach(previousVersion, 1, 3, out _), "the new job refuses the earlier incarnation");
            }

            versions.Add(membership.Version);
            AssertSame(expected, H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 3));
            previous = encoder.Wavefront;
            previousVersion = membership.Version;
            encoder.Dispose();
            Volatile.Write(ref disposed, 1);
            Assert.Equal(0, previous!.Version);
        }

        Assert.Equal(versions.Order().ToList(), versions);
        Assert.Equal(versions.Count, versions.Distinct().Count());
        Assert.Equal(0, late);
        Report($"slot reuse: 20 encoders on one slot (versions {versions[0]}..{versions[^1]}), {attaches} helper attachments, 0 after an encoder's disposal; each stream identical to serial");
        Finish(scheduler);
    }

    /// <summary>A full registry or a stopped scheduler leaves an eligible encoder serial (no job, no reservation, serial PictureBytes) without rejecting its caller; a later Reconfigure acquires a slot once one is free.</summary>
    [Fact]
    public void RegistrationFailure_LeavesTheEncoderSerial()
    {
        var options = H264EncoderTestSupport.Options(96, 64);
        var expected = Serial(options, SyntheticPattern.Motion, 2);
        List<EncodedFrame> reconfigured;
        using (var serial = new H264Encoder(options))
        {
            _ = H264EncoderTestSupport.EncodeAll(serial, SyntheticPattern.Motion, 2);
            serial.Reconfigure(options);
            reconfigured = H264EncoderTestSupport.EncodeAll(serial, SyntheticPattern.Motion, 2);
        }

        using var scheduler = Idle(1, slots: 1);
        using var holder = Encoder(options, scheduler, 1);
        using var full = Encoder(options, scheduler, 1);
        Assert.Equal(WavefrontRegistrationOutcome.RegistryFull, full.WavefrontMembership!.Outcome);
        Assert.Equal(H264WavefrontMembershipState.Owner, full.WavefrontMembership.State);
        Assert.Null(full.Wavefront);
        Assert.Equal(0, full.HelperReservationBytes);
        Assert.Equal(SerialPictureBytes(options), full.PictureBytes);
        AssertSame(expected, H264EncoderTestSupport.EncodeAll(full, SyntheticPattern.Motion, 2));
        holder.Dispose();
        full.Reconfigure(options);
        Assert.Equal(WavefrontRegistrationOutcome.Registered, full.WavefrontMembership.Outcome);
        Assert.Equal(H264WavefrontMembershipState.Slot, full.WavefrontMembership.State);
        Assert.NotNull(full.Wavefront);
        AssertSame(reconfigured, H264EncoderTestSupport.EncodeAll(full, SyntheticPattern.Motion, 2));
        full.Dispose();
        scheduler.Shutdown();
        using var stopped = Encoder(options, scheduler, 1);
        Assert.Equal(WavefrontRegistrationOutcome.Stopping, stopped.WavefrontMembership!.Outcome);
        Assert.Equal(H264WavefrontMembershipState.Ended, stopped.WavefrontMembership.State);
        Assert.Null(stopped.Wavefront);
        AssertSame(expected, H264EncoderTestSupport.EncodeAll(stopped, SyntheticPattern.Motion, 2));
        stopped.Reconfigure(options);
        Assert.Null(stopped.Wavefront);
        stopped.Dispose();
        Report("registration failure: registry full -> owner without slot, serial, no reservation; Reconfigure after the slot freed -> registered; scheduler stopped -> no owner, serial; outputs identical to serial");
        Finish(scheduler);
    }

    /// <summary>The cap is enforced by the job's attachment protocol: with 7 pool helpers, Q = 1 (constant migration) and three sessions, no picture ever holds more helpers than its cap, no worker index exceeds it, and every stream is exact with exact-once accounting.</summary>
    /// <param name="cap">The cap.</param>
    [Theory]
    [MemberData(nameof(Caps))]
    public void Cap_IsEnforcedByTheJobUnderMigration(int cap)
    {
        var options = H264EncoderTestSupport.Options(320, 176);
        var expected = Serial(options, SyntheticPattern.Motion, 6);
        using var scheduler = new H264WavefrontScheduler(4, 7, 64, 0, 1);
        var attached = new int[3];
        var maxAttached = new int[3];
        var maxWorker = new int[3];
        var helperMacroblocks = new long[3];
        var failures = new ConcurrentQueue<Exception>();
        var threads = Enumerable.Range(0, 3).Select(s => new Thread(() =>
        {
            try
            {
                using var encoder = new H264Encoder(options, new H264EncoderTestHooks
                {
                    WavefrontProbe = (point, worker, row, column) =>
                    {
                        if (point == H264WavefrontPoint.HelperAttach)
                        {
                            var now = Interlocked.Increment(ref attached[s]);
                            InterlockedMax(ref maxAttached[s], now);
                            InterlockedMax(ref maxWorker[s], worker);
                        }
                        else if (point == H264WavefrontPoint.HelperLeave)
                        {
                            Interlocked.Decrement(ref attached[s]);
                        }
                        else if (point == H264WavefrontPoint.RowComplete && worker > 0)
                        {
                            Interlocked.Add(ref helperMacroblocks[s], 20);
                        }
                    },
                }, new H264EncoderParallelism(scheduler, cap, 1));
                AssertSame(expected, H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 6));
            }
            catch (Exception e)
            {
                failures.Enqueue(e);
            }
        })).ToArray();
        foreach (var t in threads)
        {
            t.Start();
        }

        foreach (var t in threads)
        {
            Assert.True(t.Join(SchedulerLedger.Patience));
        }

        Assert.True(failures.IsEmpty, string.Join(Environment.NewLine, failures));
        Assert.All(maxAttached, m => Assert.InRange(m, 0, cap));
        Assert.All(maxWorker, m => Assert.InRange(m, 0, cap));
        Assert.True(maxAttached.Max() >= 1, "helpers attached");
        Report($"cap {cap}: 3 sessions x 6 pictures, 7 helpers, Q 1: most helpers attached at once per session {string.Join('/', maxAttached)}, highest worker index {string.Join('/', maxWorker)}; outputs identical to serial");
        Finish(scheduler, helperMacroblocks.Sum());
    }

    /// <summary>Encoders created, reconfigured across eligibility and disposed on three threads while real helpers absorb their publications (Q = 1) leave no owner, slot or attachment behind and code exactly.</summary>
    [Fact]
    public void ReconfigureAndDisposeRacingPublication()
    {
        var iterations = Iterations(25);
        var big = H264EncoderTestSupport.Options(320, 176);
        var small = H264EncoderTestSupport.Options(160, 96);
        List<EncodedFrame> Reference()
        {
            using var serial = new H264Encoder(big);
            var frames = H264EncoderTestSupport.EncodeAll(serial, SyntheticPattern.Motion, 2);
            serial.Reconfigure(small);
            frames.AddRange(H264EncoderTestSupport.EncodeAll(serial, SyntheticPattern.Motion, 1, 2));
            serial.Reconfigure(big);
            frames.AddRange(H264EncoderTestSupport.EncodeAll(serial, SyntheticPattern.Motion, 1, 3));
            return frames;
        }

        var expected = Reference();
        using var scheduler = new H264WavefrontScheduler(4, 3, 64, 0, 1);
        var failures = new ConcurrentQueue<Exception>();
        var threads = Enumerable.Range(0, 3).Select(t => new Thread(() =>
        {
            try
            {
                for (var i = 0; i < iterations; i++)
                {
                    using var encoder = new H264Encoder(big, null, new H264EncoderParallelism(scheduler, 3, 100));
                    var frames = H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 2);
                    encoder.Reconfigure(small);
                    frames.AddRange(H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 1, 2));
                    encoder.Reconfigure(big);
                    frames.AddRange(H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 1, 3));
                    encoder.Dispose();
                    AssertSame(expected, frames);
                }
            }
            catch (Exception e)
            {
                failures.Enqueue(e);
            }
        })).ToArray();
        foreach (var t in threads)
        {
            t.Start();
        }

        foreach (var t in threads)
        {
            Assert.True(t.Join(SchedulerLedger.Patience * 4));
        }

        Assert.True(failures.IsEmpty, string.Join(Environment.NewLine, failures));
        Report($"reconfigure/dispose racing publication: 3 threads x {iterations} encoders (320x176 eligible -> 160x96 ineligible -> 320x176, threshold 100), 3 helpers, Q 1; 0 failures");
        Finish(scheduler);
    }

    /// <summary>PictureBytes with the scheduler minus PictureBytes without it equals the design formula (§10.1) for eligible layouts and is 0 for ineligible ones; the reservation equals it; nothing overflows at the largest picture and cap.</summary>
    /// <param name="width">The width.</param>
    /// <param name="height">The height.</param>
    /// <param name="cap">The cap.</param>
    [Theory]
    [MemberData(nameof(PictureBytesCases))]
    public void PictureBytes_EqualsTheDesignFormula(int width, int height, int cap)
    {
        var options = H264EncoderTestSupport.Options(width, height) with { MaxFrameRate = 30 };
        using var scheduler = Idle();
        using var encoder = new H264Encoder(options, null, new H264EncoderParallelism(scheduler, cap));
        long wmbs = (width + 15) / 16, hmbs = (height + 15) / 16, mbs = wmbs * hmbs;
        var eligible = mbs >= H264EncoderParallelism.DefaultMinParallelMacroblocks;
        long max = encoder.MaxAccessUnitBytes;
        Assert.Equal((mbs * 408) + 64 + 1024, max);
        var formula = checked((cap * max) + mbs + (cap * 2720L) + ((1 + cap) * 4L * 6 * wmbs * 16) + (hmbs * 141) + (80L * (1 + cap)));
        var delta = encoder.PictureBytes - SerialPictureBytes(options);
        Assert.Equal(eligible ? formula : 0, delta);
        Assert.Equal(delta, encoder.HelperReservationBytes);
        Assert.True(encoder.PictureBytes > 0);
        encoder.Dispose();
        Report($"PictureBytes {width}x{height} ({mbs} MBs) cap {cap}: serial {SerialPictureBytes(options)} B, with scheduler {SerialPictureBytes(options) + delta} B, difference {delta} B = formula {(eligible ? formula : 0)} B");
        Finish(scheduler);
    }

    /// <summary>PictureBytes reproduces the Stage 2 measurements the design used: 720p 8,869,808 / 13,420,777 B and 1080p 20,079,968 / 30,281,620 B at 0 and 3 helpers, differences 4,550,969 and 10,201,652 B.</summary>
    [Fact]
    public void PictureBytes_MatchesTheStage2Measurements()
    {
        using var scheduler = Idle();
        foreach (var (w, h, serialBytes, parallelBytes) in new[] { (1280, 720, 8_869_808L, 13_420_777L), (1920, 1080, 20_079_968L, 30_281_620L) })
        {
            var options = H264EncoderTestSupport.Options(w, h);
            using var encoder = new H264Encoder(options, null, new H264EncoderParallelism(scheduler, 3));
            Assert.Equal(serialBytes, SerialPictureBytes(options));
            Assert.Equal(parallelBytes, encoder.PictureBytes);
            encoder.Dispose();
        }

        Finish(scheduler);
    }

    /// <summary>Returns a scheduler whose helper budget is zero once an owner registers, so no pool helper attaches.</summary>
    private static H264WavefrontScheduler Idle(int helpers = 2, int slots = 4) => new(slots, helpers, 1, 0, 4);

    /// <summary>Creates an encoder with every picture size eligible.</summary>
    private static H264Encoder Encoder(H264EncoderOptions options, H264WavefrontScheduler scheduler, int cap) => new(options, null, new H264EncoderParallelism(scheduler, cap, 1));

    /// <summary>Returns the PictureBytes of a serial encoder.</summary>
    private static long SerialPictureBytes(H264EncoderOptions options)
    {
        using var serial = new H264Encoder(options);
        return serial.PictureBytes;
    }

    /// <summary>Returns the registered slots.</summary>
    private static int RegisteredSlots(H264WavefrontScheduler scheduler) =>
        scheduler.Inspect(static a => Enumerable.Range(0, a.SlotCount).Count(s => a.GetSlot(s).Registered));

    /// <summary>Encodes frames serially.</summary>
    private static List<EncodedFrame> Serial(H264EncoderOptions options, SyntheticPattern pattern, int count)
    {
        using var encoder = new H264Encoder(options);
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

    /// <summary>Raises a value to at least a candidate.</summary>
    private static void InterlockedMax(ref int target, int candidate)
    {
        var seen = Volatile.Read(ref target);
        while (candidate > seen)
        {
            var previous = Interlocked.CompareExchange(ref target, candidate, seen);
            if (previous == seen)
            {
                return;
            }

            seen = previous;
        }
    }

    /// <summary>Returns the iteration count, from RTSP_WAVEFRONT_INTEGRATION_ITERATIONS when set.</summary>
    private static int Iterations(int fallback) => int.TryParse(Environment.GetEnvironmentVariable("RTSP_WAVEFRONT_INTEGRATION_ITERATIONS"), out var n) && n > 0 ? n : fallback;

    /// <summary>Checks the allocator invariants, no owner or slot left, then disposes the scheduler and checks it ended clean, with exact-once accounting when the helper-coded macroblocks are known.</summary>
    private static void Finish(H264WavefrontScheduler scheduler, long helperMacroblocks = -1)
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
        Assert.Equal(0, scheduler.SchedulerFaults);
        Assert.Equal(0, scheduler.JobFaults);
        Assert.Equal(0, scheduler.Inspect(static a => a.Busy));
        if (helperMacroblocks >= 0)
        {
            Assert.Equal(helperMacroblocks, charged + scheduler.EndedCharged() + discarded + scheduler.DiscardedPendingMacroblocks);
        }
    }

    /// <summary>Appends an evidence line to the file named by RTSP_WAVEFRONT_INTEGRATION_EVIDENCE, if set.</summary>
    private static void Report(string line)
    {
        var path = Environment.GetEnvironmentVariable("RTSP_WAVEFRONT_INTEGRATION_EVIDENCE");
        if (string.IsNullOrEmpty(path))
        {
            return;
        }

        lock (EvidenceGate)
        {
            File.AppendAllText(path, $"{line} ({Configuration}){Environment.NewLine}");
        }
    }

#if DEBUG
    /// <summary>The build configuration of the test assembly.</summary>
    private const string Configuration = "Debug";
#else
    /// <summary>The build configuration of the test assembly.</summary>
    private const string Configuration = "Release";
#endif
}
