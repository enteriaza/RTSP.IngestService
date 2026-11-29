// Stage 3d.1 tests of the deblocking linger (design revision 4, §21) with real helper threads and fake jobs that have
// a deblocking phase the owner opens. A helper whose picture has every code row claimed and deblocking not yet open
// stays attached, holding no unit and taking no lock, until deblocking opens (it then claims deblock rows), a decision
// is needed (urgency or unabsorbed mail: the existing Reevaluate and detach path follows), or the picture is
// abandoned, cancelled or closed. Helpers are held at known points with events (a gate inside the fake's pending read,
// the fake's unit gate), never with sleeps; timeouts only turn a hang into a failure. Every test ends by disposing the
// scheduler and checking threads, leaks, protocol violations and exact-once accounting, as the Stage 3b tests do.

using System.Collections.Concurrent;
using RTSP.IngestService.Media.Codecs.Video.H264.Encoder;

namespace RTSP.IngestService.Tests.Media.Codecs.H264;

/// <summary>The deblocking linger of the threaded wavefront scheduler.</summary>
[Collection(H264WavefrontTestGroup.Name)]
public sealed class H264WavefrontSchedulerLingerTests
{
    /// <summary>A helper that coded every row lingers attached without taking the lock, then claims every deblock row once the owner opens deblocking.</summary>
    [Fact]
    public void Linger_StaysAttachedThroughTheGapAndDeblocksOnceOpened()
    {
        var x = new Scope(slots: 1, helpers: 1);
        var owner = x.Owner(cap: 1).Register();
        owner.Publish(rows: 6, deblockRows: 6);
        Assert.True(SchedulerLedger.WaitUntil(() => owner.Job.PendingReads > 1_000), "the helper lingers");
        var reevaluations = Volatile.Read(ref x.Probe.Sections[(int)H264WavefrontSection.Reevaluate]);
        var reads = owner.Job.PendingReads;
        Assert.True(SchedulerLedger.WaitUntil(() => owner.Job.PendingReads > reads + 1_000), "the helper keeps lingering");
        Assert.Equal(reevaluations, Volatile.Read(ref x.Probe.Sections[(int)H264WavefrontSection.Reevaluate]));
        Assert.Equal((1, 1, 0), (owner.Job.Attached, owner.Job.Attaches, owner.Job.Detaches));
        Assert.Equal([0, 0, 0, 0], x.Exits);

        owner.Job.OpenDeblocking();
        Assert.True(owner.Job.SpinUntilDeblocked(), "the lingering helper deblocked the picture");
        Assert.Equal(6, owner.Job.HelperDeblockRows);
        Assert.Equal(6, owner.Job.HelperRows);
        Assert.Equal([1, 0, 0, 0], x.Exits);
        owner.CloseAndUnpublish();
        x.WaitIdle();
        Assert.Equal((1, 1), (owner.Job.Attaches, owner.Job.Detaches));
        Assert.Equal(owner.Job.HelperMacroblocks, x.Charged(owner.Slot));
        owner.Deregister();
        x.Finish();
    }

    /// <summary>Urgency (another slot's publication absorbed by an owner section) or unabsorbed mail interrupts a linger; the helper reaches the existing Reevaluate, which detaches it, and it serves the other slot.</summary>
    /// <param name="urgent">Whether the publication is absorbed (urgency) before the helper resumes, or left as mail.</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Linger_UrgencyOrMailInterruptsAndTheExistingDetachFollows(bool urgent)
    {
        var x = new Scope(slots: 2, helpers: 1);
        var a = x.Owner(cap: 1).Register();
        var b = x.Owner(cap: 1).Register();
        using var gate = new ManualResetEventSlim(false);
        a.Job.PendingGate = gate;
        a.Publish(rows: 4, deblockRows: 4);
        Assert.True(a.Job.PendingStalled.Wait(SchedulerLedger.Patience, TestContext.Current.CancellationToken), "the helper reached the linger");
        b.Publish(rows: 20);
        if (urgent)
        {
            AbsorbNow(x);
        }

        Assert.Equal(urgent, x.Scheduler.Inspect(static al => al.Urgent));
        gate.Set();
        b.Complete(code: false);
        Assert.Equal(20, b.Job.HelperRows);
        a.Job.OpenDeblocking();
        while (a.Job.OwnerDeblockUnit())
        {
        }

        Assert.True(a.Job.SpinUntilDeblocked());
        a.CloseAndUnpublish();
        x.WaitIdle();
        Assert.Equal([0, urgent ? 1 : 0, urgent ? 0 : 1, 0], x.Exits);
        Assert.Equal("Reevaluate:DetachThenReport", x.SectionAfterLinger(0));
        Assert.Equal(a.Job.Attaches, a.Job.Detaches);
        a.Deregister();
        b.Deregister();
        x.Finish();
    }

