// Stage 3d.1 tests of the real job's IsDeblockingPending and of the deblocking linger in the encoder (design revision 4,
// §21). Job-state checks run on the encoding thread inside the wavefront probe with a scheduler whose helper budget is
// zero, so no pool helper interferes; a helper that must claim the final row is a test thread attaching directly.
// Encoder-level checks use real pool helpers, steered at wavefront points so that the owner, or a helper, codes the
// final row; output is compared with serial coding. Timeouts only turn a hang into a failure.

using System.Collections.Concurrent;
using RTSP.IngestService.Media.Codecs.Video.H264.Encoder;

namespace RTSP.IngestService.Tests.Media.Codecs.H264;

/// <summary>The job's deblocking-pending state and the encoder-level deblocking linger.</summary>
[Collection(H264WavefrontTestGroup.Name)]
public sealed class H264WavefrontJobLingerTests
{
    /// <summary>The macroblock rows of the 160x96 test pictures.</summary>
    private const int Rows = 6;

    /// <summary>Pending is false while code rows remain, true once the final row is claimed (here by the owner) until deblocking opens, false between pictures; reads allocate nothing.</summary>
    [Fact]
    public void DeblockingPending_FollowsTheFinalRowClaimAndDeblockingOpening()
    {
        var options = H264EncoderTestSupport.Options(160, 96) with { MaxReferenceFrames = 1 };
        using var scheduler = Idle();
        H264WavefrontJob job = null!;
        var seen = new List<(long Generation, string Point, bool Pending)>();
        long readBytes = -1;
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
                    seen.Add((g, "band 0", job.IsDeblockingPending));
                    break;
                case H264WavefrontPoint.RowClaim:
                    seen.Add((g, $"row {row} claimed", job.IsDeblockingPending));
                    break;
                case H264WavefrontPoint.RowComplete when row == Rows - 1:
                    seen.Add((g, "final row coded", job.IsDeblockingPending));
                    if (g == 2)
                    {
                        var start = GC.GetAllocatedBytesForCurrentThread();
                        var all = true;
                        for (var i = 0; i < 100_000; i++)
                        {
                            all &= job.IsDeblockingPending;
                        }

                        readBytes = all ? GC.GetAllocatedBytesForCurrentThread() - start : -2;
                    }

                    break;
                case H264WavefrontPoint.DeblockStart when column == 0 && row == 0:
                    seen.Add((g, "deblocking open", job.IsDeblockingPending));
                    break;
            }
        }

        using var encoder = Encoder(options, scheduler, 2, Observe);
        job = encoder.Wavefront!;
        Assert.False(job.IsDeblockingPending, "nothing before the first picture");
        var units = new List<H264EncodedAccessUnit>();
        for (var i = 0; i < 3; i++)
        {
            using var frame = H264EncoderTestSupport.CreateFrame(SyntheticPattern.Motion, 160, 96, i);
            encoder.Encode(frame, units, cancellationToken: TestContext.Current.CancellationToken);
            units.ForEach(static u => u.Dispose());
            units.Clear();
            Assert.False(job.IsDeblockingPending, "nothing once the picture completed and closed");
        }

        var expected = new List<(long, string, bool)>();
        for (var g = 1; g <= 3; g++)
        {
            if (g > 1)
            {
                expected.Add((g, "band 0", false));
            }

            for (var row = 0; row < Rows; row++)
            {
                expected.Add((g, $"row {row} claimed", row == Rows - 1));
            }

            expected.Add((g, "final row coded", true));
            expected.Add((g, "deblocking open", false));
        }

        Assert.Equal(expected, seen);
        Assert.Equal(0, readBytes);
        encoder.Dispose();
        Finish(scheduler);
    }

    /// <summary>Pending becomes false at once when the picture is abandoned or cancelled in the gap, and stays false.</summary>
    /// <param name="cancel">Whether the picture is cancelled (otherwise abandoned by a failure).</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void DeblockingPending_FalseOnceAbandonedOrCancelled(bool cancel)
    {
        var options = H264EncoderTestSupport.Options(160, 96);
        using var scheduler = Idle();
        using var cancellation = new CancellationTokenSource();
        H264WavefrontJob job = null!;
        bool? before = null, after = null;
        using var encoder = Encoder(options, scheduler, 2, (point, worker, row, column) =>
        {
            if (worker == 0 && point == H264WavefrontPoint.RowComplete && row == Rows - 1)
            {
                before = job.IsDeblockingPending;
                if (cancel)
                {
                    cancellation.Cancel();
                }
                else
                {
                    job.Fail(new InvalidOperationException("Abandoned in the deblocking gap."));
                }

                after = job.IsDeblockingPending;
            }
        });

        job = encoder.Wavefront!;
        var units = new List<H264EncodedAccessUnit>();
        using (var frame = H264EncoderTestSupport.CreateFrame(SyntheticPattern.Motion, 160, 96, 0))
        {
            if (cancel)
            {
                Assert.ThrowsAny<OperationCanceledException>(() => encoder.Encode(frame, units, cancellationToken: cancellation.Token));
            }
            else
            {
                Assert.Throws<InvalidOperationException>(() => encoder.Encode(frame, units, cancellationToken: TestContext.Current.CancellationToken));
            }
        }

        Assert.Equal<(bool?, bool?)>((true, false), (before, after));
        Assert.False(job.IsDeblockingPending);
        encoder.Dispose();
        Finish(scheduler);
    }

    /// <summary>When a helper claims the final row, pending is true from its claim (not before), while the owner is still coding; the output equals serial coding.</summary>
    [Fact]
    public void DeblockingPending_TrueWhenAHelperClaimsTheFinalRow()
    {
        var options = H264EncoderTestSupport.Options(160, 96) with { MaxReferenceFrames = 1 };
        using var scheduler = Idle();
        using var claimed = new ManualResetEventSlim(false);
        var failures = new ConcurrentQueue<Exception>();
        H264WavefrontJob job = null!;
        bool? beforeClaim = null, atClaim = null, ownerWaited = null;
        Thread? helper = null;
        var helperWorker = 0;
        void Observe(H264WavefrontPoint point, int worker, int row, int column)
        {
            if (worker == 0 && point == H264WavefrontPoint.RowClaim && row == Rows - 2 && helper is null)
            {
                beforeClaim = job.IsDeblockingPending;
                var (v, g) = (job.Version, job.Generation);
                helper = new Thread(() =>
                {
                    try
                    {
                        if (!job.TryAttach(v, g, 2, out var k))
                        {
                            throw new InvalidOperationException("The helper could not attach.");
                        }

                        helperWorker = k;
                        while (job.RunUnit(k) >= 0)
                        {
                        }

                        job.Detach(k);
                    }
                    catch (Exception e)
                    {
                        failures.Enqueue(e);
                        claimed.Set();
                    }
                });
                helper.Start();
                ownerWaited = claimed.Wait(SchedulerLedger.Patience);
            }
            else if (worker > 0 && point == H264WavefrontPoint.RowClaim && row == Rows - 1)
            {
                atClaim = job.IsDeblockingPending;
                claimed.Set();
            }
        }

        using var encoder = Encoder(options, scheduler, 2, Observe);
        job = encoder.Wavefront!;
        var actual = H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, 1);
        Assert.True(helper!.Join(SchedulerLedger.Patience));
        Assert.Empty(failures);
        Assert.Equal<(bool?, bool?, bool?)>((false, true, true), (beforeClaim, atClaim, ownerWaited));
        Assert.Equal(helperWorker, job.RowWorkers[Rows - 1]);
        Assert.False(job.IsDeblockingPending);
        AssertSame(Serial(options, 1), actual);
        encoder.Dispose();
        Finish(scheduler);
    }

    /// <summary>With real pool helpers held until the owner has claimed the final row, a helper lingers through the gap in every picture and deblocks once the owner opens deblocking; the output equals serial coding.</summary>
    [Fact]
    public void Encoder_OwnerCodesTheFinalRowAndLingeringHelpersDeblock()
    {
        const int Pictures = 6;
        var options = H264EncoderTestSupport.Options(176, 112) with { MaxReferenceFrames = 1 };
        const int Last = 6;
        var probe = new LingerProbe();
        using var scheduler = new H264WavefrontScheduler(4, 2, 64, 0, 4, probe);
        H264WavefrontJob job = null!;
        long lastClaimed = 0, helperDeblocked = 0, unitsAtClaim = 0;
        var ownerFinal = 0;
        var helperDeblockPictures = 0;
        void Observe(H264WavefrontPoint point, int worker, int row, int column)
        {
            var g = job.Generation;
            if (worker > 0)
            {
                if (point == H264WavefrontPoint.HelperAttach && !SchedulerLedger.SpinUntil(() => Volatile.Read(ref lastClaimed) >= g))
                {
                    throw new TimeoutException("The owner never claimed the final row.");
                }

                if (point == H264WavefrontPoint.DeblockStart)
                {
                    Volatile.Write(ref helperDeblocked, g);
                }

                return;
            }

            switch (point)
            {
                case H264WavefrontPoint.RowClaim when row == Last:
                    Volatile.Write(ref unitsAtClaim, probe.Units);
                    Volatile.Write(ref lastClaimed, g);
                    break;
                case H264WavefrontPoint.RowComplete when row == Last:
                    if (!SchedulerLedger.SpinUntil(() => probe.Units > Volatile.Read(ref unitsAtClaim)))
                    {
                        throw new TimeoutException("No helper ran out of rows.");
                    }

                    break;
                case H264WavefrontPoint.DeblockComplete when column == 2:
                    if (!SchedulerLedger.SpinUntil(() => Volatile.Read(ref helperDeblocked) >= g))
                    {
                        throw new TimeoutException("No lingering helper deblocked.");
                    }

                    break;
                case H264WavefrontPoint.PictureComplete:
                    ownerFinal += job.RowWorkers[Last] == 0 ? 1 : 0;
                    var helperRows = 0;
                    for (var w = 1; w < job.Workers.Length; w++)
                    {
                        helperRows += job.Workers[w].DeblockRows;
                    }

                    helperDeblockPictures += helperRows > 0 ? 1 : 0;
                    break;
            }
        }

        using var encoder = Encoder(options, scheduler, 2, Observe);
        job = encoder.Wavefront!;
        var actual = H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, Pictures);
        encoder.Dispose();
        Assert.Equal((Pictures, Pictures), (ownerFinal, helperDeblockPictures));
        Assert.True(probe.Exits[0] >= Pictures, $"lingers ending at the opening: {probe.Exits[0]}");
        H264WavefrontSchedulerTests.Report($"encoder linger, owner codes the final row {H264WavefrontSchedulerTests.Configuration}: {Pictures} pictures, linger exits opened/urgent/mail/ended {string.Join('/', probe.Exits)}");
        AssertSame(Serial(options, Pictures), actual);
        Finish(scheduler);
    }

    /// <summary>With real pool helpers, a helper codes the final row of every picture (the owner, after each row it completes, waits for that claim), sees pending at that claim, and then deblocks after a linger or directly; the output equals serial coding.</summary>
    [Fact]
    public void Encoder_HelperCodesTheFinalRowThenDeblocks()
    {
        const int Pictures = 6;
        var options = H264EncoderTestSupport.Options(176, 112) with { MaxReferenceFrames = 1 };
        const int Last = 6;
        var probe = new LingerProbe();
        using var scheduler = new H264WavefrontScheduler(4, 2, 64, 0, 4, probe);
        H264WavefrontJob job = null!;
        long helperClaimed = 0;
        var pendingAtClaim = 0;
        var helperFinal = 0;
        void Observe(H264WavefrontPoint point, int worker, int row, int column)
        {
            var g = job.Generation;
            if (worker > 0 && point == H264WavefrontPoint.RowClaim && row == Last)
            {
                Interlocked.Add(ref pendingAtClaim, job.IsDeblockingPending ? 1 : 0);
                Volatile.Write(ref helperClaimed, g);
            }
            else if (worker == 0 && point == H264WavefrontPoint.RowComplete && row < Last && !SchedulerLedger.SpinUntil(() => Volatile.Read(ref helperClaimed) >= g))
            {
                throw new TimeoutException("No helper claimed the final row.");
            }
            else if (worker == 0 && point == H264WavefrontPoint.PictureComplete)
            {
                helperFinal += job.RowWorkers[Last] != 0 ? 1 : 0;
            }
        }

        using var encoder = Encoder(options, scheduler, 2, Observe);
        job = encoder.Wavefront!;
        var actual = H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, Pictures);
        encoder.Dispose();
        Assert.Equal((Pictures, Pictures), (helperFinal, pendingAtClaim));
        H264WavefrontSchedulerTests.Report($"encoder linger, a helper codes the final row {H264WavefrontSchedulerTests.Configuration}: {Pictures} pictures, linger exits opened/urgent/mail/ended {string.Join('/', probe.Exits)}");
        AssertSame(Serial(options, Pictures), actual);
        Finish(scheduler);
    }

    /// <summary>Returns a scheduler whose helper budget is zero once an owner registers, so no pool helper ever attaches.</summary>
    private static H264WavefrontScheduler Idle() => new(4, 1, 1, 0, 4);

    /// <summary>Creates an encoder on the scheduler lane with every picture size eligible.</summary>
    private static H264Encoder Encoder(H264EncoderOptions options, H264WavefrontScheduler scheduler, int cap, H264WavefrontProbe probe) =>
        new(options, new H264EncoderTestHooks { WavefrontProbe = probe }, new H264EncoderParallelism(scheduler, cap, minParallelMacroblocks: 1));

    /// <summary>Encodes frames serially.</summary>
    private static List<EncodedFrame> Serial(H264EncoderOptions options, int count)
    {
        using var encoder = new H264Encoder(options);
        return H264EncoderTestSupport.EncodeAll(encoder, SyntheticPattern.Motion, count);
    }

    /// <summary>Asserts identical access units, reconstructions and statistics.</summary>
    private static void AssertSame(List<EncodedFrame> expected, List<EncodedFrame> actual)
    {
        Assert.Equal(expected.Count, actual.Count);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.True(expected[i].Data.AsSpan().SequenceEqual(actual[i].Data), $"access unit {i} differs");
            Assert.True(expected[i].Reconstruction.AsSpan().SequenceEqual(actual[i].Reconstruction), $"reconstruction {i} differs");
            Assert.Equal(expected[i].Statistics, actual[i].Statistics);
        }
    }

    /// <summary>Checks the allocator invariants, then disposes the scheduler and checks that it ended clean.</summary>
    private static void Finish(H264WavefrontScheduler scheduler)
    {
        Assert.Null(scheduler.Inspect(static a => SchedulerChecks.Check(a, new SchedulerLedger())));
        Assert.Equal(0, scheduler.Inspect(static a => a.ActiveOwners));
        scheduler.Dispose();
        Assert.True(scheduler.Joined);
        Assert.Equal(0, scheduler.LiveHelperThreads);
        Assert.Equal(0, scheduler.SchedulerFaults);
        Assert.Equal(0, scheduler.DetachFaults);
        Assert.Equal(0, scheduler.Inspect(static a => a.Busy));
    }

    /// <summary>A scheduler probe counting helper units and linger exits.</summary>
    private sealed class LingerProbe : IH264WavefrontSchedulerProbe
    {
        /// <summary>Linger exits: opened, urgent, mail, ended.</summary>
        private readonly int[] _exits = new int[4];

        /// <summary>Helper units run (claimed or not).</summary>
        private long _units;

        /// <summary>Gets the helper units run.</summary>
        public long Units => Interlocked.Read(ref _units);

        /// <summary>Gets the linger exits: opened, urgent, mail, ended.</summary>
        public int[] Exits => [Volatile.Read(ref _exits[0]), Volatile.Read(ref _exits[1]), Volatile.Read(ref _exits[2]), Volatile.Read(ref _exits[3])];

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
            if (activity == H264WavefrontHelperActivity.Unit)
            {
                Interlocked.Increment(ref _units);
            }
            else if (activity >= H264WavefrontHelperActivity.LingerOpened)
            {
                Interlocked.Increment(ref _exits[activity - H264WavefrontHelperActivity.LingerOpened]);
            }
        }

        /// <inheritdoc/>
        public void OnFault(int helper, Exception error, bool retired)
        {
        }
    }
}