    /// <summary>Cancellation, abandonment or the owner's Close ends a linger; the helper detaches through the existing path and the owner's Close is never held by it.</summary>
    /// <param name="end">How the picture ends.</param>
    [Theory]
    [InlineData("Cancel")]
    [InlineData("Abort")]
    [InlineData("Close")]
    public void Linger_EndsOnCancellationAbortOrClose(string end)
    {
        var x = new Scope(slots: 1, helpers: 1);
        using var cancellation = new CancellationTokenSource();
        var owner = x.Owner(cap: 1);
        owner.Job.Token = cancellation.Token;
        owner.Register();
        owner.Publish(rows: 4, deblockRows: 4);
        Assert.True(SchedulerLedger.WaitUntil(() => owner.Job.PendingReads > 100), "the helper lingers");
        switch (end)
        {
            case "Cancel":
                cancellation.Cancel();
                break;
            case "Abort":
                owner.Job.Fail(new InvalidOperationException("Abandoned by the owner."));
                break;
            case "Close":
                Assert.True(owner.Job.Close(spin: true), "the owner's Close was not held by the lingering helper");
                break;
        }

        Assert.True(SchedulerLedger.WaitUntil(() => owner.Job.Attached == 0), "the helper left the picture");
        owner.CloseAndUnpublish();
        x.WaitIdle();
        Assert.Equal([0, 0, 0, 1], x.Exits);
        Assert.Equal("Reevaluate:DetachThenReport", x.SectionAfterLinger(0));
        Assert.Equal((1, 1, 0L), (owner.Job.Attaches, owner.Job.Detaches, owner.Job.HelperDeblockRows));
        Assert.Equal(owner.Job.HelperMacroblocks, x.Charged(owner.Slot));
        owner.Deregister();
        x.Finish();
    }

    /// <summary>Shutdown interrupts a linger (urgency); the helper detaches through the existing path and exits; the owner finishes alone.</summary>
    [Fact]
    public void Linger_EndsOnShutdown()
    {
        var x = new Scope(slots: 1, helpers: 1);
        var owner = x.Owner(cap: 1).Register();
        owner.Publish(rows: 4, deblockRows: 4);
        Assert.True(SchedulerLedger.WaitUntil(() => owner.Job.PendingReads > 100), "the helper lingers");
        x.Scheduler.Shutdown();
        Assert.True(SchedulerLedger.WaitUntil(() => x.Scheduler.LiveHelperThreads == 0), "the helper exited");
        owner.Job.OpenDeblocking();
        while (owner.Job.OwnerDeblockUnit())
        {
        }

        Assert.True(owner.Job.SpinUntilDeblocked());
        owner.CloseAndUnpublish();
        Assert.Equal([0, 1, 0, 0], x.Exits);
        Assert.Equal("Reevaluate:DetachThenReport", x.SectionAfterLinger(0));
        Assert.Equal((1, 1, 0L), (owner.Job.Attaches, owner.Job.Detaches, owner.Job.HelperDeblockRows));
        owner.Deregister();
        x.Finish();
    }

    /// <summary>Faults after a linger follow the existing paths: a scheduler fault retires the helper after it detaches, discarding its unreported service; a job fault is recorded in the job and the helper keeps serving.</summary>
    /// <param name="kind">Where the fault happens.</param>
    [Theory]
    [InlineData("Scheduler")]
    [InlineData("Job")]
    public void Linger_FaultsFollowTheExistingPaths(string kind)
    {
        var scheduler = kind == "Scheduler";
        var x = new Scope(slots: 1, helpers: 1) { FaultOnLinger = scheduler };
        var owner = x.Owner(cap: 1);
        owner.Job.ThrowOnDeblock = !scheduler;
        owner.Register();
        owner.Publish(rows: 4, deblockRows: 4);
        Assert.True(SchedulerLedger.WaitUntil(() => owner.Job.PendingReads > 100), "the helper lingers");
        owner.Job.OpenDeblocking();
        Assert.True(SchedulerLedger.WaitUntil(() => owner.Job.Detaches == 1), "the helper left the picture");
        while (owner.Job.OwnerDeblockUnit())
        {
        }

        Assert.True(owner.Job.SpinUntilDeblocked());
        owner.CloseAndUnpublish();
        x.WaitIdle();
        Assert.Equal([1, 0, 0, 0], x.Exits);
        Assert.Equal(0, owner.Job.HelperDeblockRows);
        if (scheduler)
        {
            Assert.Equal((1, 0, 1), (x.Scheduler.SchedulerFaults, x.Scheduler.JobFaults, x.Probe.SchedulerFaults));
            Assert.Equal(0, x.Scheduler.Inspect(static al => al.RunningHelpers));
            Assert.Equal(owner.Job.HelperMacroblocks, x.Scheduler.DiscardedPendingMacroblocks);
        }
        else
        {
            Assert.Equal((0, 1, 1), (x.Scheduler.SchedulerFaults, x.Scheduler.JobFaults, owner.Job.Failures));
            Assert.IsType<InvalidOperationException>(owner.Job.Failure);
            Assert.Equal(1, x.Scheduler.Inspect(static al => al.RunningHelpers));
            owner.Job.ThrowOnDeblock = false;
            owner.Publish(rows: 10);
            owner.Complete(code: false);
            Assert.Equal(14, owner.Job.HelperRows);
        }

        owner.Deregister();
        x.Finish(schedulerFaults: scheduler ? 1 : 0);
    }

    /// <summary>When a decision is already due as the rows run out (an unserved eligible slot), the helper does not linger: it never reads the pending state and goes straight to Reevaluate.</summary>
    [Fact]
    public void Linger_DoesNotStartWhenADecisionIsDue()
    {
        var x = new Scope(slots: 2, helpers: 1);
        var a = x.Owner(cap: 1).Register();
        var b = x.Owner(cap: 1).Register();
        using var gate = new ManualResetEventSlim(false);
        a.Job.UnitGate = gate;
        a.Publish(rows: 1, deblockRows: 2);
        Assert.True(a.Job.StallReached.Wait(SchedulerLedger.Patience, TestContext.Current.CancellationToken), "the helper is inside a unit");
        b.Publish(rows: 20);
        AbsorbNow(x);
        Assert.True(x.Scheduler.Inspect(static al => al.Urgent));
        Assert.True(a.Job.OwnerUnit(), "the owner claimed the only row");
        gate.Set();
        b.Complete(code: false);
        a.Job.OpenDeblocking();
        while (a.Job.OwnerDeblockUnit())
        {
        }

        Assert.True(a.Job.SpinUntilDeblocked());
        a.CloseAndUnpublish();
        x.WaitIdle();
        Assert.Equal([0, 0, 0, 0], x.Exits);
        Assert.Equal(0, a.Job.PendingReads);
        a.Deregister();
        b.Deregister();
        x.Finish();
    }

    /// <summary>Over many pictures with lingering helpers, each attachment names the open picture, every attachment is detached once, and the accounting balances with no rejected (stale-operation) call.</summary>
    [Fact]
    public void Linger_AcrossPicturesUsesOnlyTheCurrentAttachment()
    {
        const int Pictures = 100;
        var x = new Scope(slots: 1, helpers: 2, log: false);
        var owner = x.Owner(cap: 2).Register();
        for (var p = 1; p <= Pictures; p++)
        {
            var reads = owner.Job.PendingReads;
            owner.Publish(rows: 6, deblockRows: 6);
            if (p % 2 == 0)
            {
                while (owner.Job.OwnerUnit())
                {
                }
            }

            Assert.True(owner.Job.SpinUntilDone());
            if (p % 2 == 1)
            {
                Assert.True(SchedulerLedger.SpinUntil(() => owner.Job.PendingReads > reads || owner.Job.Attached == 0));
            }

            owner.Job.OpenDeblocking();
            while (owner.Job.OwnerDeblockUnit())
            {
            }

            Assert.True(owner.Job.SpinUntilDeblocked());
            owner.CloseAndUnpublish();
        }

        x.WaitIdle();
        var generations = owner.Job.AttachGenerations.ToArray();
        Assert.All(generations, static g => Assert.InRange(g, 1, Pictures));
        Assert.True(generations.Zip(generations.Skip(1)).All(static p => p.First <= p.Second), "attachments follow the pictures in order");
        Assert.Equal(owner.Job.Attaches, owner.Job.Detaches);
        Assert.True(x.Exits.Sum() > 0, "helpers lingered");
        H264WavefrontSchedulerTests.Report($"linger across pictures {H264WavefrontSchedulerTests.Configuration}: {Pictures} pictures, {owner.Job.Attaches} attachments, exits opened/urgent/mail/ended {string.Join('/', x.Exits)}, helper code rows {owner.Job.HelperRows}, helper deblock rows {owner.Job.HelperDeblockRows}");
        owner.Deregister();
        x.Finish();
    }

    /// <summary>The linger allocates nothing: with no probe (the production path), helper threads allocate 0 bytes between consecutive units over pictures in which every deblock row follows a linger.</summary>
    [Fact]
    public void Linger_AllocatesNothing()
    {
        const int Warmup = 100;
        const int Measured = 300;
        var ledger = new SchedulerLedger();
        var scheduler = new H264WavefrontScheduler(1, 1, 64, 0, 4);
        var job = new FakeSchedulerJob(ledger, rowWidth: 4) { MeasureAllocations = true };
        var owner = new TestOwner(scheduler, ledger, 1, job).Register();
        long lingered = 0, deblockRows = 0;
        for (var p = 1; p <= Warmup + Measured; p++)
        {
            if (p == Warmup + 1)
            {
                Volatile.Write(ref ledger.Measuring, 1);
            }

            var reads = job.PendingReads;
            var deblocked = job.HelperDeblockRows;
            owner.Publish(rows: 4, deblockRows: 4);
            Assert.True(job.SpinUntilDone());
            Assert.True(SchedulerLedger.SpinUntil(() => job.PendingReads > reads + 10), "the helper lingers");
            job.OpenDeblocking();
            Assert.True(job.SpinUntilDeblocked());
            owner.CloseAndUnpublish();
            if (p > Warmup)
            {
                lingered++;
                deblockRows += job.HelperDeblockRows - deblocked;
            }
        }

        Volatile.Write(ref ledger.Measuring, 0);
        owner.Deregister();
        scheduler.Dispose();
        Assert.True(scheduler.Joined);
        Assert.True(ledger.Violations == 0, ledger.First);
        var bytes = Interlocked.Read(ref ledger.HelperAllocated);
        var intervals = Interlocked.Read(ref ledger.HelperIntervals);
        H264WavefrontSchedulerTests.Report($"linger allocation {H264WavefrontSchedulerTests.Configuration}: {lingered} measured pictures each with a linger, helper deblock rows {deblockRows}, helper inter-unit intervals {intervals}, helper bytes {bytes}");
        Assert.Equal(Measured * 4, deblockRows);
        Assert.True(intervals >= Measured * 8, $"only {intervals} helper intervals measured");
        Assert.True(bytes == 0, $"helpers allocated {bytes} bytes in {intervals} intervals");
    }

    /// <summary>Runs an owner section (register and deregister an owner), which absorbs all pending mail.</summary>
    private static void AbsorbNow(Scope x)
    {
        Assert.True(x.Scheduler.RegisterOwner());
        Assert.True(x.Scheduler.DeregisterOwner());
    }

    /// <summary>One test's scheduler, probe, ledger, fake jobs and helper event log.</summary>
    private sealed class Scope
    {
        /// <summary>Every job created.</summary>
        private readonly ConcurrentQueue<FakeSchedulerJob> _jobs = new();

        /// <summary>Helper activities and sections, in order per helper.</summary>
        private readonly ConcurrentQueue<(int Helper, string Event)> _log = new();

        /// <summary>Linger exits by reason: opened, urgent, mail, ended.</summary>
        private readonly int[] _exits = new int[4];

        /// <summary>1 once the injected linger fault fired.</summary>
        private int _faulted;

        /// <summary>Initializes a new instance of the <see cref="Scope"/> class.</summary>
        public Scope(int slots, int helpers, int processors = 64, int quantum = 4, bool log = true)
        {
            Probe.AfterActivity = (h, a) =>
            {
                if (a >= H264WavefrontHelperActivity.LingerOpened)
                {
                    Interlocked.Increment(ref _exits[a - H264WavefrontHelperActivity.LingerOpened]);
                }

                if (log)
                {
                    _log.Enqueue((h, a.ToString()));
                }

                if (FaultOnLinger && a >= H264WavefrontHelperActivity.LingerOpened && Interlocked.Exchange(ref _faulted, 1) == 0)
                {
                    throw new InvalidOperationException("Injected scheduler fault after a linger.");
                }
            };
            if (log)
            {
                Probe.AfterSection = (h, s, r) => _log.Enqueue((h, $"{s}:{r}"));
            }

            Scheduler = new H264WavefrontScheduler(slots, helpers, processors, 0, quantum, Probe);
        }

        /// <summary>Gets the ledger.</summary>
        public SchedulerLedger Ledger { get; } = new();

        /// <summary>Gets the probe.</summary>
        public ScriptedProbe Probe { get; } = new();

        /// <summary>Gets the scheduler.</summary>
        public H264WavefrontScheduler Scheduler { get; }

        /// <summary>Gets or sets whether the first linger exit's probe callback throws (a scheduler fault).</summary>
        public bool FaultOnLinger { get; init; }

        /// <summary>Gets the linger exits so far: opened, urgent, mail, ended.</summary>
        public int[] Exits => [Volatile.Read(ref _exits[0]), Volatile.Read(ref _exits[1]), Volatile.Read(ref _exits[2]), Volatile.Read(ref _exits[3])];

        /// <summary>Creates an owner with a new job.</summary>
        public TestOwner Owner(int cap)
        {
            var job = new FakeSchedulerJob(Ledger, rowWidth: 4);
            _jobs.Enqueue(job);
            return new TestOwner(Scheduler, Ledger, cap, job);
        }

        /// <summary>Returns the first section a helper ended after its first linger exit, as "section:result", or null.</summary>
        public string? SectionAfterLinger(int helper)
        {
            var lingered = false;
            foreach (var (h, e) in _log)
            {
                if (h != helper)
                {
                    continue;
                }

                if (e.StartsWith("Linger", StringComparison.Ordinal))
                {
                    lingered = true;
                }
                else if (lingered && e.Contains(':', StringComparison.Ordinal))
                {
                    return e;
                }
            }

            return null;
        }

        /// <summary>Waits until no helper holds a budget unit.</summary>
        public void WaitIdle() => Assert.True(SchedulerLedger.WaitUntil(() => Scheduler.Inspect(static a => a.Busy == 0)), "every helper released its grant");

        /// <summary>Returns the macroblocks charged to a slot's live incarnation.</summary>
        public long Charged(int slot) => Scheduler.Inspect(a => a.GetSlot(slot).Charged);

        /// <summary>Disposes the scheduler and checks threads, leaks, violations, faults and the accounting ledger.</summary>
        public void Finish(int schedulerFaults = 0)
        {
            Scheduler.Dispose();
            Assert.True(Scheduler.Joined, "every helper thread joined");
            Assert.Equal(0, Scheduler.LiveHelperThreads);
            Assert.True(Ledger.Violations == 0, Ledger.First);
            Assert.Null(Scheduler.Inspect(a => SchedulerChecks.Check(a, Ledger)));
            Assert.Equal(schedulerFaults, Scheduler.SchedulerFaults);
            Assert.Equal(0, Scheduler.DetachFaults);
            var (busy, terminal, held, live, discarded) = Scheduler.Inspect(static a =>
            {
                var terminal = Enumerable.Range(0, a.HelperCount).All(h => a.GetHelper(h).Status is WavefrontHelperStatus.Exited or WavefrontHelperStatus.Retired);
                var held = Enumerable.Range(0, a.SlotCount).Sum(s => a.GetSlot(s).Occupancy);
                var live = Enumerable.Range(0, a.SlotCount).Where(s => a.GetSlot(s).Registered).Sum(s => a.GetSlot(s).Charged);
                return (a.Busy, terminal, held, live, a.DiscardedCharge);
            });
            Assert.Equal(0, busy);
            Assert.True(terminal, "every helper exited or retired");
            Assert.Equal(0, held);
            Assert.Equal(_jobs.Sum(j => j.HelperMacroblocks), live + Scheduler.EndedCharged() + discarded + Scheduler.DiscardedPendingMacroblocks);
            foreach (var job in _jobs)
            {
                Assert.Equal(0, job.Attached);
                Assert.Equal(job.Attaches, job.Detaches);
            }
        }
    }
}
